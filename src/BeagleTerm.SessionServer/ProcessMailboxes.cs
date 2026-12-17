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
/// was sent. Ids are unique across daemon lifetimes (<see cref="NextId"/>), so an id from before a
/// restart or live upgrade is unknown afterwards rather than someone else's.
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

    /// <summary>
    /// Who sent a message. <c>Address</c> is what a reply goes to — <c>host/address</c> for a message relayed
    /// from another host (<see cref="Host"/>), so a reply routes back the same way.
    /// </summary>
    /// <param name="Host">The host it came from, as the BeagleTerm window named the bridge it arrived on; null for this host.</param>
    /// <param name="Label">A tool's own name for itself (<c>--from-label agnt</c>): a claim, never checked.</param>
    /// <param name="AsUser">
    /// The user typing from a paired device (a phone's compose box): a typed message goes in as their own words,
    /// with no <c>[from …]</c> header — it is the user answering, not a process.
    /// </param>
    /// <param name="Verified">
    /// The sending process is the one its token proves (on its own host, by that host's daemon). False for a
    /// client outside every terminal, whose address is only its connection.
    /// </param>
    internal sealed record Sender(string Address, string? ProcessId, string? PaneId, string? Name, string ClientId,
        string? Host = null, string? Label = null, bool Verified = false, bool AsUser = false);

    /// <summary>
    /// What became of one message for one recipient, for <c>msg.status</c>: <c>queued</c> (in the mailbox),
    /// <c>read</c> (taken or acked by the recipient — <see cref="Via"/> says how: recv, ack, hook, socket), or
    /// <c>dropped</c> (the recipient exited with it unread).
    /// </summary>
    internal sealed record Receipt(string To, string? ToProcessId, string State, DateTime At, string? Via);

    internal const string Queued = "queued";
    internal const string Read = "read";
    internal const string Dropped = "dropped";

    /// <param name="Ping">
    /// Whether this message may make the daemon type a ping into an idle recipient's terminal
    /// (<see cref="MailboxPing"/>). False when its sender asked for none (<c>noPing</c>).
    /// </param>
    internal sealed record Message(
        string Id, string Thread, string? ReplyTo, Sender From, string To, string? ToProcessId,
        string Text, string Mode, DateTime SentAt, bool Ping = true);

    internal enum EnqueueResult { Ok, MailboxFull, StoreFull }

    private sealed class Box
    {
        public readonly List<Message> Items = [];
        public TaskCompletionSource Arrived = NewSignal();
        /// <summary>
        /// The ping gate (<see cref="MailboxPing"/>): set by a pingable arrival and by the reader taking or
        /// acking something, cleared by a ping. So one ping per batch: an agent that ignores it is not
        /// pinged again until a new message comes, or it reads and leaves some unread.
        /// </summary>
        public bool PingArmed;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Box> _boxes = new(StringComparer.Ordinal);
    private long _totalChars;
    private long _seq;

    // id -> (thread, sender, sending client), for replyTo and retryOf. Bounded FIFO.
    private readonly Dictionary<string, (string Thread, Sender From)> _recent = new(StringComparer.Ordinal);
    private readonly Queue<string> _recentOrder = new();

    // id -> per-recipient receipts, for msg.status. Bounded FIFO, the same size as the recent index.
    private readonly Dictionary<string, Dictionary<string, Receipt>> _receipts = new(StringComparer.Ordinal);
    private readonly Queue<string> _receiptOrder = new();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// This store's own mark in every id it mints, random per store: one daemon process holds one store, so ids
    /// from different daemon lifetimes never collide. They used to be <c>m1</c>, <c>m2</c>, … from every daemon,
    /// and a live upgrade (silent, automatic) starts a new daemon whose first message is <c>m1</c> again. An agent
    /// answering a message it read before the upgrade (<c>replyTo: m1</c>, no <c>to</c>) was then routed to the
    /// sender of the NEW daemon's <c>m1</c>, and <c>msg.status</c> of an old id reported a stranger's receipts.
    /// Now an id from another lifetime is simply unknown: the reply is refused (<c>no-recipient</c>), so the
    /// sender learns it and names its recipient, and the status is unknown.
    /// </summary>
    private readonly string _epoch;

    public ProcessMailboxes() : this(Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3)).ToLowerInvariant())
    {
    }

    internal ProcessMailboxes(string epoch) => _epoch = epoch;

    public string NextId() => "m" + Interlocked.Increment(ref _seq) + "-" + _epoch;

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

    /// <summary>
    /// Raised, outside the lock, whenever what some mailbox holds may have changed: a message arrived, was read
    /// (recv, ack, hook, socket), moved or was dropped. Never by a peek. What is unread is what is still held, so this
    /// is when the unread count a window shows is out of date (<c>mail.unread</c> on <c>process.activity</c>).
    /// </summary>
    internal Action? Changed { get; set; }

    public EnqueueResult Enqueue(Message message)
    {
        var result = EnqueueCore(message);
        if (result == EnqueueResult.Ok) Changed?.Invoke();
        return result;
    }

    private EnqueueResult EnqueueCore(Message message)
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
            NoteLocked(message, Queued, null);
            if (message.Ping) box.PingArmed = true;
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
    /// The newest <paramref name="max"/> messages still unread at any of <paramref name="addresses"/>, oldest first, and
    /// how many are unread in all. Reads only: nothing is taken, no receipt is written, the ping gate is untouched.
    /// </summary>
    public (int Unread, IReadOnlyList<Message> Newest) Waiting(IReadOnlyList<string> addresses, int max)
    {
        lock (_lock)
        {
            var all = addresses.Distinct(StringComparer.Ordinal)
                .SelectMany(a => _boxes.TryGetValue(a, out var box) ? box.Items : []).ToList();
            return (all.Count, all.Skip(Math.Max(0, all.Count - max)).ToList());
        }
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
            List<Message> taken;
            lock (_lock)
            {
                taken = TakeLocked(address, max, peek);
                _boxes.TryGetValue(address, out var box);
                // Woken by Prune: the address no longer names a live process. Recreating its mailbox
                // here would bring back what Prune just dropped, so the wait ends empty.
                if (taken.Count == 0 && waitedOn is not null && !ReferenceEquals(box, waitedOn)) return [];
                if (box is null)
                {
                    if (wait <= TimeSpan.Zero || _boxes.Count >= MaxMailboxes) return [];
                    box = new Box();
                    _boxes[address] = box;
                }
                waitedOn = box;
                arrived = box.Arrived.Task;
            }
            if (taken.Count > 0)
            {
                if (!peek) Changed?.Invoke();
                return taken;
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
            foreach (var m in taken)
            {
                _totalChars -= m.Text.Length;
                NoteLocked(m, Read, "recv");
            }
            box.PingArmed = true;
        }
        return taken;
    }

    /// <summary>
    /// Removes the named messages (or all, when <paramref name="ids"/> is null), recording each as read
    /// <paramref name="via"/> (<c>ack</c>, or how the reader says it took them: <c>hook</c>, <c>socket</c>).
    /// </summary>
    public int Ack(string address, IReadOnlyCollection<string>? ids, string via = "ack")
    {
        var removed = AckCore(address, ids, via);
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    private int AckCore(string address, IReadOnlyCollection<string>? ids, string via)
    {
        lock (_lock)
        {
            if (!_boxes.TryGetValue(address, out var box)) return 0;
            var removed = 0;
            for (var i = box.Items.Count - 1; i >= 0; i--)
            {
                if (ids is not null && !ids.Contains(box.Items[i].Id)) continue;
                _totalChars -= box.Items[i].Text.Length;
                NoteLocked(box.Items[i], Read, via);
                box.Items.RemoveAt(i);
                removed++;
            }
            if (removed > 0) box.PingArmed = true;
            return removed;
        }
    }

    /// <summary>
    /// Drops every mailbox whose address no longer names a live process, with what it held. A waiter
    /// on one is woken and returns empty rather than sleeping out its timeout (or recreating the box).
    /// </summary>
    public int Prune(Func<string, bool> isLive) => Prune(address => isLive(address) ? address : null).Dropped;

    /// <summary>
    /// The mailbox lifetime rule. <paramref name="currentAddress"/> answers, for a mailbox's address, the
    /// address the live process it names goes by NOW, or null when no live process answers to it.
    ///
    /// <list type="bullet">
    /// <item>Same address: kept. A detached process (no window attached, or suspended) is live — only an
    /// exited one is not — so a mailbox is never dropped because nobody is looking at its terminal.</item>
    /// <item>Another address: the process is alive under a new name (a message sent to its process id
    /// before it became a pane, which then made its pane id its address). Its messages MOVE to that
    /// mailbox, in order and ahead of anything that arrived there since; the count cap may be exceeded
    /// by that one move rather than lose a message, and the total-size bound is unchanged.</item>
    /// <item>Null: the process exited. Dropped, with what it held, and logged.</item>
    /// </list>
    /// Bounded by the mailbox count (<see cref="MaxMailboxes"/>); called lazily from the handler.
    /// </summary>
    public (int Dropped, int Moved) Prune(Func<string, string?> currentAddress)
    {
        List<TaskCompletionSource> wake = [];
        var dropped = 0;
        var moved = 0;
        long droppedMessages = 0;
        lock (_lock)
        {
            foreach (var (address, box) in _boxes.ToArray())
            {
                var now = currentAddress(address);
                if (now == address) continue;
                _boxes.Remove(address);
                wake.Add(box.Arrived);
                if (now is not null)
                {
                    if (box.Items.Count > 0)
                    {
                        if (!_boxes.TryGetValue(now, out var target)) _boxes[now] = target = new Box();
                        target.Items.InsertRange(0, box.Items);
                        target.PingArmed |= box.PingArmed;
                        var arrived = target.Arrived;
                        target.Arrived = NewSignal();
                        wake.Add(arrived);
                    }
                    moved++;
                    continue;
                }
                foreach (var m in box.Items)
                {
                    _totalChars -= m.Text.Length;
                    NoteLocked(m, Dropped, null);
                }
                droppedMessages += box.Items.Count;
                dropped++;
            }
        }
        foreach (var w in wake) w.TrySetResult();
        if (dropped > 0 || moved > 0) Changed?.Invoke();
        if (dropped > 0 || moved > 0)
            ServerLog.Log($"Mailboxes: dropped {dropped} of exited processes ({droppedMessages} unread message(s)); " +
                $"moved {moved} to the address their process goes by now");
        return (dropped, moved);
    }

    // ---- the idle ping (MailboxPing) ------------------------------------------------------------

    /// <summary>Whether <paramref name="address"/> is owed a ping: armed, with a pingable message unread.</summary>
    public bool PingDue(string address)
    {
        lock (_lock) return _boxes.TryGetValue(address, out var box) && DueLocked(box);
    }

    /// <summary>
    /// What a ping is about — every unread message, oldest first — and disarms the gate in the same step,
    /// so two triggers cannot both ping. Null when nothing is owed.
    /// </summary>
    public IReadOnlyList<Message>? TakePing(string address)
    {
        lock (_lock)
        {
            if (!_boxes.TryGetValue(address, out var box) || !DueLocked(box)) return null;
            box.PingArmed = false;
            return box.Items.ToList();
        }
    }

    /// <summary>A ping that was taken but could not be typed: owed again.</summary>
    public void Rearm(string address)
    {
        lock (_lock)
            if (_boxes.TryGetValue(address, out var box)) box.PingArmed = true;
    }

    private static bool DueLocked(Box box) => box.PingArmed && box.Items.Exists(m => m.Ping);

    // ---- receipts (msg.status) --------------------------------------------------------------------

    private void NoteLocked(Message m, string state, string? via)
    {
        if (!_receipts.TryGetValue(m.Id, out var byRecipient))
        {
            _receipts[m.Id] = byRecipient = new Dictionary<string, Receipt>(StringComparer.Ordinal);
            _receiptOrder.Enqueue(m.Id);
            while (_receiptOrder.Count > RecentIndexSize) _receipts.Remove(_receiptOrder.Dequeue());
        }
        // Keyed by the recipient's process when known: a mailbox that moved address is the same recipient.
        byRecipient[m.ToProcessId ?? m.To] = new Receipt(m.To, m.ToProcessId, state, DateTime.UtcNow, via);
    }

    /// <summary>What became of message <paramref name="id"/> for each recipient; null when it is not (or no longer) known.</summary>
    public IReadOnlyList<Receipt>? Receipts(string id)
    {
        lock (_lock) return _receipts.TryGetValue(id, out var r) ? r.Values.ToList() : null;
    }

    /// <summary>Test seam: total text held.</summary>
    internal long TotalChars { get { lock (_lock) return _totalChars; } }

    /// <summary>Test seam: mailboxes held.</summary>
    internal int MailboxCount { get { lock (_lock) return _boxes.Count; } }
}
