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
/// daemon had, and saw end, loses its mail, unless the agent it ran can be resumed (<see cref="Keeps"/>): then it is
/// held as well, and goes to the process that resumes it (<see cref="Follow"/>).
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
    /// <summary>What may be unread in all, in mailboxes and held; over it a send is refused (<see cref="HasRoomLocked"/>). Only what a file brings
    /// beyond twice as much goes, the oldest first, logged.</summary>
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
        string? Host = null, string? Label = null, bool Verified = false, bool AsUser = false, string? HostId = null);

    /// <summary>
    /// What became of one message for one recipient, for <c>msg.status</c>: <c>queued</c> (in the mailbox),
    /// <c>read</c> (taken or acked by the recipient — <see cref="Via"/> says how: recv, ack, hook, socket), or
    /// <c>dropped</c> (the recipient exited with it unread).
    /// </summary>
    internal sealed record Receipt(string To, string? ToProcessId, string State, DateTime At, string? Via);

    /// <summary>How a message was read when the agent itself said so (<c>bctl msg ack</c>, <c>message_ack</c>), not the reader that handed it over.</summary>
    internal const string ByName = "ack";

    internal const string Queued = "queued";
    internal const string Read = "read";
    internal const string Dropped = "dropped";

    /// <param name="Ping">
    /// Whether this message may make the daemon type a ping into an idle recipient's terminal
    /// (<see cref="MailboxPing"/>). False when its sender asked for none (<c>noPing</c>).
    /// </param>
    internal sealed record Message(
        string Id, string Thread, string? ReplyTo, Sender From, string To, string? ToProcessId,
        string Text, string Mode, DateTime SentAt, bool Ping = true, AnswerRef? Answer = null)
    {
        /// <summary>It tells a sender what was not read, after which that goes: it fits whatever the limit, here and on the sender's host, or two
        /// full hosts would wait for each other. Only a daemon says so, of its own note; nothing a sender says can.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool MakesRoom { get; init; }
    }

    /// <summary>
    /// The message is the user's own act on something the recipient asked (<see cref="Posts.AnswerMail"/>): the act's id and
    /// the post it was on. Only this daemon sets it; nothing a sender says can.
    /// </summary>
    internal sealed record AnswerRef(string EventId, string? PostId);

    /// <summary>
    /// The act a message tells of, if it is one: set when it was mailed, or read from what the store kept (its id, signed by
    /// this daemon), so a message read back after a restart is still the act's.
    /// </summary>
    internal static AnswerRef? AnswerOf(Message m) =>
        m.Answer ?? (m.From.ClientId == MessageRpcHandler.DaemonClientId && m.From.Name == Posts.AnswerMail.SenderName
                     && m.Id.StartsWith(Posts.AnswerMail.IdPrefix, StringComparison.Ordinal)
            ? new AnswerRef(m.Id[Posts.AnswerMail.IdPrefix.Length..], null) : null);

    /// <summary>
    /// <c>Duplicate</c>: this recipient was already sent this id; nothing is added. <c>NotSaved</c>: it could not be
    /// written to disk. <c>Upgrading</c>: this daemon is handing over to its successor. <c>BeingGiven</c>: an answer that is being
    /// written to a wait (<see cref="HoldAnswers"/>): it is mailed when that reply is lost.
    /// </summary>
    internal enum EnqueueResult { Ok, MailboxFull, StoreFull, Duplicate, NotSaved, Upgrading, BeingGiven }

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
        /// <summary>
        /// An answer its agent was shown in a turn that has not ended: it is read once that turn ends (<see cref="TurnEnded"/>),
        /// and shown again when the turn did not (<see cref="ShowAgain"/>). Kept in memory only: the next daemon shows it again.
        /// </summary>
        public bool Shown;
        /// <summary>Nobody has it: neither a reader nor the running turn.</summary>
        public bool Free => OfferedTo is null && !Shown;
        /// <summary>
        /// The daemon types this message itself as soon as a dialog is out of the way (<see cref="EnqueueToBeTyped"/>), so no ping
        /// tells of it. Kept in memory only: the next daemon types nothing, and pings.
        /// </summary>
        public bool ToBeTyped;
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
        /// <summary>The agent here says when its turns end (the plugin's hooks), so an answer it was shown waits for that.</summary>
        public bool SaysTurnEnds;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Box> _boxes = new(StringComparer.Ordinal);
    private long _totalChars;
    private long _seq;
    private long _order;

    private readonly MailboxStore? _store;
    /// <summary>The file the mail is in, for what is kept beside it (<see cref="DeliveryStore"/>); null in memory.</summary>
    internal MailboxStore? Store => _store;
    internal TimeProvider Time => _time;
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

    /// <summary>
    /// Whether what waits for this process is kept once it has ended: the agent it ran may be resumed as another process
    /// (<see cref="ConversationFollow.AwaitsResume"/>). Asked under the lock; must not call back here.
    /// </summary>
    internal Func<string, bool> Keeps { get; set; } = _ => false;

    /// <summary>
    /// Whether what the user says to this process is kept once it has ended, though nobody can resume its agent: what it asked
    /// stays open (<see cref="ConversationFollow.KeepAsked"/>). What a process sent it is not: that one is told it was not read.
    /// </summary>
    internal Func<string, bool> KeepsUsers { get; set; } = _ => false;

    private bool IsKept(Message m) => MailboxStore.KeyOf(m) is var process && (Keeps(process) || (IsUsers(m) && KeepsUsers(process)));

    /// <summary>The user said it: no process sent it, and it is no note of BeagleTerm's own (a shutdown, a machine in overuse).
    /// Told by the address, which has the host before it when another host's BeagleTerm wrote: the file keeps no connection id.</summary>
    private static bool IsUsers(Message m) => m.From is { ProcessId: null } from
        && (!(from.Address == "beagleterm" || (from.Host is not null && from.Address.EndsWith("/beagleterm", StringComparison.Ordinal))) || from.Name == Posts.PostRpcHandler.ReplySenderName || AnswerOf(m) is not null);

    /// <summary>
    /// Called, outside the lock, with an ended process before mail the user sent it is dropped: whoever knows what it asked may
    /// have it kept (<see cref="ConversationFollow.KeepAsked"/>). Any act prunes, also before the process's end is told of.
    /// </summary>
    internal Action<string>? Ending { get; set; }

    private bool IsUsersToGo(Item i) => IsUsers(i.Message) && !IsKept(i.Message);

    /// <summary>Tells <see cref="Ending"/> of each process that has ended with unread mail from the user, and says which.</summary>
    private HashSet<string> TellEnding(Func<string, string?> currentAddress)
    {
        if (Ending is not { } ending) return [];
        HashSet<string> gone;
        lock (_lock)
            gone = _frozen || _stopping ? [] : [.. _boxes.Where(b => b.Value.Items.Exists(IsUsersToGo) && currentAddress(b.Key) is null)
                .SelectMany(b => b.Value.Items).Where(IsUsersToGo).Select(i => MailboxStore.KeyOf(i.Message))];
        foreach (var process in gone) ending(process);
        return gone;
    }

    /// <summary>
    /// Raised, outside the lock, with the processes that ended with mail whose sender can be told: that mail is held until it
    /// was (<see cref="DropHeld"/>), so a daemon that goes down in between still tells. Null: it is dropped at once.
    /// </summary>
    internal Action<IReadOnlyList<string>>? EndedUnread { get; set; }

    /// <summary>Raised, outside the lock, when held mail that was on its way to a reader is nobody's again.</summary>
    internal Action? HeldReleased { get; set; }

    /// <param name="taken">Where it came from, when another host sent it: saved in the same commit as the message.</param>
    public EnqueueResult Enqueue(Message message, MailboxStore.Taken? taken = null)
    {
        var result = EnqueueCore(message, taken, toBeTyped: false);
        if (result == EnqueueResult.Ok) Changed?.Invoke();
        return result;
    }

    // ---- a typed message with a dialog in its way ------------------------------------------------

    /// <summary>
    /// Puts a message in its mailbox that the daemon will type once the agent's input box is back. Until then it can be read like
    /// any other. Ends with <see cref="Typed"/> or <see cref="LeaveToReader"/>.
    /// </summary>
    internal EnqueueResult EnqueueToBeTyped(Message message)
    {
        var result = EnqueueCore(message, null, toBeTyped: true);
        if (result == EnqueueResult.Ok) Changed?.Invoke();
        return result;
    }

    /// <summary>Its line goes in now: no reader is handed it meanwhile (the agent's own hook reads its mail as the line is submitted). False when it was read before.</summary>
    internal bool TakeToType(string messageId, string process)
    {
        lock (_lock)
        {
            if (_frozen) return false; // the successor gives it
            // Taken for a try that did not write (a dialog or a turn came first): still this line's.
            if (ToBeTypedLocked(messageId, process) is not { } item || !(item.Free || item.OfferedTo == TypingReader)) return false;
            (item.OfferedTo, item.WillAck) = (TypingReader, false);
            return true;
        }
    }

    /// <summary>It was typed: not mail any more.</summary>
    internal void Typed(string messageId, string process) =>
        Withdraw(i => i.ToBeTyped && i.Message.Id == messageId && i.Message.ToProcessId == process, () => { }, "typed");

    /// <summary>It will not be typed: mail like any other from now on, and the agent is owed a ping for it.</summary>
    internal void LeaveToReader(string messageId, string process)
    {
        lock (_lock)
        {
            if (ToBeTypedLocked(messageId, process) is not { } item) return;
            item.ToBeTyped = false;
            if (item.OfferedTo == TypingReader) item.OfferedTo = null;
            if (item.Message.Ping && _boxes.Values.FirstOrDefault(b => b.Items.Contains(item)) is { } box) box.PingArmed = true;
        }
    }

    private const string TypingReader = "typed";

    private Item? ToBeTypedLocked(string messageId, string process) =>
        _boxes.Values.SelectMany(b => b.Items).Concat(_held.Values.SelectMany(h => h))
            .FirstOrDefault(i => i.ToBeTyped && i.Message.Id == messageId && i.Message.ToProcessId == process);

    private EnqueueResult EnqueueCore(Message message, MailboxStore.Taken? taken, bool toBeTyped)
    {
        lock (_lock)
        {
            if (StateLocked(message) is Queued or Read) return EnqueueResult.Duplicate;
            if (_frozen) return EnqueueResult.Upgrading;
            if (IsGivenLocked(message)) return EnqueueResult.BeingGiven;
            if (!HasRoomLocked(message)) return EnqueueResult.StoreFull;
            _boxes.TryGetValue(message.To, out var box);
            if (box is null && _boxes.Count >= MaxMailboxes) return EnqueueResult.StoreFull;
            if (box?.Items.Count >= MaxMessagesPerMailbox) return EnqueueResult.MailboxFull;
            var seq = ++_order;
            if (_store is not null)
            {
                var saved = _store.Save(message, taken);
                if (saved.Result == MailboxStore.SaveResult.Failed) return EnqueueResult.NotSaved;
                if (saved.Result == MailboxStore.SaveResult.Duplicate) return EnqueueResult.Duplicate;
                seq = saved.Seq;
            }
            if (box is null) _boxes[message.To] = box = new Box();
            box.Items.Add(new Item(message, seq) { ToBeTyped = toBeTyped });
            _totalChars += message.Text.Length;
            NoteLocked(message, Queued, null);
            if (message.Ping && !toBeTyped) box.PingArmed = true;
            Wake(box);
            return EnqueueResult.Ok;
        }
    }

    /// <summary>
    /// Whether what is unread here, in mailboxes and held, still fits <see cref="MaxHeldMessages"/> and <see cref="MaxHeldChars"/> with
    /// this one. Every process may end with its mail unread, and then all of it is held: so what is accepted never has to go for want of
    /// room, and the sender hears of the limit as it sends.
    /// </summary>
    private bool HasRoomLocked(Message message)
    {
        if (message.MakesRoom) return true;
        return _totalChars + message.Text.Length <= MaxTotalChars && _boxes.Values.Sum(b => b.Items.Count) + _held.Values.Sum(h => h.Count) < MaxHeldMessages
            && _totalChars + _held.Values.Sum(h => h.Sum(i => (long)i.Message.Text.Length)) + message.Text.Length <= MaxHeldChars;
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
        lock (_lock) return _boxes.TryGetValue(address, out var box) ? box.Items.Count(i => !i.InReply && !i.Shown) : 0;
    }

    /// <summary>Messages at <paramref name="address"/> that nobody has been offered: what is left after a read.</summary>
    public int Remaining(string address)
    {
        lock (_lock) return _boxes.TryGetValue(address, out var box) ? box.Items.Count(i => i.Free) : 0;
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
                .SelectMany(a => _boxes.TryGetValue(a, out var box) ? box.Items.Where(i => !i.InReply && !i.Shown).Select(i => i.Message) : []).ToList();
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
                    : box.Items.Where(i => i.Free || (reader is not null && !i.Shown && i.WillAck && i.OfferedTo == reader.Id)).Take(max).ToList();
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
        {
            bool Reached(Item i) => i.InReply && i.OfferedTo == readerId && messages.Contains(i.Message);
            foreach (var box in _boxes.Values) ReadLocked(box, Reached, "recv");
            foreach (var (process, items) in _held.ToArray())
            {
                var gone = items.FindAll(Reached);
                if (gone.Count == 0) continue;
                items.RemoveAll(gone.Contains);
                if (items.Count == 0) _held.Remove(process);
                foreach (var i in gone) _totalChars += i.Message.Text.Length; // held text is not counted; settling takes it off
                SettleLocked(gone, Read, "recv");
            }
        }
        Changed?.Invoke();
        TellHeard();
    }

    /// <summary>
    /// What <paramref name="readerId"/> was offered and did not ack is anyone's to read again: its connection ended, or
    /// the reply could not be written. <paramref name="only"/> narrows it to one reply's messages.
    /// </summary>
    public void Release(string readerId, IReadOnlyList<Message>? only = null)
    {
        var released = 0;
        var held = 0;
        var free = new HashSet<string>(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var i in _held.Values.SelectMany(h => h).Where(i => i.OfferedTo == readerId && (only is null || only.Contains(i.Message))))
            {
                (i.OfferedTo, i.WillAck) = (null, false);
                free.Add(MailboxStore.KeyOf(i.Message));
                held++;
            }
            foreach (var box in _boxes.Values)
            {
                var back = box.Items.Where(i => i.OfferedTo == readerId && (only is null || only.Contains(i.Message))).ToList();
                if (back.Count == 0) continue;
                foreach (var i in back) (i.OfferedTo, i.WillAck) = (null, false);
                box.PingArmed = true;
                released += back.Count;
                Wake(box);
            }
        }
        if (held > 0)
        {
            HeldReleased?.Invoke();
            List<string> owed;
            lock (_lock) owed = [.. free.Where(p => !Keeps(p) && _held.ContainsKey(p))];
            if (owed.Count > 0) EndedUnread?.Invoke(owed);
        }
        if (released == 0) return;
        ServerLog.Log($"Mailboxes: {released} message(s) handed to a reader that went away before taking them; they are unread again");
        Changed?.Invoke();
    }

    /// <summary>
    /// <see cref="Ack"/> by the reader <paramref name="readerId"/> of what it was handed by a process that has ended since: read all the
    /// same, and nobody is told otherwise. Only what that connection was handed, so no terminal needs to vouch for it.
    /// </summary>
    internal int AckHeld(string readerId, IReadOnlyCollection<string> ids, string via)
    {
        var removed = 0;
        lock (_lock)
            foreach (var (process, items) in _held.ToArray())
            {
                var read = items.FindAll(i => i.WillAck && i.OfferedTo == readerId && ids.Contains(i.Message.Id));
                if (read.Count == 0) continue;
                items.RemoveAll(read.Contains);
                if (items.Count == 0) _held.Remove(process);
                foreach (var i in read) _totalChars += i.Message.Text.Length; // held text is not counted; settling takes it off
                SettleLocked(read, Read, via);
                removed += read.Count;
            }
        if (removed > 0) Changed?.Invoke();
        TellHeard();
        return removed;
    }

    /// <summary>
    /// Removes the named messages (or all, when <paramref name="ids"/> is null), recording each as read
    /// <paramref name="via"/> (<see cref="ByName"/>, or how the reader says it took them: <c>recv</c>, <c>hook</c>, <c>socket</c>).
    /// </summary>
    public int Ack(string address, IReadOnlyCollection<string>? ids, string via = "ack")
    {
        int removed;
        lock (_lock)
        {
            removed = _boxes.TryGetValue(address, out var box) ? ReadLocked(box, i => ids is null || ids.Contains(i.Message.Id), via, named: ids is not null) : 0;
        }
        if (removed > 0) Changed?.Invoke();
        TellHeard();
        return removed;
    }

    // ---- the user's answers (Posts.AnswerMail) ----------------------------------------------------------

    /// <summary>Raised, outside the lock, with answers their recipient has read: (its process, the acts).</summary>
    internal Action<string, IReadOnlyList<string>>? AnswersHeard { get; set; }
    private readonly List<(string Process, string EventId)> _heard = [];
    /// <summary>Raised, outside the lock, with the ids of the user's replies in plain words that were read.</summary>
    internal Action<IReadOnlyList<string>>? RepliesRead { get; set; }
    private readonly List<string> _repliesRead = [];

    /// <summary>Tells what was settled under the lock, after it.</summary>
    private void TellHeard()
    {
        List<(string Process, string EventId)> heard;
        List<string> replies;
        lock (_lock)
        {
            if (_heard.Count + _repliesRead.Count == 0) return;
            (heard, replies) = ([.. _heard], [.. _repliesRead]);
            _heard.Clear();
            _repliesRead.Clear();
        }
        if (replies.Count > 0) RepliesRead?.Invoke(replies);
        foreach (var of in heard.GroupBy(h => h.Process)) AnswersHeard?.Invoke(of.Key, [.. of.Select(h => h.EventId)]);
    }

    /// <summary>
    /// Read, as the reader says. An answer handed to an agent that says when its turns end is only <see cref="Item.Shown"/>, however
    /// it read it (a hook, <c>message_read</c>): a turn that crashes or is compacted away has not heard it. An
    /// agent without such hooks has heard it when it reads it. An agent that acks an answer itself (<see cref="ByName"/>), by its id
    /// (<paramref name="named"/>) or with all it was shown, says it has it: heard, whatever becomes of the turn.
    /// </summary>
    private int ReadLocked(Box box, Predicate<Item> which, string via, bool named = false)
    {
        var byName = via == ByName;
        List<Item> unsettled = box.SaysTurnEnds
            ? box.Items.FindAll(i => AnswerOf(i.Message) is not null && which(i) && !(byName && (named || i.Shown)))
            : [];
        var read = RemoveLocked(box, i => which(i) && !unsettled.Contains(i), Read, via);
        // Left of an ack of everything: answers this agent was never shown. They stay unread.
        if (byName) return read;
        foreach (var i in unsettled)
        {
            if (!i.Shown) read++;
            (i.Shown, i.OfferedTo, i.WillAck) = (true, null, false);
        }
        return read;
    }

    /// <summary>This agent says when its turns end.</summary>
    internal void SaysTurnEnds(string address)
    {
        lock (_lock)
        {
            if (!_boxes.TryGetValue(address, out var box))
            {
                if (_boxes.Count >= MaxMailboxes) return;
                _boxes[address] = box = new Box();
            }
            box.SaysTurnEnds = true;
        }
    }

    /// <summary>The agent's turn ended as turns do: the answers it was shown are heard.</summary>
    internal void TurnEnded(string address)
    {
        lock (_lock)
        {
            if (_frozen || !_boxes.TryGetValue(address, out var box)) return;
            if (RemoveLocked(box, i => i.Shown, Read, "hook") == 0) return;
        }
        Changed?.Invoke();
        TellHeard();
    }

    /// <summary>The conversation that was shown them starts anew (a crash, a resume, a compaction): unread again.</summary>
    internal void ShowAgain(string address)
    {
        lock (_lock)
        {
            if (!_boxes.TryGetValue(address, out var box) || !box.Items.Exists(i => i.Shown)) return;
            foreach (var i in box.Items) i.Shown = false;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// These answers are being written to a wait: until the result is disposed no reader is handed them too, and none is added. What
    /// <see cref="Withdraw"/> did not take by then is mail again.
    /// </summary>
    internal IDisposable HoldAnswers(IReadOnlyCollection<string> eventIds)
    {
        var hold = new AnswerHold(this);
        lock (_lock)
        {
            _given[hold.Id] = [.. eventIds];
            foreach (var i in _boxes.Values.SelectMany(b => b.Items))
                if (i.Free && AnswerOf(i.Message) is { } a && eventIds.Contains(a.EventId)) (i.OfferedTo, i.WillAck) = (hold.Id, false);
        }
        return hold;
    }

    /// <summary>The answers now being written to a wait, by <see cref="AnswerHold.Id"/>.</summary>
    private readonly Dictionary<string, HashSet<string>> _given = new(StringComparer.Ordinal);

    private bool IsGivenLocked(Message m) => AnswerOf(m) is { } a && _given.Values.Any(ids => ids.Contains(a.EventId));

    private sealed class AnswerHold(ProcessMailboxes store) : IDisposable
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public void Dispose()
        {
            lock (store._lock) store._given.Remove(Id);
            store.Release(Id);
        }
    }

    /// <summary>A wait took these answers: they are not mail any more.</summary>
    internal void Withdraw(IReadOnlyCollection<string> eventIds)
    {
        if (eventIds.Count == 0) return;
        Withdraw(i => AnswerOf(i.Message) is { } a && eventIds.Contains(a.EventId), () => _heard.RemoveAll(h => eventIds.Contains(h.EventId)));
    }

    /// <summary>What this message says was told another way: it is not mail any more.</summary>
    internal void Withdraw(string messageId) => Withdraw(i => i.Message.Id == messageId, () => { });

    private void Withdraw(Predicate<Item> Named, Action also, string via = "wait")
    {
        var gone = 0;
        lock (_lock)
        {
            foreach (var box in _boxes.Values) gone += RemoveLocked(box, Named, Read, via);
            foreach (var (process, items) in _held.ToArray())
            {
                var taken = items.FindAll(Named);
                if (taken.Count == 0) continue;
                items.RemoveAll(taken.Contains);
                if (items.Count == 0) _held.Remove(process);
                foreach (var i in taken) _totalChars += i.Message.Text.Length; // held text is not counted; settling takes it off
                SettleLocked(taken, Read, via);
                gone += taken.Count;
            }
            also();
        }
        if (gone > 0) Changed?.Invoke();
    }

    /// <summary>Whether a message is still unread in a mailbox, held for a resumed agent or not.</summary>
    internal bool Holds(string messageId)
    {
        lock (_lock) return _boxes.Values.Any(b => b.Items.Exists(i => i.Message.Id == messageId)) || _held.Values.Any(l => l.Exists(i => i.Message.Id == messageId));
    }

    /// <summary>Whether a message about act <paramref name="eventId"/> waits in a mailbox, held for a resumed agent or not.</summary>
    internal bool HoldsAnswer(string eventId)
    {
        bool Of(Item i) => AnswerOf(i.Message)?.EventId == eventId;
        lock (_lock) return _boxes.Values.Any(b => b.Items.Exists(Of)) || _held.Values.Any(l => l.Exists(Of));
    }

    /// <summary>What became of a message for a process: <see cref="Queued"/>, <see cref="Read"/>, <see cref="Dropped"/>, or null when it is not known.</summary>
    internal string? StateOf(string id, string process)
    {
        lock (_lock) return _receipts.TryGetValue(id, out var by) && by.TryGetValue(process, out var r) ? r.State : null;
    }

    /// <summary>Whether its reader was shown this message and has not said it has it (<see cref="Item.Shown"/>): delivered, not read.</summary>
    internal bool WasShown(string id)
    {
        lock (_lock) return _boxes.Values.Any(b => b.Items.Exists(i => i.Shown && i.Message.Id == id));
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
            if (state == Read && via != "wait" && AnswerOf(i.Message) is { } answer) _heard.Add((MailboxStore.KeyOf(i.Message), answer.EventId));
            else if (state == Read && via != "wait" && i.Message.From is { ClientId: MessageRpcHandler.DaemonClientId, Name: Posts.PostRpcHandler.ReplySenderName }) _repliesRead.Add(i.Message.Id);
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
    /// <item>Null: the process exited. Dropped, with what it held, and logged; what <see cref="Keeps"/> names is held, and what
    /// another process sent, here or on another host, until that one is told (<see cref="EndedUnread"/>).</item>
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
        var kept = 0;
        var owed = new HashSet<string>(StringComparer.Ordinal);
        if (_unread) SyncFromStore();
        var told = TellEnding(currentAddress);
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
                // It ended this moment: the next prune, at the latest when its end is told of, asks about its mail first.
                if (now is null && Ending is not null && box.Items.Exists(i => IsUsersToGo(i) && !told.Contains(MailboxStore.KeyOf(i.Message)))) continue;
                _boxes.Remove(address);
                wake.Add(box.Arrived);
                if (now is not null)
                {
                    if (box.Items.Count > 0)
                    {
                        if (!_boxes.TryGetValue(now, out var target)) _boxes[now] = target = new Box();
                        MergeLocked(target, box.Items);
                        target.PingArmed |= box.PingArmed;
                        target.SaysTurnEnds |= box.SaysTurnEnds;
                        Wake(target);
                    }
                    moved++;
                    continue;
                }
                foreach (var i in box.Items.ToList())
                {
                    var process = MailboxStore.KeyOf(i.Message);
                    if (!IsKept(i.Message))
                    {
                        if (EndedUnread is null || i.Message.From is not { ProcessId: { } from } sender
                            || (sender.Host is null ? from == process : sender.HostId is null)) continue;
                        owed.Add(process);
                    }
                    box.Items.Remove(i);
                    _totalChars -= i.Message.Text.Length;
                    i.Shown = false;
                    HoldLocked(i);
                    if (!owed.Contains(process)) kept++;
                }
                if (box.Items.Count > 0) SettleLocked(box.Items, Dropped, null);
                droppedMessages += box.Items.Count;
                dropped++;
            }
            if (kept > 0 || owed.Count > 0) BoundHeldLocked();
        }
        foreach (var w in wake) w.TrySetResult();
        if (claimed > 0) ServerLog.Log($"Mailboxes: {claimed} saved message(s) back in the mailboxes of processes that kept running");
        if (dropped > 0 || moved > 0 || claimed > 0) Changed?.Invoke();
        if (kept > 0) ServerLog.Log($"Mailboxes: {kept} unread message(s) of an ended process kept for the agent that resumes it");
        if (dropped > 0 || moved > 0)
            ServerLog.Log($"Mailboxes: dropped {dropped} of exited processes ({droppedMessages} unread message(s)); " +
                $"moved {moved} to the address their process goes by now");
        if (owed.Count > 0) EndedUnread?.Invoke([.. owed]);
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
            // By process too: another daemon may have given a message to the process that resumed its recipient.
            var onDisk = queued.Select(r => (r.Seq, MailboxStore.KeyOf(r.Message))).ToHashSet();
            bool OnDisk(Item i) => onDisk.Contains((i.Seq, MailboxStore.KeyOf(i.Message)));
            foreach (var r in rows)
            {
                if (!_recent.ContainsKey(r.Message.Id)) RememberLocked(r.Message.Id, r.Message.Thread, r.Message.From);
                if (r.State != Queued || StateLocked(r.Message) is null) NoteLocked(r.Message, r.State, r.Via, r.At);
            }
            foreach (var box in _boxes.Values)
                _totalChars -= box.Items.Where(i => !OnDisk(i)).Sum(i => (long)i.Message.Text.Length);
            foreach (var items in _boxes.Values.Select(b => b.Items).Concat(_held.Values)) items.RemoveAll(i => !OnDisk(i));
            var known = _boxes.Values.SelectMany(b => b.Items).Concat(_held.Values.SelectMany(h => h)).Select(i => i.Seq).ToHashSet();
            foreach (var r in queued.Where(r => !known.Contains(r.Seq) && StateLocked(r.Message) is not (Read or Dropped)))
            {
                HoldLocked(new Item(r.Message, r.Seq) { Pinged = r.Pinged });
            }
            BoundHeldLocked();
        }
        Changed?.Invoke();
    }

    private void HoldLocked(Item item)
    {
        var key = MailboxStore.KeyOf(item.Message);
        if (!_held.TryGetValue(key, out var items)) _held[key] = items = [];
        items.Add(item);
    }

    // ---- an agent that is resumed as another process (ConversationFollow) --------------------------------

    /// <summary>
    /// Mail for a process that has ended, when it is <see cref="Keeps">kept</see>: saved and held for whoever resumes its
    /// agent. Null when nobody will (the caller says the process ended), judged in the same step as <see cref="LetGo"/>.
    /// </summary>
    /// <param name="stillRunning">It has not ended: this daemon has yet to take it over, and gives it its mail then.</param>
    internal EnqueueResult? EnqueueKept(Message message, MailboxStore.Taken? taken = null, bool stillRunning = false)
    {
        EnqueueResult result;
        lock (_lock)
        {
            var process = MailboxStore.KeyOf(message);
            if (!stillRunning && !IsKept(message)) return null;
            if (StateLocked(message) is Queued or Read) return EnqueueResult.Duplicate;
            if (_frozen || _stopping) return EnqueueResult.Upgrading;
            if (IsGivenLocked(message)) return EnqueueResult.BeingGiven;
            if (_held.TryGetValue(process, out var items) && items.Count >= MaxMessagesPerMailbox) return EnqueueResult.MailboxFull;
            if (!HasRoomLocked(message)) return EnqueueResult.StoreFull;
            var seq = ++_order;
            if (_store is not null)
            {
                var saved = _store.Save(message, taken);
                if (saved.Result == MailboxStore.SaveResult.Failed) return EnqueueResult.NotSaved;
                if (saved.Result == MailboxStore.SaveResult.Duplicate) return EnqueueResult.Duplicate;
                seq = saved.Seq;
            }
            HoldLocked(new Item(message, seq));
            NoteLocked(message, Queued, null);
            BoundHeldLocked();
            result = EnqueueResult.Ok;
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>What is held for a process that has ended and nobody will resume, and no reader is being handed.</summary>
    internal IReadOnlyList<Message> HeldFor(string process)
    {
        Ending?.Invoke(process);
        lock (_lock) return _frozen || _stopping ? [] : [.. (_held.GetValueOrDefault(process) ?? []).Where(i => i.OfferedTo is null && !IsKept(i.Message)).Select(i => i.Message)];
    }

    /// <summary>The processes held mail waits for that no agent will resume (what <see cref="HeldFor"/> would answer for).</summary>
    internal IReadOnlyList<string> HeldProcesses()
    {
        lock (_lock) return _frozen || _stopping ? [] : [.. _held.Where(h => h.Value.Exists(i => !IsKept(i.Message))).Select(h => h.Key)];
    }

    /// <summary>The process of these held messages ended: they are dropped, as an exited process's are.</summary>
    internal void DropHeld(string process, IReadOnlyList<Message> messages)
    {
        lock (_lock)
        {
            // Its agent can be resumed after all, as is known by now: the mail is that one's.
            if (_frozen || _stopping || !_held.TryGetValue(process, out var items)) return;
            var gone = items.FindAll(i => i.OfferedTo is null && !IsKept(i.Message) && messages.Contains(i.Message));
            items.RemoveAll(gone.Contains);
            if (items.Count == 0) _held.Remove(process);
            foreach (var i in gone) NoteLocked(i.Message, Dropped, null);
            _store?.Settle(gone.ConvertAll(i => i.Message), Dropped, null, _time.GetUtcNow().UtcDateTime);
        }
        Changed?.Invoke();
    }

    /// <summary>Messages kept for a process that has ended; null when the file could not be read, so nobody can say.</summary>
    /// <param name="except">The acts whose message is not counted.</param>
    internal int? WaitingFor(string process, IReadOnlySet<string>? except = null)
    {
        lock (_lock)
            return _unread ? null : ItemsOfLocked(process).Count(i => IsKept(i.Message) && !(AnswerOf(i.Message) is { } a && except?.Contains(a.EventId) == true));
    }

    private List<Item> ItemsOfLocked(string process) =>
        [.. _boxes.Values.SelectMany(b => b.Items).Concat(_held.GetValueOrDefault(process) ?? [])
            .Where(i => MailboxStore.KeyOf(i.Message) == process).OrderBy(i => i.Seq)];

    /// <summary>
    /// Runs <paramref name="forget"/> when nothing waits for <paramref name="process"/>, in one step with
    /// <see cref="EnqueueKept"/>: no message can be kept for a process nobody follows any more. False when something does.
    /// </summary>
    internal bool LetGo(string process, Action forget)
    {
        lock (_lock)
        {
            if (_unread || ItemsOfLocked(process).Count > 0) return false;
            forget();
            return true;
        }
    }

    /// <summary>
    /// Everything waiting for <paramref name="from"/> becomes <paramref name="to"/>'s, whose mailbox is at
    /// <paramref name="address"/>: on disk first, in one transaction, then here, in the order it was sent. A message
    /// <paramref name="to"/> was also sent itself is not given twice. False when some of it stays for now: the file did not
    /// take it, or a reader is being handed it (<see cref="HeldReleased"/> says when that ended).
    /// </summary>
    internal bool Follow(string from, string to, string address, Func<string, string?> currentAddress, out int moved)
    {
        moved = 0;
        bool complete;
        lock (_lock)
        {
            if (_frozen || _stopping || _unread) return false;
            var all = ItemsOfLocked(from);
            var free = all.FindAll(i => i.OfferedTo is null);
            complete = free.Count == all.Count;
            if (free.Count == 0) return complete;
            List<(Item Item, Message Now)> now = [.. free.Select(i => (i, i.Message with { To = address, ToProcessId = to }))];
            var twice = now.Where(n => StateLocked(n.Now) is not null).Select(n => n.Item.Message.Id).ToHashSet(StringComparer.Ordinal);
            if (_store is not null)
            {
                if (_store.Readdress([.. now.Select(n => (n.Item.Message, n.Now))]) is not { } onDisk) return false;
                twice.UnionWith(onDisk);
            }
            foreach (var box in _boxes.Values)
                _totalChars -= box.Items.Where(free.Contains).Sum(i => (long)i.Message.Text.Length);
            foreach (var items in _boxes.Values.Select(b => b.Items)) items.RemoveAll(free.Contains);
            if (_held.TryGetValue(from, out var held))
            {
                held.RemoveAll(free.Contains);
                if (held.Count == 0) _held.Remove(from);
            }
            foreach (var (item, message) in now)
            {
                if (_receipts.TryGetValue(message.Id, out var by)) by.Remove(from);
                item.Message = message;
                (item.Pinged, item.Shown, item.ToBeTyped) = (false, false, false); // the line was for the process that ended
            }
            var given = now.Where(n => !twice.Contains(n.Now.Id)).Select(n => n.Item).ToList();
            GiveLocked(address, given, currentAddress);
            moved = given.Count;
        }
        if (moved > 0) Changed?.Invoke();
        return complete;
    }

    /// <summary>Held mail whose process this daemon has goes into that process's mailbox, in the order it was sent.</summary>
    private int ClaimLocked(Func<string, string?> currentAddress)
    {
        var claimed = 0;
        foreach (var (process, items) in _held.ToArray())
        {
            if (currentAddress(process) is not { } address) continue;
            _held.Remove(process);
            GiveLocked(address, items, currentAddress);
            claimed += items.Count;
        }
        return claimed;
    }

    private void GiveLocked(string address, List<Item> items, Func<string, string?> currentAddress)
    {
        if (items.Count == 0) return;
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
    }

    private void BoundHeldLocked()
    {
        // What an agent will still read when it is resumed goes last: a sender that cannot be told must not cost it its mail.
        var all = _held.SelectMany(h => h.Value).OrderBy(i => IsKept(i.Message)).ThenBy(i => i.Seq).ToList();
        var chars = all.Sum(i => (long)i.Message.Text.Length);
        var count = all.Count;
        var oldest = _time.GetUtcNow().UtcDateTime - MaxHeldAge;
        List<Message> gone = [];
        foreach (var i in all)
        {
            if (count <= 2 * MaxHeldMessages && chars <= 2 * MaxHeldChars && i.Message.SentAt >= oldest) continue;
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
            return box.Items.Where(i => i.Free).Select(i => i.Message).ToList();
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

    private static bool DueLocked(Box box) => box.PingArmed && box.Items.Exists(i => i.Message.Ping && i.Free && !i.ToBeTyped);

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
