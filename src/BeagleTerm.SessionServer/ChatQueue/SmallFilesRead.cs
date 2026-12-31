using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which of the small files kept per chat (its queue, its thread list) this daemon has read. One that was held by another program at start
/// may list what nobody has seen, so it is neither written nor taken for empty until it was read (<see cref="ChatQueueService"/>'s late read).
/// </summary>
internal sealed class SmallFilesRead(TranscriptStore store, string kind)
{
    /// <summary>The files this daemon has read or written, by path.</summary>
    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);
    private volatile bool _loaded;

    /// <summary>Everything that could be read at start was.</summary>
    public void Loaded() => _loaded = true;

    /// <summary>A file is there for this chat that was not read: another program held it, or the time was up.</summary>
    public bool IsUnread(string chatId) => _loaded && IsUnreadPath(store.PathFor(kind, chatId)) && File.Exists(store.PathFor(kind, chatId));

    private bool IsUnreadPath(string path) => !_known.ContainsKey(path);

    /// <summary>The paths of all such files.</summary>
    public List<string> Unread() => _loaded ? [.. store.FilesOf(kind).Where(IsUnreadPath)] : [];

    /// <summary>What the file lists is in the chat now, or the file is written anew.</summary>
    public void MarkRead(string chatId) => Settle(store.PathFor(kind, chatId));

    public void Settle(string path) => _known.TryAdd(path, 0);
}
