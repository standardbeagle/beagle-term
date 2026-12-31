using System.Collections.Concurrent;
using System.Collections.Immutable;
using BeagleTerm.Agents;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The daemon-owned prompt queue for agent chats (design §6.1, D2): what a user types while the agent is
/// mid-turn waits here, and the daemon — never a window — decides when it goes.
///
/// <para>
/// <b>Draining.</b> Exactly one item goes after a turn ends <c>done</c>. The queue PAUSES (and stays paused
/// until the user resumes it) on Stop, a failed turn, a permission question, the agent's exit, a restart, and
/// a resume that fell back to a fresh conversation — the user decides whether the queued work still makes
/// sense. A pause applies only to a queue with something in it; an emptied queue forgets its pause. A
/// pending shutdown or upgrade plan (<see cref="UpgradeHolds"/>) HOLDS the queue at turn end without pausing
/// it: the plan is checked again every <see cref="UpgradeRecheck"/> and the queue drains when it is gone, so a
/// busy queue never starves an upgrade. A detached chat keeps draining; the agent is the daemon's.
/// </para>
/// <para>
/// <b>Interrupt &amp; send.</b> The item goes to the front, the agent is asked to cancel, and the item is sent
/// once the daemon sees that turn END (cancelled, or done if it finished first). No end within
/// <see cref="InterruptTimeout"/>: the item stays queued at the front and the queue pauses. With no turn
/// running it is sent at once.
/// </para>
/// <para>
/// <b>Durability.</b> An item is recorded <c>dispatching</c> on disk BEFORE the prompt is written to the
/// agent, and leaves the file once the agent took it. So an item found <c>dispatching</c> by the next daemon
/// may or may not have been delivered: it becomes <c>uncertain</c>, offered Resend and Discard, never replayed.
/// A queue file that is behind, or whose former id still has one, is written again (<c>ChatQueueService.Saving</c>); until
/// then nothing is sent, moved to a thread or handed to the next daemon by it. One that could not be read at start is read
    /// later, and not written before that (<c>ChatQueueService.LateRead</c>).
/// A queue read back at start is paused (<see cref="ChatQueuePauses.Restored"/>) until a restart of its chat
/// adopts it (<see cref="AdoptAsync"/>) with a proven <c>session/load</c>; one that was stopped stays paused then too.
/// </para>
/// <para>
/// Every operation on one chat runs under that chat's async gate, in arrival order. Nothing here blocks a
/// thread: the agent's events call in and return at the first await.
/// </para>
/// </summary>
internal sealed partial class ChatQueueService : IDisposable
{
    public const int MaxItems = 50;
    public const int MaxTextChars = 100_000;

    private readonly IChatQueueAgent _agent;
    private readonly ChatQueueStore? _store;
    private readonly Action<string, ChatQueueSnapshot, ChatQueueItem?> _publish;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, ChatState> _chats = new(StringComparer.Ordinal);
    private readonly object _recheckLock = new();
    private ITimer? _recheck;
    private int _disposed;

    /// <param name="publish">Told every change: (chat id, the queue now, the item just handed to the agent or null).</param>
    public ChatQueueService(IChatQueueAgent agent, ChatQueueStore? store,
        Action<string, ChatQueueSnapshot, ChatQueueItem?> publish, TimeProvider? time = null, Action<string>? log = null)
    {
        _agent = agent;
        _store = store;
        _publish = publish;
        _time = time ?? TimeProvider.System;
        _log = log;
    }

    /// <summary>A shutdown or upgrade plan is in force: hold every queue at turn end.</summary>
    public Func<bool> UpgradeHolds { get; set; } = static () => false;

    /// <summary>
    /// Why one chat's queue may not send anything now, or null. A <c>/claude</c> chat handed over to a terminal (D8)
    /// answers <see cref="ChatQueuePauses.InTerminal"/>: nothing is sent — not even an explicit Send now — until the
    /// chat is back, because its conversation is the terminal's while it is there.
    /// </summary>
    public Func<string, string?> ChatHold { get; set; } = static _ => null;

    public TimeSpan InterruptTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan UpgradeRecheck { get; set; } = TimeSpan.FromSeconds(2);

    private sealed class ChatState(string chatId)
    {
        public string ChatId { get; set; } = chatId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<ChatQueueItem> Items { get; } = [];
        /// <summary>The threads this chat started, oldest first. Under the same lock as <see cref="Items"/>.</summary>
        public List<ChatThread> Threads { get; } = [];
        public string? Paused
        {
            get => _paused;
            set => (_paused, PausedBefore) = (value, null);
        }
        private string? _paused;
        /// <summary>What it was paused for when a failed save (<see cref="ChatQueuePauses.NotSaved"/>) took that place, and is again after it.</summary>
        public string? PausedBefore { get; set; }
        /// <summary>
        /// Why the queue waits for the user, whatever is shown over it meanwhile (a hold, an agent that ended); null while it
        /// runs. Kept on disk: neither a restart nor a live upgrade makes a queue go on that the user stopped.
        /// </summary>
        public string? Stopped
        {
            get => _stopped;
            set
            {
                _stopped = value;
                if (value is not (ChatQueuePauses.SignedOut or ChatQueuePauses.LimitReached)) Refused = null;
            }
        }
        private string? _stopped;
        /// <summary>What a queue stopped by a refusal waits for (<c>ChatQueueService.Refusals</c>); null for every other one.</summary>
        public ChatRefusalWait? Refused { get; set; }
        public ITimer? LimitTimer { get; set; }
        /// <summary>A queue the user stopped sends what was refused all the same, as soon as the chat can take it, and nothing else.</summary>
        public bool RefusedGoes { get; set; }
        /// <summary><see cref="Lasting"/> as it is on disk.</summary>
        public string? StoppedOnDisk { get; set; }
        /// <summary>A prompt that is only waiting for its save goes by itself; one that failed to be saved for another reason does not.</summary>
        public string? Lasting => Stopped
            ?? (Paused == ChatQueuePauses.NotSaved && !SendWhenSaved && PausedBefore is null ? ChatQueuePauses.NotSaved : null);
        public bool HeldForUpgrade { get; set; }
        public string? InterruptItemId { get; set; }
        public ITimer? InterruptTimer { get; set; }
        /// <summary>The last turn ordinal seen ending. An idle at or below it ended no turn (a resumed load's).</summary>
        public long LastCompletedOrdinal { get; set; }
        /// <summary>A file is on disk for this queue.</summary>
        public bool Persisted { get; set; }
        /// <summary>What is on disk is not this queue: a write failed, or a file under a former id is still there. Written again.</summary>
        public bool Unsaved { get; set; }
        public bool ThreadsUnsaved { get; set; }
        /// <summary>The prompts a restart would bring back, by id. Under the lock of <see cref="Items"/>.</summary>
        public Dictionary<string, string> OnDisk { get; } = new(StringComparer.Ordinal);
        /// <summary>
        /// Ids this queue, and its thread list, had before a restart of the chat. Their files stay until this one is written, and
        /// go before anything is sent. Replaced whole: other chats read them without the gate.
        /// </summary>
        public ImmutableList<string> OldQueueIds { get; set; } = [];
        public ImmutableList<string> OldThreadIds { get; set; } = [];
        /// <summary>Those of <see cref="OldQueueIds"/> whose file is not read yet: a copy of this queue, or another chat's (<c>ChatQueueService.Copies</c>).</summary>
        public ImmutableList<string> UnprovenIds { get; set; } = [];
        /// <summary>Paused only because a prompt due to be sent could not be recorded first: it goes once that is on disk.</summary>
        public bool SendWhenSaved { get; set; }
        /// <summary>
        /// The user said to send without the record on disk, which a full disk or a held file refuses. Until a save works again.
        /// </summary>
        public bool SendUnsaved { get; set; }
        /// <summary>The prompt that waits only for the save: what "Send anyway" sends.</summary>
        public string? WaitsForSave { get; set; }
        /// <summary>Why the last save failed, in fixed words for the user.</summary>
        public string? SaveProblem { get; set; }
        public ITimer? SaveRetry { get; set; }
        public int SaveRetries { get; set; }
        public bool Forgotten { get; set; }
        /// <summary>A question about one of its messages is open (<c>ChatQueueService.Judge</c>).</summary>
        public volatile bool Judging;
    }

    // ---- reads ----------------------------------------------------------------------------------------

    /// <summary>The queue as it stands, for <c>*.attached</c>. Empty for a chat with none.</summary>
    public ChatQueueSnapshot Snapshot(string chatId)
    {
        if (!_chats.TryGetValue(chatId, out var st) || st.Forgotten) return ChatQueueSnapshot.Empty with { Judge = JudgeWire(chatId) };
        lock (st.Items) return SnapshotOf(st);
    }

    private ChatQueueSnapshot SnapshotOf(ChatState st)
    {
        lock (st.Items)
            return new(st.Items.Select(i => i.ToWire()).ToList(), st.Paused, st.HeldForUpgrade, st.InterruptItemId,
                st.Threads.Where(t => !t.Hidden).Select(t => t.ToWire()).ToList(), st.Threads.Any(t => t.Telling), JudgeWire(st.ChatId),
                NotSaved: st.Unsaved && st.Items.Any(i => !st.OnDisk.TryGetValue(i.Id, out var text) || text != i.Text),
                SaveProblem: st.Unsaved ? st.SaveProblem : null, CanSendUnsaved: CanSendUnsaved(st),
                Refusal: RefusalWire(st));
    }

    // ---- start ----------------------------------------------------------------------------------------

    /// <summary>
    /// Reads the queues a previous daemon left. Every one starts paused, until its chat is back; one that was stopped, or of which nobody
    /// can tell whether a prompt was sent, stays so then. An item it was handing to the agent is <c>uncertain</c>. Returns how many
    /// queues were read.
    /// </summary>
    public int LoadRecovered()
    {
        if (_store is null) return 0;
        var count = 0;
        var queues = _store.LoadAll().Where(q => q.Items.Count > 0).ToList();
        var copies = CopiesIn(queues);
        foreach (var (chatId, items, paused) in queues)
        {
            if (copies.Contains(chatId)) continue;
            var st = new ChatState(chatId) { Persisted = true, Stopped = paused, StoppedOnDisk = paused };
            if (items.Any(i => i.State is ChatQueueStates.Dispatching or ChatQueueStates.Uncertain)) st.Stopped = ChatQueuePauses.MaybeSent;
            st.Refused = RefusedOnDisk(st, chatId);
            st.Paused = st.Stopped ?? ChatQueuePauses.Restored;
            foreach (var item in items)
            {
                if (item.State == ChatQueueStates.Dispatching) item.State = ChatQueueStates.Uncertain;
                // Typed for an earlier daemon's conversation, which this one did not hear.
                item.Judged = true;
                st.Items.Add(item);
                st.OnDisk[item.Id] = item.Text;
                _readInto[item.Id] = st;
            }
            if (!_chats.TryAdd(chatId, st)) continue;
            count++;
            TakeFormerIds(st, chatId, copies);
            ArmLimitLook(st);
        }
        SettleRecoveredMoves();
        ReadThreadLists();
        ArmLateRead();
        return count;
    }

    // ---- facts from the agent -------------------------------------------------------------------------

    /// <summary>
    /// The agent reported idle. <paramref name="completedOrdinal"/> is the turn state's completed count:
    /// an idle that does not raise it ended no turn (the one a resumed <c>session/load</c> announces), and
    /// is ignored. <paramref name="outcome"/> is how that turn ended (<see cref="AgentTurnOutcomes"/>), null
    /// when unknown.
    /// </summary>
    public Task OnTurnEndedAsync(string chatId, long completedOrdinal, string? outcome)
        => WithChat(chatId, create: false, async st =>
        {
            if (completedOrdinal <= st.LastCompletedOrdinal) return;
            st.LastCompletedOrdinal = completedOrdinal;
            if (st.Items.Count == 0) return;

            if (st.InterruptItemId is { } interruptId)
            {
                ClearInterrupt(st);
                if (Find(st, interruptId) is { State: ChatQueueStates.Queued } item)
                {
                    // The turn is over — cancelled as asked, or finished first. Either way the prompt can go.
                    if (outcome is AgentTurnOutcomes.Cancelled or AgentTurnOutcomes.Done)
                        await TryDispatchAsync(st, item, explicitByUser: true);
                    else PauseIfAny(st, outcome == AgentTurnOutcomes.Exited ? ChatQueuePauses.Exited : ChatQueuePauses.Failed);
                    Publish(st);
                    return;
                }
            }

            switch (outcome)
            {
                case AgentTurnOutcomes.Done:
                    await TryDrainAsync(st);
                    break;
                case AgentTurnOutcomes.Cancelled:
                    PauseIfAny(st, ChatQueuePauses.Stopped);
                    break;
                case AgentTurnOutcomes.Exited:
                    PauseIfAny(st, ChatQueuePauses.Exited);
                    break;
                default:
                    // Failed, or an ending nobody could read: the user decides what happens next.
                    PauseIfAny(st, ChatQueuePauses.Failed);
                    break;
            }
            Publish(st);
            JudgeNext(st);
        });

    /// <summary>The agent asked the user a question (a permission prompt).</summary>
    public Task OnPermissionRequestedAsync(string chatId)
        => WithChat(chatId, create: false, st =>
        {
            if (PauseIfAny(st, ChatQueuePauses.Permission)) Publish(st);
            return Task.CompletedTask;
        });

    /// <summary>The user pressed Stop (an abort the queue did not ask for). Ends a pending interrupt too.</summary>
    public Task OnUserStopAsync(string chatId)
        => WithChat(chatId, create: false, st =>
        {
            var changed = ClearInterrupt(st);
            st.RefusedGoes = false;
            changed |= PauseIfAny(st, ChatQueuePauses.Stopped);
            if (changed) Publish(st);
            return Task.CompletedTask;
        });

    /// <summary>The agent process is gone. <paramref name="reason"/> says why, when it is not just an exit (a handover).</summary>
    public Task OnAgentExitedAsync(string chatId, string? reason = null)
        => WithChat(chatId, create: false, st =>
        {
            var changed = ClearInterrupt(st);
            changed |= PauseIfAny(st, reason ?? ChatQueuePauses.Exited, passing: true);
            if (changed) Publish(st);
            return Task.CompletedTask;
        });

    // ---- the user's ops -------------------------------------------------------------------------------

    /// <summary>
    /// One op the user asked for: <c>add</c>, <c>interrupt</c> (Interrupt &amp; send), <c>sendNow</c>,
    /// <c>remove</c>, <c>edit</c>, <c>resume</c>, <c>resend</c>, <c>discard</c>, <c>sendUnsaved</c>, <c>limitWait</c> (<c>on</c>, <c>off</c>), and for threads (<c>ChatQueueService.Threads</c>)
    /// <c>thread</c>, <c>threadUndo</c>, <c>threadBack</c>, <c>threadTell</c>, <c>threadHide</c>, <c>keepHere</c>. Returns the queue after it;
    /// throws <see cref="ChatQueueRefusedException"/> for one that cannot be done.
    /// </summary>
    public async Task<ChatQueueSnapshot> ApplyAsync(string chatId, string op, string? text, string? itemId)
    {
        ChatQueueSnapshot? result = null;
        await WithChat(chatId, create: true, async st =>
        {
            switch (op)
            {
                case "add":
                {
                    var item = NewItem(st, text, interrupt: false);
                    lock (st.Items) st.Items.Add(item);
                    await PersistAsync(st);
                    // A turn that ended as Enter was pressed: the daemon sends it now rather than leave it waiting.
                    await TryDrainAsync(st);
                    break;
                }
                case "interrupt":
                {
                    var item = NewItem(st, text, interrupt: true);
                    InsertAtFront(st, item);
                    await PersistAsync(st);
                    await InterruptAndSendAsync(st, item);
                    break;
                }
                case "sendNow":
                {
                    var item = Require(st, itemId);
                    if (item.State is not (ChatQueueStates.Queued or ChatQueueStates.Uncertain))
                        throw new ChatQueueRefusedException("That prompt is already being sent.");
                    item.State = ChatQueueStates.Queued;
                    item.Interrupt = true;
                    SettleJudging(item);
                    lock (st.Items) st.Items.Remove(item);
                    InsertAtFront(st, item);
                    await PersistAsync(st);
                    await InterruptAndSendAsync(st, item);
                    break;
                }
                case "remove":
                case "discard":
                {
                    var item = Require(st, itemId);
                    if (item.State == ChatQueueStates.Dispatching)
                        throw new ChatQueueRefusedException("That prompt is already being sent.");
                    if (item.State == ChatQueueStates.Moving) EndMove(item);
                    if (st.InterruptItemId == item.Id) ClearInterrupt(st);
                    lock (st.Items) st.Items.Remove(item);
                    await PersistAsync(st);
                    break;
                }
                case "edit":
                {
                    var item = Require(st, itemId);
                    if (item.State != ChatQueueStates.Queued)
                        throw new ChatQueueRefusedException("Only a prompt still waiting in the queue can be edited.");
                    item.Text = ValidText(text);
                    SettleJudging(item);
                    await PersistAsync(st);
                    break;
                }
                case "resend":
                {
                    var item = Require(st, itemId);
                    if (item.State != ChatQueueStates.Uncertain)
                        throw new ChatQueueRefusedException("Only a prompt whose delivery is uncertain can be resent.");
                    item.State = ChatQueueStates.Queued;
                    lock (st.Items) st.Items.Remove(item);
                    InsertAtFront(st, item);
                    await PersistAsync(st);
                    // Sent now when the agent is free (the user asked for it); otherwise next, ahead of the rest.
                    if (!_agent.IsTurnRunning(st.ChatId)) await TryDispatchAsync(st, item, explicitByUser: true);
                    break;
                }
                case "thread":
                    await BeginThreadAsync(st, text, itemId);
                    break;
                case "threadUndo":
                    await UndoThreadAsync(st, itemId);
                    break;
                case "threadBack":
                    await ThreadBackAsync(st, itemId);
                    break;
                case "threadTell":
                    await TellThreadAsync(st, itemId);
                    break;
                case "threadHide":
                    await HideThreadAsync(st, itemId);
                    break;
                case "judgeMode":
                    ChooseJudgeMode(st, text);
                    break;
                case "keepHere":
                    KeepHere(st, itemId);
                    break;
                case "limitWait":
                    await ChooseLimitWaitAsync(st, text);
                    break;
                case "sendUnsaved":
                    await SendUnsavedAsync(st);
                    break;
                case "resume":
                    st.Paused = st.Stopped = null;
                    await TryDrainAsync(st);
                    break;
                default:
                    throw new ChatQueueRefusedException($"Unknown queue operation '{Truncate(op)}'.");
            }
            ResetPauseIfEmpty(st);
            Publish(st);
            result = SnapshotOf(st);
            JudgeNext(st);
        });
        return result ?? ChatQueueSnapshot.Empty;
    }

    /// <summary>
    /// A restart of a recovered chat (<c>adoptQueueOf</c>): the old chat's queue becomes the new one's. With
    /// <paramref name="contextRestored"/> (a proven <c>session/load</c>) a queue that was running drains as normal — at once if the
    /// agent is idle — and one that was stopped stays stopped; otherwise it pauses, because the queued prompts were written for a
    /// conversation the agent no longer has.
    /// </summary>
    public Task AdoptAsync(string newChatId, string oldChatId, bool contextRestored)
        => MoveAsync(newChatId, oldChatId, async st =>
        {
            st.Stopped = contextRestored ? st.Lasting : ChatQueuePauses.FreshSession;
            st.Paused = st.Stopped;
            await PersistMovedAsync(st);
            ResetPauseIfEmpty(st);
            await TryDrainAsync(st);
        });

    /// <summary>
    /// The other way round: the agent that took the queue of <paramref name="oldChatId"/> is about to be stopped for another one, and
    /// the queue waits with the old chat until that is up and adopts it. Whether the user had stopped it goes along.
    /// </summary>
    public Task GiveBackAsync(string oldChatId, string fromChatId)
        => MoveAsync(oldChatId, fromChatId, async st =>
        {
            st.Stopped = st.Lasting;
            st.Paused = ChatQueuePauses.Exited;
            await PersistMovedAsync(st);
            ResetPauseIfEmpty(st);
        });

    private async Task PersistMovedAsync(ChatState st)
    {
        await PersistAsync(st);
        if (!st.OldThreadIds.IsEmpty) await PersistThreadsAsync(st);
    }

    /// <summary>Makes the queue of one chat another's. <paramref name="settle"/> says what it does there, under its gate, and saves it.</summary>
    private async Task MoveAsync(string newChatId, string oldChatId, Func<ChatState, Task> settle)
    {
        if (newChatId == oldChatId) return;
        FollowThread(oldChatId, newChatId);
        // A queue that could not be read yet moves too, empty: its prompts come to the new chat (ChatQueueService.LateRead).
        ChatState? old;
        if (_store?.IsUnread(oldChatId) == true || ThreadStore?.IsUnread(oldChatId) == true) old = _chats.GetOrAdd(oldChatId, id => new ChatState(id));
        else if (!_chats.TryGetValue(oldChatId, out old)) return;
        await old.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (old.Forgotten || old.ChatId != oldChatId) return;
            if (old.Items.Count == 0 && old.Threads.Count == 0 && old.OldQueueIds.IsEmpty && _store?.IsUnread(oldChatId) != true
                && ThreadStore?.IsUnread(oldChatId) != true) return;
            if (!_chats.TryAdd(newChatId, old)) return; // the new chat already has a queue: leave both alone
            // Listed before the old id is free: a close of the old chat must find who still needs its files.
            var hadThisId = old.OldQueueIds.Contains(newChatId); // its own again, with the file that is still there
            old.OldQueueIds = old.OldQueueIds.Remove(newChatId).Add(oldChatId);
            if (old.Threads.Count > 0 || old.ThreadsUnsaved || ThreadStore?.IsUnread(oldChatId) == true) old.OldThreadIds = old.OldThreadIds.Remove(newChatId).Add(oldChatId);
            _chats.TryRemove(new KeyValuePair<string, ChatState>(oldChatId, old));
            ClearInterrupt(old);
            // A thread being started names the old chat: its message waits here again.
            EndMoves(old);
            old.ChatId = newChatId;
            old.LastCompletedOrdinal = 0;
            old.HeldForUpgrade = false;
            old.Persisted = hadThisId;
            await settle(old);
            await RecordStopAsync(old);
            Publish(old);
        }
        finally { old.Gate.Release(); }
    }

    /// <summary>
    /// The chat's agent came across a live upgrade still running (a <c>/claude</c> process the PTY host kept): the
    /// queue read back at start was paused only for the restart, which this chat did not have, so it drains again. One that waits for
    /// the user (<see cref="LoadRecovered"/>) goes on waiting.
    /// </summary>
    public Task ContinueAfterHandoverAsync(string chatId)
        => WithChat(chatId, create: false, async st =>
        {
            if (st.Paused != ChatQueuePauses.Restored) return;
            st.Paused = null;
            await TryDrainAsync(st);
            Publish(st);
        });

    /// <summary>
    /// Runs <paramref name="hold"/> under the chat's gate when its queue is empty: no prompt of the queue is on its way
    /// to the agent then, and none follows once <see cref="ChatHold"/> answers.
    /// </summary>
    public async Task<bool> TryHoldEmptyAsync(string chatId, Func<bool> hold)
    {
        var held = false;
        await WithChat(chatId, create: true, st =>
        {
            bool empty;
            lock (st.Items) empty = st.Items.Count == 0;
            // Nobody knows yet what a file that could not be read lists.
            if (_store is not null && (_store.IsUnread(st.ChatId) || st.OldQueueIds.Any(_store.IsUnread))) empty = false;
            held = empty && hold();
            return Task.CompletedTask;
        });
        return held;
    }

    /// <summary>What waits, if anything does, waits for <paramref name="reason"/>.</summary>
    public Task HoldAsync(string chatId, string reason) => HoldAsync(chatId, () => reason);

    /// <summary>As above, with the reason read under the chat's gate: null when nothing holds the chat by then.</summary>
    public Task HoldAsync(string chatId, Func<string?> why)
        => WithChat(chatId, create: false, st =>
        {
            if (why() is not { } reason) return Task.CompletedTask;
            st.Paused = null;
            PauseIfAny(st, reason, passing: true);
            Publish(st);
            return Task.CompletedTask;
        });

    /// <summary>The chat's agent was started again under the same id and is ready: its turns count from nothing.</summary>
    public async Task RestartedAsync(string chatId)
    {
        RestartedThread(chatId);
        await WithChat(chatId, create: false, async st =>
        {
            st.LastCompletedOrdinal = 0;
            if (st.Paused is ChatQueuePauses.Resting or ChatQueuePauses.WakeFailed or ChatQueuePauses.WakeUnsure) st.Paused = st.Stopped;
            await TryDrainAsync(st);
            Publish(st);
        });
    }

    /// <summary>Whether a prompt waits in the chat's queue.</summary>
    public bool HasQueued(string chatId)
    {
        if (!_chats.TryGetValue(chatId, out var st) || st.Forgotten) return false;
        lock (st.Items) return st.Items.Any(i => i.State == ChatQueueStates.Queued);
    }

    /// <summary>
    /// A hold (<see cref="ChatHold"/>) ended without the chat moving — a handover that did not happen: a queue paused only
    /// for it drains again; any other pause stays the user's to resume.
    /// </summary>
    public Task ReleaseHoldAsync(string chatId, string reason)
        => WithChat(chatId, create: false, async st =>
        {
            if (st.Paused != reason) return;
            st.Paused = st.Stopped;
            await TryDrainAsync(st);
            Publish(st);
        });

    /// <summary>Whether a queue with anything in it, or a thread, is kept for <paramref name="chatId"/>.</summary>
    public bool Has(string chatId) => _chats.TryGetValue(chatId, out var st) && !st.Forgotten && (st.Items.Count > 0 || st.Threads.Count > 0);

    /// <summary>The same, or a file that could not be read yet and may list prompts.</summary>
    public bool MayHave(string chatId) => Has(chatId) || _store?.IsUnread(chatId) == true || ThreadStore?.IsUnread(chatId) == true
        || (_chats.TryGetValue(chatId, out var st) && !st.Forgotten && !st.OldQueueIds.IsEmpty);

    /// <summary>The user closed the chat: its queue and its file go.</summary>
    public async Task ForgetAsync(string chatId, CancellationToken ct = default)
    {
        ChatState? st;
        // Its file may be being read just now: under the gate, or the prompts would be written again after the delete.
        if (_store?.IsUnread(chatId) == true) st = _chats.GetOrAdd(chatId, id => new ChatState(id));
        else if (!_chats.TryGetValue(chatId, out st))
        {
            // No queue in memory, but a file a crashed write left is still the user's to end with the chat.
            await DeleteFilesAsync(null, [chatId], [chatId], ct).ConfigureAwait(false);
            return;
        }
        await st.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Adopted by a restart while this waited (the recovered chat's close lands just after the restart took
            // its queue): the queue is the new chat's now, and the old id has nothing left to forget.
            if (st.Forgotten || st.ChatId != chatId) return;
            ClearInterrupt(st);
            EndMoves(st);
            st.Forgotten = true;
            st.SaveRetry?.Dispose();
            st.LimitTimer?.Dispose();
            // Listed until its files are gone or due to go: a chat that takes one of these ids writes its own file only then.
            // One that may be another chat's stays.
            try { await DeleteFilesAsync(st, st.OldQueueIds.RemoveRange(st.UnprovenIds).Add(chatId), st.OldThreadIds.Add(chatId), ct).ConfigureAwait(false); }
            finally { _chats.TryRemove(new KeyValuePair<string, ChatState>(chatId, st)); }
        }
        finally { st.Gate.Release(); }
    }

    // ---- decisions ------------------------------------------------------------------------------------

    private async Task InterruptAndSendAsync(ChatState st, ChatQueueItem item)
    {
        if (!_agent.IsTurnRunning(st.ChatId))
        {
            await TryDispatchAsync(st, item, explicitByUser: true);
            return;
        }
        if (st.InterruptItemId is not null) return; // already interrupting: this one goes right after it
        st.InterruptItemId = item.Id;
        var chatId = st.ChatId;
        var itemId = item.Id;
        st.InterruptTimer = _time.CreateTimer(_ => Fire(() => OnInterruptTimedOutAsync(chatId, itemId)),
            null, InterruptTimeout, Timeout.InfiniteTimeSpan);
        try { _agent.Interrupt(st.ChatId); }
        catch (Exception ex) { _log?.Invoke($"[queue] interrupt not sent: {ex.GetType().Name}"); }
    }

    private Task OnInterruptTimedOutAsync(string chatId, string itemId)
        => WithChat(chatId, create: false, st =>
        {
            if (st.InterruptItemId != itemId) return Task.CompletedTask;
            ClearInterrupt(st);
            PauseIfAny(st, ChatQueuePauses.InterruptTimedOut);
            Publish(st);
            return Task.CompletedTask;
        });

    /// <summary>Sends the first queued item when nothing stands in the way.</summary>
    private async Task TryDrainAsync(ChatState st)
    {
        if (st.InterruptItemId is not null) return;
        var refused = st.RefusedGoes ? FirstRefused(st) : null;
        st.RefusedGoes = refused is not null;
        if (refused is not null ? !_agent.IsReady(st.ChatId) : st.Paused is not null) return;
        var next = refused;
        if (next is null) lock (st.Items) next = st.Items.FirstOrDefault(i => i.State == ChatQueueStates.Queued);
        if (next is null) return;
        if (_agent.IsTurnRunning(st.ChatId)) return;
        if (_agent.HasPendingQuestion(st.ChatId))
        {
            PauseIfAny(st, ChatQueuePauses.Permission);
            return;
        }
        await TryDispatchAsync(st, next, explicitByUser: refused is not null);
    }

    /// <summary>
    /// Hands one item to the agent: <c>dispatching</c> on disk first, then the turn. An explicit send (Send
    /// now, Interrupt &amp; send, Resend) ignores a pause; nothing ignores a pending upgrade.
    /// </summary>
    private async Task TryDispatchAsync(ChatState st, ChatQueueItem item, bool explicitByUser)
    {
        if (ChatHold(st.ChatId) is { } hold)
        {
            PauseIfAny(st, hold, passing: true);
            return;
        }
        if (!explicitByUser && st.Paused is not null) return;
        if (UpgradeHolds() || _writesHeld)
        {
            st.HeldForUpgrade = true;
            ArmUpgradeRecheck();
            return;
        }
        st.HeldForUpgrade = false;

        item.State = ChatQueueStates.Dispatching;
        var saved = await PersistAsync(st);
        if (!saved && _writesHeld)
        {
            item.State = ChatQueueStates.Queued;
            st.HeldForUpgrade = true;
            ArmUpgradeRecheck();
            return;
        }
        if (!saved && !st.SendUnsaved)
        {
            item.State = ChatQueueStates.Queued;
            st.WaitsForSave = item.Id;
            // A queue the user stopped stays stopped once it is saved.
            st.SendWhenSaved = st.Paused is null || (st.SendWhenSaved && st.Paused == ChatQueuePauses.NotSaved);
            PauseIfAny(st, ChatQueuePauses.NotSaved);
            return;
        }

        var accepted = false;
        // Only the agent reads the notes: the item, and so what the user sees as sent, is what they typed.
        var (prompt, told) = WithThreadNotes(st, item.Text);
        try
        {
            _agent.StartTurn(st.ChatId, prompt, () =>
            {
                accepted = true;
                item.State = ChatQueueStates.Delivered;
                lock (st.Items) st.Items.Remove(item);
                if (item.Suggested is not null) JudgeCounts?.Add(ThreadJudgeCounts.Ignored);
                _agent.Sent(st.ChatId, item.Text);
                MarkTold(st, told);
                ResetPauseIfEmpty(st);
                Publish(st, sent: item);
            });
        }
        catch (Exception ex) when (!accepted)
        {
            item.State = ChatQueueStates.Queued;
            // A turn someone else started just now: the item waits for that turn's end. Anything else means
            // there is no agent to take it.
            if (!_agent.IsTurnRunning(st.ChatId))
            {
                _log?.Invoke($"[queue] dispatch refused for {st.ChatId}: {ex.GetType().Name}");
                PauseIfAny(st, ChatQueuePauses.Exited);
            }
            await PersistAsync(st);
            return;
        }
        catch (Exception ex)
        {
            // Thrown after the agent took the prompt: it is delivered, whatever failed behind it.
            _log?.Invoke($"[queue] after dispatch for {st.ChatId}: {ex.GetType().Name}");
        }
        // The queue's file has the message until the chat's record does: a crash in between loses it from neither.
        await ChatRecord.IsSavedAsync(st.ChatId, _agent.SavedAsync(st.ChatId));
        await PersistAsync(st);
        if (told.Count > 0) await PersistThreadsAsync(st);
    }

    // ---- upgrade hold ---------------------------------------------------------------------------------

    private void ArmUpgradeRecheck()
    {
        lock (_recheckLock)
        {
            if (_recheck is not null || Volatile.Read(ref _disposed) == 1) return;
            _recheck = _time.CreateTimer(_ => Fire(RecheckHeldAsync), null, UpgradeRecheck, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The plan is checked again; when it is gone, every held queue drains as its turn end would have.</summary>
    private async Task RecheckHeldAsync()
    {
        lock (_recheckLock)
        {
            _recheck?.Dispose();
            _recheck = null;
        }
        if (UpgradeHolds() || _writesHeld)
        {
            if (_chats.Values.Any(c => c.HeldForUpgrade)) ArmUpgradeRecheck();
            return;
        }
        foreach (var chatId in _chats.Where(kv => kv.Value.HeldForUpgrade).Select(kv => kv.Key).ToList())
        {
            await WithChat(chatId, create: false, async st =>
            {
                if (!st.HeldForUpgrade) return;
                st.HeldForUpgrade = false;
                await TryDrainAsync(st);
                Publish(st);
            });
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    private async Task WithChat(string chatId, bool create, Func<ChatState, Task> body)
    {
        ChatState? st;
        while (true)
        {
            st = create ? _chats.GetOrAdd(chatId, id => new ChatState(id)) : _chats.GetValueOrDefault(chatId);
            if (st is null) return;
            await st.Gate.WaitAsync().ConfigureAwait(false);
            // Adopted or forgotten while this waited: the state now answers to another id, or to none.
            if (!st.Forgotten && st.ChatId == chatId) break;
            st.Gate.Release();
            if (!create) return;
        }
        try
        {
            await body(st).ConfigureAwait(false);
            await RecordStopAsync(st).ConfigureAwait(false);
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>Runs an event's work, logging what it throws: an agent event or a timer must never fault.</summary>
    private void Fire(Func<Task> work)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        _ = Run();
        async Task Run()
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { _log?.Invoke($"[queue] {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    /// <summary>For the agent's events: fire and forget, in arrival order (each enters its chat's gate in turn).</summary>
    public void Post(Func<ChatQueueService, Task> work) => Fire(() => work(this));

    private ChatQueueItem NewItem(ChatState st, string? text, bool interrupt)
    {
        var valid = ValidText(text);
        lock (st.Items)
            if (st.Items.Count >= MaxItems)
                throw new ChatQueueRefusedException($"The queue is full ({MaxItems} prompts).");
        return new ChatQueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Text = valid,
            CreatedAt = _time.GetUtcNow(),
            Interrupt = interrupt,
        };
    }

    private static string ValidText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ChatQueueRefusedException("A queued prompt cannot be empty.");
        if (text.Length > MaxTextChars) throw new ChatQueueRefusedException($"A queued prompt is limited to {MaxTextChars} characters.");
        return text;
    }

    private static ChatQueueItem? Find(ChatState st, string id)
    {
        lock (st.Items) return st.Items.FirstOrDefault(i => i.Id == id);
    }

    private static ChatQueueItem Require(ChatState st, string? id)
        => (id is null ? null : Find(st, id)) ?? throw new ChatQueueRefusedException("That prompt is no longer in the queue.");

    /// <summary>To the front, but behind an interrupt already on its way: the user's order of asking is kept.</summary>
    private static void InsertAtFront(ChatState st, ChatQueueItem item)
    {
        lock (st.Items)
        {
            var at = st.InterruptItemId is { } pending && st.Items.FindIndex(i => i.Id == pending) is var p and >= 0 ? p + 1 : 0;
            st.Items.Insert(at, item);
        }
    }

    /// <param name="passing">It holds the chat only until that ends by itself, whatever its words are: the user stopped nothing.</param>
    private bool PauseIfAny(ChatState st, string reason, bool passing = false)
    {
        if (st.Items.Count == 0) return false;
        // What ends while this daemon takes its agents down was not ended by the user.
        if (!_stopping && !passing && reason is not (ChatQueuePauses.NotSaved or ChatQueuePauses.Exited)) st.Stopped = reason;
        if (st.Paused == reason) return false;
        var before = reason == ChatQueuePauses.NotSaved ? st.Paused : null;
        st.Paused = reason;
        st.PausedBefore = before;
        return true;
    }

    private static void ResetPauseIfEmpty(ChatState st)
    {
        if (st.Items.Count > 0) return;
        st.Paused = st.Stopped = null;
        st.HeldForUpgrade = false;
    }

    private static bool ClearInterrupt(ChatState st)
    {
        if (st.InterruptItemId is null) return false;
        st.InterruptTimer?.Dispose();
        st.InterruptTimer = null;
        st.InterruptItemId = null;
        return true;
    }

    private void Publish(ChatState st, ChatQueueItem? sent = null)
    {
        try { _publish(st.ChatId, SnapshotOf(st), sent); }
        catch (Exception ex) { _log?.Invoke($"[queue] publish failed: {ex.GetType().Name}"); }
    }

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 40 ? s : s[..40];

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _judging.Cancel();
        lock (_recheckLock) { _recheck?.Dispose(); _recheck = null; }
        lock (_lateReadLock) { _lateRead?.Dispose(); _lateRead = null; }
        lock (_deletes) { _deleteRetry?.Dispose(); _deleteRetry = null; }
        foreach (var st in _chats.Values)
        {
            st.InterruptTimer?.Dispose();
            st.SaveRetry?.Dispose();
            st.LimitTimer?.Dispose();
            lock (st.Items) foreach (var item in st.Items) item.MoveTimer?.Dispose();
        }
    }
}
