using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Watching a chat (<c>acp.watch</c>): another client sees the same conversation live as whoever holds it, without
/// taking it. The paired phone is the case it exists for — the web host relays the user's other device, and the
/// desktop window keeps holding the chat it shows — so the desktop and the phone see one chat, and an answer on either
/// clears it on both.
///
/// <para>
/// A watch is the attach sequence without the claim: the transcript as it stands (a snapshot, read under the entry's
/// lock with the watch registered in the same breath, so no notification is missed or seen twice — see
/// <see cref="AgentSessionEntry.SnapshotAndObserve"/>), a closing statement of what is live now, then every live
/// notification the holder hears. Each one reaches the watcher wrapped as <c>acp.watchEvent {watchId, sessionId,
/// event}</c>, where <c>event</c> is the notification itself — a watcher keys on its watch, never on a session it
/// does not hold. Live notifications are queued behind the replay on the watch's own chain, so they arrive in order.
/// </para>
/// <para>
/// Ownership is not touched: the holder keeps the chat, a reattach of it is not refused, and a watcher's disconnect
/// ends only its watches. Bounded per client (<see cref="MaxWatchesPerClient"/>).
/// </para>
/// </summary>
internal sealed partial class AgentSurface
{
    /// <summary>Chats one connection may watch at once (the web host relays a few phones, each showing one or two).</summary>
    internal const int MaxWatchesPerClient = 16;

    private sealed class Watch(string id, string sessionId, ServerClient client)
    {
        public string Id { get; } = id;
        public string SessionId { get; } = sessionId;
        public ServerClient Client { get; } = client;
        public readonly object Lock = new();
        /// <summary>The first transcript sequence number this watch hears live; everything before it is in its snapshot.</summary>
        public long FromSeq = long.MaxValue;
        /// <summary>Live notifications that arrived while the replay was still being written; null once it is done.</summary>
        public List<string>? Held = [];
        public Task Chain = Task.CompletedTask;
        public bool Ended;
    }

    private readonly Dictionary<string, Watch> _watches = new(StringComparer.Ordinal);
    private readonly object _watchLock = new();

    /// <summary>Whether <paramref name="clientId"/> watches <paramref name="sessionId"/> now.</summary>
    public bool IsWatching(string clientId, string sessionId)
    {
        lock (_watchLock)
            return _watches.Values.Any(w => w.Client.Id == clientId && w.SessionId == sessionId);
    }

    /// <summary>Watches held now (tests and health).</summary>
    internal int WatchCount { get { lock (_watchLock) return _watches.Count; } }

    private static string Wrap(Watch watch, string notification) =>
        "{\"jsonrpc\":\"2.0\",\"method\":\"" + Name_WatchEvent + "\",\"params\":{\"watchId\":"
        + JsonSerializer.Serialize(watch.Id) + ",\"chatId\":" + JsonSerializer.Serialize(watch.SessionId)
        + ",\"event\":" + notification + "}}";

    private const string Name_WatchEvent = "acp.watchEvent";

    /// <summary>
    /// A notification for the session's watchers: queued behind a replay still being written, else written on the
    /// watch's chain. <paramref name="seq"/> is the transcript number it was recorded under (null for an announcement,
    /// which no snapshot holds); a watch whose snapshot already held it skips it.
    /// </summary>
    private void DeliverToWatchers(string sessionId, string notification, long? seq)
    {
        List<Watch>? targets = null;
        lock (_watchLock)
        {
            foreach (var w in _watches.Values)
                if (w.SessionId == sessionId) (targets ??= []).Add(w);
        }
        if (targets is null) return;
        foreach (var watch in targets)
        {
            lock (watch.Lock)
            {
                if (watch.Ended || (seq is { } s && s >= 0 && s < watch.FromSeq)) continue;
                var line = Wrap(watch, notification);
                if (watch.Held is { } held) held.Add(line);
                else Enqueue(watch, line);
            }
        }
    }

    /// <summary>Appends a write to the watch's chain. Under <see cref="Watch.Lock"/>.</summary>
    private void Enqueue(Watch watch, string line)
    {
        var client = watch.Client;
        watch.Chain = watch.Chain.ContinueWith(
            _ => WriteQuietlyAsync(client, line),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// <c>acp.watch</c>: registers a watch on <paramref name="sessionId"/> for <paramref name="client"/> and hands it the
    /// conversation — the reply, the transcript (wrapped), the closing statement <paramref name="attached"/> describes,
    /// then live. Answers the refusals itself; returns the watch id, or null when it refused.
    /// </summary>
    public async Task<string?> WatchAsync(ServerClient client, JsonRpcRequest request, string sessionId,
        Func<AgentAttachView, string, object> response, Func<AgentAttachView, object> attached, CancellationToken ct)
    {
        if (!Journal.TryGet(sessionId, out var entry)
            && !(await Journal.TryRecoverAsync(sessionId, ct).ConfigureAwait(false) && Journal.TryGet(sessionId, out entry)))
        {
            await client.WriteErrorAsync(request.Id, Journal.MissingCode(sessionId), Journal.DescribeMissing(sessionId), ct)
                .ConfigureAwait(false);
            return null;
        }

        var watch = new Watch(Guid.NewGuid().ToString("N"), sessionId, client);
        bool full;
        lock (_watchLock) full = _watches.Values.Count(w => w.Client.Id == client.Id) >= MaxWatchesPerClient;
        if (full)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, "Too many chats watched on this connection",
                new { reason = "limit" }, ct).ConfigureAwait(false);
            return null;
        }

        // Registered under the entry's lock with the snapshot taken: every later notification is live for it.
        var snapshot = entry.SnapshotAndObserve(next =>
        {
            watch.FromSeq = next;
            lock (_watchLock) _watches[watch.Id] = watch;
        });

        var correlationId = request.GetStringParam("correlationId");
        try
        {
            await client.WriteResponseAsync(request.Id, response(new AgentAttachView(sessionId, correlationId, entry.Summarize()), watch.Id), ct)
                .ConfigureAwait(false);
            foreach (var json in snapshot)
            {
                await client.WriteLineAsync(Wrap(watch, json), ct).ConfigureAwait(false);
                if (client.IsFaulted) break;
            }
            // What is live now, after the history — the statement an attach closes with.
            await client.WriteLineAsync(Wrap(watch, JsonRpcProtocol.SerializeNotification(Name + ".attached",
                attached(new AgentAttachView(sessionId, correlationId, entry.Summarize())))), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"{Name} watch of {sessionId} failed mid-replay: {ex.GetType().Name}: {ex.Message}");
            EndWatch(watch.Id);
            return null;
        }
        finally
        {
            // Whatever arrived during the replay goes out now, in order, ahead of anything later.
            lock (watch.Lock)
            {
                if (watch.Held is { } held)
                {
                    watch.Held = null;
                    foreach (var line in held) Enqueue(watch, line);
                }
            }
        }
        ServerLog.Log($"{Name} session watched: id={sessionId} client={client.Id[..Math.Min(8, client.Id.Length)]}");
        return watch.Id;
    }

    /// <summary>Ends a watch the client holds. False when it holds no such watch.</summary>
    public bool Unwatch(string clientId, string watchId)
    {
        lock (_watchLock)
        {
            if (!_watches.TryGetValue(watchId, out var w) || w.Client.Id != clientId) return false;
        }
        EndWatch(watchId);
        return true;
    }

    private void EndWatch(string watchId)
    {
        Watch? watch;
        lock (_watchLock) _watches.Remove(watchId, out watch);
        if (watch is null) return;
        lock (watch.Lock)
        {
            watch.Ended = true;
            watch.Held = null;
        }
    }

    /// <summary>A disconnecting client's watches end with it; the chats they watched go on.</summary>
    public int EndWatchesOf(string clientId)
    {
        List<string> ids;
        lock (_watchLock) ids = _watches.Values.Where(w => w.Client.Id == clientId).Select(w => w.Id).ToList();
        foreach (var id in ids) EndWatch(id);
        return ids.Count;
    }

    /// <summary>A closed chat's watches end once they have been told (<c>acp.closed</c>, announced by the caller).</summary>
    public void EndWatchesOfSession(string sessionId)
    {
        List<string> ids;
        lock (_watchLock) ids = _watches.Values.Where(w => w.SessionId == sessionId).Select(w => w.Id).ToList();
        foreach (var id in ids) EndWatch(id);
    }
}
