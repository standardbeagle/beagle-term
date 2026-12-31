using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A restarted chat writes its queue under its new id and then deletes the file under the old one. A daemon that ends between the two leaves
/// the same prompts in two files, and in two chats they could be sent twice. The new file therefore names the ids it replaces. That alone
/// proves nothing: the name stays in the file after the old one is gone, and another chat can get the id. So a named file is a copy only
/// when it lists a prompt that the new one lists too. A copy is not shown, and is deleted before anything is sent.
/// </summary>
internal sealed partial class ChatQueueService
{
    /// <summary>The prompts read from queue files, by id, with the queue each came to.</summary>
    private readonly ConcurrentDictionary<string, ChatState> _readInto = new(StringComparer.Ordinal);

    /// <summary>Which of the files read at start are such copies. Of two that name each other (a chat that got its first id back) the older is.</summary>
    /// <param name="queues">Oldest file first.</param>
    private HashSet<string> CopiesIn(List<(string ChatId, List<ChatQueueItem> Items, string? Paused)> queues)
    {
        var copies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (chatId, items, _) in Enumerable.Reverse(queues))
        {
            var former = _store!.FormerIdsOf(chatId);
            if (former.Count == 0 || copies.Contains(chatId)) continue;
            var ids = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var other in queues)
                if (other.ChatId != chatId && former.Contains(other.ChatId) && other.Items.Any(i => ids.Contains(i.Id))) copies.Add(other.ChatId);
        }
        return copies;
    }

    /// <summary>The threads read from the files of thread lists, by id, with the chat each came to and when that file was written.</summary>
    private readonly ConcurrentDictionary<string, (ChatState St, DateTime Written)> _threadsReadInto = new(StringComparer.Ordinal);

    private void NoteRead(ChatState st, List<ChatThread> threads, DateTime written)
    {
        foreach (var thread in threads) _threadsReadInto[thread.Id] = (st, written);
    }

    /// <summary>
    /// The chat that has the threads listed in the file of <paramref name="fileId"/> from another file: a crash left the list under a
    /// restarted chat's old id and its new one. A thread is in one chat only, so one that both list is proof. The file written last is the
    /// chat's. What only the other lists was taken off the list since.
    /// </summary>
    private (ChatState St, DateTime Written)? OwnerOfCopy(string fileId, List<ChatThread> threads)
    {
        foreach (var thread in threads)
            if (_threadsReadInto.TryGetValue(thread.Id, out var read) && read.St.ChatId != fileId && !read.St.OldThreadIds.Contains(fileId)) return read;
        return null;
    }

    /// <summary>
    /// Makes the ids that the file of <paramref name="fileId"/>, read into <paramref name="st"/>, replaces that queue's own again: those of <paramref name="copies"/>, and those whose file could
    /// not be read yet, which is looked at when it can be. Until such a file is deleted or let go, nothing is sent.
    /// </summary>
    private void TakeFormerIds(ChatState st, string fileId, HashSet<string> copies)
    {
        foreach (var id in _store!.FormerIdsOf(fileId))
        {
            var unread = _store.IsUnread(id);
            if (id == st.ChatId || st.OldQueueIds.Contains(id) || !(unread || copies.Contains(id))) continue;
            st.OldQueueIds = st.OldQueueIds.Add(id);
            if (unread)
            {
                st.UnprovenIds = st.UnprovenIds.Add(id);
                _store.MarkUnsure(id); // before a prompt can leave this queue; a failed save tries it again
            }
            st.Unsaved = true;
        }
        if (st.Unsaved) ArmSaveRetry(st);
    }
}
