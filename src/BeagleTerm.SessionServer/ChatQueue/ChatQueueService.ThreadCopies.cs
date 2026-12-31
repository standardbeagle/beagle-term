using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A restarted chat writes its thread list under its new id and then deletes the file under the old one. A daemon that ends between the two
/// leaves both, and the threads would be listed twice. A thread is in one chat only, so files that list the same one are of the same chat.
/// They are put together in one of the two, and nothing either lists is dropped: a row that comes back can be taken off again, a lost one
/// is the only name of its branch.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>The threads read from files, by id, with the chat each came to and the file.</summary>
    private readonly ConcurrentDictionary<string, (ChatState St, ChatThreadList File)> _threadsReadInto = new(StringComparer.Ordinal);

    /// <summary>The open chat that has threads of <paramref name="list"/> from another file, and is not the one that file is of.</summary>
    private (ChatState St, ChatThreadList File)? OtherOf(ChatThreadList list)
    {
        foreach (var thread in list.Threads)
            if (_threadsReadInto.TryGetValue(thread.Id, out var read) && !read.St.Forgotten && !HasThreadFile(read.St, list.ChatId)) return read;
        return null;
    }

    private static bool HasThreadFile(ChatState st, string fileId) => st.ChatId == fileId || st.OldThreadIds.Contains(fileId);

    /// <summary>
    /// Puts the threads of <paramref name="list"/> in front of those <paramref name="st"/> has begun since, and those of
    /// <paramref name="from"/> with them. <paramref name="own"/>: the file of <paramref name="st"/>, when the list is another. A row that is here already is newer than the file's, and one that was
    /// here and is not any more was taken off.
    /// </summary>
    private void PutTogether(ChatState st, ChatThreadList list, ChatState? from = null, ChatThreadList? own = null)
    {
        var rows = list.Threads.Where(t => !_threadsReadInto.TryGetValue(t.Id, out var read) || read.St.Forgotten).ToList();
        lock (st.Items)
        {
            if (from is not null)
                lock (from.Items)
                {
                    rows.AddRange(from.Threads);
                    from.Threads.Clear();
                }
            var twoFiles = from is not null || list.Threads.Any(t => st.Threads.Any(known => known.Id == t.Id));
            rows.RemoveAll(t => st.Threads.Any(known => known.Id == t.Id));
            st.Threads.InsertRange(0, rows);
            if (twoFiles)
            {
                List<ChatThread> inOrder = [.. st.Threads.OrderBy(t => t.CreatedAt)];
                st.Threads.Clear();
                st.Threads.AddRange(inOrder);
            }
        }
        foreach (var thread in rows.Concat(list.Threads)) _threadsReadInto[thread.Id] = (st, own ?? list);
    }

    /// <summary>The files of these ids are in this chat's list now: they are deleted once that is saved.</summary>
    private static void ReplacesFiles(ChatState st, params IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (!HasThreadFile(st, id)) st.OldThreadIds = st.OldThreadIds.Add(id);
        st.ThreadsUnsaved = true;
    }

    /// <summary>The list of <paramref name="from"/> becomes that of <paramref name="st"/>, whose file <paramref name="list"/> is.</summary>
    private void TakeOver(ChatState st, ChatThreadList list, ChatState from)
    {
        PutTogether(st, list, from);
        ReplacesFiles(st, from.OldThreadIds.Add(from.ChatId));
        from.OldThreadIds = [];
        from.ThreadsUnsaved = false;
    }

    private void ReadThreadLists()
    {
        if (ThreadStore is null) return;
        foreach (var list in ThreadStore.LoadAll())
        {
            if (OtherOf(list) is { } other && other.File.Replaces(list))
            {
                PutTogether(other.St, list, own: other.File);
                ReplacesFiles(other.St, list.ChatId);
                ArmSaveRetry(other.St);
                continue;
            }
            var st = _chats.GetOrAdd(list.ChatId, id => new ChatState(id));
            if (OtherOf(list) is not { St: var from }) PutTogether(st, list);
            else
            {
                TakeOver(st, list, from);
                ArmSaveRetry(st);
            }
        }
    }

    /// <summary>Takes in a list that could not be read at start: into the chat that has, or had, its id, or the one that has its threads.</summary>
    private async Task TakeInThreadsAsync(ChatThreadList list)
    {
        var fileId = list.ChatId;
        while (true)
        {
            var st = _chats.Values.FirstOrDefault(s => s.OldThreadIds.Contains(fileId)) ?? _chats.GetOrAdd(fileId, id => new ChatState(id));
            var other = OtherOf(list);
            if (other?.St == st) continue; // it took this id just now
            await st.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Nobody waits for these two the other way round: only a chat and its own thread are held together elsewhere.
                if (other is not null) await other.Value.St.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (st.Forgotten || !HasThreadFile(st, fileId) || OtherOf(list)?.St != other?.St) continue; // closed or restarted while this waited
                    if (_writesHeld || !ThreadStore!.IsUnread(fileId)) return;
                    lock (_deletes) if (_deletes.Contains((fileId, true))) return; // closed: the file only waits to be deleted

                    if (other is null && st.Threads.Count == 0 && st.OldThreadIds.IsEmpty
                        && list.Threads.Any(t => _threadsReadInto.TryGetValue(t.Id, out var read) && read.St.Forgotten && read.File.Replaces(list)))
                    {
                        // The user closed the chat that continued this one.
                        ThreadStore.MarkRead(fileId);
                        await DeleteFilesAsync(st, [], [fileId], CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    ChatState[] changed = other is null ? [st] : [st, other.Value.St]; // who got the rows is saved first
                    if (other is not { } o) PutTogether(st, list);
                    // One that was restarted since is what the user works in.
                    else if (o.St.ChatId != o.File.ChatId || o.File.Replaces(list))
                    {
                        PutTogether(o.St, list, own: o.File);
                        ReplacesFiles(o.St, fileId);
                        st.OldThreadIds = st.OldThreadIds.Remove(fileId); // only the one that has the rows may delete it
                        changed = [o.St, st];
                    }
                    else TakeOver(st, list, o.St);
                    ThreadStore.MarkRead(fileId); // last: until then nobody writes there
                    foreach (var chat in changed)
                    {
                        if (chat.ThreadsUnsaved || other is null) await PersistThreadsAsync(chat);
                        Publish(chat);
                    }
                    return;
                }
                finally { other?.St.Gate.Release(); }
            }
            finally { st.Gate.Release(); }
        }
    }
}
