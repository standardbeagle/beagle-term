using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Store;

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
        register("pty:resolveCommand", p => { HandlePtyResolveCommand(p); return Task.CompletedTask; });
        register("pty:iframe:postMessage", HandlePtyIframePostMessageAsync);
        register("pty:iframe:release", p => { HandlePtyIframeRelease(p); return Task.CompletedTask; });
        register("session:rename", p => { HandleSessionRename(p); return Task.CompletedTask; });
    }


    private void HandlePtyInput(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.GetProperty("sessionId").GetString()!;
        var input = payload.GetProperty("input").GetString() ?? "";

        DiagnosticLog.Log($"[PTY] Input received - sessionId: {sessionId}, inputLength: {input.Length}, input: {(input.Length <= 10 ? input : input[..10] + "...")}");

        var session = _ptySessionManager.GetSession(sessionId);
        if (session == null)
        {
            DiagnosticLog.Log($"[PTY] Session not found: {sessionId}");
            _sender.ReplyError("pty:input", ids, $"PTY session not found: {sessionId}");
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

    private void HandlePtyResolveCommand(JsonElement payload)
    {
        var command = payload.GetProperty("command").GetString() ?? "";
        var requestId = payload.TryGetProperty("requestId", out var reqIdElement)
            ? reqIdElement.GetString() ?? ""
            : "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidElement)
            ? sidElement.GetString()
            : null;
        // Which runspace to resolve in. Must be the one the command will execute in, or the
        // user's own aliases and functions are invisible to routing.
        var sessionManagerId = payload.TryGetProperty("sessionManagerId", out var smElement)
            ? smElement.GetString()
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

            // Null resolves to the local session; an unknown id throws and lands in the catch
            // below, which reports it on the result rather than resolving in the wrong runspace.
            var context = _sessionContextManager.GetContextForSession(sessionId);

            // Heartbeat the frontend for the duration of the resolve, mirroring the daemon's
            // $/progress on the bridge below us. Both hops need it: the bridge heartbeat keeps
            // SessionBridge from giving up on a slow-but-alive daemon, but the frontend runs its
            // own deadline over the WebSocket and would still fail the command underneath us.
            // A resolve that fails is not cosmetic — routing is decided here, so the command
            // never runs at all.
            var resolveDone = new CancellationTokenSource();
            var heartbeat = Task.Run(async () =>
            {
                try
                {
                    while (!resolveDone.IsCancellationRequested)
                    {
                        await Task.Delay(ResolveProgressInterval, resolveDone.Token);
                        _sender.Send("pty:resolveCommand:progress", new { requestId, command });
                    }
                }
                catch (OperationCanceledException) { /* resolve finished */ }
            });

            _ = Task.Run(() =>
            {
                try
                {
                    // resolvedCommand is set only when the typed command was an alias/wrapper.
                    // The PTY spawns an executable directly, so the frontend must launch the
                    // expansion rather than the alias name — otherwise routing an alias to a
                    // PTY only swaps "ran without a TTY" for "could not start terminal process".
                    var (usePty, resolvedCommand) = context.ResolvePty(command, sessionManagerId);
                    _sender.Send("pty:resolveCommand:result",
                        new { requestId, command, recommendPty = usePty, resolvedCommand });
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyResolveCommand failed: {ex}");
                    // Last-resort PTY default ONLY because the command type is genuinely
                    // undeterminable here (e.g. runspace not ready). Carry the error so the
                    // frontend surfaces it instead of silently misrouting (masked the ls bug).
                    _sender.Send("pty:resolveCommand:result", new
                    {
                        requestId,
                        command,
                        recommendPty = true,
                        error = ErrorSanitizer.ForClient(ex)
                    });
                }
                finally
                {
                    // Stop the heartbeat, then dispose only once it has actually observed the
                    // cancellation — disposing while it is still inside Task.Delay(token) would
                    // race an ObjectDisposedException onto a healthy resolve.
                    resolveDone.Cancel();
                    _ = heartbeat.ContinueWith(_ => resolveDone.Dispose(), TaskScheduler.Default);
                }
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PtyMessageHandler] HandlePtyResolveCommand failed: {ex}");
            _sender.Send("pty:resolveCommand:result", new
            {
                requestId,
                command,
                recommendPty = true,
                error = ErrorSanitizer.ForClient(ex)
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
