using System.Collections.Immutable;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Keeping the files of a chat's queue and thread list what the chat shows. Windows can refuse a write or a delete for as long
/// as another program holds the file, so each is tried again in the background until it lands. A queue counts as saved once it is
/// written under the chat's id AND no file is left under an id the chat had before: such a file would bring a prompt back that was
/// sent since. The next daemon of a live upgrade reads these files, so none is handed over that is behind.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>The next daemon reads the files now: nothing here writes them, and nothing is sent.</summary>
    private volatile bool _writesHeld;

    /// <summary>
    /// The terminals are paused meanwhile. All tries at a held file fit in, and what is known to be behind was tried before the pause
    /// (<see cref="NotSaved"/>).
    /// </summary>
    internal static readonly TimeSpan HandoverSaveTimeout = TimeSpan.FromSeconds(0.75);
    internal const string HandoverNotSaved = "the prompts queued in a chat could not be saved";

    /// <summary>This daemon ends, and its agents with it.</summary>
    private volatile bool _stopping;

    /// <summary>Writes the queue when it was stopped, or goes on, since the last write: the next daemon must know which.</summary>
    private async Task RecordStopAsync(ChatState st)
    {
        if (st.Unsaved || st.Forgotten || !st.Persisted || st.Items.Count == 0 || st.Lasting == st.StoppedOnDisk) return;
        await PersistAsync(st).ConfigureAwait(false);
    }

    /// <summary>What a live upgrade cannot hand on now, for the user, or null: tried once more within <paramref name="tryFor"/>.</summary>
    public string? NotSaved(TimeSpan tryFor)
    {
        if (tryFor > TimeSpan.Zero && (HasDeletes || _chats.Values.Any(IsBehind))) SaveAll(lastBeforeHandover: false, tryFor);
        if (!_chats.Values.Any(IsBehind)) return null;
        return _chats.Values.Where(IsBehind).Select(st => st.SaveProblem).FirstOrDefault(p => p is not null) is { } why
            ? $"{HandoverNotSaved}: {why}" : HandoverNotSaved;
    }

    private static bool CanSendUnsaved(ChatState st) => st.Unsaved && st.Paused == ChatQueuePauses.NotSaved;

    /// <summary>
    /// "Send anyway": the prompt goes without its record on disk, and so do the next ones until a save works, so that a full disk never
    /// ends a conversation. The file may still list what was sent: after a restart it can be there again, which the user was told.
    /// In a queue that was paused before the save failed, only the prompt that was asked for goes.
    /// </summary>
    private async Task SendUnsavedAsync(ChatState st)
    {
        if (!CanSendUnsaved(st)) return; // saved meanwhile: it goes, or went, as any other
        if (st.PausedBefore is not null && _agent.IsTurnRunning(st.ChatId)) // its turn end sends nothing from a paused queue
            throw new ChatQueueRefusedException("A turn is running. Send it when that has ended, or press Send now to interrupt it.");
        st.SendUnsaved = true;
        st.SendWhenSaved = false;
        st.Paused = st.PausedBefore;
        if (st.WaitsForSave is { } id && Find(st, id) is { State: ChatQueueStates.Queued } item && !_agent.IsTurnRunning(st.ChatId))
            await TryDispatchAsync(st, item, explicitByUser: true);
        else await TryDrainAsync(st);
    }

    /// <summary>In fixed words: a system message can hold a path.</summary>
    internal static string ProblemOf(Exception ex)
    {
        if (ex is QueueUnreadException or ThreadsUnreadException) return ex.Message;
        if (DiskRoom.IsDiskFull(ex)) return "the disk is full";
        var readOnly = ex is UnauthorizedAccessException
            || (ex is IOException io && (OperatingSystem.IsWindows() ? (io.HResult & 0xFFFF) == 19 : io.HResult == 30)); // WRITE_PROTECT, EROFS
        return readOnly ? "BeagleTerm is not allowed to write in its data folder" : "the file could not be written; another program may be holding it";
    }

    /// <summary>Whether the chat's files on disk are not what it shows.</summary>
    internal bool IsBehindForTests(string chatId) => _chats.TryGetValue(chatId, out var st) && (st.Unsaved || st.ThreadsUnsaved);

    /// <summary>Makes the queue's files what it is now. False when that failed (logged): it is tried again until it is done.</summary>
    /// <param name="lastBeforeHandover">Written although the writes are held: the last time before the next daemon reads them.</param>
    private async Task<bool> PersistAsync(ChatState st, bool lastBeforeHandover = false)
    {
        if (_store is null) return true;
        if (_writesHeld && !lastBeforeHandover)
        {
            st.Unsaved = true;
            return false;
        }
        List<ChatQueueItem> items;
        lock (st.Items) items = [.. st.Items];
        var wrote = false;
        var stopped = st.Lasting;
        try
        {
            if (items.Count > 0 || st.Persisted)
            {
                if (_store.IsUnread(st.ChatId)) throw new QueueUnreadException();
                if (HasFilesOf(st.ChatId, except: st, s => s.OldQueueIds))
                    throw new IOException("the file still holds the prompts of the chat that continued this one");
                await _store.SaveAsync(st.ChatId, items, stopped, st.OldQueueIds, st.Refused).ConfigureAwait(false);
                st.StoppedOnDisk = stopped;
                st.Persisted = items.Count > 0;
                st.UnprovenIds = st.UnprovenIds.Remove(st.ChatId); // an id it got back: the file is its own now
                wrote = true;
                lock (st.Items)
                {
                    st.OnDisk.Clear();
                    foreach (var item in items) st.OnDisk[item.Id] = item.Text;
                }
            }
            foreach (var id in st.OldQueueIds)
            {
                if (_store.IsUnread(id)) throw new QueueUnreadException();
                if (st.UnprovenIds.Contains(id)) // settled without a look at its prompts: no queue, or another chat has taken it in
                {
                    st.UnprovenIds = st.UnprovenIds.Remove(id);
                    st.OldQueueIds = st.OldQueueIds.Remove(id);
                    continue;
                }
#if STATEWALK_SEAMS
                StatewalkSeams.At("chat.queue.copied");
#endif
                await _store.DeleteAsync(id).ConfigureAwait(false);
                st.OldQueueIds = st.OldQueueIds.Remove(id);
            }
            st.Unsaved = false;
            if (wrote) st.SendUnsaved = false; // saving works again; with nothing to write, nothing is known
            st.WaitsForSave = null;
            st.SaveProblem = null;
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[queue] not saved for {st.ChatId}: {ex.GetType().Name}: {ex.Message}");
            st.SaveProblem = ProblemOf(ex);
            st.Unsaved = true;
            // Whatever is still there is behind: if this daemon ends before a save works, the next one must ask. So may be an unread copy of
            // this queue, and a prompt can leave the queue before that is read.
            foreach (var id in !wrote && st.Persisted ? st.OldQueueIds.Add(st.ChatId) : st.OldQueueIds)
                if ((!_store.IsUnread(id) || st.UnprovenIds.Contains(id)) && !_store.MarkUnsure(id)) _log?.Invoke($"[queue] nor could it be marked as behind: {id}");
            ArmSaveRetry(st);
            if (ex is QueueUnreadException) ArmLateRead();
            return false;
        }
    }

    /// <summary>The same for the thread list. It is what the user sees, never what decides a send.</summary>
    private async Task PersistThreadsAsync(ChatState st, bool lastBeforeHandover = false)
    {
        if (ThreadStore is null) return;
        if (_writesHeld && !lastBeforeHandover)
        {
            st.ThreadsUnsaved = true;
            return;
        }
        List<ChatThread> threads;
        lock (st.Items) threads = [.. st.Threads];
        try
        {
            if (ThreadStore.IsUnread(st.ChatId) || st.OldThreadIds.Any(ThreadStore.IsUnread)) throw new ThreadsUnreadException();
            if (HasFilesOf(st.ChatId, except: st, s => s.OldThreadIds))
                throw new IOException("the file still holds the threads of the chat that continued this one");
            await ThreadStore.SaveAsync(st.ChatId, threads, st.OldThreadIds).ConfigureAwait(false);
            foreach (var id in st.OldThreadIds)
            {
                await ThreadStore.DeleteAsync(id).ConfigureAwait(false);
                st.OldThreadIds = st.OldThreadIds.Remove(id);
            }
            st.ThreadsUnsaved = false;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[queue] threads not saved for {st.ChatId}: {ex.GetType().Name}: {ex.Message}");
            st.SaveProblem = ProblemOf(ex);
            st.ThreadsUnsaved = true;
            ArmSaveRetry(st);
            if (ex is ThreadsUnreadException) ArmLateRead();
        }
    }

    /// <summary>Whether another chat was <paramref name="chatId"/> before a restart and still needs the file under that id.</summary>
    private bool HasFilesOf(string chatId, ChatState? except, Func<ChatState, ImmutableList<string>> oldIds)
        => _chats.Values.Any(other => other != except && oldIds(other).Contains(chatId));

    /// <summary>
    /// Deletes what the user ended, except a file another chat still needs. One that fails does not keep the others, and is tried
    /// again until it is gone, or the closed chat's prompts would come back with the next daemon.
    /// </summary>
    private async Task DeleteFilesAsync(ChatState? of, ImmutableList<string> queues, ImmutableList<string> threads, CancellationToken ct)
    {
        Exception? failed = null;
        foreach (var id in queues)
            if (_store is not null && !HasFilesOf(id, of, s => s.OldQueueIds)) await TryAsync(id, threadList: false, () => _store!.DeleteAsync(id, ct));
        foreach (var id in threads)
            if (ThreadStore is not null && !HasFilesOf(id, of, s => s.OldThreadIds)) await TryAsync(id, threadList: true, () => ThreadStore!.DeleteAsync(id, ct));
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);

        async Task TryAsync(string id, bool threadList, Func<Task> delete)
        {
            try { await delete().ConfigureAwait(false); }
            catch (Exception ex)
            {
                failed ??= ex;
                lock (_deletes) _deletes.Add((id, threadList));
                ArmDeleteRetry();
            }
        }
    }

    /// <summary>Files of closed chats that could not be deleted yet. Its own lock.</summary>
    private readonly HashSet<(string Id, bool ThreadList)> _deletes = [];
    private ITimer? _deleteRetry;

    private bool HasDeletes { get { lock (_deletes) return _deletes.Count > 0; } }

    private void ArmDeleteRetry()
    {
        lock (_deletes)
        {
            if (_deleteRetry is not null || _deletes.Count == 0 || Volatile.Read(ref _disposed) == 1) return;
            _deleteRetry = _time.CreateTimer(_ => Fire(DeleteAgainAsync), null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task DeleteAgainAsync()
    {
        List<(string Id, bool ThreadList)> due;
        lock (_deletes)
        {
            _deleteRetry?.Dispose();
            _deleteRetry = null;
            due = [.. _deletes];
        }
        foreach (var file in due)
        {
            if (_writesHeld) break; // the next daemon's files now
            try
            {
                // A chat has that id again and has written there, or had it and still needs the file: it is that chat's own.
                if (!HasFilesOf(file.Id, except: null, file.ThreadList ? s => s.OldThreadIds : s => s.OldQueueIds)
                    && (!_chats.TryGetValue(file.Id, out var again) || !(file.ThreadList ? again.Threads.Count > 0 : again.Persisted || again.Items.Count > 0)
                        || (file.ThreadList ? ThreadStore!.IsUnread(file.Id) : _store!.IsUnread(file.Id)))) // still the closed chat's: nothing is written over it
                    await (file.ThreadList ? ThreadStore!.DeleteAsync(file.Id) : _store!.DeleteAsync(file.Id)).ConfigureAwait(false);
                lock (_deletes) _deletes.Remove(file);
            }
            catch (Exception ex) { _log?.Invoke($"[queue] a closed chat's file is still there: {ex.GetType().Name}: {ex.Message}"); }
        }
        ArmDeleteRetry();
    }

    /// <summary>Tries again in 2 seconds, then in twice that each time, up to a minute.</summary>
    private void ArmSaveRetry(ChatState st)
    {
        if (st.SaveRetry is not null || st.Forgotten || _writesHeld || Volatile.Read(ref _disposed) == 1) return;
        var wait = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(st.SaveRetries++, 5)));
        st.SaveRetry = _time.CreateTimer(_ => Fire(() => SaveAgainAsync(st)), null, wait, Timeout.InfiniteTimeSpan);
    }

    private async Task SaveAgainAsync(ChatState st, bool whatever = false)
    {
        await st.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            st.SaveRetry?.Dispose();
            st.SaveRetry = null;
            if (st.Forgotten || _writesHeld) return;
            if (st.Unsaved || whatever) await PersistAsync(st);
            if (st.ThreadsUnsaved) await PersistThreadsAsync(st);
            if (st.SaveRetry is null) st.SaveRetries = 0;
            if (st.Unsaved) return;
            if (st.SendWhenSaved)
            {
                st.SendWhenSaved = false;
                if (st.Paused == ChatQueuePauses.NotSaved)
                {
                    st.Paused = null;
                    await TryDrainAsync(st);
                }
            }
            else if (st is { Paused: ChatQueuePauses.NotSaved, PausedBefore: { } before }) st.Paused = before;
            await RecordStopAsync(st);
            Publish(st);
        }
        finally { st.Gate.Release(); }
    }

    /// <summary>
    /// This daemon stops: what a failed write left behind is tried once more, now. Never longer than <paramref name="within"/>,
    /// and no time at all when everything is saved.
    /// </summary>
    public void SaveBeforeStop(TimeSpan within)
    {
        _stopping = true;
        if (_writesHeld || !(HasDeletes || _chats.Values.Any(IsBehind))) return;
        if (!SaveAll(lastBeforeHandover: false, within)) _log?.Invoke("[queue] prompts could not be saved before the stop");
    }

    /// <summary>
    /// The next daemon of a live upgrade reads the files after this: everything is in them, and from here on nothing is written or
    /// sent. False when a file did not take it in that time, so the queue must not be handed over by it.
    /// </summary>
    public bool HoldWrites(TimeSpan within)
    {
        _writesHeld = true;
        return SaveAll(lastBeforeHandover: true, within);
    }

    /// <summary>
    /// The live upgrade failed and this daemon carries on: what was due meanwhile is written, and prompts that waited go. Every
    /// queue is written, saved or not: the other daemon may have been at the files.
    /// </summary>
    public void ResumeWrites()
    {
        if (!_writesHeld) return;
        _writesHeld = false;
        foreach (var st in _chats.Values) Fire(() => SaveAgainAsync(st, whatever: true));
        ArmDeleteRetry();
        ArmLateRead();
    }

    private static bool IsBehind(ChatState st) => st.Unsaved || st.ThreadsUnsaved;

    private bool SaveAll(bool lastBeforeHandover, TimeSpan within)
    {
        using var late = new CancellationTokenSource(within);
        try { return Task.Run(() => SaveAllAsync(lastBeforeHandover, late.Token)).WaitAsync(late.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Goes through every chat's gate, so a prompt just being sent is recorded as sent.</summary>
    private async Task<bool> SaveAllAsync(bool lastBeforeHandover, CancellationToken ct)
    {
        var all = await SaveEachAsync(lastBeforeHandover, ct).ConfigureAwait(false);
        // A closed chat's file: the next daemon would show its prompts again. It keeps nobody from going on.
        if (!lastBeforeHandover && HasDeletes) await DeleteAgainAsync().WaitAsync(ct).ConfigureAwait(false);
        // What waits only for a file that could not be read. Last, as a held file takes its time. While the files are handed over, that one
        // is the next daemon's to read.
        if (!all && !lastBeforeHandover && _chats.Values.Any(NeedsUnread))
        {
            await ReadLateAsync().WaitAsync(ct).ConfigureAwait(false);
            all = await SaveEachAsync(lastBeforeHandover, ct).ConfigureAwait(false);
        }
        return all;
    }

    private bool NeedsUnread(ChatState st) =>
        (st.ThreadsUnsaved && ThreadStore is not null && (ThreadStore.IsUnread(st.ChatId) || st.OldThreadIds.Any(ThreadStore.IsUnread)))
        || st.Unsaved && _store is not null && (_store.IsUnread(st.ChatId) || st.OldQueueIds.Any(_store.IsUnread));

    private async Task<bool> SaveEachAsync(bool lastBeforeHandover, CancellationToken ct)
    {
        var all = true;
        foreach (var st in _chats.Values)
        {
            await st.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (st.Forgotten) continue;
                if (st.Unsaved) await PersistAsync(st, lastBeforeHandover);
                if (st.ThreadsUnsaved) await PersistThreadsAsync(st, lastBeforeHandover);
                all &= !IsBehind(st);
            }
            finally { st.Gate.Release(); }
        }
        return all;
    }
}
