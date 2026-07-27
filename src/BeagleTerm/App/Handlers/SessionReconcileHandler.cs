using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles the GUI↔backend bridge reconcile handshake (<c>session:reconcile</c>).
///
/// When the GUI bridge reconnects after a backend restart, the new backend starts with
/// empty session tracking while the persistent local daemon still holds the live
/// sessions. The frontend sends the process IDs it believes are alive (grouped by
/// session manager); this handler asks the daemon which of those actually survived via
/// the per-session-manager <c>sm.reconcile</c> RPC and emits <c>process:exited</c> for
/// every process the daemon no longer tracks. That flips the terminal's exited guard so
/// stale keystrokes are never sent to IDs the new backend never heard of.
///
/// Scope note: this is the LOCAL analog of <see cref="WorkspaceMessageHandler"/>'s
/// remote reconcile. Only LOCAL session managers are reconciled here — the frontend
/// filters remote (WSL/SSH) managers out, and remote reconnect is owned by the workspace
/// reconcile path. Everything routes through the local bridge (the persistent daemon).
/// </summary>
internal sealed class SessionReconcileHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly ISessionBridgeManager _localBridgeManager;

    public SessionReconcileHandler(MessageSender sender, ISessionBridgeManager localBridgeManager)
    {
        _sender = sender;
        _localBridgeManager = localBridgeManager;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("session:reconcile", HandleReconcileAsync);
    }

    private async Task HandleReconcileAsync(JsonElement payload)
    {
        if (!payload.TryGetProperty("sessions", out var sessionsEl) ||
            sessionsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        ISessionBridge bridge;
        try
        {
            bridge = await _localBridgeManager.GetOrCreateBridgeAsync(new LocalTransportConfig());
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SessionReconcileHandler] Local bridge unavailable — skipping reconcile: {ex.Message}");
            return;
        }

        var reconciled = 0;
        var ended = 0;

        foreach (var entry in sessionsEl.EnumerateArray())
        {
            var sessionManagerId = entry.TryGetProperty("sessionManagerId", out var smEl)
                ? smEl.GetString() : null;
            if (string.IsNullOrEmpty(sessionManagerId)) continue;

            var processIds = ReadStringArray(entry, "processIds");
            if (processIds.Count == 0) continue;

            JsonRpcResponse response;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                response = await bridge.SendRequestAsync("sm.reconcile",
                    new { sessionManagerId }, cts.Token);
            }
            catch (Exception ex)
            {
                // A transient RPC failure must NOT mark sessions dead — leave them be.
                DiagnosticLog.Log($"[SessionReconcileHandler] sm.reconcile failed for {sessionManagerId}: {ex.Message} — skipping entry");
                continue;
            }

            if (response.IsError || response.Result is not { } result)
            {
                DiagnosticLog.Log($"[SessionReconcileHandler] sm.reconcile error for {sessionManagerId}: " +
                    $"{response.Error?.Message ?? "no result"} — skipping entry");
                continue;
            }

            var aliveIds = ReadReconcileIds(result, "alive");
            var exitedCodes = ReadExitedCodes(result, "exited");

            foreach (var processId in processIds)
            {
                if (aliveIds.Contains(processId))
                {
                    reconciled++;
                    continue;
                }

                // Exited (daemon-confirmed) or lost (daemon no longer tracks it): either way
                // the process is gone, so tell the frontend to stop treating it as live.
                var exitCode = exitedCodes.TryGetValue(processId, out var code) ? code : (int?)null;
                _sender.Send("process:exited", new { processId, exitCode });
                ended++;
            }
        }

        DiagnosticLog.Log($"[SessionReconcileHandler] Bridge reconcile: {reconciled} alive, {ended} ended");
    }

    private static List<string> ReadStringArray(JsonElement parent, string name)
    {
        var result = new List<string>();
        if (parent.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && s.Length > 0)
                    result.Add(s);
            }
        }
        return result;
    }

    private static HashSet<string> ReadReconcileIds(JsonElement result, string name)
    {
        var ids = new HashSet<string>();
        if (result.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id)
                    ids.Add(id);
            }
        }
        return ids;
    }

    private static Dictionary<string, int?> ReadExitedCodes(JsonElement result, string name)
    {
        var codes = new Dictionary<string, int?>();
        if (result.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id)
                    continue;
                int? exitCode = item.TryGetProperty("exitCode", out var ecEl) &&
                                ecEl.ValueKind == JsonValueKind.Number
                    ? ecEl.GetInt32() : null;
                codes[id] = exitCode;
            }
        }
        return codes;
    }
}
