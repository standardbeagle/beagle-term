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
/// the per-session-manager <c>sm.reconcile</c> RPC and turns each answer into a
/// <see cref="ReconcileVerdict"/>: a proven exit becomes <c>process:exited</c>, a manager the
/// daemon does not know (it restarted) becomes ONE <c>process:interrupted</c> naming the
/// casualties, and anything unproven is left alone.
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
    private readonly SessionTransportRegistry _registry;

    public SessionReconcileHandler(MessageSender sender, ISessionBridgeManager localBridgeManager, SessionTransportRegistry registry)
    {
        _sender = sender;
        _localBridgeManager = localBridgeManager;
        _registry = registry;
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
        var interrupted = 0;

        foreach (var entry in sessionsEl.EnumerateArray())
        {
            var sessionManagerId = entry.TryGetProperty("sessionManagerId", out var smEl)
                && smEl.ValueKind == JsonValueKind.String ? smEl.GetString() : null;
            if (string.IsNullOrEmpty(sessionManagerId)) continue;

            var processIds = ReadStringArray(entry, "processIds");
            if (processIds.Count == 0) continue;

            JsonRpcResponse? response = null;
            string? failure = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                response = await bridge.SendRequestAsync("sm.reconcile",
                    new { sessionManagerId, resumeFor = processIds.Take(256).ToList() }, cts.Token);
            }
            catch (Exception ex)
            {
                // A transient RPC failure must NOT mark sessions dead: it is Unverified below.
                failure = ex.Message;
            }

            var recorded = entry.TryGetProperty("daemonInstanceId", out var daemonEl) && daemonEl.ValueKind == JsonValueKind.String
                ? daemonEl.GetString() : null;
            // Not registered: a page from before this backend started asks, and which computer its terminals are on is not known.
            var config = _registry.TryGet(sessionManagerId, out var known) ? known : null;
            var verdicts = SessionReconciler.FromSmReconcile(response, processIds, failure, recorded, config);
            var restarted = new List<string>();
            string? restartedDaemon = null;
            foreach (var (processId, verdict) in verdicts)
            {
                switch (verdict)
                {
                    case ReconcileVerdict.Alive:
                        reconciled++;
                        break;
                    case ReconcileVerdict.Exited exitedVerdict:
                        // The one verdict that ends a process: the daemon that owns it says so. It ended while this
                        // window was away, so its last output was never seen: the daemon hands that over with the exit.
                        if (!await LastScreenComesAsync(bridge, processId))
                            _sender.Send("process:exited", new { processId, exitCode = exitedVerdict.ExitCode });
                        ended++;
                        break;
                    case ReconcileVerdict.DaemonRestarted r:
                        restarted.Add(processId);
                        restartedDaemon ??= r.DaemonInstanceId;
                        break;
                    case ReconcileVerdict.Unverified u:
                        DiagnosticLog.Log($"[SessionReconcileHandler] {processId} on {sessionManagerId} unverified: {u.Reason} — left as it is");
                        break;
                }
            }

            if (restarted.Count > 0)
            {
                // Not exits. A clean `process:exited` for these made the frontend forget their
                // layout records, so a daemon restart silently erased what the desktop held. The
                // frontend reports them as an interruption and keeps the records.
                var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["sessionManagerId"] = sessionManagerId,
                    ["processIds"] = restarted,
                    ["reason"] = "daemon-restarted",
                };
                if (restartedDaemon is not null) fields["daemonInstanceId"] = restartedDaemon;
                // OSC 7577: what the daemon recorded as each casualty's resume command, verbatim.
                if (response?.Result is { ValueKind: JsonValueKind.Object } reconcileResult
                    && reconcileResult.TryGetProperty("resumable", out var resumable) && resumable.ValueKind == JsonValueKind.Object)
                    fields["resumable"] = resumable.Clone();
                // What the daemon decided comes back by itself (the shutdown ledger of the daemon that went), verbatim.
                if (response?.Result is { ValueKind: JsonValueKind.Object } withContinuable
                    && withContinuable.TryGetProperty("continuable", out var continuable) && continuable.ValueKind == JsonValueKind.Object)
                    fields["continuable"] = continuable.Clone();
                _sender.Send("process:interrupted", fields);
                interrupted += restarted.Count;
            }
        }

        DiagnosticLog.Log($"[SessionReconcileHandler] Bridge reconcile: {reconciled} alive, {ended} ended, {interrupted} lost to a daemon restart");
    }

    /// <summary>
    /// Whether the daemon still has the last screen of a terminal that has ended. Attaching then brings the screen and
    /// after it the <c>process.exited</c>, both over the usual way, so nothing is announced here. False when it has none
    /// (too long ago, a pipe, an older daemon) or did not answer.
    /// </summary>
    private static async Task<bool> LastScreenComesAsync(ISessionBridge bridge, string processId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var reply = await bridge.SendRequestAsync("process.attach", new { processId }, cts.Token);
            return reply.Error is null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SessionReconcileHandler] {processId} ended; its last screen was not handed over: {ex.GetType().Name}");
            return false;
        }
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
}
