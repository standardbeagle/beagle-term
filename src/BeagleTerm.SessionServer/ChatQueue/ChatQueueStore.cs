namespace BeagleTerm.SessionServer;

/// <summary>
/// A chat's queue on disk: one small file per chat in the <see cref="TranscriptStore"/> directory, kind
/// <c>queue</c>, rewritten whole on every change (<see cref="TranscriptStore.ResetAsync"/>) and deleted when
/// the queue empties. Not the transcript: that is append-only core data, and a queue is a few prompts that
/// come and go. The precedent is <see cref="ProgramResumeStore"/>.
/// </summary>
internal sealed class ChatQueueStore(TranscriptStore store)
{
    public const string Kind = "queue";

    /// <summary>Writes the queue (or deletes its file when empty), completing when that is on disk.</summary>
    public Task SaveAsync(string chatId, IReadOnlyList<ChatQueueItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0) return store.DeleteAsync(Kind, chatId, ct);
        var header = new TranscriptHeader { DaemonInstanceId = SessionServer.InstanceId };
        return store.ResetAsync(Kind, chatId, header, items.Select(i => i.ToLine()).ToList(), ct);
    }

    public Task DeleteAsync(string chatId, CancellationToken ct = default) => store.DeleteAsync(Kind, chatId, ct);

    /// <summary>Every queue a previous daemon left, by chat id. For daemon start, before any write.</summary>
    public IReadOnlyList<(string ChatId, List<ChatQueueItem> Items)> LoadAll()
    {
        var result = new List<(string, List<ChatQueueItem>)>();
        foreach (var t in store.LoadAll(Kind))
        {
            if (string.IsNullOrEmpty(t.Header.Key)) continue;
            var items = t.Lines.Select(ChatQueueItem.FromLine).OfType<ChatQueueItem>().ToList();
            result.Add((t.Header.Key, items));
        }
        return result;
    }
}
