using System.Collections.Concurrent;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The <c>desktop.changed</c> stream: one monotonic revision per daemon process and a bounded,
/// ordered queue to every subscribed client. Every successful <c>desktop.*</c> write publishes the
/// RESULTING rows, never a patch, so applying a change twice is harmless and a client that misses
/// one (a full queue, a reconnect) notices the revision gap and lists again. Nothing is buffered for
/// a client that is not subscribed: a gap costs one <c>desktop.list</c>.
///
/// <para>
/// Subscribers are of two kinds. Every subscriber gets <c>desktop.changed</c>. A subscriber that
/// said it is a <b>window</b> (the GUI's bridge) also gets the requests only a window can act on —
/// <c>desktop.focusRequested</c>, <c>desktop.splitRequested</c>, <c>desktop.forwardRequested</c>,
/// <c>window.callRequested</c> —
/// and its presence is how the daemon knows whether "no BeagleTerm window is attached".
/// </para>
///
/// <para>
/// Those window requests go to <b>local</b> windows only (<see cref="ServerClient.IsLocalWindow"/>). A
/// remote window — a phone, relayed by the web host — hears <c>desktop.changed</c> like any subscriber,
/// but it never lays out a desktop, opens an editor or performs a forwarded edit, so it is never handed
/// one, never counts as "a window is attached", and never answers for one. Before this the newest
/// window took every once-only request, and a phone that connected after the desktop window would have
/// taken them all.
/// </para>
///
/// <para>
/// Writes to a client go through one drain task per subscriber, so the order a client sees is the
/// order revisions were minted, and a slow client never stalls the <c>desktop:layout</c> chain: its
/// queue fills, further changes are dropped for it, and the last of them shows the gap (<see cref="FeedQueue"/>).
/// </para>
/// </summary>
internal sealed class DesktopChangeFeed
{
    internal const int MaxSubscribers = 64;
    internal const int QueuePerSubscriber = 256;

    private sealed class Subscriber(string clientId, bool window, Func<string, Task> write, Func<bool>? localWindow, string? hostUri)
    {
        public string ClientId { get; } = clientId;
        public bool Window { get; } = window;
        /// <summary>Takes window requests: subscribed as a window and, asked now, still a LOCAL window.</summary>
        public bool TakesWindowRequests => Window && (localWindow?.Invoke() ?? true);
        /// <summary>The address the window reaches this host by; null when it did not say.</summary>
        public string? HostUri { get; } = hostUri;
        public long Order { get; init; }
        public FeedQueue Queue { get; } = new(QueuePerSubscriber, write);
    }

    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new(StringComparer.Ordinal);
    private readonly object _publish = new();
    private long _rev;
    private long _order;

    /// <summary>The last revision published (0 before the first write).</summary>
    /// <summary>The daemon's event bus, once wired (<see cref="SessionServer"/>); null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    public long Rev => Interlocked.Read(ref _rev);

    /// <summary>Subscribers registered now (tests).</summary>
    internal int SubscriberCount => _subscribers.Count;

    /// <summary>True when at least one LOCAL window is subscribed (a remote window takes no window request).</summary>
    public bool HasWindow => _subscribers.Values.Any(s => s.TakesWindowRequests);

    /// <summary>
    /// Subscribes (or re-subscribes, replacing the earlier entry) a client. Returns false when the
    /// subscriber cap is reached. <paramref name="write"/> writes one framed line to the client; it
    /// is only ever called from this subscriber's drain task, one line at a time. <paramref name="localWindow"/>
    /// is asked each time a window request is routed — whether the client is still a LOCAL window
    /// (<see cref="ServerClient.IsLocalWindow"/>); null means a window is local (tests).
    /// </summary>
    public bool Subscribe(string clientId, bool window, Func<string, Task> write, Func<bool>? localWindow = null,
        string? hostUri = null)
    {
        if (!_subscribers.ContainsKey(clientId) && _subscribers.Count >= MaxSubscribers) return false;
        var sub = new Subscriber(clientId, window, write, localWindow, hostUri) { Order = Interlocked.Increment(ref _order) };
        if (_subscribers.TryGetValue(clientId, out var old)) old.Queue.Complete();
        _subscribers[clientId] = sub;
        _ = DrainAsync(sub);
        return true;
    }

    /// <summary>
    /// The address this host is reached by from the user's window: <paramref name="clientId"/>'s own word when it is a window that
    /// gave one, else the newest window's. Rows name their host so, and a daemon does not know by itself what it is called elsewhere.
    /// </summary>
    public string? HostUriFor(string clientId) =>
        _subscribers.GetValueOrDefault(clientId)?.HostUri
        ?? _subscribers.Values.Where(s => s.TakesWindowRequests && s.HostUri is not null).MaxBy(s => s.Order)?.HostUri;

    public void Unsubscribe(string clientId)
    {
        if (_subscribers.TryRemove(clientId, out var sub)) sub.Queue.Complete();
    }

    /// <summary>Whether <paramref name="clientId"/> is a subscribed LOCAL window (it publishes the directory, holds browser panels).</summary>
    public bool IsLocalWindow(string clientId) => _subscribers.TryGetValue(clientId, out var s) && s.TakesWindowRequests;

    /// <summary>
    /// Mints the next revision and queues <c>desktop.changed</c> to every subscriber. The payload is
    /// <c>{daemonInstanceId, rev, origin:{clientId, requestId}, op, …fields}</c>. <paramref name="read"/>
    /// gives the fields, once it is this one's turn: the <c>desktop:layout</c> chain orders one client's
    /// edits only, and of two clients' at once the higher revision must not carry the older rows.
    /// </summary>
    public long Publish(string op, string? originClientId, string? originRequestId,
        Func<IReadOnlyDictionary<string, object?>> read)
    {
        lock (_publish) return PublishLocked(op, originClientId, originRequestId, read());
    }

    /// <summary>The same, with fields that are what they are whenever it is said.</summary>
    public long Publish(string op, string? originClientId, string? originRequestId, IReadOnlyDictionary<string, object?> fields) =>
        Publish(op, originClientId, originRequestId, () => fields);

    private long PublishLocked(string op, string? originClientId, string? originRequestId,
        IReadOnlyDictionary<string, object?> fields)
    {
        var rev = Interlocked.Increment(ref _rev);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["daemonInstanceId"] = SessionServer.InstanceId,
            ["rev"] = rev,
            ["origin"] = new { clientId = originClientId, requestId = originRequestId },
            ["op"] = op,
        };
        foreach (var (k, v) in fields) payload[k] = v;
        var line = JsonRpcProtocol.SerializeNotification("desktop.changed", payload);
        Bus?.Emit(Events.EventTypes.DesktopChanged,
            new Events.EventSubject(DesktopId: fields.TryGetValue("desktopId", out var d) ? d as string : null),
            new { op, rev });
        foreach (var sub in _subscribers.Values)
            sub.Queue.Publish(line); // full → the client sees the gap and re-lists
        return rev;
    }

    /// <summary>
    /// Queues a window-only notification to every LOCAL window. Returns how many windows it was queued to;
    /// 0 is the caller's "no BeagleTerm window is attached".
    /// </summary>
    public int NotifyWindows(string method, object payload)
    {
        string? line = null;
        var delivered = 0;
        foreach (var sub in _subscribers.Values)
        {
            if (!sub.TakesWindowRequests) continue;
            line ??= JsonRpcProtocol.SerializeNotification(method, payload);
            if (sub.Queue.TryOffer(line)) delivered++;
        }
        return delivered;
    }

    /// <summary>
    /// Queues a window-only notification to ONE window — the most recently subscribed, which is the
    /// window most recently opened. For a request that must be performed once (a forwarded edit),
    /// never by every window. Returns that window's client id, or null when none took it.
    /// </summary>
    public string? NotifyOneWindow(string method, object payload)
    {
        foreach (var window in WindowsByPreference(null))
            if (NotifyWindow(window, method, payload)) return window;
        return null;
    }

    /// <summary>
    /// The subscribed LOCAL windows in the order a once-only request tries them: <paramref name="prefer"/>
    /// first when it is one, then newest first. A remote window is never in it, preferred or not: a
    /// <c>window.call</c> or a forwarded desktop edit is performed in front of the computer.
    /// </summary>
    public IReadOnlyList<string> WindowsByPreference(string? prefer)
    {
        var windows = _subscribers.Values.Where(s => s.TakesWindowRequests).OrderByDescending(s => s.Order).Select(s => s.ClientId).ToList();
        if (prefer is not null && windows.Remove(prefer)) windows.Insert(0, prefer);
        return windows;
    }

    /// <summary>Queues a window-only notification to the LOCAL window <paramref name="clientId"/>; false when it did not take it.</summary>
    public bool NotifyWindow(string clientId, string method, object payload) =>
        _subscribers.TryGetValue(clientId, out var sub) && sub.TakesWindowRequests
        && sub.Queue.TryOffer(JsonRpcProtocol.SerializeNotification(method, payload));

    private static async Task DrainAsync(Subscriber sub)
    {
        try
        {
            await sub.Queue.DrainAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A client that cannot be written to is going away; its cleanup unsubscribes it.
            ServerLog.Log($"desktop.changed delivery to {sub.ClientId} stopped: {ex.GetType().Name}");
        }
    }
}
