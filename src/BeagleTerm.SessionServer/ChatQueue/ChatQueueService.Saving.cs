using System.Collections.Immutable;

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

    /// <summary>The terminals are paused meanwhile. Several tries at a held file fit in.</summary>
    internal static readonly TimeSpan HandoverSaveTimeout = TimeSpan.FromSeconds(1.5);
    internal const string HandoverNotSaved = "the prompts queued in a chat could not be saved";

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
        try
        {
            if (items.Count > 0 || st.Persisted)
            {
                if (HasFilesOf(st.ChatId, except: st, s => s.OldQueueIds))
                    throw new IOException("the file still holds the prompts of the chat that continued this one");
                await _store.SaveAsync(st.ChatId, items).ConfigureAwait(false);
                st.Persisted = items.Count > 0;
                lock (st.Items)
                {
                    st.OnDisk.Clear();
                    foreach (var item in items) st.OnDisk[item.Id] = item.Text;
                }
            }
            foreach (var id in st.OldQueueIds)
            {
                await _store.DeleteAsync(id).ConfigureAwait(false);
                st.OldQueueIds = st.OldQueueIds.Remove(id);
            }
            st.Unsaved = false;
            return true;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[queue] not saved for {st.ChatId}: {ex.GetType().Name}: {ex.Message}");
            st.Unsaved = true;
            ArmSaveRetry(st);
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
            if (HasFilesOf(st.ChatId, except: st, s => s.OldThreadIds))
                throw new IOException("the file still holds the threads of the chat that continued this one");
            await ThreadStore.SaveAsync(st.ChatId, threads).ConfigureAwait(false);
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
            st.ThreadsUnsaved = true;
            ArmSaveRetry(st);
        }
    }

    /// <summary>Whether another chat was <paramref name="chatId"/> before a restart and still needs the file under that id.</summary>
    private bool HasFilesOf(string chatId, ChatState? except, Func<ChatState, ImmutableList<string>> oldIds)
        => _chats.Values.Any(other => other != except && oldIds(other).Contains(chatId));

    /// <summary>Deletes what the user ended, except a file another chat still needs. One that fails does not keep the others.</summary>
    private async Task DeleteFilesAsync(ChatState? of, ImmutableList<string> queues, ImmutableList<string> threads, CancellationToken ct)
    {
        Exception? failed = null;
        foreach (var id in queues)
            if (_store is not null && !HasFilesOf(id, of, s => s.OldQueueIds)) await TryAsync(() => _store!.DeleteAsync(id, ct));
        foreach (var id in threads)
            if (ThreadStore is not null && !HasFilesOf(id, of, s => s.OldThreadIds)) await TryAsync(() => ThreadStore!.DeleteAsync(id, ct));
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);

        async Task TryAsync(Func<Task> delete)
        {
            try { await delete().ConfigureAwait(false); }
            catch (Exception ex) { failed ??= ex; }
        }
    }

    /// <summary>Tries again in 2 seconds, then in twice that each time, up to a minute.</summary>
    private void ArmSaveRetry(ChatState st)
    {
        if (st.SaveRetry is not null || st.Forgotten || _writesHeld || Volatile.Read(ref _disposed) == 1) return;
        var wait = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(st.SaveRetries++, 5)));
        st.SaveRetry = _time.CreateTimer(_ => Fire(() => SaveAgainAsync(st)), null, wait, Timeout.InfiniteTimeSpan);
    }

    private async Task SaveAgainAsync(ChatState st)
    {
        await st.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            st.SaveRetry?.Dispose();
            st.SaveRetry = null;
            if (st.Forgotten || _writesHeld) return;
            if (st.Unsaved) await PersistAsync(st);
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
        if (_writesHeld || !_chats.Values.Any(IsBehind)) return;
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

    /// <summary>The live upgrade failed and this daemon carries on: what was due meanwhile is written, and held prompts go.</summary>
    public void ResumeWrites()
    {
        if (!_writesHeld) return;
        _writesHeld = false;
        foreach (var st in _chats.Values.Where(IsBehind)) Fire(() => SaveAgainAsync(st));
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
