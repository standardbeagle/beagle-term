namespace BeagleTerm.SessionServer;

/// <summary>
/// Per-recipient message queues for <c>msg.*</c> (<see cref="MessageRpcHandler"/>): what one process
/// sends another through the daemon, held until the recipient reads it.
///
/// <para>
/// In memory, by design and by bound: the daemon is the source of truth, so a message survives the
/// GUI reloading or a VPN dropping, but not the daemon restarting. Every limit is checked before
/// anything is stored, and a full mailbox REFUSES a new message rather than dropping an old one — the
/// sender learns its message did not land; a reader that never reads cannot silently erase what it
/// was sent.
/// </para>
/// <para>
/// A mailbox is keyed by the recipient's address (its pane id, else its process id). It lives as
/// long as that address resolves to a live process: <see cref="Prune"/> drops the rest, and the
/// handler calls it lazily, so nothing has to hook process exit.
/// </para>
/// </summary>
internal sealed class ProcessMailboxes
{
    internal const int MaxTextChars = 16 * 1024;
    internal const int MaxMessagesPerMailbox = 256;
    internal const int MaxMailboxes = 1024;
    internal const long MaxTotalChars = 4L * 1024 * 1024;
    internal const int RecentIndexSize = 4096;

    /// <summary>Who sent a message. <c>Address</c> is what a reply goes to.</summary>
    internal sealed record Sender(string Address, string? ProcessId, string? PaneId, string? Name, string ClientId);

    internal sealed record Message(
        string Id, string Thread, string? ReplyTo, Sender From, string To, string? ToProcessId,
        string Text, string Mode, DateTime SentAt);

    internal enum EnqueueResult { Ok, MailboxFull, StoreFull }

    private sealed class Box
    {
        public readonly List<Message> Items = [];
        public TaskCompletionSource Arrived = NewSignal();
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Box> _boxes = new(StringComparer.Ordinal);
    private long _totalChars;
    private long _seq;

    // id -> (thread, sender, sending client), for replyTo and retryOf. Bounded FIFO.
    private readonly Dictionary<string, (string Thread, Sender From)> _recent = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentOrder = new();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string NextId() => "m" + Interlocked.Increment(ref _seq);

    /// <summary>Records a sent message's thread and sender so a reply (or a retry) can find them.</summary>
    public void Remember(string id, string thread, Sender from)
    {
        lock (_lock)
        {
            if (!_recent.ContainsKey(id))
            {
                _recentOrder.Enqueue(id);
                while (_recentOrder.Count > RecentIndexSize) _recent.Remove(_recentOrder.Dequeue());
            }
            _recent[id] = (thread, from);
        }
    }

    public (string Thread, Sender From)? Recall(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_lock) return _recent.TryGetValue(id, out var r) ? r : null;
    }

    public EnqueueResult Enqueue(Message message)
    {
        lock (_lock)
        {
            if (_totalChars + message.Text.Length > MaxTotalChars) return EnqueueResult.StoreFull;
            if (!_boxes.TryGetValue(message.To, out var box))
            {
                if (_boxes.Count >= MaxMailboxes) return EnqueueResult.StoreFull;
                box = new Box();
                _boxes[message.To] = box;
            }
            if (box.Items.Count >= MaxMessagesPerMailbox) return EnqueueResult.MailboxFull;
            box.Items.Add(message);
            _totalChars += message.Text.Length;
            var arrived = box.Arrived;
            box.Arrived = NewSignal();
            arrived.TrySetResult();
            return EnqueueResult.Ok;
        }
    }

    /// <summary>Messages waiting for <paramref name="address"/>.</summary>
    public int Count(string address)
    {
        lock (_lock) return _boxes.TryGetValue(address, out var box) ? box.Items.Count : 0;
    }

    /// <summary>
    /// Up to <paramref name="max"/> of the oldest messages; removed unless <paramref name="peek"/>.
    /// With <paramref name="wait"/>, waits for the first one to arrive (an empty list on timeout).
    /// </summary>
    public async Task<IReadOnlyList<Message>> ReceiveAsync(string address, int max, bool peek, TimeSpan wait,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        Box? waitedOn = null;
        while (true)
        {
            Task arrived;
            lock (_lock)
            {
                var got = TakeLocked(address, max, peek);
                if (got.Count > 0) return got;
                _boxes.TryGetValue(address, out var box);
                // Woken by Prune: the address no longer names a live process. Recreating its mailbox
                // here would bring back what Prune just dropped, so the wait ends empty.
                if (waitedOn is not null && !ReferenceEquals(box, waitedOn)) return [];
                if (box is null)
                {
                    if (wait <= TimeSpan.Zero || _boxes.Count >= MaxMailboxes) return [];
                    box = new Box();
                    _boxes[address] = box;
                }
                waitedOn = box;
                arrived = box.Arrived.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return [];
            try { await arrived.WaitAsync(remaining, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private List<Message> TakeLocked(string address, int max, bool peek)
    {
        if (!_boxes.TryGetValue(address, out var box) || box.Items.Count == 0) return [];
        var n = Math.Min(max, box.Items.Count);
        var taken = box.Items.GetRange(0, n);
        if (!peek)
        {
            box.Items.RemoveRange(0, n);
            foreach (var m in taken) _totalChars -= m.Text.Length;
        }
        return taken;
    }

    /// <summary>Removes the named messages (or all, when <paramref name="ids"/> is null).</summary>
    public int Ack(string address, IReadOnlyCollection<string>? ids)
    {
        lock (_lock)
        {
            if (!_boxes.TryGetValue(address, out var box)) return 0;
            var removed = 0;
            for (var i = box.Items.Count - 1; i >= 0; i--)
            {
                if (ids is not null && !ids.Contains(box.Items[i].Id)) continue;
                _totalChars -= box.Items[i].Text.Length;
                box.Items.RemoveAt(i);
                removed++;
            }
            return removed;
        }
    }

    /// <summary>
    /// Drops every mailbox whose address no longer names a live process, with what it held. A waiter
    /// on one is woken and returns empty rather than sleeping out its timeout (or recreating the box).
    /// </summary>
    public int Prune(Func<string, bool> isLive)
    {
        List<TaskCompletionSource> wake = [];
        var dropped = 0;
        lock (_lock)
        {
            foreach (var (address, box) in _boxes.ToArray())
            {
                if (isLive(address)) continue;
                foreach (var m in box.Items) _totalChars -= m.Text.Length;
                _boxes.Remove(address);
                wake.Add(box.Arrived);
                dropped++;
            }
        }
        foreach (var w in wake) w.TrySetResult();
        return dropped;
    }

    /// <summary>Test seam: total text held.</summary>
    internal long TotalChars { get { lock (_lock) return _totalChars; } }

    /// <summary>Test seam: mailboxes held.</summary>
    internal int MailboxCount { get { lock (_lock) return _boxes.Count; } }
}
