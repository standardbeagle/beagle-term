using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Handles all session.* RPC methods: create, attach, detach, close,
/// list, rename, resize, input.
///
/// Manages PTY sessions (ManagedSession) and delegates PS session listing
/// to <see cref="PsRpcHandler"/>.
/// </summary>
internal sealed class SessionRpcHandler : RpcHandlerBase
{
    private readonly ConcurrentDictionary<string, ManagedSession> _sessions;
    private readonly ConcurrentDictionary<string, ServerClient> _clients;
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers;
    private readonly PsRpcHandler _psHandler;

    private int _sessionCounter;

    public SessionRpcHandler(
        ConcurrentDictionary<string, ManagedSession> sessions,
        ConcurrentDictionary<string, ServerClient> clients,
        ConcurrentDictionary<string, SessionManagerInstance> sessionManagers,
        PsRpcHandler psHandler)
    {
        _sessions = sessions;
        _clients = clients;
        _sessionManagers = sessionManagers;
        _psHandler = psHandler;

        Register("session.create", RpcWork.NewWork, HandleSessionCreate);
        Register("session.attach", RpcWork.Plumbing, HandleSessionAttach);
        Register("session.detach", RpcWork.Plumbing, HandleSessionDetach);
        Register("session.close", RpcWork.Plumbing, HandleSessionClose);
        Register("session.list", RpcWork.Plumbing, HandleSessionList);
        Register("session.rename", RpcWork.Plumbing, HandleSessionRename);
        Register("session.resize", RpcWork.Plumbing, HandleSessionResize);
        Register("session.input", RpcWork.Plumbing, HandleSessionInput);
    }

    /// <summary>
    /// Detaches all sessions attached to the specified client. Called during client disconnect cleanup.
    /// </summary>
    internal void DetachClient(string clientId)
    {
        foreach (var (_, session) in _sessions)
        {
            // Id-checked atomic detach: a plain AttachedClientId==clientId check-then-Detach races a
            // concurrent Attach(newClient) and could clear the freshly-attached client.
            session.DetachIf(clientId);
        }
    }

    /// <summary>
    /// Disposes all sessions and clears the dictionary. Called during server shutdown.
    /// </summary>
    internal void DisposeAll()
    {
        foreach (var (_, session) in _sessions)
        {
            session.Exited -= OnSessionExited;
            session.Dispose();
        }
        _sessions.Clear();
    }

    /// <summary>
    /// Disposes and removes sessions whose PTY exited before <paramref name="cutoff"/>. The
    /// <c>session.*</c> counterpart of <see cref="SessionManagerInstance.ReapExitedProcesses(DateTime)"/>,
    /// with the same grace: an exited session is kept for the TTL so a GUI that was disconnected
    /// at exit time still learns the exit code (via <c>session.list</c> / <c>session.attach</c>)
    /// when it reattaches. Running sessions are never touched.
    /// </summary>
    internal int ReapExitedSessions(DateTime cutoff) =>
        ReapExitedSessions(_sessions, cutoff, s => s.Exited -= OnSessionExited);

    /// <summary>
    /// The reaping policy over the session map directly, so it is unit-testable without a server:
    /// the shared <see cref="ExitedPtyRetention.Reap{T}"/>, with "exited" as
    /// <c>ManagedSession</c> spells it (see its <c>ExitFinalisedAt</c>). <paramref name="onRemoved"/>
    /// runs after a session has been won from the map and before it is disposed (the caller
    /// unhooks its exit handler there).
    /// </summary>
    internal static int ReapExitedSessions(
        ConcurrentDictionary<string, ManagedSession> sessions, DateTime cutoff,
        Action<ManagedSession>? onRemoved = null)
        => ExitedPtyRetention.Reap(sessions, cutoff, onRemoved);

    /// <summary>
    /// Saves all session metadata to the provided list for crash recovery.
    /// </summary>
    internal List<SessionInfo> GetSessionInfos()
    {
        var infos = new List<SessionInfo>();
        foreach (var (_, session) in _sessions)
        {
            infos.Add(new SessionInfo
            {
                Id = session.Id,
                Name = session.Name,
                Command = session.Command,
                Cwd = session.Cwd,
                Pid = session.Pid,
                State = session.AttachedClientId is not null ? SessionState.Running : SessionState.Detached,
                Created = session.Created,
                LastAttached = session.LastAttached
            });
        }
        return infos;
    }

    /// <summary>Public (allowlisted) text for a <c>session.create</c> whose PTY would not start.</summary>
    internal const string SpawnFailedMessage = "The terminal could not be started";

    /// <summary>The PTY spawn. Test seam, as <see cref="SessionManagerInstance.SpawnPtyAsync"/>.</summary>
    internal Func<Porta.Pty.PtyOptions, CancellationToken, Task<IPtyConnection>> SpawnPtyAsync { get; set; }
        = PortaPtySpawn.SpawnAsync;

    private async Task HandleSessionCreate(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var command = request.GetStringParam("command") ?? ShellResolver.GetDefaultShell();

        // Resolve CWD: prefer request param, then the PS host's tracked CWD
        // (which reflects user's cd commands), then $HOME. Never use
        // Environment.CurrentDirectory — the daemon may have inherited a
        // Windows-mapped path like /mnt/c/Windows from wsl.exe.
        var cwd = request.GetStringParam("cwd");
        var psSessionId = request.GetStringParam("psSessionId");
        if (string.IsNullOrEmpty(cwd))
        {
            // Look up PS host by psSessionId (per-tab), falling back to client-level lookup
            var psSm = psSessionId != null && _sessionManagers.TryGetValue(psSessionId, out var bySession)
                ? bySession
                : null;
            if (psSm != null)
                cwd = psSm.Cwd;
            cwd ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        var name = request.GetStringParam("name")
            ?? $"session-{Interlocked.Increment(ref _sessionCounter)}";

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        // Non-positive is "not measured yet" and gets the default; an oversized geometry is
        // refused before anything is allocated for it.
        if (cols <= 0) cols = 80;
        if (rows <= 0) rows = 24;
        if (!TerminalGeometry.IsValid(cols, rows))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    TerminalGeometry.InvalidMessage, cancellationToken);
            }
            return;
        }

        // Parse args array from request
        var args = Array.Empty<string>();
        if (request.GetParam("args") is { } argsEl && argsEl.ValueKind == JsonValueKind.Array)
        {
            args = argsEl.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.String)
                .Select(a => a.GetString()!)
                .ToArray();
        }

        var sessionId = Guid.NewGuid().ToString("N");
        ServerLog.Log($"Creating session {sessionId}: command={CommandLog.Name(command, args)} cwd={cwd} cols={cols} rows={rows}");

        // The same environment and command resolution a process.spawn PTY gets (PtyEnvironment):
        // server env + the owning PS session's overlay (so $env:XXX changes propagate) + terminal
        // vars. The overlay only — never the runspace, which failed the create whenever a command
        // had been running longer than the read wait.
        var envSm = psSessionId != null && _sessionManagers.TryGetValue(psSessionId, out var envBySession)
            ? envBySession
            : null;
        var agent = Secrets.AgentStart.Agent(command, args) is not null;
        var ptyEnv = PtyEnvironment.Build(cols.Value, rows.Value, envSm?.SnapshotEnvironmentOverlay(),
            agent: agent, claudeTui: envSm?.ClaudeTuiSetting);
        var (program, programArgs) = SpawnCommandResolver.ApplyEnvPrefix(command, args, ptyEnv);
        var (app, commandLine) = AiCliOverride.Resolve(program, programArgs);
        // Found the way the user's shell would find it, as process.spawn does (SpawnCommandResolver);
        // ptyEnv's PATH is the owning session's own, searched first.
        var executable = app;

        IPtyConnection ptyConnection;
        try
        {
            SpawnCommandResolver.ThrowIfFolderIsGone(command, cwd);
            executable = SpawnCommandResolver.Resolve(app, ptyEnv, message => ServerLog.Log($"session.create: {message}"));
            // E2E only, as process.spawn (MinimalShells): no profile or rc files in a test run's shells.
            (executable, commandLine) = MinimalShellPolicy.Apply(executable, commandLine);
            SpawnCommandResolver.ThrowIfUnresolvedForPty(executable);
            ptyConnection = await SpawnPtyAsync(new Porta.Pty.PtyOptions
            {
                App = executable,
                CommandLine = commandLine,
                Cols = cols.Value,
                Rows = rows.Value,
                Cwd = cwd,
                Name = $"beagle-session-{sessionId}",
                Environment = ptyEnv
            }, cancellationToken);
        }
        catch (Exception ex) when (SpawnCommandResolver.TranslateStartFailure(ex, executable) is
            ExecutableNotFoundException notFound)
        {
            RpcErrorScrub.LogFault("session.create", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, notFound.Message,
                new { command = notFound.Command, reason = notFound.Reason }, cancellationToken);
            return;
        }
        catch (PtyHost.PtyHostSpawnUnsureException ex)
        {
            RpcErrorScrub.LogFault("session.create", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, ex.Message,
                new { command, reason = PtyHost.PtyHostSpawnUnsureException.Reason }, cancellationToken);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any other start failure (a refused cwd, an exhausted pty pool, a ConPTY fault) used
            // to escape to the dispatcher's catch-all: answered, but not as a session.create
            // failure the client could tell apart. Fixed text — the exception names host paths
            // (security rule 3) — and the request's id.
            RpcErrorScrub.LogFault("session.create", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, SpawnFailedMessage,
                new { command, reason = "spawn-failed" }, cancellationToken);
            return;
        }
        ServerLog.Log($"PTY spawned pid={ptyConnection.Pid} session={sessionId}");

        // Same cols/rows the PTY was spawned with: the session's screen is laid out at this
        // width, so a mismatch shows as wrongly-wrapped text in the first painted snapshot.
        ManagedSession session;
        try
        {
            session = new ManagedSession(
                sessionId, name, command, cwd, ptyConnection, cols.Value, rows.Value, agent);
            session.Exited += OnSessionExited;
            // expectPaint: false — a brand-new session has nothing on its screen to paint, and no
            // ReplayBufferedOutputAsync call follows this one to release the hold.
            session.Attach(client, expectPaint: false);
        }
        catch
        {
            // Nothing holds the terminal yet: a failure here would strand its child and its master.
            try { ptyConnection.Kill(); } catch { }
            ptyConnection.Dispose();
            throw;
        }
        ServerLog.Log($"Client {client.Id[..8]} attached to session {sessionId}");

        if (!_sessions.TryAdd(sessionId, session))
        {
            ptyConnection.Kill();
            ptyConnection.Dispose();
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    "Failed to register session", cancellationToken);
            }
            return;
        }

        // Start reading UNCONDITIONALLY, and before the reply can fail. This is the only place
        // the read loop is ever started, and a PTY with no reader is a silent leak: nothing
        // drains its output, ReadOutputAsync never observes the exit, so ExitedAt is never
        // stamped and ReapExitedSessions (which requires it) never reclaims the fd or the child.
        // The client's own drop is exactly the window that used to skip this — WriteLineAsync
        // rethrows OperationCanceledException when the CALLER's token is cancelled, so the
        // StartReading() below the reply was never reached. Ordering against the reply is not a
        // concern: WebSocket/StreamWriter sends are serialised per client, and the ring holds
        // output for a client that has not been told its sessionId yet. Mirrors
        // ProcessRpcHandler.HandleProcessSpawn, which documented this first.
        session.StartReading();
        ServerLog.Log($"Reading started for session {sessionId}");

        var replyLanded = true;
        if (!request.IsNotification)
        {
            try
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    sessionId,
                    name,
                    pid = ptyConnection.Pid,
                    command,
                    cwd
                }, cancellationToken);
                // WriteLineAsync swallows transport errors and marks the client faulted instead
                // of throwing, so a "successful" write can still have gone nowhere.
                replyLanded = !client.IsFaulted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                replyLanded = false;
                RpcErrorScrub.LogFault("session.create reply", ex);
            }
            catch (OperationCanceledException)
            {
                replyLanded = false;
            }
            ServerLog.Log($"Response sent for session.create {sessionId} (landed={replyLanded})");
        }

        if (!replyLanded)
        {
            // The client never learned this sessionId, so it must not hold the session: bound to
            // a dead client the session is one a later attach has to fight, and it reads as
            // attached-and-receiving when nobody is. Detached, it is exactly the reattachable
            // state session.list and session.attach already understand.
            session.DetachIf(client.Id);
            ServerLog.Log($"session.create: reply to {client.Id} failed; {sessionId} left unattached");
        }
    }

    private async Task HandleSessionAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        await ServerClient.SettleIfClosedAsync(_clients, session.AttachedClientId, client, request, cancellationToken);
        // `takeover` names the holder the caller expects to displace — the owner reconnecting
        // after a bridge loss names its own dead bridge's client id, which sshd has not yet
        // faulted. Absent (or the legacy `true`, which is ignored): a live foreign holder refuses.
        var takeover = AttachTakeover.Parse(request);
        CallerIdentity.Of(client, request); // a terminal's program is not the window it is kept for (PtyOutputPump.TryClaim)
        // Only a window takes over what the user's window holds (OwnershipGuard): by id it is a consent bypass.
        if (OwnershipGuard.IsUserHeld(session.GuardedBy, client)) takeover = null;

        var attached = session.Attach(client, takeover: takeover);
        if (!attached && session.IsEnding)
        {
            // Refused because it has just ended: its last screen is there once the exit has been reported.
            try { await session.ExitSettled.WaitAsync(ProcessRpcHandler.EndSettleLimit, cancellationToken); }
            catch (TimeoutException) { /* refused below */ }
            attached = session.Attach(client, takeover: takeover);
        }
        if (!attached)
        {
            // Same refusal the process.* path gives: a live client holds it, and taking it over
            // would let one GUI silently steal another's terminal. The holder's id rides in
            // `data` so the caller can make an informed takeover next time; the message stays
            // fixed text.
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                AttachTakeover.RefusedMessage,
                OwnershipGuard.HolderData(session.GuardedBy, client), cancellationToken);
            return;
        }

        // The window closes a terminal the reply says has ended, so its last screen goes first. The claim keeps the end
        // from being reported in between.
        var ended = !session.EndNotReported;
        if (ended) await session.ReplayBufferedOutputAsync();

        // Attach held live delivery for the paint, so the paint runs whatever happens to the
        // reply: a write that throws must not leave the session's output held forever.
        try
        {
            if (!request.IsNotification)
            {
                await client.WriteResponseAsync(request.Id, new
                {
                    sessionId,
                    attached = true,
                    alive = !ended,
                    name = session.Name,
                    pid = session.Pid,
                    command = session.Command,
                    exitCode = session.ReportedExitCode
                }, cancellationToken);
            }
        }
        finally
        {
            if (!ended) await session.ReplayBufferedOutputAsync();
        }
    }

    private async Task HandleSessionDetach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        // Id-checked: detach releases the HOLDER's stream, so an unowned caller doing it would
        // silently cut another window's terminal off from its output while leaving it looking
        // attached. DetachIf is the same guard the disconnect path uses; the refusal here makes
        // the attempt visible rather than a no-op.
        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, session.GuardedBy, cancellationToken))
        {
            return;
        }

        // DetachIf, not Detach: the check above and the act must be one step, or an Attach landing
        // between them is cleared by a caller that no longer holds the session. A `force` that
        // names the holder detaches that holder, and nobody else.
        if (!session.DetachIf(client.Id) && OwnershipGuard.ParseForce(request) is { } named)
            session.DetachIf(named);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                detached = true
            }, cancellationToken);
        }
    }

    private async Task HandleSessionClose(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        // Owner-checked BEFORE the remove: closing kills the PTY, and on the shared default
        // instance one window could otherwise end another's terminal by id. A detached session
        // has no holder and stays closable by anyone (the reattach contract). See OwnershipGuard.
        if (_sessions.TryGetValue(sessionId, out var held)
            && await OwnershipGuard.RefuseIfForeignAsync(
                client, request, held.GuardedBy, cancellationToken))
        {
            return;
        }

        if (!_sessions.TryRemove(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        session.Exited -= OnSessionExited;
        session.Dispose();

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                closed = true
            }, cancellationToken);
        }
    }

    private async Task HandleSessionList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var sessions = new List<object>();
        foreach (var (_, session) in _sessions)
        {
            sessions.Add(new
            {
                sessionId = session.Id,
                type = "pty",
                name = session.Name,
                command = session.Command,
                cwd = session.Cwd,
                pid = session.Pid,
                attached = session.AttachedClientId is not null,
                running = session.EndNotReported,
                exitCode = session.ReportedExitCode,
                createdAt = session.Created.ToString("O")
            });
        }

        foreach (var (sessionId, sm) in _psHandler.GetAllManagers())
        {
            sessions.Add(new
            {
                sessionId,
                type = "ps",
                name = sm.HostName,
                cwd = sm.Cwd,
                // A manager is in this list only while it is live. Without the field the GUI's
                // reconcile read every surviving PowerShell session as exited after a reconnect.
                running = true,
                createdAt = sm.Created.ToString("O")
            });
        }

        // See ProcessRpcHandler.HandleProcessList for why the instance id rides on the LIST.
        await client.WriteResponseAsync(request.Id,
            new { sessions, daemonInstanceId = SessionServer.InstanceId, predecessorInstanceIds = SessionServer.PredecessorInstanceIds }, cancellationToken);
    }

    private async Task HandleSessionRename(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var name = request.GetStringParam("name");

        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(name))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'name' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        // Owner-checked like process.*: on the shared default instance a second window must not
        // rename, resize or type into a terminal another window holds. A session with no holder
        // is fair game (the reattach contract). See OwnershipGuard.
        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, session.GuardedBy, cancellationToken))
        {
            return;
        }

        session.Name = name;

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                name
            }, cancellationToken);
        }
    }

    private async Task HandleSessionResize(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        if (!TerminalGeometry.IsValid(cols, rows))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                TerminalGeometry.InvalidMessage, cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, session.GuardedBy, cancellationToken))
        {
            return;
        }

        try
        {
            session.Resize(cols.Value, rows.Value, CellPixelSize.FromRequest(request));
        }
        catch (Exception ex)
        {
            // Opaque public error; the raw text (PTY/ioctl detail) stays in the server log.
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "session.resize", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("session.resize", ex);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                cols = cols.Value,
                rows = rows.Value
            }, cancellationToken);
        }
    }

    private async Task HandleSessionInput(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var data = request.GetStringParam("data");

        if (string.IsNullOrEmpty(sessionId) || data is null)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' and/or 'data' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        if (await OwnershipGuard.RefuseIfForeignAsync(
                client, request, session.GuardedBy, cancellationToken))
        {
            return;
        }

        try
        {
            session.WriteInput(data);
        }
        catch (ArgumentException ex)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                ex.Message, cancellationToken);
            return;
        }
        catch (Exception ex)
        {
            // Opaque public error; the raw text (stream/IO detail) stays in the server log.
            if (!request.IsNotification)
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "session.input", ex,
                    cancellationToken);
            else
                RpcErrorScrub.LogFault("session.input", ex);
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { sessionId, written = true }, cancellationToken);
        }
    }

    private void OnSessionExited(string sessionId, int exitCode)
    {
        ServerLog.Log($"OnSessionExited: session={sessionId} exitCode={exitCode} clientCount={_clients.Count}");

        var notification = JsonRpcProtocol.SerializeNotification("session.exited", new
        {
            sessionId,
            exitCode
        });

        // Notify the attached client, or — when the session is detached — the owning connection
        // if it is still alive. This keeps the VPN-reliability contract (a client that detached
        // its session but stayed connected must still learn the process exited) while preserving
        // per-connection isolation: only the owner is targeted, never every client. If the owning
        // connection has dropped, delivery is a no-op and the exit is reconciled on reattach via
        // session.list.
        if (_sessions.TryGetValue(sessionId, out var session)
            && (session.AttachedClientId ?? session.OwnerClientId) is { } targetId
            && _clients.TryGetValue(targetId, out var client))
        {
            _ = client.WriteLineAsync(notification, CancellationToken.None);
        }
    }


    // ── Live upgrade (docs/design/live-upgrade.md) ──────────────────────────────────────────

    /// <summary>The live <c>session.*</c> PTY sessions a handover moves.</summary>
    internal IReadOnlyList<ManagedSession> HandoverCandidates() =>
        _sessions.Values.Where(s => s.IsRunning).ToList();

    /// <summary>The donor lets go of a session the adopter now serves: removed, never killed.</summary>
    internal void ForgetHandedOver(ManagedSession session)
    {
        session.Exited -= OnSessionExited;
        session.ReleaseForHandover();
        _sessions.TryRemove(session.Id, out _);
    }

    /// <summary>The adopter's half: registers a handed-over session, detached, and starts reading.</summary>
    internal bool AdoptHandedOver(ManagedSession session)
    {
        if (!_sessions.TryAdd(session.Id, session)) return false;
        session.Exited += OnSessionExited;
        session.StartReading();
        ServerLog.Log($"session.adopt: id={session.Id} pid={session.Pid} (live upgrade)");
        return true;
    }
}
