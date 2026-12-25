using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Frontend messages for PTY sessions in the <c>pty:*</c> id-space (<see cref="PtySessionManager"/>).
///
/// <para>
/// <c>pty:create</c>, <c>pty:resize</c>, <c>pty:list</c>, <c>pty:closeAll</c> and
/// <c>session:list</c> are gone: no frontend sent them. Terminals are spawned and resized through
/// the daemon's <c>process:*</c> id-space (<see cref="ProcessHandler"/>); remote PTY sessions in
/// this id-space still arrive via <c>workspace:openTab</c> and <c>connection:attach</c>, which
/// emit <c>pty:created</c> themselves.
/// </para>
/// </summary>
internal sealed class PtyMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly PtySessionManager _ptySessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly ConcurrentDictionary<string, bool> _backgroundedPtySessions;

    public PtyMessageHandler(
        MessageSender sender,
        PtySessionManager ptySessionManager,
        SessionContextManager sessionContextManager,
        ConcurrentDictionary<string, bool> backgroundedPtySessions)
    {
        _sender = sender;
        _ptySessionManager = ptySessionManager;
        _sessionContextManager = sessionContextManager;
        _backgroundedPtySessions = backgroundedPtySessions;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("pty:input", p => { HandlePtyInput(p); return Task.CompletedTask; });
        register("pty:background", p => { HandlePtyBackground(p); return Task.CompletedTask; });
        register("pty:foreground", p => { HandlePtyForeground(p); return Task.CompletedTask; });
        register("pty:close", p => { HandlePtyClose(p); return Task.CompletedTask; });
        register("pty:detach", p => { HandlePtyDetach(p); return Task.CompletedTask; });
        register("pty:resolveCommand", HandlePtyResolveCommandAsync);
        register("pty:resolveLaunch", HandlePtyResolveLaunchAsync);
        register("pty:recoverCwd", HandlePtyRecoverCwdAsync);
        register("pty:iframe:postMessage", HandlePtyIframePostMessageAsync);
        register("pty:iframe:release", p => { HandlePtyIframeRelease(p); return Task.CompletedTask; });
        register("session:rename", p => { HandleSessionRename(p); return Task.CompletedTask; });
    }


    private void HandlePtyInput(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var input = payload.GetProperty("input").GetString() ?? "";

        DiagnosticLog.Log($"[PTY] Input received - sessionId: {sessionId}, inputLength: {input.Length}");

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            DiagnosticLog.Log($"[PTY] Session not found: {sessionId}");
            _sender.ReplyError("pty:input", ids, $"PTY session not found: {sessionId}");
            return;
        }

        DiagnosticLog.Log($"[PTY] Session found - command: {CommandLog.Program(session.Command)}, pid: {session.Pid}, isRunning: {session.IsRunning}");

        try
        {
            session.Write(input);
            DiagnosticLog.Log("[PTY] Write successful");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PTY] Write failed: {ex.Message}");
            _sender.ReplyError("pty:input", ids, $"Failed to write to PTY session {sessionId}: {ErrorSanitizer.ForClient(ex)}");
        }
    }


    private void HandlePtyBackground(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.ReplyError("pty:background", RequestIds.From(payload), $"PTY session not found: {sessionId}");
            return;
        }

        _backgroundedPtySessions[sessionId] = true;

        _sender.Send("pty:backgrounded", new
        {
            sessionId,
            command = session.Command,
            pid = session.Pid,
            isRunning = session.IsRunning
        });
    }

    private void HandlePtyForeground(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.ReplyError("pty:foreground", RequestIds.From(payload), $"PTY session not found: {sessionId}");
            return;
        }

        _backgroundedPtySessions.TryRemove(sessionId, out _);

        _sender.Send("pty:foregrounded", new
        {
            sessionId,
            command = session.Command,
            pid = session.Pid,
            isRunning = session.IsRunning
        });
    }

    private void HandlePtyClose(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        _backgroundedPtySessions.TryRemove(sessionId, out _);

        _sessionContextManager.UnregisterSession(sessionId);

        var closed = _ptySessionManager.CloseSession(sessionId);

        if (closed)
        {
            _sender.Send("pty:closed", new { sessionId });
        }
        else
        {
            _sender.ReplyError("pty:close", RequestIds.From(payload), $"PTY session not found: {sessionId}");
        }
    }


    private void HandlePtyDetach(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.ReplyError("pty:detach", ids, $"PTY session not found: {sessionId}");
            return;
        }

        _backgroundedPtySessions.TryRemove(sessionId, out _);

        var detached = _ptySessionManager.DetachSession(sessionId);
        if (!detached)
        {
            _sender.ReplyError("pty:detach", ids, $"Failed to detach PTY session: {sessionId}");
        }
        // pty:detached is sent by the SessionDetached event handler
    }


    /// <summary>
    /// Spacing of <c>pty:resolveCommand:progress</c> heartbeats. Comfortably inside the frontend's
    /// resolve deadline, so losing one tick to a busy send queue does not by itself fail routing.
    /// </summary>
    private static readonly TimeSpan ResolveProgressInterval = TimeSpan.FromSeconds(2);

    /// <remarks>
    /// The resolve is awaited, never waited on. It used to run a synchronous
    /// <c>ResolvePty</c> (sync-over-async over the bridge) inside a <c>Task.Run</c>, which parked a
    /// pool thread for as long as the bridge took — through a reconnect, the whole reconnect (46s
    /// observed). Enough of those starved the pool, and the read loop and the very heartbeats below
    /// then queued behind them: "pty:resolveCommand: no reply and no progress". The fast path and
    /// session lookup still answer inline; everything that can wait on the bridge runs after
    /// <see cref="HandlerYield.OffReadThread"/>, so the read thread never touches it either.
    /// </remarks>
    /// <summary>
    /// <c>pty:resolveLaunch {command, sessionManagerId, cwd?}</c> → <c>pty:resolveLaunch:result {argv}</c>:
    /// the argv a terminal opened by <c>/x</c>, <c>/tile</c>, <c>/task</c> or a restart starts, expanded
    /// by the host that will run it. <c>argv</c> null means the host could not say (a line that needs
    /// a shell, an older daemon): the caller keeps the typed words. A failure to reach the host is an
    /// error, not a null — it is the same host the spawn would then fail to reach. So is a session that has
    /// ended, on its host or for this backend: <c>session-manager-gone</c>, which the page answers by
    /// connecting the tab again and asking again. No other session is asked in its place.
    /// </summary>
    private async Task HandlePtyResolveLaunchAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var command = payload.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString() ?? "" : "";
        var cwd = payload.TryGetProperty("cwd", out var w) && w.ValueKind == JsonValueKind.String
            ? w.GetString() : null;
        try
        {
            await HandlerYield.OffReadThread();
            var context = _sessionContextManager.GetContextForSession(ids.RoutingSessionId);
            var argv = await context.ResolveLaunchAsync(command, ids.SessionManagerId, string.IsNullOrEmpty(cwd) ? null : cwd);
            _sender.Reply("pty:resolveLaunch", ids, new Dictionary<string, object?> { ["argv"] = argv });
        }
        catch (Exception ex) when (ex is SessionEndedException or UnknownSessionException)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] pty:resolveLaunch: {ex.Message}");
            _sender.ReplyError("pty:resolveLaunch", ids, SessionEndedException.Text, BridgeRefusals.SessionManagerGoneCode);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyResolveLaunch failed: {ex}");
            _sender.ReplyError("pty:resolveLaunch", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// <c>pty:recoverCwd {sessionManagerId, claudeSessionId}</c> → <c>pty:recoverCwd:result {cwd}</c>:
    /// where a lost terminal's claude conversation was started, proven by the session's host from
    /// the conversation's own file (<c>procinfo.claudeSessionCwd</c>). <c>cwd</c> null means the host
    /// could not prove one, and the restart asks the user instead.
    /// </summary>
    private async Task HandlePtyRecoverCwdAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var claudeSessionId = JsonPayload.String(payload, "claudeSessionId");
        try
        {
            await HandlerYield.OffReadThread();
            string? cwd = null;
            if (!string.IsNullOrEmpty(claudeSessionId)
                && await SessionContextResolution.ResolveBridgeAsync(_sessionContextManager, ids.RoutingSessionId) is { } bridge)
            {
                cwd = await new BeagleTerm.App.Capabilities.ProcessInfoProxy(bridge).ClaudeSessionCwdAsync(claudeSessionId);
            }
            _sender.Reply("pty:recoverCwd", ids, new Dictionary<string, object?> { ["cwd"] = cwd });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyRecoverCwd failed: {ex}");
            _sender.ReplyError("pty:recoverCwd", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandlePtyResolveCommandAsync(JsonElement payload)
    {
        var command = payload.GetProperty("command").GetString() ?? "";
        // Every answer — result, progress, failure — echoes the request's ids through RequestIds
        // (correlationId AND the legacy requestId), never a hand-picked subset. A request with no
        // id used to be answered with requestId "", which matches any other id-less caller.
        var ids = RequestIds.From(payload);
        var sessionId = ids.SessionId;
        // Which runspace to resolve in. Must be the one the command will execute in, or the
        // user's own aliases and functions are invisible to routing.
        var sessionManagerId = ids.SessionManagerId;

        void Reply(string type, Dictionary<string, object?> fields)
        {
            fields["command"] = command;
            _sender.ReplyAs(type, ids, fields);
        }

        ISessionContext context;
        try
        {
            // Fast path: static alias/keyword maps need no runspace or network RPC.
            // Handles ls, gci, Get-ChildItem, PS keywords, etc. instantly.
            var fastResult = CommandAliasResolver.TryResolveWithoutRunspace(command);
            if (fastResult.HasValue)
            {
                Reply("pty:resolveCommand:result", new() { ["recommendPty"] = fastResult.Value });
                return;
            }

            // Null resolves to the local session; an unknown id throws and lands in the catch
            // below, which reports it on the result rather than resolving in the wrong runspace.
            context = _sessionContextManager.GetContextForSession(sessionId);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyResolveCommand failed: {ex}");
            Reply("pty:resolveCommand:result",
                new() { ["recommendPty"] = true, ["error"] = ErrorSanitizer.ForClient(ex) });
            return;
        }

        // Heartbeat the frontend for the duration of the resolve, mirroring the daemon's
        // $/progress on the bridge below us. Both hops need it: the bridge heartbeat keeps
        // SessionBridge from giving up on a slow-but-alive daemon, but the frontend runs its
        // own deadline over the WebSocket and would still fail the command underneath us.
        // A resolve that fails is not cosmetic — routing is decided here, so the command
        // never runs at all. Started BEFORE anything that can wait on the bridge.
        var resolveDone = new CancellationTokenSource();
        var heartbeat = Task.Run(async () =>
        {
            try
            {
                while (!resolveDone.IsCancellationRequested)
                {
                    await Task.Delay(ResolveProgressInterval, resolveDone.Token);
                    Reply("pty:resolveCommand:progress", new());
                }
            }
            catch (OperationCanceledException) { /* resolve finished */ }
        });

        try
        {
            await HandlerYield.OffReadThread();

            // resolvedCommand is set only when the typed command was an alias/wrapper.
            // The PTY spawns an executable directly, so the frontend must launch the
            // expansion rather than the alias name — otherwise routing an alias to a
            // PTY only swaps "ran without a TTY" for "could not start terminal process".
            var (usePty, resolvedCommand) = await context.ResolvePtyAsync(command, sessionManagerId);
            Reply("pty:resolveCommand:result",
                new() { ["recommendPty"] = usePty, ["resolvedCommand"] = resolvedCommand });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyResolveCommand failed: {ex}");
            // Last-resort PTY default ONLY because the command type is genuinely
            // undeterminable here (e.g. runspace not ready). Carry the error so the
            // frontend surfaces it instead of silently misrouting (masked the ls bug).
            Reply("pty:resolveCommand:result",
                new() { ["recommendPty"] = true, ["error"] = ErrorSanitizer.ForClient(ex) });
        }
        finally
        {
            // Stop the heartbeat, then dispose only once it has actually observed the
            // cancellation — disposing while it is still inside Task.Delay(token) would
            // race an ObjectDisposedException onto a healthy resolve.
            resolveDone.Cancel();
            _ = heartbeat.ContinueWith(_ => resolveDone.Dispose(), TaskScheduler.Default);
        }
    }


    private async Task HandlePtyIframePostMessageAsync(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement) ? sidElement.GetString() : null;
        if (string.IsNullOrEmpty(sessionId)) return;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session?.Socket == null) return;

        var data = payload.TryGetProperty("data", out var dataElement) ? (object)dataElement : null;
        if (data != null)
        {
            await session.Socket.DeliverIframeMessage(data);
        }
    }

    private void HandlePtyIframeRelease(JsonElement payload)
    {
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement) ? sidElement.GetString() : null;
        if (string.IsNullOrEmpty(sessionId)) return;

        _sender.Send("pty:iframe:release", new { sessionId });
    }


    private void HandleSessionRename(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var name = payload.GetProperty("name").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.ReplyError("session:rename", ids, $"PTY session not found: {sessionId}");
            return;
        }

        // Known gap: a daemon-hosted PTY (WorkspacePtyTransport) is also named on the daemon
        // (`session.rename`), and that name is what `session.list` reports after a reload. It is
        // not forwarded here because the daemon-side session id is private to the transport —
        // PtySession exposes neither it nor the connection — so the GUI-side id is all this
        // handler has, and the daemon would reject it. Forwarding needs the transport to expose
        // its remote session id first.
        session.Name = name;
        _sender.ReplyAs("session:renamed", ids, new Dictionary<string, object?>
        {
            ["sessionId"] = sessionId, ["name"] = name,
        });
    }

}
