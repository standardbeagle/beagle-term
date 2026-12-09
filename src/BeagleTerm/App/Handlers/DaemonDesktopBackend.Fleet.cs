using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's half of the fleet's leases (docs/features/fleet-leases.md). The table lives in the
/// LOCAL daemon; a WSL/SSH daemon cannot reach it, so it hands its agents' requests to this window as
/// <c>fleet.forwardRequested</c>, and this performs them on the local daemon on that agent's behalf.
/// </summary>
internal sealed partial class DaemonDesktopBackend
{
    /// <summary>The methods a remote daemon may have this window perform; nothing else is relayed.</summary>
    private static readonly HashSet<string> FleetForwardable =
        ["fleet.lease", "fleet.renew", "fleet.release", "fleet.status", "fleet.resources", "fleet.addResource", "fleet.removeResource",
         "fleet.allocation", "fleet.reserve", "fleet.unreserve", "fleet.cancel", "fleet.stats",
         "fleet.overuseReply"];

    /// <summary>The reasons a forward answer may carry back; the daemon's own fixed set, nothing else.</summary>
    private static readonly HashSet<string> FleetReasons =
        ["bad-request", "no-identity", "unknown", "busy", "not-found", "not-yours", "in-use", "invalid", "not-saved", "unreachable", "failed",
         "force-required", "no-tman", "not-here", "refused", "cancelled", "no-incident"];

    internal const string FleetSubscriptionId = "window-fleet";
    private static readonly TimeSpan FleetDebounce = TimeSpan.FromMilliseconds(150);
    private int _fleetScheduled;

    /// <summary>
    /// Asks the local daemon for its <c>fleet.*</c> events, so the dock's leases change as they do
    /// (<c>fleet:changed</c>; the page asks <c>fleet:status</c> again). Only the local daemon owns a table.
    /// </summary>
    private async Task SubscribeFleetAsync(ISessionBridge bridge)
    {
        var r = await bridge.SendRequestAsync("events.subscribe", new
        {
            subscriptionId = FleetSubscriptionId,
            types = new[] { "fleet.*" },
        }).ConfigureAwait(false);
        if (r.IsError) { DiagnosticLog.Log($"[DaemonDesktopBackend] fleet events refused by the local daemon: {r.Error?.Code}"); return; }
        OnFleetEvent();
        await SubscribeFleetAllocationAsync(bridge).ConfigureAwait(false);
    }

    /// <summary>
    /// The Fleet panel's live snapshot (docs/features/fleet-allocation.md): the page never subscribes;
    /// this does, once per local bridge, and relays each <c>fleet.allocationChanged {rev, snapshot}</c>
    /// as <c>fleet:allocationChanged</c>. The daemon already debounces to one a second. An older daemon
    /// without allocation answers method-not-found, and the panel then shows only what it reads.
    /// </summary>
    private async Task SubscribeFleetAllocationAsync(ISessionBridge bridge)
    {
        try
        {
            var r = await bridge.SendRequestAsync("fleet.subscribe", Window.Params()).ConfigureAwait(false);
            if (r.IsError) { DiagnosticLog.Log($"[DaemonDesktopBackend] fleet allocation not subscribed: {r.Error?.Code}"); return; }
            if (r.Result is { ValueKind: JsonValueKind.Object } first) OnFleetAllocationChanged(first);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet allocation subscribe failed: {ex.GetType().Name}");
        }
    }

    private long _fleetAllocationRev = -1;
    private string? _fleetAllocationInstance;

    internal void OnFleetAllocationChanged(JsonElement p)
    {
        if (_disposed) return;
        var rev = p.TryGetProperty("rev", out var rv) && rv.TryGetInt64(out var n) ? n : -1;
        var instance = p.TryGetProperty("snapshot", out var snap) && snap.ValueKind == JsonValueKind.Object
            && snap.TryGetProperty("instanceId", out var iid) && iid.ValueKind == JsonValueKind.String ? iid.GetString() : null;
        // rev is per daemon process: a new instance starts over, an older rev of the same one is stale.
        if (instance == _fleetAllocationInstance && rev >= 0 && rev <= Interlocked.Read(ref _fleetAllocationRev)) return;
        _fleetAllocationInstance = instance;
        Interlocked.Exchange(ref _fleetAllocationRev, rev);
        _notify?.Invoke("fleet:allocationChanged", p);
    }

    internal void OnFleetEvent()
    {
        if (Interlocked.Exchange(ref _fleetScheduled, 1) == 1) return;
        _ = Task.Delay(FleetDebounce).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _fleetScheduled, 0);
            if (!_disposed) _notify?.Invoke("fleet:changed", new { });
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Performs a remote daemon's forwarded fleet request on the local daemon, as the process that
    /// daemon proved (<c>onBehalfOf</c>, with the host the request ARRIVED on — never one it names),
    /// and answers <c>fleet.forwardResult</c> on the bridge it came from.
    /// </summary>
    private async Task PerformFleetForwardAsync(string? host, ISessionBridge from, JsonElement p)
    {
        var forwardId = Str(p, "forwardId");
        if (string.IsNullOrEmpty(forwardId)) return;
        bool ok = false;
        JsonElement? result = null;
        string? reason = "failed";
        try
        {
            var method = Str(p, "method");
            var hostKey = WindowHostKey(host);
            if (host is null || host == LocalKey || string.IsNullOrEmpty(hostKey)) reason = "failed"; // the local daemon owns the table
            else if (method is null || !FleetForwardable.Contains(method)) reason = "bad-request";
            else
            {
                var args = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (p.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object)
                    foreach (var prop in ps.EnumerateObject())
                        if (prop.Name is not ("onBehalfOf" or "window" or "remote" or "force" or "callerToken")) args[prop.Name] = prop.Value.Clone();
                if (Str(p, "processId") is { } pid)
                    args["onBehalfOf"] = new { host = hostKey, processId = pid, name = Str(p, "processName") };
                Window.Into(args);

                TimeSpan budget = p.TryGetProperty("timeoutMs", out var t) && t.TryGetDouble(out var ms) && ms > 0
                    ? TimeSpan.FromMilliseconds(Math.Min(ms, 120_000))
                    : TimeSpan.FromSeconds(30);
                using var cts = new CancellationTokenSource(budget);
                ISessionBridge local;
                try { local = await _acquire(null, cts.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: local daemon unreachable: {ex.GetType().Name}");
                    local = null!;
                    reason = "unreachable";
                }
                if (local is not null)
                {
                    var r = await local.SendRequestAsync(method, args, cts.Token).ConfigureAwait(false);
                    if (r.Error is { } error)
                    {
                        var why = error.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("reason", out var w)
                            && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                        reason = why is not null && FleetReasons.Contains(why) ? why : "failed";
                    }
                    else
                    {
                        ok = true;
                        result = r.Result;
                        reason = null;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward failed: {ex.GetType().Name}");
            ok = false;
            reason = "failed";
        }
        try
        {
            await from.SendRequestAsync("fleet.forwardResult", new { forwardId, ok, result = ok ? result : null, reason = ok ? null : reason })
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet.forwardResult not delivered: {ex.GetType().Name}");
        }
    }
}
