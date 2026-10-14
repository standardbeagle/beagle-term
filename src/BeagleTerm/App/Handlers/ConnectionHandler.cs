using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

internal sealed class ConnectionHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;
    private readonly PtySessionManager _ptySessionManager;

    /// <summary>
    /// The by-key connection controls (reconnect, cancel, disconnect). They are addressed to the
    /// managers as a set, so this handler does not know which transport a key is on — it used to
    /// call <c>WorkspaceConnectionManager.Default</c> directly for three of the four, which made
    /// each of them an SSH-only control that silently ignored every other key.
    /// </summary>
    private readonly ITransportResolver? _transportResolver;

    /// <summary>
    /// Shared with <see cref="PtyEventCoordinator"/> and <see cref="WorkspaceMessageHandler"/>:
    /// every producer of <c>pty:created</c> must register the id here, or the coordinator defers
    /// the session's exit for 10 s and then reports a bogus "exited before session was fully
    /// created" plus a late <c>pty:exited</c>. This handler was the one producer that did not.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _ptyCreatedSent;

    public ConnectionHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager,
        PtySessionManager ptySessionManager,
        ConcurrentDictionary<string, byte>? ptyCreatedSent = null,
        ITransportResolver? transportResolver = null)
    {
        _transportResolver = transportResolver;
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _ptySessionManager = ptySessionManager;
        _ptyCreatedSent = ptyCreatedSent ?? new ConcurrentDictionary<string, byte>();
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("connection:reconnect", p => { HandleConnectionReconnect(p); return Task.CompletedTask; });
        register("connection:cancelReconnect", p => { HandleConnectionCancelReconnect(p); return Task.CompletedTask; });
        register("connection:detach", p => { HandleConnectionDetach(p); return Task.CompletedTask; });
        // DESIGN-2: Cancel an in-progress initial bootstrap. Tries both workspace
        // and WSL managers; at most one will have a live in-progress CTS for the key.
        register("workspace:cancel", p => { HandleWorkspaceCancel(p); return Task.CompletedTask; });
        register("connection:listSessions", HandleConnectionListSessions);
        register("connection:attach", HandleConnectionAttachAsync);
        // pty:reattach lives HERE rather than in PtyMessageHandler because what it drives is
        // connection lifecycle, not terminal I/O: it re-runs the bridge-level session.attach that
        // a link loss interrupted. Everything in PtyMessageHandler talks to a session that is
        // already reachable; this one is the way back when it is not.
        register("pty:reattach", HandlePtyReattachAsync);
    }

    /// <summary>
    /// How long a Retry may spend getting a bridge and completing <c>session.attach</c> before it
    /// is reported as failed. Bounded on purpose: <c>GetOrCreateBridgeAsync</c> will sit through a
    /// full connect (SSH 120 s / WSL 180 s) and the user is staring at a frozen pane meanwhile.
    /// Generous enough for a warm reconnect, short enough to answer.
    /// </summary>
    private static readonly TimeSpan ReattachDeadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// User-driven Retry for a pane frozen by <c>pty:unverified</c>.
    ///
    /// <para>The frontend could previously only send <c>pty:foreground</c>, which resolves an
    /// already-live session and cannot make a transport re-run its attach — so Retry on the one
    /// state it exists for did nothing. This asks the transport itself.</para>
    ///
    /// <para>Answers <c>pty:reattached</c> (its own name, not <c>pty:foregrounded</c>, so the
    /// frontend can tell a recovered session from a foregrounded one) or
    /// <c>pty:reattach:error</c>. A refusal is NOT an exit: the transport raises
    /// <c>SessionUnverified</c> again — arriving at the frontend as a fresh <c>pty:unverified</c>
    /// — and the session record stays exactly where it was.</para>
    /// </summary>
    private async Task HandlePtyReattachAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionId = payload.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;

        if (string.IsNullOrEmpty(sessionId))
        {
            _sender.ReplyError("pty:reattach", ids, "pty:reattach requires sessionId");
            return;
        }

        var session = _ptySessionManager.GetSession(sessionId);
        if (session is null)
        {
            _sender.ReplyError("pty:reattach", ids, $"PTY session not found: {sessionId}");
            return;
        }

        if (!session.SupportsReattach)
        {
            // A local PTY owns its child directly; there is no daemon to re-attach to, and
            // pretending otherwise would answer success for a no-op.
            _sender.ReplyError("pty:reattach", ids, "This session's transport cannot be re-attached");
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(ReattachDeadline);
            var reattached = await session.TryReattachAsync(cts.Token);

            if (!reattached)
            {
                DiagnosticLog.Log($"[ConnectionHandler] pty:reattach refused for {sessionId}");
                _sender.ReplyError("pty:reattach", ids,
                    "The host would not hand this session back. It may have been taken over, or have exited.");
                return;
            }

            DiagnosticLog.Log($"[ConnectionHandler] pty:reattach succeeded for {sessionId}");
            _sender.ReplyAs("pty:reattached", ids, new Dictionary<string, object?>
            {
                ["sessionId"] = session.Id,
                ["pid"] = session.Pid,
                ["host"] = session.Host,
                ["transport"] = session.TransportKind,
                ["isRunning"] = session.IsRunning
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ConnectionHandler] pty:reattach failed for {sessionId}: {ex.Message}");
            _sender.ReplyError("pty:reattach", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleConnectionReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:reconnect", RequestIds.From(payload), "connection:reconnect requires connectionKey");
            return;
        }

        var triggered = _transportResolver?.TriggerReconnect(connectionKey) ?? false;
        if (!triggered)
        {
            DiagnosticLog.Log($"[ConnectionHandler] connection:reconnect: no manager restarted key '{connectionKey}'");
        }
        // Answered either way: the connection controls are how a user gets out of a stuck
        // connect, and a control that cannot say whether it did anything reads as one that hung.
        _sender.Reply("connection:reconnect", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["triggered"] = triggered });
    }

    private void HandleConnectionCancelReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:cancelReconnect", RequestIds.From(payload), "connection:cancelReconnect requires connectionKey");
            return;
        }

        _transportResolver?.CancelReconnect(connectionKey);
        _sender.Reply("connection:cancelReconnect", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey });
    }

    private void HandleWorkspaceCancel(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("workspace:cancel", RequestIds.From(payload), "workspace:cancel requires connectionKey");
            return;
        }

        var cancelled = _transportResolver?.CancelConnect(connectionKey) ?? false;

        DiagnosticLog.Log($"[ConnectionHandler] workspace:cancel key={connectionKey} cancelled={cancelled}");
        _sender.Reply("workspace:cancel", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey, ["cancelled"] = cancelled });
    }

    private void HandleConnectionDetach(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:detach", RequestIds.From(payload), "connection:detach requires connectionKey");
            return;
        }

        DiagnosticLog.Log($"[ConnectionHandler] connection:detach: gracefully disconnecting '{connectionKey}'");

        // Graceful disconnect: closes the connection, removes it from the cache, cancels reconnect,
        // fires the Disconnected state. Does NOT trigger auto-reconnect.
        _transportResolver?.Disconnect(connectionKey);
        _sender.Reply("connection:detach", RequestIds.From(payload),
            new Dictionary<string, object?> { ["connectionKey"] = connectionKey });
    }

    private async Task HandleConnectionListSessions(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:listSessions", RequestIds.From(payload), "connection:listSessions requires connectionKey");
            return;
        }

        if (!WorkspaceConnectionManager.Default.TryGetConnection(connectionKey, out var connection))
        {
            _sender.Send("connection:sessions:error", new { connectionKey, error = "Not connected" });
            return;
        }

        try
        {
            var sessions = await _ptySessionManager.ListRemoteSessionsAsync(connection);
            var sessionList = sessions.Select(s => new
            {
                sessionId = s.Id,
                type = s.Type,
                name = s.Name,
                cwd = s.Cwd,
                createdAt = (string?)null // session.list doesn't always include this
            }).ToArray();

            _sender.Send("connection:sessions", new { connectionKey, sessions = sessionList });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ConnectionHandler] connection:listSessions failed for {connectionKey}: {ex.Message}");
            _sender.Send("connection:sessions:error", new { connectionKey, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleConnectionAttachAsync(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        var sessionId = payload.TryGetProperty("sessionId", out var sid) ? sid.GetString() : null;
        var desktopId = payload.TryGetProperty("desktopId", out var did) ? did.GetString() : null;
        var sessionType = payload.TryGetProperty("sessionType", out var st) ? st.GetString() : "pty";

        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.ReplyError("connection:attach", RequestIds.From(payload), "connection:attach requires connectionKey");
            return;
        }

        if (string.IsNullOrEmpty(sessionId))
        {
            _sender.ReplyError("connection:attach", RequestIds.From(payload), "connection:attach requires sessionId");
            return;
        }

        if (!WorkspaceConnectionManager.Default.TryGetConnection(connectionKey, out var connection))
        {
            _sender.Send("connection:attach:error", new { connectionKey, sessionId, error = "Not connected" });
            return;
        }

        var config = connection.Config;

        try
        {
            if (sessionType == "ps")
            {
                // For PS sessions: verify the session is alive on the remote, then register locally
                var verifyResponse = await connection.SendRequestAsync("ps.execute",
                    new { sessionId, command = "Get-Location | Select-Object -ExpandProperty Path" });

                string cwd = "~";
                if (!verifyResponse.IsError && verifyResponse.Result is { } result
                    && result.TryGetProperty("sessionId", out _))
                {
                    // Session exists on remote; try to get CWD from a quick round-trip
                    // The ps.execute response just confirms the session is valid.
                    // We'll get the actual CWD from the ps.complete notification, but for now use ~
                }
                else if (verifyResponse.IsError)
                {
                    _sender.Send("connection:attach:error", new
                    {
                        connectionKey,
                        sessionId,
                        error = $"Remote session not found or not alive: {verifyResponse.Error?.Message ?? "unknown error"}"
                    });
                    return;
                }

                _sessionContextManager.RegisterBridgeSession(sessionId, config);

                var name = $"WS: {config.Username ?? ""}@{config.Hostname}";

                DiagnosticLog.Log($"[ConnectionHandler] connection:attach PS session={sessionId} connection={connectionKey}");
                _sender.Send("session:created", new { sessionId, name, host = connectionKey, desktopId, type = "ps", cwd });
            }
            else
            {
                // For PTY sessions: attach via PtySessionManager (calls session.attach RPC)
                var cols = payload.TryGetProperty("cols", out var colsEl) ? colsEl.GetInt32() : 80;
                var rows = payload.TryGetProperty("rows", out var rowsEl) ? rowsEl.GetInt32() : 24;

                var session = await _ptySessionManager.AttachRemoteSessionAsync(
                    config, sessionId, cols, rows);

                _sessionContextManager.RegisterBridgeSession(session.Id, config);

                DiagnosticLog.Log($"[ConnectionHandler] connection:attach PTY session={session.Id} connection={connectionKey}");
                _ptyCreatedSent.TryAdd(session.Id, 0);
                _sender.Send("pty:created", new
                {
                    sessionId = session.Id,
                    command = session.Command,
                    name = session.Name,
                    pid = session.Pid,
                    host = session.Host,
                    transport = session.TransportKind,
                    cols,
                    rows,
                    cwd = session.Cwd,
                    desktopId
                });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ConnectionHandler] connection:attach failed for {connectionKey}/{sessionId}: {ex.Message}");
            _sender.Send("connection:attach:error", new { connectionKey, sessionId, error = ErrorSanitizer.ForClient(ex) });
        }
    }
}
