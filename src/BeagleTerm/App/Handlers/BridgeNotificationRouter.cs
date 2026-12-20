using BeagleTerm.App;
using BeagleTerm.Utilities;
using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Subscribes once per <see cref="ISessionBridge"/> and forwards JSON-RPC notifications
/// from the SessionServer back to the frontend using a method-name to frontend-type map.
///
/// Extracted from SmHandler and ProcessHandler which had structurally identical wiring.
///
/// Thread-safety: <see cref="WireIfNeeded(ISessionBridge,string?)"/> is safe to call
/// concurrently from the background bridge-initialization Task and the frontend-driven
/// message dispatcher. Only the call that wins the
/// <see cref="ConcurrentDictionary{TKey,TValue}.TryAdd"/> race subscribes
/// <see cref="WireNotificationForwarding"/>, preventing duplicate event subscriptions
/// which would double-fire every sm.output / sm.complete notification (root cause of
/// duplicate execution IDs seen before Fix-1).
///
/// DESIGN-1a: when a <c>sessionManagerId</c> is provided to
/// <see cref="WireIfNeeded(ISessionBridge,string?)"/>, the router injects a
/// <see cref="CorrelationTuple"/> into every forwarded notification. This guarantees
/// that <c>sessionId</c> is always present on sm:output / sm:object / process:output
/// even if the raw notification from the session server omits it (defensive), so the
/// frontend can route by session rather than by GUI focus state.
/// </summary>
internal sealed class BridgeNotificationRouter : IDisposable
{
    private readonly MessageSender _sender;
    private readonly IReadOnlyDictionary<string, string> _methodToFrontendType;
    private readonly ConcurrentDictionary<ISessionBridge, WiredEntry> _wiredBridges =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Mutable per-bridge wiring state. The sessionManagerId is read dynamically by the
    /// notification handler so a null-first wiring (startup local bridge) can be UPGRADED to
    /// a real id when one arrives — previously the first (null) TryAdd won permanently
    /// disabled DESIGN-1a correlation injection with no upgrade path.
    ///
    /// <para>
    /// A bridge is per HOST, not per session manager: two tabs on one SSH host share it. The
    /// first id wired used to be injected into every notification that named no session, so the
    /// second tab's <c>process.output</c> went to the frontend labelled as the first tab's. With
    /// a second, different id wired the bridge is ambiguous and nothing is injected — a
    /// notification with no session id is the honest answer, one with another session's is not.
    /// A notice about the HOST (the daemon announcing its stop) is the opposite case: it concerns
    /// every manager on the bridge, so it is sent once for each.
    /// </para>
    /// </summary>
    private sealed class WiredEntry
    {
        private readonly object _gate = new();
        private readonly List<string> _ids = new();

        /// <summary>The one manager this bridge is known to serve, or null (none yet, or several).</summary>
        public string? SessionManagerId
        {
            get { lock (_gate) return _ids.Count == 1 ? _ids[0] : null; }
        }

        /// <summary>The host's own id (<see cref="HostLink"/>), while this window is linked to it. Not one of the managers.</summary>
        public volatile string? HostId;

        /// <summary>Every manager wired on this bridge, in the order they arrived.</summary>
        public string[] All()
        {
            lock (_gate) return _ids.ToArray();
        }

        public void Add(string? sessionManagerId)
        {
            if (sessionManagerId is null) return;
            lock (_gate)
            {
                if (!_ids.Contains(sessionManagerId, StringComparer.Ordinal)) _ids.Add(sessionManagerId);
            }
        }

        public void Remove(string sessionManagerId)
        {
            lock (_gate) _ids.Remove(sessionManagerId);
        }

        /// <summary>This bridge's own subscriptions, released when it dies.</summary>
        public List<IDisposable> Subscriptions { get; } = new();
    }
    // Tracks every NotificationReceived subscription so Dispose() detaches them. The bridge
    // outlives this router (it survives GUI reconnects, which build a fresh MessageRouter and
    // thus a fresh router); without teardown the old lambda stays attached and notifications
    // N-fold-broadcast into dead senders. See .claude/rules/event-subscriptions.md.
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));

    private readonly IReadOnlySet<string> _hostWideMethods;
    private readonly Func<string, bool> _isLive;

    /// <param name="hostWideMethods">
    /// Notifications that describe the host, not one session: sent once per manager on the bridge.
    /// </param>
    /// <param name="isLive">
    /// Whether a wired manager still exists — a second guard for a host-wide notice, behind the
    /// forgetting that <paramref name="registry"/> drives.
    /// </param>
    /// <param name="fastPath">
    /// Whether <see cref="HotMethods"/> take the fast frame (<see cref="BridgeFastPath"/>); null
    /// takes the process-wide switch.
    /// </param>
    /// <param name="registry">
    /// When given, a manager that leaves it is forgotten on every bridge. Ids used to be wired and
    /// never removed, so a bridge two tabs had shared stayed ambiguous after one of them closed,
    /// and the remaining tab's notifications went out with no session id for the rest of the run.
    /// </param>
    public BridgeNotificationRouter(
        MessageSender sender,
        IReadOnlyDictionary<string, string> methodToFrontendType,
        IReadOnlySet<string>? hostWideMethods = null,
        Func<string, bool>? isLive = null,
        SessionTransportRegistry? registry = null,
        bool? fastPath = null)
    {
        _fastPath = fastPath ?? BridgeFastPath.Enabled;
        _sender = sender;
        _methodToFrontendType = methodToFrontendType;
        _hostWideMethods = hostWideMethods ?? new HashSet<string>();
        _isLive = isLive ?? (_ => true);
        if (registry is not null)
        {
            // The registry is shared across GUI reconnects; this router is not.
            _tracker.Track(() => registry.Unregistered += OnUnregistered,
                () => registry.Unregistered -= OnUnregistered);
        }
    }

    private void OnUnregistered(string sessionManagerId, TransportConfig _) => Forget(sessionManagerId);

    /// <summary>Removes <paramref name="sessionManagerId"/> from every bridge it was wired on.</summary>
    public void Forget(string sessionManagerId) => ForgetExcept(sessionManagerId, keep: null);

    private void ForgetExcept(string sessionManagerId, ISessionBridge? keep)
    {
        foreach (var (bridge, entry) in _wiredBridges)
        {
            if (!ReferenceEquals(bridge, keep)) entry.Remove(sessionManagerId);
        }
    }

    /// <summary>
    /// Drops a bridge that reported its death: its subscriptions are released and its entry
    /// removed, so the table holds live bridges only. Not remembered as dead: a later
    /// <see cref="WireIfNeeded(ISessionBridge,string?)"/> wires it afresh, which is the safe side
    /// should a transport ever bring the same object back — forwarding silently off for a live
    /// bridge would lose every notification on it.
    /// </summary>
    private void Unwire(ISessionBridge bridge)
    {
        if (!_wiredBridges.TryRemove(bridge, out var entry)) return;
        List<IDisposable> subscriptions;
        lock (entry.Subscriptions) subscriptions = [.. entry.Subscriptions];
        foreach (var subscription in subscriptions) subscription.Dispose();
    }

    /// <summary>
    /// Wires notification forwarding on the bridge if not already wired.
    /// Subsequent calls for the same bridge — including concurrent ones — are no-ops.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>
    /// Wires notification forwarding on the bridge if not already wired, associating a
    /// <paramref name="sessionManagerId"/> for <see cref="CorrelationTuple"/> injection.
    /// While the bridge serves exactly one known manager every forwarded notification
    /// will include <c>sessionId</c> (and, if present, <c>executionId</c>) so the frontend
    /// can route by session rather than by GUI focus state (DESIGN-1a).
    /// Subsequent calls for the same bridge — including concurrent ones — are no-ops.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId)
    {
        // A manager is served by one bridge at a time: wired here, it has left any other (a
        // reconnect hands it a new bridge, and the old one must stop counting it).
        if (sessionManagerId is not null) ForgetExcept(sessionManagerId, keep: bridge);

        var entry = new WiredEntry();
        entry.Add(sessionManagerId);
        if (_wiredBridges.TryAdd(bridge, entry))
        {
            WireNotificationForwarding(bridge, entry);
        }
        else if (_wiredBridges.TryGetValue(bridge, out var existing))
        {
            // Upgrades a null-first wiring once the real session id is known, and marks the
            // bridge ambiguous when this is a second manager on it.
            existing.Add(sessionManagerId);
        }
    }

    /// <summary>
    /// Forwards a bridge's host-wide notifications once, under the host's own id, from now on; null goes back to a copy
    /// per session manager.
    /// </summary>
    public void WireHost(ISessionBridge bridge, string? hostId)
    {
        if (hostId is not null) WireIfNeeded(bridge);
        if (_wiredBridges.TryGetValue(bridge, out var entry)) entry.HostId = hostId;
    }

    private void WireNotificationForwarding(ISessionBridge bridge, WiredEntry entry)
    {
        EventHandler<WorkspaceNotificationEventArgs> handler = (_, e) =>
        {
            if (!_methodToFrontendType.TryGetValue(e.Method, out var frontendType))
            {
                return;
            }

            if (e.Params is { } p)
            {
                // Structured trace for SSH/workspace output-routing bugs (FgLz19G0No8N).
                // Opt-in via BEAGLE_TRACE=routing. Zero cost when disabled (single bitmask check).
                // Emits JSONL with bridge hash, method, frontend type, and sessionId/executionId
                // extracted from params — enough to bisect which bridge emitted output with
                // which IDs at runtime. See Services/Diagnostics/BeagleTrace.cs.
                if (BeagleTrace.IsEnabled(BeagleTrace.Category.Routing))
                {
                    string? sessionId = null, executionId = null;
                    if (p.ValueKind == JsonValueKind.Object)
                    {
                        if (p.TryGetProperty("sessionId", out var sEl) && sEl.ValueKind == JsonValueKind.String)
                            sessionId = sEl.GetString();
                        if (p.TryGetProperty("executionId", out var xEl) && xEl.ValueKind == JsonValueKind.String)
                            executionId = xEl.GetString();
                    }
                    BeagleTrace.Emit(BeagleTrace.Category.Routing, "bridge_notification", new
                    {
                        bridge = $"0x{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(bridge):X8}",
                        method = e.Method,
                        frontendType,
                        sessionId,
                        executionId,
                    });
                }

                // DESIGN-1a: inject correlation tuple so sessionId is guaranteed on every
                // forwarded notification. Read the id dynamically from the entry so a
                // null-first wiring that was later upgraded starts injecting correctly.
                // Fields already present in the raw notification are preserved (server wins).
                if (p.ValueKind == JsonValueKind.Object && _hostWideMethods.Contains(e.Method)
                    && !p.TryGetProperty("sessionId", out JsonElement _))
                {
                    var managers = entry.All().Where(_isLive).ToArray();
                    // The host's own, told once by its own id, however many managers there are, none included. Only its
                    // stop is each manager's: what they show ends with it.
                    if (entry.HostId is { } hostId && (managers.Length == 0 || e.Method != "server.shuttingDown")) managers = [hostId];
                    foreach (var managerId in managers)
                    {
                        var copy = JsonSerializer.Deserialize<Dictionary<string, object?>>(p.GetRawText())!;
                        new CorrelationTuple(managerId, null).MergeInto(copy);
                        _sender.Send(frontendType, copy);
                    }
                    if (managers.Length > 0) return;
                }

                var sessionManagerId = entry.SessionManagerId;

                // It did not exit: the process that ran it went. Told to the page as the loss it is, on the one path every
                // loss takes, because each of its exit listeners would end the block and forget the record.
                if (e.Method == "process.exited" && LostWith(p) is { } lostWith)
                {
                    _sender.Send("process:interrupted", lostWith);
                    return;
                }

                // Fast path: a chunk of output is written straight into its frontend frame —
                // the same frame the slow path below builds, without re-parsing the params into
                // a dictionary and serializing that again (BridgeFastPath). The routing decisions
                // above (host-wide fan-out, the one-manager injection rule) are untouched.
                if (_fastPath && p.ValueKind == JsonValueKind.Object && HotMethods.Contains(e.Method)
                    && TrySendFast(frontendType, p, sessionManagerId))
                {
                    return;
                }

                if (sessionManagerId is not null && p.ValueKind == JsonValueKind.Object)
                {
                    string? rawExecutionId = null;
                    if (p.TryGetProperty("executionId", out var xMerge) && xMerge.ValueKind == JsonValueKind.String)
                        rawExecutionId = xMerge.GetString();

                    var tuple = new CorrelationTuple(sessionManagerId, rawExecutionId);
                    var payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(p.GetRawText())!;
                    tuple.MergeInto(payload);
                    _sender.Send(frontendType, payload);
                    return;
                }

                _sender.Send(frontendType, JsonSerializer.Deserialize<object>(p.GetRawText())!);
            }
        };

        EventHandler<TransportDisconnectedEventArgs> onDisconnected = (_, _) => Unwire(bridge);
        // A deliberate disconnect (TeardownBridge, the stale-connection removal in a connect)
        // unsubscribes the read loop before closing, so Disconnected never fires for it and the
        // entry — with its subscriptions and the bridge itself — used to stay here for good.
        EventHandler onClosed = (_, _) => Unwire(bridge);

        lock (entry.Subscriptions)
        {
            entry.Subscriptions.Add(_tracker.Track(
                () => bridge.NotificationReceived += handler,
                () => bridge.NotificationReceived -= handler));
            entry.Subscriptions.Add(_tracker.Track(
                () => bridge.Disconnected += onDisconnected,
                () => bridge.Disconnected -= onDisconnected));
            entry.Subscriptions.Add(_tracker.Track(
                () => bridge.Closed += onClosed,
                () => bridge.Closed -= onClosed));
        }
    }

    /// <summary>
    /// The notifications that arrive once per chunk of output, and so take the fast path. The
    /// daemon's method names: <c>sm.output</c> → <c>sm:output</c>, <c>sm.object</c> →
    /// <c>sm:object</c>, <c>sm.error</c> → <c>sm:exec:error</c> (SmHandler);
    /// <c>process.output</c> → <c>process:output</c> (ProcessHandler). A method missing from a
    /// router's map is never forwarded, so listing all of them here is harmless.
    /// </summary>
    internal static readonly IReadOnlySet<string> HotMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "sm.output", "sm.outputs", "sm.object", "sm.objects", "sm.error", "process.output",
    };

    private readonly bool _fastPath;

    /// <summary><c>process:interrupted</c> for a <c>process.exited</c> that names what it was lost with, or null for an exit.</summary>
    internal static Dictionary<string, object?>? LostWith(JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object
            || !p.TryGetProperty("lostWith", out var with) || with.ValueKind != JsonValueKind.String
            || !p.TryGetProperty("processId", out var id) || id.ValueKind != JsonValueKind.String) return null;
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["processIds"] = new[] { id.GetString() },
            ["reason"] = "daemon-restarted",
            ["lostWith"] = with.GetString(),
        };
        if (p.TryGetProperty("sessionManagerId", out var sm) && sm.ValueKind == JsonValueKind.String) fields["sessionManagerId"] = sm.GetString();
        return fields;
    }

    /// <summary>
    /// The fast frame for an object payload. The slow path's two object cases, both covered:
    /// with one known manager, the params plus <c>sessionId</c> if absent (the
    /// <see cref="CorrelationTuple"/>'s <c>executionId</c> is read FROM the params, so merging it
    /// never adds anything); with none, the params as they are. False sends nothing and the caller
    /// takes the slow path — a fast-path fault degrades to the old cost, never to a lost chunk.
    /// </summary>
    private bool TrySendFast(string frontendType, JsonElement p, string? sessionManagerId) =>
        _sender.TrySendObjectFrame(frontendType, p, sessionManagerId, executionId: null);

    /// <summary>How many bridges have forwarding wired (diagnostics and tests).</summary>
    internal int WiredBridgeCount => _wiredBridges.Count;

    public void Dispose() => _tracker.Dispose();
}
