using System.Runtime.CompilerServices;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's half of the fleet's leases (docs/features/fleet-leases.md). The table lives in ONE
/// daemon, its home: the inventory's hub when <c>machines.kdl</c> names one (it says so in
/// <c>fleet.home</c>), else this computer's LOCAL daemon. Any other daemon cannot reach it, so it hands
/// its agents' requests to this window as <c>fleet.forwardRequested</c>, and this performs them on the
/// home on that agent's behalf. The window decides nothing about leases: it carries requests to the
/// daemon that does, and the dock reads the table there. The allocation plane (reservations, the
/// snapshot, run history, over-use incidents) has its own owner, the aggregator, which the forwarding
/// daemon names as the request's <c>plane</c> and the window finds by <c>fleet.home</c>'s <c>aggregates</c>.
/// </summary>
internal sealed partial class DaemonDesktopBackend
{
    /// <summary>The methods a remote daemon may have this window perform; nothing else is relayed.</summary>
    private static readonly HashSet<string> FleetForwardable =
        ["fleet.lease", "fleet.renew", "fleet.release", "fleet.status", "fleet.resources", "fleet.addResource", "fleet.removeResource",
         "fleet.allocation", "fleet.reserve", "fleet.unreserve", "fleet.cancel", "fleet.stats",
         "fleet.overuseReply", "fleet.startNow", "fleet.prio"];

    /// <summary>Those that act on what belongs to a terminal: the request names the terminal that asks.</summary>
    private static readonly HashSet<string> FleetNeedsTerminal =
        ["fleet.release", "fleet.unreserve", "fleet.cancel", "fleet.overuseReply", "fleet.startNow", "fleet.prio"];

    /// <summary>The reasons a forward answer may carry back; the daemon's own fixed set, nothing else.</summary>
    private static readonly HashSet<string> FleetReasons =
        ["bad-request", "no-identity", "unknown", "busy", "not-found", "not-yours", "in-use", "invalid", "not-saved", "unreachable", "failed",
         "force-required", "no-tman", "not-here", "refused", "cancelled", "no-incident", "ambiguous", "not-waiting",
         "not-your-project", "not-lower", "start-is-the-users", "priority-unknown", "would-delay", "displaced"];

    internal const string FleetSubscriptionId = "window-fleet";
    private static readonly TimeSpan FleetHomeProbeBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// What one daemon says it owns, from its <c>fleet.home</c> answer: the lease table as the inventory's
    /// declared home, and the allocation plane (the snapshot, reservations, run history and over-use
    /// incidents) as the aggregator. An older daemon that does not say <c>aggregates</c> owns no allocation plane here.
    /// </summary>
    private readonly record struct FleetRole(bool DeclaredHome, bool Aggregates);

    /// <summary>Per bridge: what its daemon owns (a probe that did not answer is not kept).</summary>
    private readonly ConditionalWeakTable<ISessionBridge, Task<FleetRole>> _fleetRoleProbes = new();

    /// <summary>How this window names its own computer as the host of a lease it relays from its local daemon.</summary>
    internal static string FleetWindowHost => "window-" + Environment.MachineName.ToLowerInvariant();

    /// <summary>
    /// The daemon that owns the lease table, as the daemons say: a connected one that the inventory
    /// declares the home (this computer's own first), else this computer's local daemon — the owner
    /// when no hub is named. An older daemon (no <c>fleet.home</c>) is never the declared home.
    /// </summary>
    internal async Task<ISessionBridge> FleetHomeAsync(CancellationToken ct)
    {
        var local = await _acquire(null, ct).ConfigureAwait(false);
        if (await IsDeclaredFleetHomeAsync(local).ConfigureAwait(false)) return local;
        foreach (var b in await FleetRemotesWhereAsync(r => r.DeclaredHome, except: null).ConfigureAwait(false)) return b;
        return local;
    }

    /// <summary>
    /// The daemon that owns the allocation plane — the one whose <c>fleet.home</c> says <c>aggregates</c>
    /// (this computer's local daemon first) — never <paramref name="except"/>, the daemon a forward came
    /// from. Null when no connected daemon says it aggregates: the window does not guess one, since only the
    /// aggregator holds the incidents and reservations a request names.
    /// </summary>
    internal async Task<ISessionBridge?> FleetAggregatorAsync(ISessionBridge? except, CancellationToken ct)
    {
        var local = await _acquire(null, ct).ConfigureAwait(false);
        if (!ReferenceEquals(local, except) && (await FleetRoleOfAsync(local).ConfigureAwait(false)).Aggregates) return local;
        foreach (var b in await FleetRemotesWhereAsync(r => r.Aggregates, except).ConfigureAwait(false)) return b;
        return null;
    }

    /// <summary>The connected remote daemons whose role matches, asked together.</summary>
    private async Task<List<ISessionBridge>> FleetRemotesWhereAsync(Func<FleetRole, bool> match, ISessionBridge? except)
    {
        List<ISessionBridge> remotes;
        lock (_liveGate) remotes = _live.Where(kv => kv.Key != LocalKey).Select(kv => kv.Value.Bridge)
            .Where(b => !ReferenceEquals(b, except)).Distinct().ToList();
        var probes = remotes.Select(async b => (Bridge: b, Role: await FleetRoleOfAsync(b).ConfigureAwait(false))).ToList();
        return [.. (await Task.WhenAll(probes).ConfigureAwait(false)).Where(r => match(r.Role)).Select(r => r.Bridge)];
    }

    private async Task<bool> IsDeclaredFleetHomeAsync(ISessionBridge bridge) => (await FleetRoleOfAsync(bridge).ConfigureAwait(false)).DeclaredHome;

    /// <summary>Asked once per bridge; a probe that did not answer (a daemon still deciding, a slow link) is asked again next time.</summary>
    private Task<FleetRole> FleetRoleOfAsync(ISessionBridge bridge) => _fleetRoleProbes.GetValue(bridge, ProbeFleetRoleAsync);

    private async Task<FleetRole> ProbeFleetRoleAsync(ISessionBridge bridge)
    {
        await Task.Yield(); // so a failure below forgets a probe the table already holds
        try
        {
            using var cts = new CancellationTokenSource(FleetHomeProbeBudget);
            var r = await bridge.SendRequestAsync("fleet.home", new { }, cts.Token).ConfigureAwait(false);
            if (r.IsError || r.Result is not { ValueKind: JsonValueKind.Object } o) return default;
            var decided = !o.TryGetProperty("decided", out var d) || d.ValueKind != JsonValueKind.False;
            var declared = o.TryGetProperty("declared", out var dc) && dc.ValueKind == JsonValueKind.True;
            var aggregates = o.TryGetProperty("aggregates", out var ag) && ag.ValueKind == JsonValueKind.True;
            if (!decided) _fleetRoleProbes.Remove(bridge);
            return new FleetRole(declared, aggregates);
        }
        catch (Exception ex)
        {
            _fleetRoleProbes.Remove(bridge);
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet.home probe failed: {ex.GetType().Name}");
            return default;
        }
    }
    private static readonly TimeSpan FleetDebounce = TimeSpan.FromMilliseconds(150);
    private int _fleetScheduled;

    /// <summary>
    /// Asks the lease table's home for its <c>fleet.*</c> events, so the dock's leases change as they do
    /// (<c>fleet:changed</c>; the page asks <c>fleet:status</c> again): the local daemon always (its own
    /// table, and the Fleet panel's snapshot), a remote one when it is the declared home.
    /// </summary>
    private async Task SubscribeFleetAsync(string? host, ISessionBridge bridge)
    {
        if (host is not null && host != LocalKey)
        {
            if (!await IsDeclaredFleetHomeAsync(bridge).ConfigureAwait(false)) return;
            var home = await bridge.SendRequestAsync("events.subscribe", new
            {
                subscriptionId = FleetSubscriptionId,
                types = new[] { "fleet.*" },
            }).ConfigureAwait(false);
            if (home.IsError) DiagnosticLog.Log($"[DaemonDesktopBackend] fleet events refused by the home daemon: {home.Error?.Code}");
            else OnFleetEvent();
            return;
        }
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
    /// this does, once per local bridge, and relays each <c>fleet.allocationChanged</c> as <c>fleet:allocationChanged</c>: the
    /// steps since the one before, which a page can tell it missed, or the whole snapshot (all an older daemon sends).
    /// The daemon already debounces to one a second. An older daemon
    /// without allocation answers method-not-found, and the panel then shows only what it reads.
    /// </summary>
    private async Task SubscribeFleetAllocationAsync(ISessionBridge bridge)
    {
        try
        {
            var r = await bridge.SendRequestAsync("fleet.subscribe", Window.Into(new Dictionary<string, object?> { ["steps"] = true })).ConfigureAwait(false);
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
        var named = p.TryGetProperty("snapshot", out var snap) && snap.ValueKind == JsonValueKind.Object ? snap : p;
        var instance = named.TryGetProperty("instanceId", out var iid) && iid.ValueKind == JsonValueKind.String ? iid.GetString() : null;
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
            if (_disposed) return;
            _notify?.Invoke("fleet:changed", new { });
            _ = CarryFleetLeaseRowsAsync();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// One read of a fleet machine (<c>fleet.hostRead</c>: its tman's queue, runs or help, its free disk, its runs' process chains) over the connection this window
    /// already holds to it, asked by this computer's daemon so that its poll starts no ssh. The machine is the one whose connection key
    /// the URI resolves to; nothing is connected for it, and null (no connection, or a daemon there too old) sends the asker to ssh. Asked
    /// by another host's daemon it is refused: a host is not told what its neighbours run.
    /// </summary>
    /// <remarks>
    /// A host daemon that does not answer in time is answered <c>timeout</c>, never <c>unreachable</c>: the asker pauses its reads
    /// over a connection that timed out (FleetHostReader.QuietFor), and an <c>unreachable</c> would have it wait the same nine
    /// seconds again on every poll.
    /// </remarks>
    private async Task<(JsonElement? Read, string? Reason)> ReadFleetHostAsync(string? arrivedOn, string? method, JsonElement p)
    {
        if (arrivedOn is not null && arrivedOn != LocalKey || method != "fleet.hostRead"
            || !p.TryGetProperty("params", out var ps) || ps.ValueKind != JsonValueKind.Object
            || Str(ps, "uri") is not { } uri || Str(ps, "what") is not { } what) return (null, "unreachable");
        var key = WindowHostKey(uri);
        ISessionBridge? bridge;
        lock (_liveGate) bridge = _live.Where(kv => kv.Key != LocalKey && WindowHostKey(kv.Key) == key).Select(kv => kv.Value.Bridge).FirstOrDefault();
        if (bridge is null) return (null, "unreachable");
        using var cts = new CancellationTokenSource(FleetHostReadBudget);   // inside the asker's own ten
        var args = new Dictionary<string, object?> { ["what"] = what };
        // A proc read names its pids; they go on as they came (the host's daemon checks and bounds them).
        if (ps.TryGetProperty("pids", out var pids) && pids.ValueKind == JsonValueKind.Array) args["pids"] = pids;
        try
        {
            var r = await bridge.SendRequestAsync("fleet.hostRead", Window.Into(args), cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            return r.IsError || r.Result is not { ValueKind: JsonValueKind.Object } answer ? (null, "unreachable") : (answer, null);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return (null, "timeout"); }
    }

    /// <summary>How long a host read over a held connection may take: inside the asking daemon's own ten seconds.</summary>
    internal TimeSpan FleetHostReadBudget { get; set; } = TimeSpan.FromSeconds(9);

    private int _fleetRowsRunning;
    private int _fleetRowsAgain;
    private int _fleetRowsLater;
    private static readonly TimeSpan FleetRowsEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The Fleet panel's snapshot is built by this computer's local daemon, which does not own the lease
    /// table while the inventory's hub does. So after every lease event this reads the owner's table
    /// (<c>fleet.status</c>, with <c>fleet.home</c>'s hub name for the owner's own terminals) and hands
    /// it to the local daemon as <c>fleet.leaseRows</c>; the daemon decides whether to use it. Nothing
    /// to carry when the local daemon is the owner. One at a time; an event during a run runs it again. Read again every
    /// <see cref="FleetRowsEvery"/> besides: a read that failed is made good, and the daemon can tell rows still kept from old ones.
    /// </summary>
    internal async Task CarryFleetLeaseRowsAsync()
    {
        Interlocked.Exchange(ref _fleetRowsAgain, 1);
        if (Interlocked.Exchange(ref _fleetRowsRunning, 1) == 1) return;
        try
        {
            while (!_disposed && Interlocked.Exchange(ref _fleetRowsAgain, 0) == 1)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var local = await _acquire(null, cts.Token).ConfigureAwait(false);
                var home = await FleetHomeAsync(cts.Token).ConfigureAwait(false);
                if (ReferenceEquals(home, local)) continue;
                var who = await home.SendRequestAsync("fleet.home", new { }, cts.Token).ConfigureAwait(false);
                var status = await home.SendRequestAsync("fleet.status", Window.Params(), cts.Token).ConfigureAwait(false);
                if (status.IsError || status.Result is not { ValueKind: JsonValueKind.Object } rows) continue;
                var hub = !who.IsError && who.Result is { ValueKind: JsonValueKind.Object } w && w.TryGetProperty("hub", out var h)
                    && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
                string? homeKey;
                lock (_liveGate) homeKey = _live.Where(kv => kv.Key != LocalKey && ReferenceEquals(kv.Value.Bridge, home)).Select(kv => kv.Key).FirstOrDefault();
                // hubAddress: how a message reaches the owner's own terminals, which the inventory's name for it may not.
                var args = new Dictionary<string, object?>
                {
                    ["hub"] = hub,
                    ["hubAddress"] = homeKey is null ? null : MessageHosts.Label(homeKey, MachineName),
                    ["status"] = rows,
                };
                Window.Into(args);
                var r = await local.SendRequestAsync("fleet.leaseRows", args, cts.Token).ConfigureAwait(false);
                if (r.IsError) DiagnosticLog.Log($"[DaemonDesktopBackend] fleet.leaseRows refused by the local daemon: {r.Error?.Code}");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] carrying the fleet's lease rows failed: {ex.GetType().Name}");
        }
        finally
        {
            Interlocked.Exchange(ref _fleetRowsRunning, 0);
            // An event that landed after the last pass and before this line found the runner busy.
            if (!_disposed && Volatile.Read(ref _fleetRowsAgain) == 1) _ = CarryFleetLeaseRowsAsync();
            if (Interlocked.Exchange(ref _fleetRowsLater, 1) == 0)
                _ = Task.Delay(FleetRowsEvery).ContinueWith(_ =>
                {
                    Interlocked.Exchange(ref _fleetRowsLater, 0);
                    if (!_disposed) _ = CarryFleetLeaseRowsAsync();
                }, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Performs a daemon's forwarded fleet request on the daemon that owns its plane, as the process that
    /// daemon proved (<c>onBehalfOf</c>, with the host the request ARRIVED on — never one it names; this
    /// computer's local daemon is <see cref="FleetWindowHost"/>), and answers <c>fleet.forwardResult</c> on
    /// the bridge it came from. The forwarding daemon says the plane (<c>plane</c>): <c>allocation</c> goes
    /// to the aggregator (<see cref="FleetAggregatorAsync"/>), <c>lease</c> — or none, from an older daemon —
    /// to the lease table's home (<see cref="FleetHomeAsync"/>). The two are different daemons whenever the
    /// inventory names a hub: the hub holds the table, the window's local daemon aggregates. Nothing is ever
    /// handed back to the daemon it came from, which forwarded because it does not own that plane.
    /// </summary>
    /// <remarks>
    /// <c>plane: "host"</c> is the aggregator asking for one read of a machine (<see cref="ReadFleetHostAsync"/>).
    /// </remarks>
    private async Task PerformFleetForwardAsync(string? host, ISessionBridge from, JsonElement p)
    {
        var forwardId = Str(p, "forwardId");
        if (string.IsNullOrEmpty(forwardId)) return;
        bool ok = false;
        JsonElement? result = null;
        string? reason = "failed";
        Func<JsonElement?, Task>? giveBack = null;
        try
        {
            var method = Str(p, "method");
            var hostKey = host is null || host == LocalKey ? FleetWindowHost : WindowHostKey(host);
            var plane = Str(p, "plane");
            if (string.IsNullOrEmpty(hostKey)) reason = "failed";
            else if (plane == "host")
            {
                var (read, why) = await ReadFleetHostAsync(host, method, p).ConfigureAwait(false);
                (ok, result, reason) = (read is not null, read, read is null ? why ?? "unreachable" : null);
            }
            else if (method is null || !FleetForwardable.Contains(method)) reason = "bad-request";
            else if (FleetNeedsTerminal.Contains(method) && string.IsNullOrEmpty(Str(p, "processId"))) reason = "no-identity";
            else if (plane is not (null or "lease" or "allocation")) reason = "bad-request";
            else
            {
                var args = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (p.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object)
                    foreach (var prop in ps.EnumerateObject())
                        if (prop.Name is not ("onBehalfOf" or "window" or "remote" or "force" or "callerToken")) args[prop.Name] = prop.Value.Clone();
                if (Str(p, "processId") is { } pid)
                    args["onBehalfOf"] = new
                    {
                        host = hostKey,
                        processId = pid,
                        name = Str(p, "processName"),
                        // The same two names a run's origin has for its host (FirstFoundAsync), so the owner can compare them.
                        address = MessageHosts.Label(host == LocalKey ? null : host, MachineName),
                        hostId = HostIdOf(host),
                    };
                Window.Into(args);

                TimeSpan budget = p.TryGetProperty("timeoutMs", out var t) && t.TryGetDouble(out var ms) && ms > 0
                    ? TimeSpan.FromMilliseconds(Math.Min(ms, 120_000))
                    : TimeSpan.FromSeconds(30);
                using var cts = new CancellationTokenSource(budget);
                ISessionBridge? home;
                try
                {
                    home = plane == "allocation"
                        ? await FleetAggregatorAsync(except: from, cts.Token).ConfigureAwait(false)
                        : await FleetHomeAsync(cts.Token).ConfigureAwait(false);
                    if (home is null)
                    {
                        DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: no connected daemon aggregates the fleet for {method}");
                        reason = "unreachable";
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: the {plane ?? "lease"} plane's daemon is unreachable: {ex.GetType().Name}");
                    home = null;
                    reason = "unreachable";
                }
                // A daemon that forwards does not own that plane: never hand its request back to it.
                if (home is not null && ReferenceEquals(home, from)) { home = null; reason = "unreachable"; }
                if (home is not null)
                {
                    // A reservation is waited for past the budget: the owner can still grant it, and nothing else would end it then.
                    var reserves = method == "fleet.reserve";
                    var answering = home.SendRequestAsync(method, args, reserves ? CancellationToken.None : cts.Token);
                    if (reserves)
                    {
                        giveBack = granted => GiveReservationBackAsync(home, granted, args);
                        if (await Task.WhenAny(answering, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false) != answering)
                        {
                            _ = GiveBackLateAsync(answering, giveBack);
                            throw new TimeoutException();
                        }
                    }
                    var r = await answering.ConfigureAwait(false);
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
            reason = ex is TimeoutException ? "timeout" : "failed";
        }
        // Its link is down, so its terminal has been told that the window is gone, and nobody will use what was granted.
        if (ok && giveBack is not null && !IsLive(from))
        {
            await giveBack(result).ConfigureAwait(false);
            return;
        }
        try
        {
            var told = await from.SendRequestAsync("fleet.forwardResult", new { forwardId, ok, result = ok ? result : null, reason = ok ? null : reason })
                .ConfigureAwait(false);
            // Nobody waited for it any more. An answer that never came proves nothing: the terminal may have its reservation.
            if (ok && giveBack is not null && told.Result is { ValueKind: JsonValueKind.Object } t
                && t.TryGetProperty("settled", out var settled) && settled.ValueKind == JsonValueKind.False)
                await giveBack(result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet.forwardResult not delivered: {ex.GetType().Name}");
        }
    }

    private bool IsLive(ISessionBridge bridge)
    {
        lock (_liveGate) return _live.Values.Any(s => ReferenceEquals(s.Bridge, bridge));
    }

    /// <summary>The owner's answer to a reservation whose terminal was already told that it timed out.</summary>
    private static async Task GiveBackLateAsync(Task<JsonRpcResponse> answering, Func<JsonElement?, Task> giveBack)
    {
        try
        {
            var r = await answering.ConfigureAwait(false);
            if (r.Error is null) await giveBack(r.Result).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: a reservation's late answer never came: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Ends a reservation the owner granted and its terminal was never told of. If this fails, the terminal's exit ends it
    /// (FleetRpcHandler.ForwardExit). Model: tests/Statewalk/models/reservation-forward-race.kdl.
    /// </summary>
    private async Task GiveReservationBackAsync(ISessionBridge home, JsonElement? granted, IReadOnlyDictionary<string, object?> reserved)
    {
        if (granted is not { ValueKind: JsonValueKind.Object } g || !g.TryGetProperty("allocation", out var a)
            || a.ValueKind != JsonValueKind.Object || Str(a, "id") is not { } id) return;
        try
        {
            var args = new Dictionary<string, object?>(StringComparer.Ordinal) { ["allocationId"] = id, ["onBehalfOf"] = reserved["onBehalfOf"] };
            var r = await home.SendRequestAsync("fleet.unreserve", Window.Into(args)).ConfigureAwait(false);
            if (r.Error is { } error) DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: an unused reservation was not given back: {error.Message}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DaemonDesktopBackend] fleet forward: an unused reservation was not given back: {ex.GetType().Name}");
        }
    }
}
