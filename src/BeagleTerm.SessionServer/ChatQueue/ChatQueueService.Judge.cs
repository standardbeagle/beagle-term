namespace BeagleTerm.SessionServer;

/// <summary>
/// Marking the waiting messages that look like separate work (docs/design/chat-threads.md §3).
///
/// <para>
/// A message is judged while it waits for a turn to end, in the order they were typed, one at a time per chat. The question
/// is asked outside the chat's gate and nothing waits for it: a message whose turn comes first is sent, and the answer that
/// comes after it is dropped. An answer only ever puts a mark on a message that still waits, unchanged; the user starts the
/// thread or not. So the judge can neither lose, delay, reorder nor repeat a message.
/// </para>
/// </summary>
internal sealed partial class ChatQueueService
{
    private readonly CancellationTokenSource _judging = new();
    private volatile ThreadJudge? _judge;

    /// <summary>Who marks messages; null: nobody does. Set once the daemon has found a model.</summary>
    public ThreadJudge? Judge
    {
        get => _judge;
        set => _judge = value;
    }

    /// <summary>Where what the user makes of the marks is counted.</summary>
    public ThreadJudgeCounts? JudgeCounts { get; set; }

    /// <summary>What the chat's project does with a message that looks separate (<see cref="ThreadJudgeModes"/>).</summary>
    public Func<string, string> JudgeModeOf { get; set; } = static _ => ThreadJudgeModes.Ask;

    /// <summary>Remembers the choice for the chat's project; false when there is none to remember it for.</summary>
    public Func<string, string, bool> SetJudgeMode { get; set; } = static (_, _) => false;

    private Dictionary<string, object?>? JudgeWire(string chatId) => _judge is not { } judge ? null : new()
    {
        ["mode"] = JudgeModeOf(chatId),
        ["restsUntil"] = judge.RestsUntil?.ToUnixTimeMilliseconds(),
    };

    /// <summary>
    /// Tells the windows what the judge does for a chat they have heard nothing of yet: one just started, or running since
    /// before the judge was found. In the background, since finding the chat's project can start git. A chat with no queue gets
    /// none made for this: a restart could then not take over the queue it is owed (<see cref="AdoptAsync"/>).
    /// </summary>
    public void AnnounceJudge(string chatId)
    {
        if (_judge is null) return;
        Fire(() => Task.Run(async () =>
        {
            if (!_chats.ContainsKey(chatId)) _publish(chatId, Snapshot(chatId), null);
            // Also where a queue began meanwhile: what was just sent may be older than what it said.
            await WithChat(chatId, create: false, st => { Publish(st); return Task.CompletedTask; });
        }));
    }

    /// <summary>The <c>judgeMode</c> op. Off takes the marks away too; a question still open is answered for nobody.</summary>
    private void ChooseJudgeMode(ChatState st, string? mode)
    {
        if (!ThreadJudgeModes.IsMode(mode)) throw new ChatQueueRefusedException("Choose ask, auto or off.");
        if (!SetJudgeMode(st.ChatId, mode!)) throw new ChatQueueRefusedException("This choice could not be kept for the project.");
        if (mode != ThreadJudgeModes.Off) return;
        lock (st.Items)
            foreach (var item in st.Items.Where(i => i.State == ChatQueueStates.Queued)) SettleJudging(item);
    }

    /// <summary>A move nobody asked for did not work out: the message waits here in its place, marked, and nothing pauses.</summary>
    private async Task ReturnAutoAsync(ChatState st, ChatQueueItem item, string title)
    {
        item.AutoTitle = null;
        await ReturnAsync(st, item, reason: null);
        item.Suggested = title;
        Publish(st);
        await TryDrainAsync(st);
    }

    /// <summary>Asks about the first message nothing is known of, if one waits for a turn and no question is open. Under the chat's gate.</summary>
    private void JudgeNext(ChatState st)
    {
        if (_judge is not { Available: true } judge || ThreadHost is not { } host || st.Judging || Volatile.Read(ref _disposed) == 1) return;
        if (JudgeModeOf(st.ChatId) == ThreadJudgeModes.Off) return;
        if (!_agent.IsTurnRunning(st.ChatId)) return; // not waiting for a turn: about to be sent, or paused for the user
        while (true)
        {
            ChatQueueItem? item;
            var recent = _agent.RecentOf(st.ChatId);
            lock (st.Items)
            {
                item = st.Items.FirstOrDefault(i => i is { State: ChatQueueStates.Queued, Judged: false });
                if (item is null) return;
                // What waits ahead of it, to be sent here, is part of the conversation it was typed in.
                foreach (var ahead in st.Items.TakeWhile(i => i != item))
                    if (ahead is { State: ChatQueueStates.Queued, Suggested: null }) recent = recent.WithMessage(ahead.Text);
            }
            if (item.Interrupt || _agent.HasPendingQuestion(st.ChatId) || ThreadJudge.Stays(item.Text, recent))
            {
                item.Judged = true;
                continue;
            }
            st.Judging = true;
            var question = item.Question = new object();
            var (chatId, text) = (st.ChatId, item.Text);
            Fire(() => AskJudgeAsync(judge, host, st, chatId, item, question, text, recent));
            return;
        }
    }

    /// <summary>
    /// A short title when <paramref name="draft"/>, still in the composer, looks like separate work; null for anything else,
    /// also where nothing is judged. Only a question: the queue is not changed and none is made, nothing is counted, and what
    /// the user sends is judged as if it had never been asked.
    /// </summary>
    public async Task<string?> DraftTitleAsync(string chatId, string draft, CancellationToken ct)
    {
        if (_judge is not { Available: true } judge || ThreadHost is not { } host) return null;
        var recent = _agent.RecentOf(chatId);
        if (_chats.TryGetValue(chatId, out var st))
            lock (st.Items)
                foreach (var ahead in st.Items)
                    if (ahead is { State: ChatQueueStates.Queued, Suggested: null }) recent = recent.WithMessage(ahead.Text);
        if (_agent.HasPendingQuestion(chatId) || ThreadJudge.Stays(draft, recent)) return null;
        if (JudgeModeOf(chatId) == ThreadJudgeModes.Off || !await host.CanCreateAsync(chatId).ConfigureAwait(false)) return null;
        return await judge.AskAsync(draft, recent, ct).ConfigureAwait(false) is { To: ThreadJudgement.New, Title: { } title } ? title : null;
    }

    private async Task AskJudgeAsync(ThreadJudge judge, IChatThreadHost host, ChatState st, string chatId, ChatQueueItem item, object question,
        string text, ChatRecent recent)
    {
        ThreadJudgement? answer = null;
        try
        {
            // Nothing is offered where no thread could be started.
            if (await host.CanCreateAsync(chatId).ConfigureAwait(false))
                answer = await judge.AskAsync(text, recent, _judging.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; } // the daemon is stopping
        catch (Exception ex) { _log?.Invoke($"[queue] judging for {chatId}: {ex.GetType().Name}"); }
#if STATEWALK_SEAMS
        StatewalkSeams.At("chat.judge.answered");
#endif
        // The state itself, not its id: a restart may have moved the queue to another chat meanwhile.
        await st.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (st.Forgotten) return;
            var rests = judge.RestsUntil is not null;
            try
            {
                bool waits;
                lock (st.Items)
                    waits = item.State == ChatQueueStates.Queued && ReferenceEquals(item.Question, question) && st.Items.Contains(item);
                if (waits)
                {
                    item.Question = null;
                    item.Judged = true;
                    item.JudgedStays = answer is { To: not ThreadJudgement.New };
                    if (answer is not null) JudgeCounts?.Add(ThreadJudgeCounts.Judged);
                    // The mode as it is now: it may have changed while the question was open, from another chat too.
                    var mode = JudgeModeOf(st.ChatId);
                    if (answer is { To: ThreadJudgement.New, Title: { } title } && mode != ThreadJudgeModes.Off)
                    {
                        if (mode == ThreadJudgeModes.Auto && st.InterruptItemId != item.Id)
                        {
                            item.AutoTitle = title;
                            JudgeCounts?.Add(ThreadJudgeCounts.Moved);
                            await BeginThreadAsync(st, text: null, item.Id);
                            if (item.State != ChatQueueStates.Moving) item.AutoTitle = null; // could not be saved
                        }
                        else
                        {
                            item.Suggested = title;
                            JudgeCounts?.Add(ThreadJudgeCounts.Marked);
                        }
                        Publish(st);
                    }
                }
            }
            finally { st.Judging = false; } // last: IsJudging is read outside the gate, and says the answer is dealt with
            if (rests) Publish(st); // the header says that nothing is judged for a while
            JudgeNext(st);
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>A question about a message of this chat is open, or its answer is not dealt with yet.</summary>
    internal bool IsJudging(string chatId) => _chats.TryGetValue(chatId, out var st) && st.Judging;

    /// <summary>The user said where the message goes: its mark is gone and it is not asked about again.</summary>
    private static void SettleJudging(ChatQueueItem item)
    {
        item.Judged = true;
        item.Question = null;
        item.Suggested = null;
        item.JudgedStays = false;
    }

    /// <summary>The <c>keepHere</c> op: the marked message is to be sent here after all.</summary>
    private void KeepHere(ChatState st, string? itemId)
    {
        var item = Require(st, itemId);
        if (item.Suggested is not null) JudgeCounts?.Add(ThreadJudgeCounts.Kept);
        SettleJudging(item);
    }

    /// <summary>The user starts a thread with the message: what that says of the judge is counted.</summary>
    private void CountMove(ChatQueueItem item)
    {
        if (item.Suggested is not null) JudgeCounts?.Add(ThreadJudgeCounts.Accepted);
        else if (item.JudgedStays) JudgeCounts?.Add(ThreadJudgeCounts.Missed);
        var accepted = item.Suggested is not null || item.AutoTitle is not null;
        SettleJudging(item);
        item.MovedOnMark = accepted;
    }
}
