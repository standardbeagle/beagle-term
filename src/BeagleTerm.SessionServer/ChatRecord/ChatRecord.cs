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

    // ---- writes (in the order they are called; a task completes when its line is on file, and faults when it is not) ----
    // On file is what the end of this process leaves there. The machine's own end may take the last seconds: nothing is synced per line.

    /// <summary>Starts the record anew. What was moved to the archive before stays there.</summary>
    internal void Begin(TranscriptHeader header) => store.Begin(kind, chatId, header);

    /// <summary>The same chat goes on: what the record holds stays, and <paramref name="lines"/> follow it.</summary>
    internal void Continue(TranscriptHeader header, IReadOnlyList<string> lines) => store.Continue(kind, chatId, header, lines);

    /// <summary>
    /// The record, just begun, goes on from the one of <paramref name="chatId"/>'s forerunner <paramref name="from"/>: the same conversation, started
    /// again under a new id after its host ended. The cursor for what was carried; null when there was nothing. The old record stays.
    /// </summary>
    internal async Task<string?> CarryAsync(string from) => await store.CarryAsync(kind, from, chatId).ConfigureAwait(false) is { } place ? ChatPage.CursorOf(place) : null;

    /// <summary>How long a sender's answer waits for what they said to be on file. A disk that hangs must not hold up the chat's Stop too.</summary>
    internal static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether what <paramref name="saved"/> stands for is on file; false when it could not be written, or the disk has not said so in
    /// time. The agent has it either way, so the sender is told that it was sent and not saved.
    /// </summary>
    internal static async Task<bool> IsSavedAsync(string chatId, Task saved, TimeSpan? limit = null)
    {
        try
        {
            await saved.WaitAsync(limit ?? SaveLimit).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Chat {chatId}: what the user said is not in its record: {ex.GetType().Name}");
            return false;
        }
    }

    internal Task Append(string line) => store.AppendAsync(kind, chatId, line, lost => GapLine(chatId, lost));

    /// <summary>What stands in an <c>/acp</c> chat's record where <paramref name="lost"/> lines could not be written.</summary>
    internal static string GapLine(string chatId, long lost) => ChatStamp.New(TimeProvider.System)
        .Into(BeagleTerm.Terminal.JsonRpcProtocol.SerializeNotification("acp.gap", new { sessionId = chatId, lost }));

    /// <summary>
    /// Completes when the record can take more. What reads a chat's agent waits here before each read, so a slow disk holds the
    /// agent back and costs no line.
    /// </summary>
    internal ValueTask RoomAsync(CancellationToken ct) => store.RoomAsync(ct);

    /// <summary>
    /// A chunk of a CLI's output. <paramref name="through"/>: the place in the PTY host's stream it ends at, written
    /// with it or not at all (<see cref="PipeStreamMark"/>).
    /// </summary>
    /// <param name="saved">Told when the chunk is on file, or that it could not be written.</param>
    internal void AppendOutput(ReadOnlySpan<byte> bytes, long? through, TaskCompletionSource? saved = null)
    {
        if (!bytes.IsEmpty) store.AppendBase64(kind, chatId, bytes, through is { } at ? PipeStreamMark.Of(at) : null, chat: true, saved);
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
    /// The page in front of <paramref name="before"/> (a cursor of <see cref="ChatPage"/>), or the newest one. It begins with what
    /// the user said where it can, so that a page holds whole turns. Null when there is no record, or the cursor's line is not in it.
    /// </summary>
    internal async Task<ChatPage?> ReadPageAsync(string? before, CancellationToken ct)
    {
        long? place = null;
        if (before is not null)
        {
            if (!ChatPage.TryRead(before, out place, out var rankOf)) return null;
            if (rankOf is not null && (place = await PlaceOfAsync(rankOf, ct).ConfigureAwait(false)) is null) return null;
        }

        var lines = new List<string>();
        var places = new List<long>();
        long chars = 0, first = 0;
        var more = false;
        var found = await store.ReadBackAsync(kind, chatId, place, (at, line) =>
        {
            if (PipeStreamMark.Is(line)) return true;
            // This line ends where the page may begin: at a turn, or in one that is too long at any line's start. Not between a
            // stamp and what it is the stamp of.
            if (chars >= ChatPage.Chars && at + line.Length > ChatPage.Rest && (ChatPage.StartsTurn(lines[^1])
                || chars >= ChatPage.MaxChars && (kind != ClaudeKind || LineChunks.EndsWithNewline(line) && !ChatStamp.BeginsEntry(line))))
            {
                more = true;
                return false;
            }
            lines.Add(kind != ClaudeKind && !ChatStamp.BeginsEntry(line) ? ChatStamp.OfPlace(at).Into(line) : line);
            places.Add(at);
            chars += line.Length;
            first = at;
            return true;
        }, ct).ConfigureAwait(false);
        if (!found) return null;
        lines.Reverse();
        places.Reverse();
        return new ChatPage(kind == ClaudeKind ? Stamped(lines, places) : lines, more ? ChatPage.CursorOf(first) : null);
    }

    /// <summary>
    /// Where the first of the lines a cursor names stands. A later one counts only when those before it are nowhere in the record,
    /// because the disk refused them. Null when none is there.
    /// </summary>
    private async Task<long?> PlaceOfAsync(Func<string, int> rankOf, CancellationToken ct)
    {
        (int Rank, long Place)? best = null;
        await store.ReadBackAsync(kind, chatId, null, (at, line) =>
        {
            if (rankOf(line) is >= 0 and var rank && (best is null || rank < best.Value.Rank)) best = (rank, at);
            return best is not { Rank: 0 };
        }, ct).ConfigureAwait(false);
        return best?.Place;
    }

    /// <summary>What the chat had done in front of <paramref name="before"/>. Page by page, so that a long record holds up nobody's writes. Null as <see cref="ReadPageAsync"/>.</summary>
    internal async Task<ChatTotals?> ReadTotalsAsync(string before, CancellationToken ct)
    {
        var totals = new ChatTotals();
        for (string? at = before; at is not null;)
        {
            if (await ReadPageAsync(at, ct).ConfigureAwait(false) is not { } page) return null;
            totals.AddPage(kind == ClaudeKind, page.Lines);
            at = page.Before;
        }
        return totals;
    }

    /// <summary>A page of <c>/claude</c>'s stream with a stamp, by its place, in front of what was recorded before there were stamps.</summary>
    private static List<string> Stamped(List<string> lines, List<long> places)
    {
        var stamped = new List<string>(lines.Count);
        var (lineStart, old) = (true, true);
        for (var i = 0; i < lines.Count; i++)
        {
            // From the first stamp on, everything has one.
            old = old && !ChatStamp.BeginsEntry(lines[i]);
            if (old && lineStart && !ChatPage.StartsTurn(lines[i]))
                stamped.Add(Convert.ToBase64String(ChatStamp.OfPlace(places[i]).Line()));
            stamped.Add(lines[i]);
            lineStart = LineChunks.EndsWithNewline(lines[i]);
        }
        return stamped;
    }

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
