using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A queue file that could not be read at start: on Windows a scanner can hold it at that moment. Its prompts are in no chat then, and the
/// chat's next prompt would be written over them. So nothing is written there until it was read, which is tried again in the background.
/// The chat may be in use by then, or restarted under a new id: the prompts come in front of what was typed since, and wait for the user.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>Its text is shown to the user (<see cref="ProblemOf"/>).</summary>
    private sealed class QueueUnreadException() : IOException(UnreadProblem);
    internal const string UnreadProblem = "the file with this chat's earlier prompts can't be read yet; another program may be holding it";

    /// <summary>The same for the list of the chat's threads.</summary>
    private sealed class ThreadsUnreadException() : IOException(ThreadsUnreadProblem);
    internal const string ThreadsUnreadProblem = "the file with this chat's earlier threads can't be read yet; another program may be holding it";

    private readonly object _lateReadLock = new();
    private ITimer? _lateRead;
    private int _lateReads;
    /// <summary>The messages that were on their way to a thread when the last daemon ended, by id: each waits in the chat it came from.</summary>
    private readonly ConcurrentDictionary<string, byte> _movingAtStart = new(StringComparer.Ordinal);

    /// <summary>In 2 seconds, then in twice that each time, up to a minute, until every file was read.</summary>
    private void ArmLateRead()
    {
        if (_store is null || _writesHeld || Volatile.Read(ref _disposed) == 1) return;
        try
        {
            if (_store.Unread().Count == 0 && ThreadStore?.Unread() is not { Count: > 0 }) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // not even listed: look again
        lock (_lateReadLock)
        {
            if (_lateRead is not null || Volatile.Read(ref _disposed) == 1) return;
            var wait = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(_lateReads++, 5)));
            _lateRead = _time.CreateTimer(_ => Fire(ReadLateAsync), null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task ReadLateAsync()
    {
        lock (_lateReadLock)
        {
            _lateRead?.Dispose();
            _lateRead = null;
        }
        if (_store is null || _writesHeld) return; // ResumeWrites looks again
        try
        {
            foreach (var path in _store.Unread())
            {
                try
                {
                    if (await _store.ReadLateAsync(path).ConfigureAwait(false) is { } queue) await TakeInAsync(queue.ChatId, queue.Items, queue.Paused).ConfigureAwait(false);
                }
                catch (Exception ex) { _log?.Invoke($"[queue] a queue file still cannot be read: {ex.GetType().Name}: {ex.Message}"); }
            }
            foreach (var path in ThreadStore?.Unread() ?? [])
            {
                try
                {
                    if (await ThreadStore!.ReadLateAsync(path).ConfigureAwait(false) is { } list) await TakeInThreadsAsync(list.ChatId, list.Threads, list.Written).ConfigureAwait(false);
                }
                catch (Exception ex) { _log?.Invoke($"[queue] a thread list still cannot be read: {ex.GetType().Name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Invoke($"[queue] the queue files cannot be listed: {ex.GetType().Name}"); }
        ArmLateRead();
    }

    /// <summary>Puts the threads the file of <paramref name="fileId"/> lists in front of those the chat, by that id or a later one, has started since.</summary>
    private async Task TakeInThreadsAsync(string fileId, List<ChatThread> threads, DateTime written)
    {
        var other = OwnerOfCopy(fileId, threads);
        if (other is { } owner && owner.Written >= written)
        {
            await DropThreadCopyAsync(owner.St, fileId).ConfigureAwait(false);
            return;
        }
        if (!await TakeInOwnThreadsAsync(fileId, threads, written).ConfigureAwait(false) || other is not { St: var older, Written: var before }) return;
        // What was read at start was the copy: all of it goes, and its file when the chat has begun no thread since.
        var copy = threads.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        copy.UnionWith(_threadsReadInto.Where(r => r.Value.St == older && r.Value.Written == before).Select(r => r.Key));
        await older.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (older.Forgotten) return;
            lock (older.Items) older.Threads.RemoveAll(t => copy.Contains(t.Id));
            await PersistThreadsAsync(older);
            Publish(older);
        }
        finally { older.Gate.Release(); }
    }

    /// <summary>The file of <paramref name="fileId"/> is an older copy of this chat's list: it is not shown, and deleted.</summary>
    private async Task DropThreadCopyAsync(ChatState st, string fileId)
    {
        await st.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_writesHeld || !ThreadStore!.IsUnread(fileId)) return;
            ThreadStore.MarkRead(fileId);
            if (st.Forgotten)
            {
                await DeleteFilesAsync(st, [], [fileId], CancellationToken.None).ConfigureAwait(false);
                return;
            }
            st.OldThreadIds = st.OldThreadIds.Add(fileId);
            await PersistThreadsAsync(st);
            Publish(st);
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>False when nothing was taken in: the chat was closed, or somebody else read the file.</summary>
    private async Task<bool> TakeInOwnThreadsAsync(string fileId, List<ChatThread> threads, DateTime written)
    {
        while (true)
        {
            var st = _chats.Values.FirstOrDefault(s => s.OldThreadIds.Contains(fileId)) ?? _chats.GetOrAdd(fileId, id => new ChatState(id));
            await st.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (st.Forgotten || (st.ChatId != fileId && !st.OldThreadIds.Contains(fileId))) continue; // closed or restarted while this waited
                if (_writesHeld || !ThreadStore!.IsUnread(fileId)) return false;
                lock (_deletes) if (_deletes.Contains((fileId, true))) return false; // closed: the file only waits to be deleted
                lock (st.Items)
                {
                    threads.RemoveAll(t => st.Threads.Any(known => known.Id == t.Id));
                    st.Threads.InsertRange(0, threads);
                }
                NoteRead(st, threads, written);
                ThreadStore.MarkRead(fileId);
                await PersistThreadsAsync(st);
                Publish(st);
                return true;
            }
            finally { st.Gate.Release(); }
        }
    }

    /// <summary>Puts what the file of <paramref name="fileId"/> lists into the chat that has, or had, that id.</summary>
    private async Task TakeInAsync(string fileId, List<ChatQueueItem> items, string? paused)
    {
        while (true)
        {
            var st = _chats.Values.FirstOrDefault(s => s.OldQueueIds.Contains(fileId)) ?? _chats.GetOrAdd(fileId, id => new ChatState(id));
            await st.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var owns = st.ChatId == fileId || st.OldQueueIds.Contains(fileId);
                if (st.Forgotten || !owns) continue; // closed or restarted while this waited
                if (_writesHeld || !_store!.IsUnread(fileId)) return;
                lock (_deletes) if (_deletes.Contains((fileId, false))) return; // closed: the file only waits to be deleted
                if (st.UnprovenIds.Contains(fileId))
                {
                    st.UnprovenIds = st.UnprovenIds.Remove(fileId);
                    if (!items.Any(i => _readInto.TryGetValue(i.Id, out var into) && into == st))
                    {
                        st.OldQueueIds = st.OldQueueIds.Remove(fileId);
                        await PersistAsync(st); // it waits for that file no longer
                        Publish(st);
                        continue; // another chat's, which got that id since
                    }
                    // The copy a crash left. What only it lists was removed from the new file, or typed under an id the chat got back: the user knows.
                    items.RemoveAll(i => _readInto.TryGetValue(i.Id, out var into) && into == st);
                    foreach (var item in items) item.State = ChatQueueStates.Uncertain;
                }

                // Listed in another chat too: a crash left it in a chat and in its thread's queue. It waits there.
                var elsewhere = _chats.Values.Where(s => s != st).SelectMany(s => { lock (s.Items) return s.Items.Select(i => i.Id).ToList(); }).ToHashSet(StringComparer.Ordinal);
                // Or it waited there at the start, and may have been sent since.
                items.RemoveAll(i => elsewhere.Contains(i.Id) || _movingAtStart.ContainsKey(i.Id));
                foreach (var item in items)
                {
                    if (item.State == ChatQueueStates.Moving) _movingAtStart.TryAdd(item.Id, 0); // the thread's file may still be unread
                    // Of a thread that was starting nobody can tell any more: its own queue has been running since.
                    // Nor of one that was read in another chat's file and is not there any more: sent, or ended with that chat.
                    if (item.State is ChatQueueStates.Dispatching or ChatQueueStates.Moving || _readInto.ContainsKey(item.Id)) item.State = ChatQueueStates.Uncertain;
                    item.Judged = true;
                    _readInto[item.Id] = st;
                }
                bool inUse;
                lock (st.Items)
                {
                    inUse = st.ChatId != fileId || st.Items.Count > 0;
                    st.Items.InsertRange(0, items);
                    if (items.Count > 0)
                    {
                        st.Stopped = items.Any(i => i.State == ChatQueueStates.Uncertain) ? ChatQueuePauses.MaybeSent
                            : paused ?? st.Stopped ?? (inUse ? ChatQueuePauses.ReadLate : null);
                        st.Paused = st.Stopped ?? ChatQueuePauses.Restored;
                        st.SendWhenSaved = false;
                    }
                }
                if (st.ChatId == fileId) st.Persisted = true;
                TakeFormerIds(st, fileId, copies: []);
                _store.MarkRead(fileId);
                await PersistAsync(st);
                Publish(st);
                return;
            }
            finally { st.Gate.Release(); }
        }
    }
}
