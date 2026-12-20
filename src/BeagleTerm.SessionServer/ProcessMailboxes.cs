namespace BeagleTerm.SessionServer;

/// <summary>
/// Per-recipient message queues for <c>msg.*</c> (<see cref="MessageRpcHandler"/>): what one process
/// sends another through the daemon, held until the recipient reads it.
///
/// <para>
/// A view over the <c>inbox</c> table (<see cref="MailboxStore"/>): a message is accepted only once it is on
/// disk, so what a sender was told is "queued" survives this daemon restarting or handing over to a newer
/// one. Without a store (tests) it is in memory alone. Every limit is checked before
/// anything is stored, and a full mailbox — or a message that cannot be saved — is REFUSED rather than
/// dropping an old one: the sender learns its message did not land; a reader that never reads cannot
/// silently erase what it was sent. Ids are unique across daemon lifetimes (<see cref="NextId"/>), so an id this
/// store does not know is unknown rather than someone else's.
/// </para>
/// <para>
/// A mailbox is keyed by the recipient's address (its pane id, else its process id). It lives as
/// long as that address resolves to a live process: <see cref="Prune(Func{string, string?})"/> drops the rest, called
/// by the handler before each act and when a process leaves the index.
/// </para>
/// <para>
/// Mail read back from disk is <b>held</b> by process id until this daemon has that process: after a live
/// upgrade or a crash recovery the process arrives a moment later and takes it; after a restart its fate is
/// unknown (the daemon took it down, and its agent may resume as another process), so it stays, outside the
/// limits on live mail, within <see cref="MaxHeldChars"/> and <see cref="MaxHeldAge"/>. Only a process this
/// daemon had, and saw end, loses its mail.
/// </para>
/// <para>
/// Reading does not remove. A reader is <b>offered</b> messages (<see cref="OfferAsync"/>); they leave once it
/// acks them, or, for a reader that never acks, once the reply was written (<see cref="Taken"/>). An offer whose
/// reader went away comes back (<see cref="Release"/>).
/// </para>
/// </summary>
internal sealed class ProcessMailboxes
{
    internal const int MaxTextChars = 16 * 1024;
    internal const int MaxMessagesPerMailbox = 256;
    internal const int MaxMailboxes = 1024;
    internal const long MaxTotalChars = 4L * 1024 * 1024;
    internal const int RecentIndexSize = 4096;
    /// <summary>Text held for processes this daemon has not got; over it the oldest goes, logged.</summary>
    internal const long MaxHeldChars = MaxTotalChars;
    internal const int MaxHeldMessages = 5000;
    internal static readonly TimeSpan MaxHeldAge = TimeSpan.FromDays(90);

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

    /// <summary>
    /// <c>Duplicate</c>: this recipient was already sent this id; nothing is added. <c>NotSaved</c>: it could not be
    /// written to disk. <c>Upgrading</c>: this daemon is handing over to its successor.
    /// </summary>
    internal enum EnqueueResult { Ok, MailboxFull, StoreFull, Duplicate, NotSaved, Upgrading }

    /// <summary>Who is reading: its connection, and whether a reply can still reach it.</summary>
    internal sealed record Reader(string Id, Func<bool> IsAlive);

    private sealed class Item(Message message, long seq)
    {
        public Message Message = message;
        /// <summary>The order accepted: the row's number, or this store's own count without one.</summary>
        public readonly long Seq = seq;
        public bool Pinged;
        /// <summary>The connection it is being handed to; null when nobody is.</summary>
        public string? OfferedTo;
        /// <summary>That reader says when it has it (an ack); otherwise the written reply is the proof.</summary>
        public bool WillAck;
        /// <summary>On its way to a reader that never acks: no longer unread for anyone else.</summary>
        public bool InReply => OfferedTo is not null && !WillAck;
    }

    private sealed class Box
    {
        public readonly List<Item> Items = [];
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
    private long _order;

    private readonly MailboxStore? _store;
    private readonly TimeProvider _time;
    /// <summary>Mail from disk by process id, oldest first, for processes this daemon has not got (yet).</summary>
    private readonly Dictionary<string, List<Item>> _held = new(StringComparer.Ordinal);
    private bool _unread;   // the file could not be read: tried again at the next prune
    private bool _frozen;   // handing over: the successor owns the mail
    private bool _stopping; // going down: what ends now was taken down, it did not exit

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

    /// <param name="store">Where mail is kept; null keeps it in memory (tests).</param>
    public ProcessMailboxes(MailboxStore? store = null, TimeProvider? time = null)
    {
        _epoch = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
        _store = store;
        _time = time ?? TimeProvider.System;
        SyncFromStore();
    }

    public string NextId() => "m" + Interlocked.Increment(ref _seq) + "-" + _epoch;

    /// <summary>Records a sent message's thread and sender so a reply (or a retry) can find them.</summary>
    public void Remember(string id, string thread, Sender from)
    {
        lock (_lock) RememberLocked(id, thread, from);
    }

    private void RememberLocked(string id, string thread, Sender from)
    {
        if (!_recent.ContainsKey(id))
        {
            _recentOrder.Enqueue(id);
            while (_recentOrder.Count > RecentIndexSize) _recent.Remove(_recentOrder.Dequeue());
        }
        _recent[id] = (thread, from);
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
            if (StateLocked(message) is Queued or Read) return EnqueueResult.Duplicate;
            if (_frozen) return EnqueueResult.Upgrading;
            if (_totalChars + message.Text.Length > MaxTotalChars) return EnqueueResult.StoreFull;
            _boxes.TryGetValue(message.To, out var box);
            if (box is null && _boxes.Count >= MaxMailboxes) return EnqueueResult.StoreFull;
            if (box?.Items.Count >= MaxMessagesPerMailbox) return EnqueueResult.MailboxFull;
            var seq = ++_order;
            if (_store is not null)
            {
                var saved = _store.Save(message);
                if (saved.Result == MailboxStore.SaveResult.Failed) return EnqueueResult.NotSaved;
                if (saved.Result == MailboxStore.SaveResult.Duplicate) return EnqueueResult.Duplicate;
                seq = saved.Seq;
            }
            if (box is null) _boxes[message.To] = box = new Box();
            box.Items.Add(new Item(message, seq));
            _totalChars += message.Text.Length;
            NoteLocked(message, Queued, null);
            if (message.Ping) box.PingArmed = true;
            Wake(box);
            return EnqueueResult.Ok;
        }
    }

    private static void Wake(Box box)
    {
        var arrived = box.Arrived;
        box.Arrived = NewSignal();
        arrived.TrySetResult();
    }

    private string? StateLocked(Message m) =>
        _receipts.TryGetValue(m.Id, out var by) && by.TryGetValue(MailboxStore.KeyOf(m), out var r) ? r.State : null;

    /// <summary>Messages unread at <paramref name="address"/>: one offered to a reader counts until it acks.</summary>
    public int Count(string address)
    {
        lock (_lock) return _boxes.TryGetValue(address, out var box) ? box.Items.Count(i => !i.InReply) : 0;
    }

    /// <summary>Messages at <paramref name="address"/> that nobody has been offered: what is left after a read.</summary>
    public int Remaining(string address)
    {
        lock (_lock) return _boxes.TryGetValue(address, out var box) ? box.Items.Count(i => i.OfferedTo is null) : 0;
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
                .SelectMany(a => _boxes.TryGetValue(a, out var box) ? box.Items.Where(i => !i.InReply).Select(i => i.Message) : []).ToList();
            return (all.Count, all.Skip(Math.Max(0, all.Count - max)).ToList());
        }
    }

    /// <summary>
    /// Up to <paramref name="max"/> of the oldest messages; removed unless <paramref name="peek"/>.
    /// With <paramref name="wait"/>, waits for the first one to arrive (an empty list on timeout).
    /// For a caller in this process: one that answers over a connection offers instead (<see cref="OfferAsync"/>).
    /// </summary>
    public async Task<IReadOnlyList<Message>> ReceiveAsync(string address, int max, bool peek, TimeSpan wait,
        CancellationToken ct)
    {
        if (peek) return await WaitForMailAsync(address, max, null, false, wait, ct).ConfigureAwait(false);
        var reader = new Reader(Guid.NewGuid().ToString("N"), () => true);
        var got = await OfferAsync(address, max, reader, willAck: false, wait, ct).ConfigureAwait(false);
        Taken(reader.Id, got);
        return got;
    }

    /// <summary>
    /// Offers up to <paramref name="max"/> of the oldest messages to <paramref name="reader"/>: they stay in the mailbox,
    /// and no other reader is handed them, until it acks them (<paramref name="willAck"/>; asking again on the same
    /// connection gets them again), or the caller says what became of the reply: <see cref="Taken"/> or
    /// <see cref="Release"/>. A reader that has gone is offered nothing.
    /// </summary>
    public Task<IReadOnlyList<Message>> OfferAsync(string address, int max, Reader reader, bool willAck, TimeSpan wait, CancellationToken ct) =>
        WaitForMailAsync(address, max, reader, willAck, wait, ct);

    private async Task<IReadOnlyList<Message>> WaitForMailAsync(string address, int max, Reader? reader, bool willAck,
        TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        Box? waitedOn = null;
        while (true)
        {
#if STATEWALK_SEAMS
            StatewalkSeams.At("mailbox.offering");
#endif
            Task arrived;
            lock (_lock)
            {
                // Its connection ended while it waited. Handing it mail now would lose the mail.
                if (reader is not null && !reader.IsAlive()) return [];
                _boxes.TryGetValue(address, out var box);
                var found = box is null || (_frozen && reader is not null) ? []
                    : box.Items.Where(i => i.OfferedTo is null || (reader is not null && i.WillAck && i.OfferedTo == reader.Id)).Take(max).ToList();
                if (found.Count > 0)
                {
                    if (reader is not null)
                        foreach (var i in found) (i.OfferedTo, i.WillAck) = (reader.Id, willAck);
                    return found.Select(i => i.Message).ToList();
                }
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

    /// <summary>The reply carrying these messages was written to a reader that does not ack: they are read (<c>recv</c>).</summary>
    public void Taken(string readerId, IReadOnlyList<Message> messages)
    {
        if (messages.Count == 0) return;
        lock (_lock)
            foreach (var box in _boxes.Values)
                RemoveLocked(box, i => i.InReply && i.OfferedTo == readerId && messages.Contains(i.Message), Read, "recv");
        Changed?.Invoke();
    }

    /// <summary>
    /// What <paramref name="readerId"/> was offered and did not ack is anyone's to read again: its connection ended, or
    /// the reply could not be written. <paramref name="only"/> narrows it to one reply's messages.
    /// </summary>
    public void Release(string readerId, IReadOnlyList<Message>? only = null)
    {
        var released = 0;
        lock (_lock)
            foreach (var box in _boxes.Values)
            {
                var back = box.Items.Where(i => i.OfferedTo == readerId && (only is null || only.Contains(i.Message))).ToList();
                if (back.Count == 0) continue;
                foreach (var i in back) (i.OfferedTo, i.WillAck) = (null, false);
                box.PingArmed = true;
                released += back.Count;
                Wake(box);
            }
        if (released == 0) return;
        ServerLog.Log($"Mailboxes: {released} message(s) handed to a reader that went away before taking them; they are unread again");
        Changed?.Invoke();
    }

    /// <summary>
    /// Removes the named messages (or all, when <paramref name="ids"/> is null), recording each as read
    /// <paramref name="via"/> (<c>ack</c>, or how the reader says it took them: <c>recv</c>, <c>hook</c>, <c>socket</c>).
    /// </summary>
    public int Ack(string address, IReadOnlyCollection<string>? ids, string via = "ack")
    {
        int removed;
        lock (_lock)
            removed = _boxes.TryGetValue(address, out var box) ? RemoveLocked(box, i => ids is null || ids.Contains(i.Message.Id), Read, via) : 0;
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    private int RemoveLocked(Box box, Predicate<Item> which, string state, string? via)
    {
        var gone = box.Items.FindAll(which);
        if (gone.Count == 0) return 0;
        box.Items.RemoveAll(gone.Contains);
        box.PingArmed = true;
        SettleLocked(gone, state, via);
        return gone.Count;
    }

    private void SettleLocked(List<Item> gone, string state, string? via)
    {
        foreach (var i in gone)
        {
            _totalChars -= i.Message.Text.Length;
            NoteLocked(i.Message, state, via);
        }
        _store?.Settle(gone.ConvertAll(i => i.Message), state, via, _time.GetUtcNow().UtcDateTime);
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
    /// Mail held from disk is only ever claimed here, by a process this daemon now has: "no such process" proves
    /// nothing about one it never had. While handing over or going down nothing is pruned at all.
    /// Bounded by the mailbox count (<see cref="MaxMailboxes"/>); called lazily from the handler.
    /// </summary>
    public (int Dropped, int Moved) Prune(Func<string, string?> currentAddress)
    {
        List<TaskCompletionSource> wake = [];
        var dropped = 0;
        var moved = 0;
        long droppedMessages = 0;
        if (_unread) SyncFromStore();
        var claimed = 0;
        lock (_lock)
        {
            if (_frozen) return (0, 0);
            claimed = ClaimLocked(currentAddress);
            if (_stopping) return (0, 0);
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
                        MergeLocked(target, box.Items);
                        target.PingArmed |= box.PingArmed;
                        Wake(target);
                    }
                    moved++;
                    continue;
                }
                if (box.Items.Count > 0) SettleLocked(box.Items, Dropped, null);
                droppedMessages += box.Items.Count;
                dropped++;
            }
        }
        foreach (var w in wake) w.TrySetResult();
        if (claimed > 0) ServerLog.Log($"Mailboxes: {claimed} saved message(s) back in the mailboxes of processes that kept running");
        if (dropped > 0 || moved > 0 || claimed > 0) Changed?.Invoke();
        if (dropped > 0 || moved > 0)
            ServerLog.Log($"Mailboxes: dropped {dropped} of exited processes ({droppedMessages} unread message(s)); " +
                $"moved {moved} to the address their process goes by now");
        return (dropped, moved);
    }

    private static void MergeLocked(Box target, IEnumerable<Item> items)
    {
        var all = target.Items.Concat(items).OrderBy(i => i.Seq).ToList();
        target.Items.Clear();
        target.Items.AddRange(all);
    }

    // ---- from disk, and across a hand-over -----------------------------------------------------------

    /// <summary>
    /// Makes memory agree with the file: what is queued there and unknown here is held for its process, what another
    /// daemon settled meanwhile goes. At start, when a hand-over arrives, and when one that was begun did not happen.
    /// </summary>
    internal void SyncFromStore()
    {
        if (_store is null) return;
        lock (_lock)
        {
            _unread = true;
            if (_store.Load() is not { } rows) return;
            _unread = false;
            var queued = rows.Where(r => r.State == Queued).ToList();
            var onDisk = queued.Select(r => r.Seq).ToHashSet();
            foreach (var r in rows)
            {
                if (!_recent.ContainsKey(r.Message.Id)) RememberLocked(r.Message.Id, r.Message.Thread, r.Message.From);
                if (r.State != Queued || StateLocked(r.Message) is null) NoteLocked(r.Message, r.State, r.Via, r.At);
            }
            foreach (var box in _boxes.Values)
                _totalChars -= box.Items.Where(i => !onDisk.Contains(i.Seq)).Sum(i => (long)i.Message.Text.Length);
            foreach (var items in _boxes.Values.Select(b => b.Items).Concat(_held.Values)) items.RemoveAll(i => !onDisk.Contains(i.Seq));
            var known = _boxes.Values.SelectMany(b => b.Items).Concat(_held.Values.SelectMany(h => h)).Select(i => i.Seq).ToHashSet();
            foreach (var r in queued.Where(r => !known.Contains(r.Seq) && StateLocked(r.Message) is not (Read or Dropped)))
            {
                var key = MailboxStore.KeyOf(r.Message);
                if (!_held.TryGetValue(key, out var items)) _held[key] = items = [];
                items.Add(new Item(r.Message, r.Seq) { Pinged = r.Pinged });
            }
            BoundHeldLocked();
        }
        Changed?.Invoke();
    }

    /// <summary>Held mail whose process this daemon has goes into that process's mailbox, in the order it was sent.</summary>
    private int ClaimLocked(Func<string, string?> currentAddress)
    {
        var claimed = 0;
        foreach (var (process, items) in _held.ToArray())
        {
            if (currentAddress(process) is not { } address) continue;
            _held.Remove(process);
            if (items.Count == 0) continue;
            foreach (var i in items)
            {
                // Saved by process id (MailboxStore); shown by the address each goes by in this daemon.
                var sender = i.Message.From;
                if (sender is { Host: null, ProcessId: { } pid } && currentAddress(pid) is { } at)
                    sender = sender with { Address = at, PaneId = at.StartsWith('%') ? at : null };
                i.Message = i.Message with { From = sender, To = address };
                _totalChars += i.Message.Text.Length;
                NoteLocked(i.Message, Queued, null);
            }
            if (!_boxes.TryGetValue(address, out var box)) _boxes[address] = box = new Box();
            MergeLocked(box, items);
            box.PingArmed |= items.Exists(i => i.Message.Ping && !i.Pinged);
            Wake(box);
            claimed += items.Count;
        }
        return claimed;
    }

    private void BoundHeldLocked()
    {
        var all = _held.SelectMany(h => h.Value).OrderBy(i => i.Seq).ToList();
        var chars = all.Sum(i => (long)i.Message.Text.Length);
        var count = all.Count;
        var oldest = _time.GetUtcNow().UtcDateTime - MaxHeldAge;
        List<Message> gone = [];
        foreach (var i in all)
        {
            if (count <= MaxHeldMessages && chars <= MaxHeldChars && i.Message.SentAt >= oldest) continue;
            var key = MailboxStore.KeyOf(i.Message);
            _held[key].Remove(i);
            if (_held[key].Count == 0) _held.Remove(key);
            count--;
            chars -= i.Message.Text.Length;
            NoteLocked(i.Message, Dropped, null);
            gone.Add(i.Message);
        }
        if (gone.Count == 0) return;
        _store?.Settle(gone, Dropped, null, _time.GetUtcNow().UtcDateTime);
        ServerLog.Log($"Mailboxes: dropped {gone.Count} unread message(s) for processes that never came back " +
            $"(over {MaxHeldAge.TotalDays:0} days old, or over the limit on mail held for them): {string.Join(',', gone.Take(32).Select(m => m.Id))}");
    }

    /// <summary>
    /// This daemon is handing over: it takes no more mail, hands none out and drops none. What a reader acks is still
    /// recorded, which the successor reads when the processes arrive there (<see cref="SyncFromStore"/>).
    /// </summary>
    internal void Freeze()
    {
        lock (_lock) _frozen = true;
    }

    internal bool IsFrozen { get { lock (_lock) return _frozen; } }

    /// <summary>The hand-over did not happen: this daemon carries on, with whatever the successor did meanwhile.</summary>
    internal void Thaw()
    {
        lock (_lock)
        {
            if (!_frozen) return;
            _frozen = _stopping = false;
        }
        SyncFromStore();
        lock (_lock) foreach (var box in _boxes.Values) Wake(box);
    }

    /// <summary>This daemon is going down: a process that ends from here on was taken down with it, and keeps its mail.</summary>
    internal void KeepAll()
    {
        lock (_lock) _stopping = true;
    }

    /// <summary>Test seam: messages held for processes this daemon has not got.</summary>
    internal int HeldCount { get { lock (_lock) return _held.Values.Sum(h => h.Count); } }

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
            return box.Items.Where(i => i.OfferedTo is null).Select(i => i.Message).ToList();
        }
    }

    /// <summary>The ping about these messages was typed: remembered across a restart, so nobody is told of them twice.</summary>
    public void Pinged(IReadOnlyList<Message> messages)
    {
        lock (_lock) _store?.MarkPinged(messages);
    }

    /// <summary>A ping that was taken but could not be typed: owed again.</summary>
    public void Rearm(string address)
    {
        lock (_lock)
            if (_boxes.TryGetValue(address, out var box)) box.PingArmed = true;
    }

    private static bool DueLocked(Box box) => box.PingArmed && box.Items.Exists(i => i.Message.Ping && i.OfferedTo is null);

    // ---- receipts (msg.status) --------------------------------------------------------------------

    private void NoteLocked(Message m, string state, string? via, DateTime? at = null)
    {
        if (!_receipts.TryGetValue(m.Id, out var byRecipient))
        {
            _receipts[m.Id] = byRecipient = new Dictionary<string, Receipt>(StringComparer.Ordinal);
            _receiptOrder.Enqueue(m.Id);
            while (_receiptOrder.Count > RecentIndexSize) _receipts.Remove(_receiptOrder.Dequeue());
        }
        // Keyed by the recipient's process when known: a mailbox that moved address is the same recipient.
        byRecipient[m.ToProcessId ?? m.To] = new Receipt(m.To, m.ToProcessId, state, at ?? _time.GetUtcNow().UtcDateTime, via);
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
