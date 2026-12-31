using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A chat's queue on disk: one small file per chat in the <see cref="TranscriptStore"/> directory, kind
/// <c>queue</c>, rewritten whole on every change (<see cref="TranscriptStore.ResetAsync"/>) and deleted when
/// the queue empties. Not the transcript: that is append-only core data, and a queue is a few prompts that
/// come and go. The precedent is <see cref="ProgramResumeStore"/>.
/// <para>
/// Both agent surfaces keep their queues under this one kind, keyed by their own chat ids (an ACP session id, a
/// <c>/claude</c> process id). The header's <see cref="TranscriptHeader.Command"/> names the surface a file belongs
/// to (<paramref name="surface"/>), so each surface's handler reads back only its own; a file that names none was
/// written before <c>/claude</c> had a queue, and is ACP's.
/// </para>
/// </summary>
internal sealed class ChatQueueStore(TranscriptStore store, string surface = ChatQueueStore.AcpSurface)
{
    public const string Kind = "queue";
    public const string AcpSurface = "acp";
    public const string ClaudeSurface = "claude";

    /// <summary><see cref="TranscriptHeader.QueueState"/> of a queue nothing had paused.</summary>
    public const string Running = "running";

    /// <summary>By chat id: the ids whose files the one read for it was written to replace.</summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _formerIds = new(StringComparer.Ordinal);

    /// <summary>
    /// The ids the chat had before, by the file that was read. Their files may be copies a crash left, or since then belong to another chat
    /// that got the id.
    /// </summary>
    public IReadOnlyList<string> FormerIdsOf(string chatId) => _formerIds.TryGetValue(chatId, out var ids) ? ids : [];

    private readonly ConcurrentDictionary<string, ChatRefusalWait> _refusals = new(StringComparer.Ordinal);

    /// <summary>What the queue waited for beside its reason, by the file that was read; null when it said nothing.</summary>
    public ChatRefusalWait? RefusalOf(string chatId) => _refusals.GetValueOrDefault(chatId);

    /// <summary>The files this daemon has read or written, by path.</summary>
    private readonly ConcurrentDictionary<string, byte> _known = new(StringComparer.Ordinal);
    private volatile bool _loaded;

    /// <summary>
    /// A file is there for this chat that <see cref="LoadAll"/> did not get to read: another program held it, or the time was up. It may
    /// list prompts nobody has seen, so it is neither written nor taken for an empty queue until <see cref="ReadLateAsync"/> read it.
    /// </summary>
    public bool IsUnread(string chatId) => _loaded && IsUnreadPath(store.PathFor(Kind, chatId)) && File.Exists(store.PathFor(Kind, chatId));

    private bool IsUnreadPath(string path) => !_known.ContainsKey(path);

    /// <summary>The paths of all such files, of either surface.</summary>
    public List<string> Unread() => _loaded ? [.. store.FilesOf(Kind).Where(IsUnreadPath)] : [];

    /// <summary>What the file lists is in the chat's queue now.</summary>
    public void MarkRead(string chatId) => _known.TryAdd(store.PathFor(Kind, chatId), 0);

    /// <summary>
    /// Reads one of <see cref="Unread"/>. It stays unread until <see cref="MarkRead"/>, or a write in between would lose it. Null, and
    /// settled, when it holds no queue of this surface. Throws while it still cannot be read.
    /// </summary>
    public async Task<(string ChatId, List<ChatQueueItem> Items, string? Paused)?> ReadLateAsync(string path)
    {
        if (await store.LoadFileAsync(path).ConfigureAwait(false) is { } t && QueueOf(t) is { } queue && store.PathFor(Kind, queue.ChatId) == path)
            return queue;
        _known.TryAdd(path, 0);
        return null;
    }

    /// <summary>Writes the queue (or deletes its file when empty), completing when that is on disk.</summary>
    /// <param name="paused">Why it is paused, for the next daemon; null while it runs.</param>
    /// <param name="formerIds">Ids whose files this one replaces and which are deleted next: a crash in between leaves both.</param>
    public async Task SaveAsync(string chatId, IReadOnlyList<ChatQueueItem> items, string? paused = null, IReadOnlyList<string>? formerIds = null,
        ChatRefusalWait? refusal = null, CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            await DeleteAsync(chatId, ct).ConfigureAwait(false);
            return;
        }
        MarkRead(chatId);
        var header = new TranscriptHeader
        {
            DaemonInstanceId = SessionServer.InstanceId, Command = surface, QueueState = paused ?? Running,
            FormerKeys = formerIds is { Count: > 0 } ? formerIds : null, QueueRefusal = refusal,
        };
        await store.ResetAsync(Kind, chatId, header, items.Select(i => i.ToLine()).ToList(), ct, callerTriesAgain: true).ConfigureAwait(false);
        ClearUnsure(chatId);
    }

    public async Task DeleteAsync(string chatId, CancellationToken ct = default)
    {
        await store.DeleteAsync(Kind, chatId, ct, callerTriesAgain: true).ConfigureAwait(false);
        ClearUnsure(chatId);
    }

    /// <summary>
    /// An empty file beside the queue's own: that one is behind, and could not be written. It can list a prompt that was sent, or not say
    /// that the user stopped the queue. A name of its own, so it can be made while another program holds the queue's file. Gone with the
    /// next write or delete that works. False when it could not be made either.
    /// </summary>
    public bool MarkUnsure(string chatId)
    {
        try
        {
            using (new FileStream(UnsurePath(chatId), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>One that stays makes the next daemon ask once too often, which is the safe side.</summary>
    private void ClearUnsure(string chatId)
    {
        try { File.Delete(UnsurePath(chatId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string UnsurePath(string chatId) => Path.ChangeExtension(store.PathFor(Kind, chatId), ".unsure");

    /// <summary>
    /// Every queue a previous daemon left, by chat id, with why it waits for the user, or null for one that was running. For daemon start,
    /// before any write.
    /// </summary>
    public IReadOnlyList<(string ChatId, List<ChatQueueItem> Items, string? Paused)> LoadAll()
    {
        var result = new List<(string, List<ChatQueueItem>, string?)>();
        foreach (var t in store.LoadAll(Kind))
        {
            if (!string.IsNullOrEmpty(t.Header.Key)) MarkRead(t.Header.Key);
            if (QueueOf(t) is { } queue) result.Add(queue);
        }
        _loaded = true;
        return result;
    }

    /// <summary>Null for a file of the other surface, or one that names no chat.</summary>
    private (string ChatId, List<ChatQueueItem> Items, string? Paused)? QueueOf(RecoveredTranscript t)
    {
        if (string.IsNullOrEmpty(t.Header.Key) || (t.Header.Command ?? AcpSurface) != surface) return null;
        var items = t.Lines.Select(ChatQueueItem.FromLine).OfType<ChatQueueItem>().ToList();
        var paused = File.Exists(UnsurePath(t.Header.Key)) ? ChatQueuePauses.MaybeSent
            : t.Header.QueueState == Running ? null
            : string.IsNullOrEmpty(t.Header.QueueState) ? ChatQueuePauses.Unknown : t.Header.QueueState;
        if (t.Header.FormerKeys is { Count: > 0 } former) _formerIds[t.Header.Key] = former;
        if (t.Header.QueueRefusal is { } refusal) _refusals[t.Header.Key] = refusal;
        return (t.Header.Key, items, paused);
    }
}
