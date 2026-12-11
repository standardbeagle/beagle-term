using System.Collections.Concurrent;
using System.Threading.Channels;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// The <c>post.changed</c> / <c>post.removed</c> stream to every subscribed client, shaped like
/// <see cref="DesktopChangeFeed"/>: one monotonic revision per daemon process (<c>rev</c>, beside
/// <c>daemonInstanceId</c>), minted under one lock with the line queued to every subscriber in that same order, and a
/// bounded queue drained by one task per subscriber. Each change carries the post as it now stands, never a patch, so
/// applying one twice is harmless; a client that misses one (its queue was full, it reconnected) sees the revision gap
/// and lists again (<c>post.list</c> answers with the revision it is current to). Nothing is buffered for a client
/// that is not subscribed.
///
/// <para>
/// This is what makes "answered on one client, cleared on every other" hold when a frame is lost: without a revision
/// a dropped <c>post.changed</c> left a question open on a window until its next reconnect.
/// </para>
/// </summary>
internal sealed class PostFeed
{
    internal const int MaxSubscribers = 64;
    internal const int QueuePerSubscriber = 512;

    private sealed class Subscriber(string clientId, Func<string, Task> write)
    {
        public string ClientId { get; } = clientId;
        public Channel<string> Queue { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(QueuePerSubscriber)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        public Func<string, Task> Write { get; } = write;
    }

    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new(StringComparer.Ordinal);
    private readonly object _publish = new();
    private long _rev;

    /// <summary>The last revision published (0 before the first change).</summary>
    public long Rev => Interlocked.Read(ref _rev);

    internal int SubscriberCount => _subscribers.Count;

    /// <summary>Subscribes (or re-subscribes) a client; false at the cap. <paramref name="write"/> writes one framed line.</summary>
    public bool Subscribe(string clientId, Func<string, Task> write)
    {
        if (!_subscribers.ContainsKey(clientId) && _subscribers.Count >= MaxSubscribers) return false;
        var sub = new Subscriber(clientId, write);
        if (_subscribers.TryGetValue(clientId, out var old)) old.Queue.Writer.TryComplete();
        _subscribers[clientId] = sub;
        _ = DrainAsync(sub);
        return true;
    }

    public void Unsubscribe(string clientId)
    {
        if (_subscribers.TryRemove(clientId, out var sub)) sub.Queue.Writer.TryComplete();
    }

    /// <summary>
    /// Mints the next revision and queues <paramref name="method"/> with <c>{daemonInstanceId, rev, …fields}</c> to every
    /// subscriber. The revision is minted even with nobody listening, so a client's gap check is against every change.
    /// </summary>
    public long Publish(string method, IReadOnlyDictionary<string, object?> fields)
    {
        lock (_publish)
        {
            var rev = ++_rev;
            if (_subscribers.IsEmpty) return rev;
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["daemonInstanceId"] = SessionServer.InstanceId,
                ["rev"] = rev,
            };
            foreach (var (k, v) in fields) payload[k] = v;
            var line = JsonRpcProtocol.SerializeNotification(method, payload);
            foreach (var sub in _subscribers.Values)
                sub.Queue.Writer.TryWrite(line); // full: dropped, and the client's next change shows the gap
            return rev;
        }
    }

    private static async Task DrainAsync(Subscriber sub)
    {
        try
        {
            await foreach (var line in sub.Queue.Reader.ReadAllAsync().ConfigureAwait(false))
                await sub.Write(line).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A client that cannot be written to is going away; its cleanup unsubscribes it.
            ServerLog.Log($"post.changed delivery to {sub.ClientId} stopped: {ex.GetType().Name}");
        }
    }
}
