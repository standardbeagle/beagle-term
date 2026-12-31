namespace BeagleTerm.SessionServer;

/// <summary>
/// What comes back from a thread (docs/design/chat-threads.md §3.7). When its turn ends, the chat that started it shows its
/// last message and what it changed. Nothing reaches that chat's agent by itself: "Tell this chat" adds two lines to the
/// user's next message there, and never starts a turn.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>A turn began in <paramref name="chatId"/>. For a thread, what its last turn said is not its result while it works.</summary>
    public Task OnThreadTurnBeganAsync(string chatId)
        => WithParentOfAsync(chatId, (st, at) =>
        {
            var working = _agent.IsTurnRunning(chatId);
            if (st.Threads[at].Working == working) return false;
            st.Threads[at] = st.Threads[at] with { Working = working };
            return true;
        }, persist: false);

    /// <summary>
    /// A turn of <paramref name="chatId"/> ended; <paramref name="message"/> is what the agent said last in it. Nothing for a
    /// chat that is no thread. The changed files are read outside every gate: a large repository takes seconds.
    /// </summary>
    public async Task OnThreadTurnEndedAsync(string chatId, long completedOrdinal, string? outcome, string? message)
    {
        if (ParentOf(chatId) is not { } listed) return;
        ChatThreadChanges? changes = null;
        if (listed.Thread is { Root: { Length: > 0 } root, BaseSha: { Length: > 0 } baseSha } && ThreadHost is { } host)
        {
            try { changes = await host.ChangesAsync(root, baseSha).ConfigureAwait(false); }
            catch (Exception ex) { _log?.Invoke($"[queue] changes of thread {chatId}: {ex.GetType().Name}"); }
        }
        await WithParentOfAsync(chatId, (st, at) =>
        {
            var thread = st.Threads[at];
            // The turn already shown (a later announcement of the same end says less), or an older one read slowly.
            if (completedOrdinal <= thread.Turn) return false;
            st.Threads[at] = thread with
            {
                Turn = completedOrdinal,
                Working = _agent.IsTurnRunning(chatId),
                Result = new ChatThreadResult(outcome, message, changes?.Count, changes?.Names ?? []),
                Told = false,
            };
            return true;
        }, persist: true).ConfigureAwait(false);
    }

    /// <summary>The thread as its chat lists it, for a reader; null when it is not listed.</summary>
    public ChatThread? ThreadOf(string chatId, string threadId)
    {
        if (!_chats.TryGetValue(chatId, out var st)) return null;
        lock (st.Items) return st.Threads.FirstOrDefault(t => t.Id == threadId && !t.Hidden);
    }

    /// <summary>The chat a thread was started from, and the thread as that chat lists it.</summary>
    public (string ChatId, ChatThread Thread)? ParentOf(string threadChatId)
    {
        foreach (var st in _chats.Values)
            lock (st.Items)
                if (st.Threads.FirstOrDefault(t => t.ChatId == threadChatId) is { } thread) return (st.ChatId, thread);
        return null;
    }

    /// <summary>Changes the row of the thread that runs as <paramref name="threadChatId"/>, under its chat's gate.</summary>
    private async Task WithParentOfAsync(string threadChatId, Func<ChatState, int, bool> change, bool persist)
    {
        // Asked again when the row went to another chat while this waited (ChatQueueService.ThreadCopies).
        var found = false;
        for (var tries = 0; !found && tries < 5 && ParentOf(threadChatId) is { } listed; tries++)
            await WithChat(listed.ChatId, create: false, async st =>
            {
                lock (st.Items)
                {
                    var at = st.Threads.FindIndex(t => t.ChatId == threadChatId);
                    found = at >= 0;
                    if (!found || !change(st, at)) return;
                }
                if (persist) await PersistThreadsAsync(st);
                Publish(st);
            }).ConfigureAwait(false);
    }

    /// <summary>"Tell this chat": the thread's result goes with the user's next message here.</summary>
    private async Task TellThreadAsync(ChatState st, string? threadId)
    {
        lock (st.Items)
        {
            var at = st.Threads.FindIndex(t => t.Id == threadId && !t.Hidden);
            if (at < 0) throw new ChatQueueRefusedException("That thread is no longer listed here.");
            if (st.Threads[at].Result is null) throw new ChatQueueRefusedException("That thread has not finished yet.");
            st.Threads[at] = st.Threads[at] with { Telling = true, Told = false };
        }
        await PersistThreadsAsync(st);
    }

    /// <summary>
    /// The results waiting to go with <paramref name="text"/>, as Claude reads them after it, and the threads they are of.
    /// A slash command takes none: the CLI would read them as its arguments.
    /// </summary>
    private static (string Text, List<string> Threads) WithThreadNotes(ChatState st, string text)
    {
        if (text.TrimStart().StartsWith('/')) return (text, []);
        List<ChatThread> telling;
        lock (st.Items) telling = st.Threads.Where(t => t is { Telling: true, Result: not null }).ToList();
        return telling.Count == 0
            ? (text, [])
            : (text + "\n\n" + string.Join('\n', telling.Select(t => t.Note())), telling.Select(t => t.Id).ToList());
    }

    /// <summary>They went with a message the agent took. A thread hidden while it waited to be told goes now.</summary>
    private static void MarkTold(ChatState st, List<string> threads)
    {
        lock (st.Items)
        {
            st.Threads.RemoveAll(t => t.Hidden && threads.Contains(t.Id));
            for (var i = 0; i < st.Threads.Count; i++)
                if (threads.Contains(st.Threads[i].Id)) st.Threads[i] = st.Threads[i] with { Telling = false, Told = true };
        }
    }
}
