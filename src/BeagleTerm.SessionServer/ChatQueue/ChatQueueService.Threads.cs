using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Moving one message out of a chat's queue into a thread of its own (docs/design/chat-threads.md).
///
/// <para>
/// <b>The move.</b> The item is marked <see cref="ChatQueueStates.Moving"/> on disk and stays where it is while its folder
/// is made and a window starts the thread's agent. Then, under both chats' gates: it is saved in the thread's queue, taken
/// out of the chat's queue on disk, and only then may the thread send it. So an item still marked moving was never sent,
/// by either chat, and every way the move can stop returns it to its place: a crash, a folder that could not be made, an
/// agent that did not start, a window that went away, Undo.
/// </para>
/// <para>
/// Lock order is chat, then thread. The thread's state is new, so no other operation holds it while waiting for the chat.
/// </para>
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>What makes and stops threads; null on a surface that has none (ACP).</summary>
    public IChatThreadHost? ThreadHost { get; set; }

    public ChatThreadStore? ThreadStore { get; init; }

    /// <summary>Who decides how many threads run at once; null: no limit.</summary>
    public IThreadSlots? Slots { get; set; }

    /// <summary>How long a folder waits for a window to start the thread's agent before the message returns.</summary>
    public TimeSpan ThreadStartTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The <c>thread</c> op, under the chat's gate: marks the item and starts making its folder.</summary>
    private async Task BeginThreadAsync(ChatState st, string? text, string? itemId)
    {
        if (ThreadHost is null) throw new ChatQueueRefusedException("This chat cannot start threads.");
        ChatQueueItem item;
        if (itemId is null)
        {
            item = NewItem(st, text, interrupt: false);
            item.State = ChatQueueStates.Moving;
            lock (st.Items) st.Items.Add(item);
        }
        else
        {
            item = Require(st, itemId);
            if (item.State != ChatQueueStates.Queued || st.InterruptItemId == item.Id)
                throw new ChatQueueRefusedException("Only a prompt still waiting in the queue can start a thread.");
            item.State = ChatQueueStates.Moving;
            CountMove(item);
        }
        if (!await PersistAsync(st))
        {
            item.State = ChatQueueStates.Queued;
            st.SendWhenSaved = false; // asked for in a thread: never sent here by itself
            PauseIfAny(st, ChatQueuePauses.NotSaved);
            return;
        }
        var chatId = st.ChatId;
        var move = item.Move = new object();
        Fire(() => MakePlaceAsync(chatId, item.Id, move));
    }

    /// <summary>Outside the gate: making a worktree of a large repository takes seconds, and the chat must not wait for it.</summary>
    private async Task MakePlaceAsync(string chatId, string itemId, object move)
    {
        if (!await TakeSlotAsync(chatId, itemId, move).ConfigureAwait(false)) return;
        ChatThreadPlace? place = null;
        string? failure = null;
        try { place = await ThreadHost!.CreateAsync(chatId).ConfigureAwait(false); }
        catch (ChatQueueRefusedException ex) { failure = ex.Message; }
        catch (Exception ex)
        {
            _log?.Invoke($"[queue] thread folder for {chatId}: {ex.GetType().Name}: {ex.Message}");
            failure = ChatQueuePauses.ThreadFailed;
        }

        var used = false;
        await WithChat(chatId, create: false, async st =>
        {
            if (Find(st, itemId) is not { } item || !ReferenceEquals(item.Move, move)) return; // undone meanwhile
            if (place is null)
            {
                await ReturnAsync(st, item, failure);
            }
            else
            {
                used = true;
                // The timer first: a snapshot is read without the gate, and whoever sees the folder may count on the timeout.
                item.MoveTimer = _time.CreateTimer(_ => Fire(() => ReleaseThreadAsync(chatId, itemId, place, ChatQueuePauses.ThreadNotStarted)),
                    null, ThreadStartTimeout, Timeout.InfiniteTimeSpan);
                item.Place = place;
            }
            Publish(st);
        });
        if (place is not null && !used) await ThreadHost!.DiscardAsync(place).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the move may go on now. With no room the message keeps its place, says why, and is asked for again by
    /// <see cref="RetryWaitingThreads"/>; Undo sends it here meanwhile. No folder is made for it before it has a slot.
    /// </summary>
    private async Task<bool> TakeSlotAsync(string chatId, string itemId, object move)
    {
        if (Slots is not { } slots) return true;
        var goes = false;
        await WithChat(chatId, create: false, st =>
        {
            if (Find(st, itemId) is not { HasSlot: false } item || !ReferenceEquals(item.Move, move)) return Task.CompletedTask;
            var was = item.SlotWait;
            item.SlotWait = slots.TryTake(item.Id);
            // Nobody asked for this move, so nothing waits for it: the message keeps its place here, with a mark.
            if (item is { SlotWait: not null, AutoTitle: { } title }) return ReturnAutoAsync(st, item, title);
            goes = item.HasSlot = item.SlotWait is null;
            if (item.SlotWait != was) Publish(st);
            return Task.CompletedTask;
        });
        return goes;
    }

    /// <summary>There may be room now: every message that waits for a slot asks again. Whose turn it is, the slots know.</summary>
    public void RetryWaitingThreads()
    {
        foreach (var st in _chats.Values)
        {
            List<(string Id, object Move)> waiting;
            lock (st.Items) waiting = st.Items.Where(i => i is { SlotWait: not null, Move: not null }).Select(i => (i.Id, i.Move!)).ToList();
            foreach (var (id, move) in waiting) Fire(() => MakePlaceAsync(st.ChatId, id, move));
        }
    }

    /// <summary>
    /// A window is starting the thread's agent: its folder, or null when the message is no longer waiting for one (undone,
    /// timed out, or another window was first). The wait for the start has no limit from here, since the agent may have to
    /// queue for room; the caller ends it with <see cref="TakeThreadAsync"/> or <see cref="ReleaseThreadAsync"/>.
    /// </summary>
    public async Task<ChatThreadPlace?> ClaimThreadAsync(string chatId, string itemId)
    {
        ChatThreadPlace? place = null;
        await WithChat(chatId, create: false, st =>
        {
            if (Find(st, itemId) is not { State: ChatQueueStates.Moving, Place: { } ready, Claimed: false } item) return Task.CompletedTask;
            item.Claimed = true;
            item.MoveTimer?.Dispose();
            item.MoveTimer = null;
            place = ready;
            return Task.CompletedTask;
        });
        return place;
    }

    /// <summary>
    /// The thread meant for <paramref name="place"/> did not start: the message goes back to its place.
    /// <paramref name="reason"/> pauses the queue, saying why. Nothing happens when the message was undone since, even if it
    /// is on its way to another folder by now.
    /// </summary>
    public Task ReleaseThreadAsync(string chatId, string itemId, ChatThreadPlace place, string reason)
        => WithChat(chatId, create: false, async st =>
        {
            if (Find(st, itemId) is not { } item || item.Place != place) return;
            await ReturnAsync(st, item, reason);
            Publish(st);
        });

    /// <summary>
    /// The thread's agent runs as <paramref name="threadChatId"/> in <paramref name="place"/>: the message becomes that
    /// chat's first. False when it was undone, or could not be saved, and is in this chat's queue: the thread has nothing
    /// to do.
    /// </summary>
    public async Task<bool> TakeThreadAsync(string chatId, string itemId, ChatThreadPlace place, string threadChatId)
    {
        var moved = false;
        await WithChat(chatId, create: false, async st =>
        {
            if (Find(st, itemId) is not { Claimed: true } item || item.Place != place) return;
            await WithChat(threadChatId, create: true, async thread =>
            {
                var own = new ChatQueueItem { Id = item.Id, Text = item.Text, CreatedAt = item.CreatedAt };
                lock (thread.Items) thread.Items.Insert(0, own);
                if (!await PersistAsync(thread))
                {
                    lock (thread.Items) thread.Items.Remove(own);
                    return;
                }
#if STATEWALK_SEAMS
                StatewalkSeams.At("chat.thread.saved");
#endif
                int at;
                lock (st.Items)
                {
                    at = st.Items.IndexOf(item);
                    st.Items.RemoveAt(at);
                }
                if (!await PersistAsync(st))
                {
                    lock (st.Items) st.Items.Insert(at, item);
                    lock (thread.Items) thread.Items.Remove(own);
                    await PersistAsync(thread);
                    return;
                }
                // The chat has let go of it, on disk: from here it is the thread's, and may be sent.
                moved = true;
                if (item.HasSlot) Slots?.HandOver(item.Id, threadChatId);
                lock (st.Items)
                    st.Threads.Add(new ChatThread(item.Id, item.Text, threadChatId, place.Cwd, place.Branch, place.Uncommitted,
                        item.CreatedAt.ToUnixTimeMilliseconds()) { Root = place.Root, BaseSha = place.BaseSha });
                await PersistThreadsAsync(st);
                await TryDrainAsync(thread);
                Publish(thread);
            });
            if (!moved) await ReturnAsync(st, item, ChatQueuePauses.NotSaved);
            ResetPauseIfEmpty(st);
            Publish(st);
        });
        return moved;
    }

    /// <summary>
    /// "Stop and send here": ends the thread's agent and puts its message at the front of this chat's queue. The thread is
    /// forgotten last, so a failure on the way leaves it listed, with its text, to try again.
    /// </summary>
    private async Task ThreadBackAsync(ChatState st, string? threadId)
    {
        ChatThread? thread;
        lock (st.Items) thread = st.Threads.FirstOrDefault(t => t.Id == threadId);
        if (thread is null || ThreadHost is null) throw new ChatQueueRefusedException("That thread is no longer listed here.");
        await RefuseWithWorkAsync(thread);
        // Its file may list this very message, and others.
        var known = _chats.TryGetValue(thread.ChatId, out var running);
        if (_store is not null && (_store.IsUnread(thread.ChatId) || (known && running!.OldQueueIds.Any(_store.IsUnread))))
            throw new ChatQueueRefusedException("The file with that thread's prompts can't be read yet; another program may be holding it. Try again in a minute.");
        if (running is not null)
            lock (running.Items)
                if (running.Items.Any(i => i.Id != thread.Id))
                    throw new ChatQueueRefusedException("That thread has other prompts waiting. Send or remove them first.");
        var item = NewItem(st, thread.Text, interrupt: false);
        try { await ThreadHost.StopAsync(thread.ChatId).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not ChatQueueRefusedException)
        {
            _log?.Invoke($"[queue] thread {thread.ChatId} not stopped: {ex.GetType().Name}");
            throw new ChatQueueRefusedException("The thread could not be stopped, so nothing was sent here.");
        }
        // Unsent, it is still in the thread's own queue: that copy goes before this one exists.
        var gone = true;
        await WithChat(thread.ChatId, create: false, async own =>
        {
            int removed;
            lock (own.Items) removed = own.Items.RemoveAll(i => i.Id == thread.Id);
            // Asked again after the first removal was not saved: the file still lists it.
            if (removed == 0 && !own.Unsaved) return;
            ResetPauseIfEmpty(own);
            gone = await PersistAsync(own);
            Publish(own);
        });
        if (!gone) throw new ChatQueueRefusedException(ChatQueuePauses.NotSaved);
        InsertAtFront(st, item);
        if (!await PersistAsync(st))
        {
            lock (st.Items) st.Items.Remove(item);
            throw new ChatQueueRefusedException(ChatQueuePauses.NotSaved);
        }
        lock (st.Items) st.Threads.Remove(thread);
        await PersistThreadsAsync(st);
        await TryDrainAsync(st);
    }

    /// <summary>Whether <paramref name="chatId"/> is a thread some chat here started.</summary>
    public bool IsThread(string chatId) => _chats.Values.Any(st =>
    {
        lock (st.Items) return st.Threads.Any(t => t.ChatId == chatId);
    });

    /// <summary>A thread's chat was restarted under another id: the chat that lists it follows.</summary>
    private void FollowThread(string oldChatId, string newChatId)
    {
        foreach (var parent in _chats.Values)
        {
            lock (parent.Items)
            {
                var at = parent.Threads.FindIndex(t => t.ChatId == oldChatId);
                if (at < 0) continue;
                parent.Threads[at] = parent.Threads[at] with { ChatId = newChatId, Turn = 0, Working = false }; // a new process counts its turns from one
            }
            Fire(() => WithChat(parent.ChatId, create: false, async st =>
            {
                await PersistThreadsAsync(st);
                Publish(st);
            }));
        }
    }

    /// <summary>A thread's agent was started again under the same id: its turns count from one again.</summary>
    private void RestartedThread(string chatId) => FollowThread(chatId, chatId);

    /// <summary>The folders of the threads that are listed: each can be written to again, also while its agent is stopped.</summary>
    public IReadOnlyList<string> ThreadFolders()
    {
        var folders = new List<string>();
        foreach (var st in _chats.Values)
            lock (st.Items) folders.AddRange(st.Threads.Where(t => !t.Hidden).Select(t => t.Root).OfType<string>());
        return folders;
    }

    /// <summary>What a thread's branch holds that is not on main, in words for the user; null: nothing.</summary>
    public Func<ChatThread, Task<string?>>? WorkLeft { get; set; }

    /// <summary>The row is what names the thread's branch in the chat: it stays until the work is merged or dropped.</summary>
    private async Task RefuseWithWorkAsync(ChatThread thread)
    {
        if (WorkLeft is { } ask && await ask(thread).ConfigureAwait(false) is { } left) throw new ChatQueueRefusedException(left);
    }

    /// <summary>Takes a thread off the chat's list. Its agent, folder and conversation are not touched.</summary>
    private async Task HideThreadAsync(ChatState st, string? threadId)
    {
        ChatThread? thread;
        lock (st.Items) thread = st.Threads.FirstOrDefault(t => t.Id == threadId);
        if (thread is not null) await RefuseWithWorkAsync(thread);
        lock (st.Items)
        {
            // Claude is still to be told of it: the row goes once that is done.
            var at = st.Threads.FindIndex(t => t.Id == threadId);
            if (at >= 0 && st.Threads[at].Telling) st.Threads[at] = st.Threads[at] with { Hidden = true };
            else if (at >= 0) st.Threads.RemoveAt(at);
        }
        await PersistThreadsAsync(st);
    }

    /// <summary>The Undo of a move that has not happened yet: the message waits in its place again, and is sent here.</summary>
    private async Task UndoThreadAsync(ChatState st, string? itemId)
    {
        var item = Require(st, itemId);
        if (item.State != ChatQueueStates.Moving) throw new ChatQueueRefusedException("That prompt is not starting a thread.");
        if (item.MovedOnMark) JudgeCounts?.Add(ThreadJudgeCounts.Undone);
        await ReturnAsync(st, item, reason: null);
        await TryDrainAsync(st);
    }

    /// <summary>Back to waiting in its place, which it never left. A reason pauses the queue: the user asked for a thread, not for it to be sent here.</summary>
    private async Task ReturnAsync(ChatState st, ChatQueueItem item, string? reason)
    {
        if (reason is not null && item.AutoTitle is { } title)
        {
            await ReturnAutoAsync(st, item, title);
            return;
        }
        item.AutoTitle = null;
        EndMove(item);
        item.State = ChatQueueStates.Queued;
        SettleJudging(item);
        item.MovedOnMark = false;
        if (reason is not null)
        {
            st.SendWhenSaved = false;
            PauseIfAny(st, reason);
        }
        await PersistAsync(st);
    }

    /// <summary>Ends what a move holds: its timer, its slot or its turn for one, and a folder no thread will use.</summary>
    private void EndMove(ChatQueueItem item)
    {
        item.MoveTimer?.Dispose();
        item.MoveTimer = null;
        item.Move = null;
        item.Claimed = false;
        if (item.HasSlot || item.SlotWait is not null) Slots?.Free(item.Id);
        item.HasSlot = false;
        item.SlotWait = null;
        if (item.Place is not { } place) return;
        item.Place = null;
        Fire(() => ThreadHost!.DiscardAsync(place));
    }

    private void EndMoves(ChatState st)
    {
        List<ChatQueueItem> moving;
        lock (st.Items) moving = st.Items.Where(i => i.State == ChatQueueStates.Moving).ToList();
        foreach (var item in moving)
        {
            EndMove(item);
            item.State = ChatQueueStates.Queued;
        }
    }

    /// <summary>
    /// After the queue files are read: a message still marked moving was sent by nobody, so it waits in its chat again, and
    /// a copy a crash left in the thread's queue goes.
    /// </summary>
    private void SettleRecoveredMoves()
    {
        var moving = new HashSet<string>(StringComparer.Ordinal);
        foreach (var st in _chats.Values)
            foreach (var item in st.Items.Where(i => i.State == ChatQueueStates.Moving))
            {
                moving.Add(item.Id);
                item.State = ChatQueueStates.Queued;
                item.Recovered = true;
            }
        foreach (var id in moving) _movingAtStart.TryAdd(id, 0);
        if (moving.Count > 0)
            foreach (var (chatId, st) in _chats)
            {
                if (st.Items.RemoveAll(i => moving.Contains(i.Id) && !i.Recovered) == 0) continue;
                Fire(() => WithChat(chatId, create: false, s => PersistAsync(s)));
            }
        if (ThreadStore is null) return;
        foreach (var (chatId, threads, written) in ThreadStore.LoadAll().Reverse())
        {
            if (OwnerOfCopy(chatId, threads) is { } owner)
            {
                owner.St.OldThreadIds = owner.St.OldThreadIds.Add(chatId);
                owner.St.ThreadsUnsaved = true;
                ArmSaveRetry(owner.St);
                continue;
            }
            var st = _chats.GetOrAdd(chatId, id => new ChatState(id));
            st.Threads.AddRange(threads);
            NoteRead(st, threads, written);
        }
    }
}
