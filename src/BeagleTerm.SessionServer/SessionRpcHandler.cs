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

        Register("session.create", HandleSessionCreate);
        Register("session.attach", HandleSessionAttach);
        Register("session.detach", HandleSessionDetach);
        Register("session.close", HandleSessionClose);
        Register("session.list", HandleSessionList);
        Register("session.rename", HandleSessionRename);
        Register("session.resize", HandleSessionResize);
        Register("session.input", HandleSessionInput);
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
        if (cols is null || rows is null)
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'cols' and/or 'rows' parameter", cancellationToken);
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
        ServerLog.Log($"Creating session {sessionId}: command={command} args=[{string.Join(", ", args)}] cwd={cwd} cols={cols} rows={rows}");

        // Build PTY environment: start with server process env + terminal vars,
        // then overlay the client's PS session env so $env:XXX changes propagate.
        var ptyEnv = BuildPtyEnvironment(cols.Value, rows.Value);
        {
            var envSm = psSessionId != null && _sessionManagers.TryGetValue(psSessionId, out var envBySession)
                ? envBySession
                : null;
            if (envSm != null)
            {
                try
                {
                    foreach (var kvp in envSm.GetEnvironmentVariables())
                        ptyEnv[kvp.Key] = kvp.Value;
                }
                catch (Exception ex)
                {
                    ServerLog.Log($"session.create - failed to read PS env: {ex.Message}");
                }
            }
        }

        var ptyConnection = await PtyProvider.SpawnAsync(new Porta.Pty.PtyOptions
        {
            App = command,
            CommandLine = args,
            Cols = cols.Value,
            Rows = rows.Value,
            Cwd = cwd,
            Name = $"beagle-session-{sessionId}",
            Environment = ptyEnv
        }, cancellationToken);
        // Mark the PTY master fd CLOEXEC so it is not inherited by shells forked
        // for other sessions (Porta.Pty omits this — see PtyCloexec).
        BeagleTerm.Utilities.PtyCloexec.TryMarkCloexec(ptyConnection.ReaderStream);

        ServerLog.Log($"PTY spawned pid={ptyConnection.Pid} session={sessionId}");

        // Same cols/rows the PTY was spawned with: the session's screen is laid out at this
        // width, so a mismatch shows as wrongly-wrapped text in the first painted snapshot.
        var session = new ManagedSession(
            sessionId, name, command, cwd, ptyConnection, cols.Value, rows.Value);
        session.Exited += OnSessionExited;
        // expectPaint: false — a brand-new session has nothing on its screen to paint, and no
        // ReplayBufferedOutputAsync call follows this one to release the hold.
        session.Attach(client, expectPaint: false);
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

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                name,
                pid = ptyConnection.Pid,
                command,
                cwd
            }, cancellationToken);
            ServerLog.Log($"Response sent for session.create {sessionId}");
        }

        // Start reading AFTER the response is sent to avoid concurrent writes
        // to the client StreamWriter (response vs output notifications).
        session.StartReading();
        ServerLog.Log($"Reading started for session {sessionId}");
    }

    private async Task HandleSessionAttach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        session.Attach(client);

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new
            {
                sessionId,
                attached = true,
                alive = session.IsRunning,
                name = session.Name,
                pid = session.Pid,
                command = session.Command,
                exitCode = session.ExitCode
            }, cancellationToken);
        }

        await session.ReplayBufferedOutputAsync();
    }

    private async Task HandleSessionDetach(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        session.Detach();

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
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryRemove(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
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
                running = session.IsRunning,
                exitCode = session.ExitCode,
                createdAt = session.Created.ToString("O")
            });
        }

        foreach (var (sessionId, sm) in _psHandler.GetAllManagers())
        {
            sessions.Add(new
            {
                sessionId,
                type = "ps",
                name = sm.Host.Name,
                cwd = sm.Cwd,
                createdAt = sm.Created.ToString("O")
            });
        }

        await client.WriteResponseAsync(request.Id, new { sessions }, cancellationToken);
    }

    private async Task HandleSessionRename(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var sessionId = request.GetStringParam("sessionId");
        var name = request.GetStringParam("name");

        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(name))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' and/or 'name' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session '{sessionId}' not found", cancellationToken);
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
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' parameter", cancellationToken);
            return;
        }

        var cols = GetIntParam(request, "cols");
        var rows = GetIntParam(request, "rows");
        if (cols is null || rows is null || cols <= 0 || rows <= 0)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing or invalid 'cols' and/or 'rows' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        try
        {
            session.Resize(cols.Value, rows.Value);
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    ex.Message, cancellationToken);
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
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Missing required 'sessionId' and/or 'data' parameter", cancellationToken);
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    $"Session '{sessionId}' not found", cancellationToken);
            return;
        }

        try
        {
            session.WriteInput(data);
        }
        catch (ArgumentException ex)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    ex.Message, cancellationToken);
            return;
        }
        catch (Exception ex)
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    ex.Message, cancellationToken);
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

    private static Dictionary<string, string> BuildPtyEnvironment(int cols, int rows)
    {
        // Inherit the full parent environment (server was launched via login shell,
        // so this includes the user's PATH, NVM_DIR, XDG_* dirs, etc.)
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }

        // Override PTY-specific vars
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["COLUMNS"] = cols.ToString();
        env["LINES"] = rows.ToString();

        // Ensure critical vars have sane defaults
        if (!env.ContainsKey("HOME"))
            env["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!env.ContainsKey("LANG"))
            env["LANG"] = "en_US.UTF-8";

        return env;
    }
}
