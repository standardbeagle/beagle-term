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
    /// </summary>
    private sealed class WiredEntry
    {
        public volatile string? SessionManagerId;
    }
    // Tracks every NotificationReceived subscription so Dispose() detaches them. The bridge
    // outlives this router (it survives GUI reconnects, which build a fresh MessageRouter and
    // thus a fresh router); without teardown the old lambda stays attached and notifications
    // N-fold-broadcast into dead senders. See .claude/rules/event-subscriptions.md.
    private readonly EventSubscriptionTracker _tracker = new(msg => DiagnosticLog.Log(msg));

    public BridgeNotificationRouter(
        MessageSender sender,
        IReadOnlyDictionary<string, string> methodToFrontendType)
    {
        _sender = sender;
        _methodToFrontendType = methodToFrontendType;
    }

    /// <summary>
    /// Wires notification forwarding on the bridge if not already wired.
    /// Subsequent calls for the same bridge — including concurrent ones — are no-ops.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge) => WireIfNeeded(bridge, sessionManagerId: null);

    /// <summary>
    /// Wires notification forwarding on the bridge if not already wired, associating a
    /// <paramref name="sessionManagerId"/> for <see cref="CorrelationTuple"/> injection.
    /// When <paramref name="sessionManagerId"/> is non-null every forwarded notification
    /// will include <c>sessionId</c> (and, if present, <c>executionId</c>) so the frontend
    /// can route by session rather than by GUI focus state (DESIGN-1a).
    /// Subsequent calls for the same bridge — including concurrent ones — are no-ops.
    /// </summary>
    public void WireIfNeeded(ISessionBridge bridge, string? sessionManagerId)
    {
        var entry = new WiredEntry { SessionManagerId = sessionManagerId };
        if (_wiredBridges.TryAdd(bridge, entry))
        {
            WireNotificationForwarding(bridge, entry);
        }
        else if (sessionManagerId is not null
                 && _wiredBridges.TryGetValue(bridge, out var existing)
                 && existing.SessionManagerId is null)
        {
            // Upgrade a null-first wiring once the real session id is known.
            existing.SessionManagerId = sessionManagerId;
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

        _tracker.Track(
            () => bridge.NotificationReceived += handler,
            () => bridge.NotificationReceived -= handler);
    }

    public void Dispose() => _tracker.Dispose();
}
