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

    /// <summary>Writes the queue (or deletes its file when empty), completing when that is on disk.</summary>
    public Task SaveAsync(string chatId, IReadOnlyList<ChatQueueItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0) return DeleteAsync(chatId, ct);
        var header = new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId, Command = surface };
        return store.ResetAsync(Kind, chatId, header, items.Select(i => i.ToLine()).ToList(), ct, callerTriesAgain: true);
    }

    public Task DeleteAsync(string chatId, CancellationToken ct = default) => store.DeleteAsync(Kind, chatId, ct, callerTriesAgain: true);

    /// <summary>Every queue a previous daemon left, by chat id. For daemon start, before any write.</summary>
    public IReadOnlyList<(string ChatId, List<ChatQueueItem> Items)> LoadAll()
    {
        var result = new List<(string, List<ChatQueueItem>)>();
        foreach (var t in store.LoadAll(Kind))
        {
            if (string.IsNullOrEmpty(t.Header.Key)) continue;
            if ((t.Header.Command ?? AcpSurface) != surface) continue;
            var items = t.Lines.Select(ChatQueueItem.FromLine).OfType<ChatQueueItem>().ToList();
            result.Add((t.Header.Key, items));
        }
        return result;
    }
}
