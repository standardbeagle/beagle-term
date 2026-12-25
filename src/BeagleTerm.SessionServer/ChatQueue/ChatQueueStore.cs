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

    /// <summary>Writes the queue (or deletes its file when empty), completing when that is on disk.</summary>
    /// <param name="paused">Why it is paused, for the next daemon; null while it runs.</param>
    public async Task SaveAsync(string chatId, IReadOnlyList<ChatQueueItem> items, string? paused = null, CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            await DeleteAsync(chatId, ct).ConfigureAwait(false);
            return;
        }
        var header = new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId, Command = surface, QueueState = paused ?? Running };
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
            if (string.IsNullOrEmpty(t.Header.Key)) continue;
            if ((t.Header.Command ?? AcpSurface) != surface) continue;
            var items = t.Lines.Select(ChatQueueItem.FromLine).OfType<ChatQueueItem>().ToList();
            var paused = File.Exists(UnsurePath(t.Header.Key)) ? ChatQueuePauses.MaybeSent
                : t.Header.QueueState == Running ? null
                : string.IsNullOrEmpty(t.Header.QueueState) ? ChatQueuePauses.Unknown : t.Header.QueueState;
            result.Add((t.Header.Key, items, paused));
        }
        return result;
    }
}
