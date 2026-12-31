using BeagleTerm.SessionServer.PtyHost;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The transcript of one chat, <c>/claude</c> or <c>/acp</c>: the one way to it in the <see cref="TranscriptStore"/>.
/// Which file it is and how a chunk of output becomes a line is decided here alone, so those who write (a chat's process, the journal) and those who read (a reload, a thread started
/// again, a restart or crash of the session server) cannot differ.
/// </summary>
internal sealed class ChatRecord(TranscriptStore store, string kind, string chatId)
{
    /// <summary>A <c>/claude</c> chat, keyed by its process: the CLI's output, one base64 line per chunk.</summary>
    internal const string ClaudeKind = "pipes";

    /// <summary>An <c>/acp</c> chat, keyed by its session: one notification per line.</summary>
    internal const string AcpKind = "acp";

    internal static ChatRecord OfClaude(TranscriptStore store, string processId) => new(store, ClaudeKind, processId);

    // ---- writes (in the order they are called; none waits for the disk) ----

    /// <summary>Starts the record anew. What was moved to the archive before stays there.</summary>
    internal void Begin(TranscriptHeader header) => store.Begin(kind, chatId, header);

    /// <summary>The same chat goes on: what the record holds stays, and <paramref name="lines"/> follow it.</summary>
    internal void Continue(TranscriptHeader header, IReadOnlyList<string> lines) => store.Continue(kind, chatId, header, lines);

    internal void Append(string line) => store.Append(kind, chatId, line);

    /// <summary>
    /// A chunk of a CLI's output. <paramref name="through"/>: the place in the PTY host's stream it ends at, written
    /// with it or not at all (<see cref="PipeStreamMark"/>).
    /// </summary>
    internal void AppendOutput(ReadOnlySpan<byte> bytes, long? through)
    {
        if (!bytes.IsEmpty) store.AppendBase64(kind, chatId, bytes, through is { } at ? PipeStreamMark.Of(at) : null);
        else if (through is { } place) _ = MarkAsync(place);
    }

    /// <summary>Says that all output up to <paramref name="offset"/> is in the record. Completes when that is on file.</summary>
    internal Task MarkAsync(long offset) => store.AppendMarkAsync(kind, chatId, PipeStreamMark.Of(offset));

    /// <summary>Puts <paramref name="lines"/> in the place of what the record holds, less its archive, which stays. Completes when they are on file.</summary>
    internal Task ReplaceAsync(TranscriptHeader header, IReadOnlyList<string> lines, CancellationToken ct) =>
        store.ResetAsync(kind, chatId, header, lines, ct);

    /// <summary>The user ended the chat: its record goes, the archive with it.</summary>
    internal void Delete() => store.Delete(kind, chatId);

    /// <summary><see cref="Delete"/>, completing when it is gone and faulting when it could not be removed.</summary>
    internal Task DeleteAsync(CancellationToken ct) => store.DeleteAsync(kind, chatId, ct);

    // ---- reads ----

    /// <summary>Whether a file is kept. False is no proof of a delete (<see cref="TranscriptStore.Exists"/>).</summary>
    internal bool Exists => store.Exists(kind, chatId);

    /// <summary>
    /// The record as it stands behind every write before this call, or null when there is none. A read that fails throws.
    /// <paramref name="includeArchive"/>: the older part too, which was moved aside.
    /// </summary>
    internal Task<RecoveredTranscript?> ReadAsync(CancellationToken ct, bool includeArchive = false) =>
        store.LoadAsync(kind, chatId, includeArchive, ct);

    /// <summary>
    /// Every readable record of a surface, for the start of the session server. <paramref name="rest"/>: the read itself,
    /// when it did not finish in time and this is a part (<see cref="TranscriptStore.LoadAll(string, out Task{IReadOnlyList{RecoveredTranscript}}?, TimeSpan?)"/>).
    /// </summary>
    internal static IReadOnlyList<RecoveredTranscript> ReadAll(TranscriptStore store, string kind,
        out Task<IReadOnlyList<RecoveredTranscript>>? rest, TimeSpan? timeout = null) => store.LoadAll(kind, out rest, timeout);

    /// <summary>A <c>/claude</c> chat's output so far, chunk by chunk, with every write before this on file. Throws when it cannot be read.</summary>
    internal async Task<List<byte[]>> ReadOutputAsync(CancellationToken ct)
    {
        var chunks = new List<byte[]>();
        await store.FlushAsync(ct).ConfigureAwait(false);
        if (await ReadAsync(ct).ConfigureAwait(false) is not { } transcript) return chunks;
        foreach (var line in transcript.Lines)
        {
            try { chunks.Add(Convert.FromBase64String(line)); }
            catch (FormatException) { /* one bad line does not cost the conversation */ }
        }
        return chunks;
    }
}
