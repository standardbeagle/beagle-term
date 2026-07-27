using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

internal sealed class PtyMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly PtySessionManager _ptySessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly SessionStore _sessionStore;
    private readonly ITransportResolver _transportResolver;
    private readonly ConcurrentDictionary<string, bool> _backgroundedPtySessions;
    private readonly ConcurrentDictionary<string, int?> _deferredPtyExits;
    private readonly ConcurrentDictionary<string, long> _deferredPtyExitTimes;
    private readonly ConcurrentDictionary<string, byte> _ptyCreatedSent;

    public PtyMessageHandler(
        MessageSender sender,
        PtySessionManager ptySessionManager,
        SessionContextManager sessionContextManager,
        SessionStore sessionStore,
        ITransportResolver transportResolver,
        ConcurrentDictionary<string, bool> backgroundedPtySessions,
        ConcurrentDictionary<string, int?> deferredPtyExits,
        ConcurrentDictionary<string, long> deferredPtyExitTimes,
        ConcurrentDictionary<string, byte> ptyCreatedSent)
    {
        _sender = sender;
        _ptySessionManager = ptySessionManager;
        _sessionContextManager = sessionContextManager;
        _sessionStore = sessionStore;
        _transportResolver = transportResolver;
        _backgroundedPtySessions = backgroundedPtySessions;
        _deferredPtyExits = deferredPtyExits;
        _deferredPtyExitTimes = deferredPtyExitTimes;
        _ptyCreatedSent = ptyCreatedSent;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("pty:create", HandlePtyCreateAsync);
        register("pty:input", p => { HandlePtyInput(p); return Task.CompletedTask; });
        register("pty:resize", p => { HandlePtyResize(p); return Task.CompletedTask; });
        register("pty:background", p => { HandlePtyBackground(p); return Task.CompletedTask; });
        register("pty:foreground", p => { HandlePtyForeground(p); return Task.CompletedTask; });
        register("pty:close", p => { HandlePtyClose(p); return Task.CompletedTask; });
        register("pty:list", _ => { HandlePtyList(); return Task.CompletedTask; });
        register("pty:closeAll", _ => { HandlePtyCloseAll(); return Task.CompletedTask; });
        register("pty:detach", p => { HandlePtyDetach(p); return Task.CompletedTask; });
        register("pty:analyzeCommand", p => { HandlePtyAnalyzeCommand(p); return Task.CompletedTask; });
        register("pty:resolveCommand", p => { HandlePtyResolveCommand(p); return Task.CompletedTask; });
        register("pty:iframe:postMessage", HandlePtyIframePostMessageAsync);
        register("pty:iframe:release", p => { HandlePtyIframeRelease(p); return Task.CompletedTask; });
        register("session:list", _ => { HandleSessionList(); return Task.CompletedTask; });
        register("session:rename", p => { HandleSessionRename(p); return Task.CompletedTask; });
    }

    private async Task HandlePtyCreateAsync(JsonElement payload)
    {
        DiagnosticLog.Log($"pty:create received, payload: {payload}");

        var command = payload.TryGetProperty("command", out var cmdElement)
            ? cmdElement.GetString()
            : null;

        var args = payload.TryGetProperty("args", out var argsElement) && argsElement.ValueKind == JsonValueKind.Array
            ? argsElement.EnumerateArray().Select(a => a.GetString() ?? "").ToArray()
            : [];

        var cwd = payload.TryGetProperty("cwd", out var cwdElement)
            ? cwdElement.GetString()
            : null;

        var cols = payload.TryGetProperty("cols", out var colsElement)
            ? colsElement.GetInt32()
            : 80;

        var rows = payload.TryGetProperty("rows", out var rowsElement)
            ? rowsElement.GetInt32()
            : 24;

        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        var correlationId = payload.TryGetProperty("correlationId", out var corrElement)
            ? corrElement.GetString()
            : null;

        var psSessionId = payload.TryGetProperty("psSessionId", out var pssSidElement)
            ? pssSidElement.GetString()
            : null;

        Dictionary<string, string>? environment = null;
        if (payload.TryGetProperty("environment", out var envElement) && envElement.ValueKind == JsonValueKind.Object)
        {
            environment = new Dictionary<string, string>();
            foreach (var prop in envElement.EnumerateObject())
            {
                environment[prop.Name] = prop.Value.GetString() ?? "";
            }
        }

        var name = payload.TryGetProperty("name", out var nameElement)
            ? nameElement.GetString()
            : null;

        var host = payload.TryGetProperty("host", out var hostElement)
            ? hostElement.GetString()
            : null;

        if (!_transportResolver.TryParse(host, out var transport))
        {
            _sender.SendError($"Invalid host URI: {host}");
            return;
        }

        var isRemoteDaemon = _transportResolver.IsRemoteDaemon(transport);

        // Handle special __edit__ command
        if (command == "__edit__")
        {
            try
            {
                // Use the session context (local or remote) to resolve the editor.
                // For PTY create, we may not have a PS session yet; use psSessionId or default.
                var editContext = _sessionContextManager.GetContextForSession(psSessionId);

                var resolved = editContext.ResolveEditor();
                command = resolved.editor;
                args = [.. resolved.args, .. args];
            }
            catch (Exception ex)
            {
                _sender.SendError($"Failed to resolve editor: {ex.Message}");
                return;
            }
        }

        if (isRemoteDaemon)
        {
            command ??= string.Empty;
            // Pass through the CWD to the remote daemon so PTY sessions
            // open in the correct directory (e.g., after user runs cd).
            // The remote daemon validates the path on its own filesystem.
        }
        else
        {
            command ??= PtySession.GetDefaultShell();

            var localContext = _sessionContextManager.GetContextForSession(psSessionId);

            if (string.IsNullOrEmpty(cwd))
            {
                cwd = localContext.GetCurrentDirectory();
            }

            if (environment == null)
            {
                try
                {
                    environment = localContext.GetEnvironmentVariables();
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"pty:create - failed to read session env: {ex.Message}");
                }
            }
        }

        var options = new PtyOptions
        {
            Command = command,
            Args = args,
            Cwd = cwd,
            Cols = cols,
            Rows = rows,
            Name = name,
            Environment = environment,
            Transport = transport
        };

        try
        {
            var session = await _ptySessionManager.CreateSessionAsync(options, sessionId);

            if (_transportResolver.IsRemoteDaemon(transport))
                _sessionContextManager.RegisterBridgeSession(session.Id, transport!);

            _ptyCreatedSent.TryAdd(session.Id, 0);

            DiagnosticLog.Log($"pty:created sessionId={session.Id} command={session.Command} pid={session.Pid} host={session.Host} transport={session.TransportKind}");
            _sender.Send("pty:created", new
            {
                sessionId = session.Id,
                correlationId,
                command = session.Command,
                name = session.Name,
                pid = session.Pid,
                host = session.Host,
                transport = session.TransportKind,
                cols,
                rows,
                cwd
            });

            if (_deferredPtyExits.TryRemove(session.Id, out var deferredExitCode))
            {
                _deferredPtyExitTimes.TryRemove(session.Id, out _);
                DiagnosticLog.Log($"pty:exited FLUSHED (deferred) sessionId={session.Id} exitCode={deferredExitCode}");
                _ptyCreatedSent.TryRemove(session.Id, out _);
                _sender.Send("pty:exited", new { sessionId = session.Id, exitCode = deferredExitCode });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"pty:create FAILED: {ex}");
            _sender.SendError($"Failed to create PTY session: {ex.Message}");
        }
    }

    private void HandlePtyInput(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var input = payload.GetProperty("input").GetString() ?? "";

        DiagnosticLog.Log($"[PTY] Input received - sessionId: {sessionId}, inputLength: {input.Length}, input: {(input.Length <= 10 ? input : input[..10] + "...")}");

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            DiagnosticLog.Log($"[PTY] Session not found: {sessionId}");
            _sender.SendError($"PTY session not found: {sessionId}");
            return;
        }

        DiagnosticLog.Log($"[PTY] Session found - command: {session.Command}, pid: {session.Pid}, isRunning: {session.IsRunning}");

        try
        {
            session.Write(input);
            DiagnosticLog.Log("[PTY] Write successful");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PTY] Write failed: {ex.Message}");
            _sender.SendError($"Failed to write to PTY session {sessionId}: {ex.Message}");
        }
    }

    private void HandlePtyResize(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var cols = payload.GetProperty("cols").GetInt32();
        var rows = payload.GetProperty("rows").GetInt32();

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.SendError($"PTY session not found: {sessionId}");
            return;
        }

        try
        {
            session.Resize(cols, rows);
            _sender.Send("pty:resized", new { sessionId, cols, rows });
        }
        catch (Exception ex)
        {
            _sender.SendError($"Failed to resize PTY session {sessionId}: {ex.Message}");
        }
    }

    private void HandlePtyBackground(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.SendError($"PTY session not found: {sessionId}");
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
            _sender.SendError($"PTY session not found: {sessionId}");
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
            _sender.SendError($"PTY session not found: {sessionId}");
        }
    }

    private void HandlePtyCloseAll()
    {
        _backgroundedPtySessions.Clear();

        _sessionContextManager.UnregisterAll();
        _ptySessionManager.CloseAllSessions();
        _sender.Send("pty:allClosed", new { });
    }

    private void HandlePtyDetach(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.SendError($"PTY session not found: {sessionId}");
            return;
        }

        _backgroundedPtySessions.TryRemove(sessionId, out _);

        var detached = _ptySessionManager.DetachSession(sessionId);
        if (!detached)
        {
            _sender.SendError($"Failed to detach PTY session: {sessionId}");
        }
        // pty:detached is sent by the SessionDetached event handler
    }

    private void HandlePtyList()
    {
        var sessions = _ptySessionManager.ListSessions();

        var sessionList = sessions.Select(s =>
        {
            var isBackgrounded = _backgroundedPtySessions.TryGetValue(s.Id, out var bg) && bg;

            return new
            {
                sessionId = s.Id,
                command = s.Command,
                pid = s.Pid,
                isRunning = s.IsRunning,
                exitCode = s.ExitCode,
                isBackgrounded
            };
        });

        _sender.Send("pty:list", new { sessions = sessionList });
    }

    private void HandlePtyResolveCommand(JsonElement payload)
    {
        var command = payload.GetProperty("command").GetString() ?? "";
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? ""
            : "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        try
        {
            // Fast path: static alias/keyword maps need no runspace or network RPC.
            // Handles ls, gci, Get-ChildItem, PS keywords, etc. instantly.
            var fastResult = CommandAliasResolver.TryResolveWithoutRunspace(command);
            if (fastResult.HasValue)
            {
                _sender.Send("pty:resolveCommand:result", new { requestId, command, recommendPty = fastResult.Value });
                return;
            }

            var context = _sessionContextManager.GetContext(sessionId ?? "default");
            _ = Task.Run(() =>
            {
                try
                {
                    var usePty = context.ShouldUsePty(command);
                    _sender.Send("pty:resolveCommand:result", new { requestId, command, recommendPty = usePty });
                }
                catch (Exception ex)
                {
                    // Last-resort PTY default ONLY because the command type is genuinely
                    // undeterminable here (e.g. runspace not ready). Carry the error so the
                    // frontend surfaces it instead of silently misrouting (masked the ls bug).
                    _sender.Send("pty:resolveCommand:result", new
                    {
                        requestId,
                        command,
                        recommendPty = true,
                        error = ex.Message
                    });
                }
            });
        }
        catch (Exception ex)
        {
            _sender.Send("pty:resolveCommand:result", new
            {
                requestId,
                command,
                recommendPty = true,
                error = ex.Message
            });
        }
    }

    private void HandlePtyAnalyzeCommand(JsonElement payload)
    {
        var command = payload.GetProperty("command").GetString() ?? "";
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? ""
            : "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;

        try
        {
            var context = _sessionContextManager.GetContext(sessionId ?? "default");
            var analysis = context.AnalyzeCommand(command);

            _sender.Send("pty:analyzeCommand:result", new
            {
                requestId,
                command,
                requiresInteraction = analysis.RequiresInteraction,
                recommendPty = analysis.RecommendPty,
                reason = analysis.Reason.ToString(),
                commandName = analysis.CommandName,
                missingParameters = analysis.MissingParameters,
                canBypassWithConfirm = analysis.CanBypassWithConfirm
            });
        }
        catch (Exception ex)
        {
            _sender.Send("pty:analyzeCommand:result", new
            {
                requestId,
                command,
                error = ex.Message
            });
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

    private void HandleSessionList()
    {
        var activeSessions = _ptySessionManager.ListSessions()
            .Select(s => s.ToSessionInfo())
            .ToList();

        var activeIds = new HashSet<string>(activeSessions.Select(s => s.Id));

        var persisted = _sessionStore.GetAllPtySessions();

        var merged = activeSessions.Select(s => new
        {
            sessionId = s.Id,
            name = s.Name,
            command = s.Command,
            cwd = s.Cwd,
            host = s.Host,
            transport = s.TransportKind,
            pid = s.Pid,
            state = s.State.ToString().ToLowerInvariant(),
            created = s.Created,
            lastAttached = s.LastAttached
        }).ToList();

        foreach (var p in persisted)
        {
            if (!activeIds.Contains(p.Id))
            {
                merged.Add(new
                {
                    sessionId = p.Id,
                    name = p.Name,
                    command = p.Command,
                    cwd = p.Cwd,
                    host = p.Host,
                    transport = p.TransportKind,
                    pid = p.Pid,
                    state = p.State,
                    created = p.CreatedAt,
                    lastAttached = p.LastAttachedAt,
                });
            }
        }

        _sender.Send("session:list:result", new { sessions = merged });
    }

    private void HandleSessionRename(JsonElement payload)
    {
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var name = payload.GetProperty("name").GetString()!;

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            _sender.SendError($"PTY session not found: {sessionId}");
            return;
        }

        session.Name = name;
        _sender.Send("session:renamed", new { sessionId, name });
    }

}
