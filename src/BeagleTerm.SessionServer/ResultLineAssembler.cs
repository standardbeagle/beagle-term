using System.Buffers;
using System.Text.Json;
using BeagleTerm.Agents;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Recognises the end of a /claude turn in the bytes its process writes (B11). The CLI speaks
/// JSON Lines over a pipe, and the read loop is chunked, not line-framed — a result line can
/// straddle two reads or share one with other lines — so this assembles lines from chunks and
/// tests each complete one.
///
/// <para>
/// Pipes mode only, and run on the read loop's own buffer AFTER the chunk is in the ring and
/// OUTSIDE the pump's lock: parsing JSON under that lock would stall attach and delivery.
/// </para>
/// <para>
/// The scan is on raw bytes: a raw <c>0x0A</c> cannot occur inside a JSON string and no UTF-8
/// continuation byte is <c>0x0A</c>. Each line has one trailing <c>\r</c> removed, is started at
/// its first <c>{</c>, and parsed; only a line whose TOP-LEVEL <c>type</c> is the string
/// <c>"result"</c> ends a turn — never a substring, since a tool's output can carry the text
/// <c>"type":"result"</c> inside a nested value. A line longer than the cap cannot be judged:
/// the caller is told (it marks the open turn uncertain) and the bytes up to the next newline are
/// discarded.
/// </para>
/// </summary>
internal sealed class ResultLineAssembler
{
    /// <summary>The tail cap: one line longer than this cannot be judged.</summary>
    public const int DefaultMaxLineBytes = 4 * 1024 * 1024;

    private readonly int _maxLineBytes;
    private readonly ArrayBufferWriter<byte> _tail = new();
    private bool _discarding;

    public ResultLineAssembler(int maxLineBytes = DefaultMaxLineBytes, bool startMidStream = false)
    {
        _maxLineBytes = maxLineBytes;
        // Started on a stream already under way: the first bytes may be the middle of a line, which
        // must not be judged as if it were a whole one.
        _discarding = startMidStream;
    }

    /// <summary>Bytes held for a line not yet terminated. Tests.</summary>
    internal int TailBytes => _tail.WrittenCount;

    /// <summary>
    /// The partial line it holds and whether it is skipping the rest of one, for a live upgrade: the adopter reads
    /// the next byte of the same stream, so a line cut by the handover is judged whole there, once.
    /// </summary>
    internal (byte[] Tail, bool Discarding) ExportForHandover() => (_tail.WrittenSpan.ToArray(), _discarding);

    /// <summary>An assembler that carries on from <see cref="ExportForHandover"/>.</summary>
    internal static ResultLineAssembler FromHandover(byte[] tail, bool discarding, int maxLineBytes = DefaultMaxLineBytes)
    {
        var assembler = new ResultLineAssembler(maxLineBytes);
        if (tail.Length > maxLineBytes) { assembler._discarding = true; return assembler; }
        assembler._tail.Write(tail);
        assembler._discarding = discarding;
        return assembler;
    }

    /// <summary>
    /// Feeds one chunk. <paramref name="onResult"/> is called with the outcome for each complete
    /// result line (<c>done</c>, <c>failed</c>, or null when the line says neither), and
    /// <paramref name="onOverflow"/> once for each line too long to judge.
    /// </summary>
    public void Feed(ReadOnlySpan<byte> chunk, Action<string?> onResult, Action onOverflow)
    {
        while (!chunk.IsEmpty)
        {
            var newline = chunk.IndexOf((byte)'\n');
            if (newline < 0)
            {
                if (_discarding) return;
                if ((long)_tail.WrittenCount + chunk.Length > _maxLineBytes)
                {
                    Overflow(onOverflow);
                    return;
                }
                _tail.Write(chunk);
                return;
            }

            var segment = chunk[..newline];
            chunk = chunk[(newline + 1)..];

            if (_discarding)
            {
                _discarding = false;
                continue;
            }

            if (_tail.WrittenCount > 0)
            {
                if ((long)_tail.WrittenCount + segment.Length > _maxLineBytes)
                {
                    _tail.Clear();
                    onOverflow();
                    continue;
                }
                _tail.Write(segment);
                Judge(_tail.WrittenSpan, onResult);
                _tail.Clear();
            }
            else if (segment.Length > _maxLineBytes)
            {
                onOverflow();
            }
            else
            {
                Judge(segment, onResult);
            }
        }
    }

    private void Overflow(Action onOverflow)
    {
        _tail.Clear();
        _discarding = true;
        onOverflow();
    }

    private static void Judge(ReadOnlySpan<byte> line, Action<string?> onResult)
    {
        if (TryReadResult(line, out var outcome)) onResult(outcome);
    }

    /// <summary>
    /// Whether <paramref name="line"/> (no newline) is a result record, and if so its outcome:
    /// <c>failed</c> when <c>is_error</c> is true, <c>done</c> when it is false or the
    /// <c>subtype</c> is <c>success</c>, otherwise null. The field names were not verified against
    /// the CLI (the page only reads cost and usage from a result), so an unrecognised result still
    /// ends the turn, with no outcome.
    /// </summary>
    public static bool TryReadResult(ReadOnlySpan<byte> line, out string? outcome)
    {
        outcome = null;
        if (!line.IsEmpty && line[^1] == (byte)'\r') line = line[..^1];
        var brace = line.IndexOf((byte)'{');
        if (brace < 0) return false;
        line = line[brace..];

        try
        {
            var reader = new Utf8JsonReader(line, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;

            string? type = null;
            string? subtype = null;
            bool? isError = null;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return false;
                var name = reader.ValueSpan;
                var escaped = reader.ValueIsEscaped;
                if (!reader.Read()) return false;

                if (!escaped && name.SequenceEqual("type"u8))
                    type = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                else if (!escaped && name.SequenceEqual("subtype"u8))
                    subtype = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                else if (!escaped && name.SequenceEqual("is_error"u8))
                    isError = reader.TokenType switch
                    {
                        JsonTokenType.True => true,
                        JsonTokenType.False => false,
                        _ => null,
                    };
                // A container value (one of ours with the wrong type, or anything else) is skipped
                // whole, so a nested "type":"result" is never read as the record's own.
                reader.Skip();
            }

            if (!string.Equals(type, "result", StringComparison.Ordinal)) return false;
            outcome = isError switch
            {
                true => AgentTurnOutcomes.Failed,
                false => AgentTurnOutcomes.Done,
                null => string.Equals(subtype, "success", StringComparison.Ordinal) ? AgentTurnOutcomes.Done : null,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
