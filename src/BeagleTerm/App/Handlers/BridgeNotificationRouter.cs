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
        SessionTransportRegistry? registry = null)
    {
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
                    foreach (var managerId in managers)
                    {
                        var copy = JsonSerializer.Deserialize<Dictionary<string, object?>>(p.GetRawText())!;
                        new CorrelationTuple(managerId, null).MergeInto(copy);
                        _sender.Send(frontendType, copy);
                    }
                    if (managers.Length > 0) return;
                }

                var sessionManagerId = entry.SessionManagerId;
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

        lock (entry.Subscriptions)
        {
            entry.Subscriptions.Add(_tracker.Track(
                () => bridge.NotificationReceived += handler,
                () => bridge.NotificationReceived -= handler));
            entry.Subscriptions.Add(_tracker.Track(
                () => bridge.Disconnected += onDisconnected,
                () => bridge.Disconnected -= onDisconnected));
        }
    }

    public void Dispose() => _tracker.Dispose();
}
