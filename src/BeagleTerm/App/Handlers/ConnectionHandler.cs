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

    public ConnectionHandler(
        MessageSender sender,
        SessionContextManager sessionContextManager,
        PtySessionManager ptySessionManager)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _ptySessionManager = ptySessionManager;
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
    }

    private void HandleConnectionReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.SendError("connection:reconnect requires connectionKey");
            return;
        }

        var triggered = WorkspaceConnectionManager.Default.TriggerReconnect(connectionKey);
        if (!triggered)
        {
            DiagnosticLog.Log($"[ConnectionHandler] connection:reconnect: no known config for key '{connectionKey}'");
        }
    }

    private void HandleConnectionCancelReconnect(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.SendError("connection:cancelReconnect requires connectionKey");
            return;
        }

        WorkspaceConnectionManager.Default.CancelReconnect(connectionKey);
    }

    private void HandleWorkspaceCancel(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.SendError("workspace:cancel requires connectionKey");
            return;
        }

        var wsCancelled = WorkspaceConnectionManager.Default.CancelConnect(connectionKey);
        var wslCancelled = WslConnectionManager.Default.CancelConnect(connectionKey);

        DiagnosticLog.Log(
            $"[ConnectionHandler] workspace:cancel key={connectionKey} " +
            $"workspaceCancelled={wsCancelled} wslCancelled={wslCancelled}");
    }

    private void HandleConnectionDetach(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.SendError("connection:detach requires connectionKey");
            return;
        }

        DiagnosticLog.Log($"[ConnectionHandler] connection:detach: gracefully disconnecting '{connectionKey}'");

        // Graceful disconnect: closes SSH, removes from cache, cancels reconnect, fires Disconnected state.
        // Does NOT trigger auto-reconnect.
        WorkspaceConnectionManager.Default.Disconnect(connectionKey);
    }

    private async Task HandleConnectionListSessions(JsonElement payload)
    {
        var connectionKey = payload.TryGetProperty("connectionKey", out var ck) ? ck.GetString() : null;
        if (string.IsNullOrEmpty(connectionKey))
        {
            _sender.SendError("connection:listSessions requires connectionKey");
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
            _sender.Send("connection:sessions:error", new { connectionKey, error = ex.Message });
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
            _sender.SendError("connection:attach requires connectionKey");
            return;
        }

        if (string.IsNullOrEmpty(sessionId))
        {
            _sender.SendError("connection:attach requires sessionId");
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
            _sender.Send("connection:attach:error", new { connectionKey, sessionId, error = ex.Message });
        }
    }
}
