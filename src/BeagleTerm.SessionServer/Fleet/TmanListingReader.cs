using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Reads <c>tman ls --all --json</c> as it arrives, one run at a time: a busy runner's listing is tens of megabytes (12,700
/// records and 34 MB on 2026-12-21, over the 32 MB it was once held to), so it is never held whole and has no size at
/// which it stops being read. Only one run must fit in memory (<see cref="MaxRunChars"/>, far past any record tman writes).
/// </summary>
internal sealed class TmanListingReader
{
    /// <summary>The most one run (or one value beside the runs) may take. Past it the text is not a run listing.</summary>
    internal const int MaxRunChars = 16 * 1024 * 1024;

    private readonly List<TmanRunRecord> _finished = [];
    private readonly HashSet<string> _liveWrappers = new(StringComparer.Ordinal);
    private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = 32 });
    private bool _rooted, _runsNext, _inRuns, _sawRuns, _done;

    /// <summary>The listing <paramref name="stdout"/> carries, or null when it is not one, or was cut off.</summary>
    public static async Task<TmanRunListing?> ReadAsync(Stream stdout, CancellationToken ct)
    {
        // Through a decoder, as every other tman answer is: a byte that is not UTF-8 (a path) becomes U+FFFD, not a lost listing.
        using var text = new StreamReader(stdout, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: true);
        var listing = new TmanListingReader();
        var chars = new char[32 * 1024];
        var encoder = Encoding.UTF8.GetEncoder();   // stateful: a surrogate pair may fall across two reads
        var held = new byte[128 * 1024];
        var length = 0;
        while (true)
        {
            var n = await text.ReadAsync(chars.AsMemory(), ct).ConfigureAwait(false);
            var need = length + Encoding.UTF8.GetMaxByteCount(n + 1);
            if (need > held.Length) Array.Resize(ref held, Math.Max(need, held.Length * 2));
            length += encoder.GetBytes(chars.AsSpan(0, n), held.AsSpan(length), flush: n == 0);
            if (!listing.Take(held.AsSpan(0, length), final: n == 0, out var used)) return null;
            if (n == 0) return listing._done ? listing.Result : null;
            if (length - used > MaxRunChars) return null;
            held.AsSpan(used, length - used).CopyTo(held);
            length -= used;
        }
    }

    /// <summary>The listing in <paramref name="json"/>, by the same rules; null when it is not one.</summary>
    public static TmanRunListing? Read(string json)
    {
        var listing = new TmanListingReader();
        return listing.Take(Encoding.UTF8.GetBytes(json), final: true, out _) && listing._done ? listing.Result : null;
    }

    private TmanRunListing? Result => _sawRuns ? new TmanRunListing(_finished, _liveWrappers) : null;

    /// <summary>
    /// Takes the whole runs in <paramref name="data"/>. <paramref name="used"/> is how much of it is done with; the rest is an
    /// unfinished value, to be given again with more after it. False when this is not a run listing.
    /// </summary>
    private bool Take(ReadOnlySpan<byte> data, bool final, out int used)
    {
        var reader = new Utf8JsonReader(data, final, _state);
        used = 0;
        try
        {
            // After the listing only white space may follow: anything else is a program that went wrong, whatever it printed first.
            if (_done) return data.IndexOfAnyExcept(" \t\r\n"u8) < 0 && (used = data.Length) >= 0;
            while (!_done)
            {
                var before = reader;
                if (!reader.Read()) { reader = before; break; }
                if (!_rooted)
                {
                    _rooted = true;
                    if (reader.TokenType == JsonTokenType.StartArray) _inRuns = _sawRuns = true;
                    else if (reader.TokenType != JsonTokenType.StartObject) return false;
                }
                else if (_inRuns)
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        _inRuns = false;
                        if (reader.CurrentDepth == 0) _done = true;
                    }
                    else if (reader.TokenType != JsonTokenType.StartObject) { if (!reader.TrySkip()) { reader = before; break; } }
                    else if (JsonDocument.TryParseValue(ref reader, out var run)) { using (run) Take(run.RootElement); }
                    else { reader = before; break; }
                }
                else if (reader.TokenType == JsonTokenType.EndObject) _done = true;
                else if (reader.TokenType == JsonTokenType.PropertyName) _runsNext = reader.ValueTextEquals("runs"u8) || reader.ValueTextEquals("Runs"u8);
                else if (_runsNext)
                {
                    if (reader.TokenType != JsonTokenType.StartArray) return false;
                    _runsNext = false;
                    _inRuns = _sawRuns = true;
                }
                else if (!reader.TrySkip()) { reader = before; break; }
            }
        }
        catch (JsonException) { return false; }
        used = (int)reader.BytesConsumed;
        _state = reader.CurrentState;
        if (!_done) return true;
        if (data[used..].IndexOfAnyExcept(" \t\r\n"u8) >= 0) return false;
        used = data.Length;
        return true;
    }

    private void Take(JsonElement run)
    {
        if (TmanRunRecords.Record(run) is { } finished) _finished.Add(finished);
        else if (TmanRunRecords.WrapperOf(run) is { } wrapper) _liveWrappers.Add(wrapper);
    }
}
