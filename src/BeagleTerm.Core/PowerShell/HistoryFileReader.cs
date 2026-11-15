using System.Text;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Reads the last N entries of a PSReadLine history file without reading the rest of it.
///
/// <para>
/// The file only ever grows — a long-lived machine's is megabytes and tens of thousands of lines —
/// and every caller wants its END: <c>ps.getHistory</c> the last 500 entries for ArrowUp, the
/// history completion provider the last 1000. Reading it whole (<c>File.ReadAllLines</c>) made each
/// call cost the size of the user's entire history, and the frontend used to ask after every
/// command. This reads backwards in growing chunks until it holds enough entries, and caches the
/// answer by (path, length, last-write time), so an unchanged file costs one <c>stat</c>.
/// </para>
/// <para>
/// Entries are joined across PSReadLine's continuation format (every line of a multi-line command
/// but the last ends with a backtick), exactly as the whole-file parse did. A chunk that starts
/// mid-file can begin mid-line, or in the middle of a continued entry, so the first line and the
/// first entry of any window that does not reach the start of the file are discarded and the
/// window is grown until enough complete entries remain.
/// </para>
/// </summary>
internal static class HistoryFileReader
{
    internal const int DefaultChunkBytes = 64 * 1024;

    /// <summary>
    /// The most of a history file's tail one read will hold. Enough for thousands of ordinary
    /// entries; a tail made of a few enormous ones yields fewer entries rather than the whole file.
    /// </summary>
    internal const int MaxTailBytes = 4 * 1024 * 1024;

    private sealed record CacheEntry(long Length, DateTime LastWriteUtc, IReadOnlyList<string> Entries);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<(string Path, int Max), CacheEntry> Cache = new();

    /// <summary>
    /// The last <paramref name="maxEntries"/> entries of <paramref name="path"/>, from the cache
    /// when the file's length and last-write time are unchanged. Empty when the file is missing.
    /// </summary>
    public static IReadOnlyList<string> Read(string path, int maxEntries)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return [];

        var key = (Path.GetFullPath(path), maxEntries);
        var length = info.Length;
        var lastWrite = info.LastWriteTimeUtc;
        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out var hit) && hit.Length == length && hit.LastWriteUtc == lastWrite)
                return hit.Entries;
        }

        var entries = ReadTail(path, maxEntries, DefaultChunkBytes, out _).AsReadOnly();
        lock (CacheLock)
        {
            // Keyed by what was stat'ed BEFORE the read: an append racing the read leaves a
            // stale key, so the next call re-reads rather than trusting a half-seen file.
            Cache[key] = new CacheEntry(length, lastWrite, entries);
        }
        return entries;
    }

    /// <summary>
    /// Reads backwards from the end of the file in chunks (doubling from
    /// <paramref name="initialChunkBytes"/>) until the window holds more than
    /// <paramref name="maxEntries"/> complete entries or reaches the start of the file.
    /// </summary>
    internal static List<string> ReadTail(string path, int maxEntries, int initialChunkBytes, out long bytesRead,
        int maxWindowBytes = MaxTailBytes)
    {
        bytesRead = 0;
        if (maxEntries <= 0) return [];

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
        var end = fs.Length;
        var start = end;
        var chunk = (long)Math.Max(1, initialChunkBytes);
        var buffer = Array.Empty<byte>();

        while (true)
        {
            // Never grow the window past maxWindowBytes, even on the doubling step.
            var newStart = Math.Max(Math.Max(0, start - chunk), end - Math.Max(1, maxWindowBytes));
            chunk *= 2;

            // Prepend the newly read range to what is already held.
            var added = (int)(start - newStart);
            var grown = new byte[buffer.Length + added];
            fs.Position = newStart;
            fs.ReadExactly(grown, 0, added);
            Buffer.BlockCopy(buffer, 0, grown, added, buffer.Length);
            buffer = grown;
            bytesRead += added;
            start = newStart;

            var atFileStart = start == 0;
            var atCap = !atFileStart && buffer.Length >= maxWindowBytes;
            var offset = 0;
            if (!atFileStart)
            {
                // The window begins mid-line: drop through the first newline. A '\n' byte never
                // occurs inside a UTF-8 multi-byte sequence, so the cut is always on a character.
                var newline = Array.IndexOf(buffer, (byte)'\n');
                if (newline < 0)
                {
                    // A tail with no line break in the whole window (one enormous entry, or a
                    // file that is not a history file): give up rather than read the file whole.
                    if (atCap) return [];
                    continue;
                }
                offset = newline + 1;
            }
            else if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                offset = 3;
            }

            var entries = Parse(Encoding.UTF8.GetString(buffer, offset, buffer.Length - offset));

            if (atFileStart)
                return entries.Count > maxEntries ? entries.GetRange(entries.Count - maxEntries, maxEntries) : entries;

            // The first entry may be the tail of a continued command whose head is further back;
            // only the ones after it are known to be whole.
            if (entries.Count > maxEntries)
                return entries.GetRange(entries.Count - maxEntries, maxEntries);

            // The window is as large as it is allowed to get: answer with the entries it holds
            // that are known to be whole, fewer than asked for, instead of growing toward the
            // whole file (a few enormous entries at the end used to read all of it into memory).
            if (atCap)
                return entries.Count > 1 ? entries.GetRange(1, entries.Count - 1) : [];
        }
    }

    /// <summary>The PSReadLine history format: one entry per line, backtick-continued.</summary>
    internal static List<string> Parse(string text)
    {
        var entries = new List<string>();
        var continuation = new StringBuilder();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (line.EndsWith('`'))
            {
                continuation.Append(line, 0, line.Length - 1).Append('\n');
                continue;
            }
            continuation.Append(line);
            if (continuation.Length > 0 && !string.IsNullOrWhiteSpace(continuation.ToString()))
                entries.Add(continuation.ToString());
            continuation.Clear();
        }
        if (continuation.Length > 0)
            entries.Add(continuation.ToString());
        return entries;
    }
}
