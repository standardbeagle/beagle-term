using System.Buffers;
using System.Buffers.Text;
using System.IO.Compression;
using System.Text.Json;

namespace BeagleTerm.Terminal;

/// <summary>
/// Compressed output: how a session server sends terminals' output to a window that asked for it, on one connection.
///
/// <para>Each terminal has a stream of its own, so what one terminal shows never changes the size of another's output. A stream
/// begins with a notification, <c>$/outputStream {stream, method, idName, id}</c>, and goes on in lines that are not JSON:
/// <c>~STREAM SEQ BASE64</c>, where SEQ is the output's number or <c>-</c>. The Brotli data of a line ends in a flush, so a line can be
/// read as soon as it is there. A stream number that begins again belongs to the terminal named last. Output in plain notifications may
/// come between the lines and is no part of the stream.</para>
///
/// <para>Compressed sizes can say something about a terminal's contents to somebody who sees the encrypted traffic and can also
/// place text in that terminal. That is what the two switches are for (docs/design/typing-latency.md).</para>
/// </summary>
internal static class CompressedOutput
{
    /// <summary>The parameter of <c>health</c> a window asks with. A session server that does not know it goes on in plain notifications.</summary>
    internal const string Param = "outputCodec";
    internal const string Brotli = "br";
    internal const string StreamMethod = "$/outputStream";
    internal const byte LineMark = (byte)'~';

    /// <summary>The most output one line stands for. More goes in a plain notification, and a line that says more is an error.</summary>
    internal const int MaxOutputBytes = 1024 * 1024;

    /// <summary>The terminals that have a stream at the same time on one connection; the one that was silent longest gives its own up.</summary>
    internal const int MaxStreams = 32;

    // 256 KB are remembered: a few screens of a full-screen program. Quality 4 is the first that finds repeats further back well.
    internal const int Quality = 4;
    internal const int WindowBits = 18;
}

/// <summary>The session server's half, for one connection. Not thread-safe: a line must be written before the next one is made.</summary>
internal sealed class OutputCompressor : IDisposable
{
    private sealed class Entry(object terminal, int number)
    {
        internal object Terminal = terminal;
        internal readonly int Number = number;
        internal BrotliEncoder Encoder = new(CompressedOutput.Quality, CompressedOutput.WindowBits);
        internal long LastUsed;
    }

    private readonly List<Entry> _streams = [];
    private ArrayBufferWriter<byte> _line = new(4096);
    private long _uses;

    /// <summary>The terminals that have a stream now (tests).</summary>
    internal int StreamCount => _streams.Count;

    /// <summary>
    /// The lines for <paramref name="raw"/>, good until the next call. <paramref name="terminal"/> is told apart by reference;
    /// its names are only used when its stream begins.
    /// </summary>
    internal ReadOnlyMemory<byte> Encode(object terminal, string method, string idName, string id, ReadOnlySpan<byte> raw, long? seq)
    {
        if (raw.Length > CompressedOutput.MaxOutputBytes) throw new ArgumentOutOfRangeException(nameof(raw));
        // A repaint's line can be large, and there is one for each connection: it is not kept.
        if (_line.Capacity > 256 * 1024) _line = new(4096);
        _line.ResetWrittenCount();

        var stream = StreamOf(terminal, out var begins);
        if (begins) WriteStart(stream.Number, method, idName, id);

        var compressed = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(raw.Length) + 64);
        try
        {
            var length = Compress(ref stream.Encoder, raw, compressed);
            var line = _line.GetSpan(48 + Base64.GetMaxEncodedToUtf8Length(length));
            var at = 0;
            line[at++] = CompressedOutput.LineMark;
            at += Format(stream.Number, line[at..]);
            line[at++] = (byte)' ';
            if (seq is { } n) at += Format(n, line[at..]);
            else line[at++] = (byte)'-';
            line[at++] = (byte)' ';
            if (Base64.EncodeToUtf8(compressed.AsSpan(0, length), line[at..], out _, out var written) != OperationStatus.Done)
                throw new InvalidOperationException("base64 encoding stopped");
            at += written;
            line[at++] = (byte)'\n';
            _line.Advance(at);
        }
        finally { ArrayPool<byte>.Shared.Return(compressed); }
        return _line.WrittenMemory;
    }

    private static int Compress(ref BrotliEncoder encoder, ReadOnlySpan<byte> raw, byte[] destination)
    {
        var length = 0;
        while (!raw.IsEmpty)
        {
            var status = encoder.Compress(raw, destination.AsSpan(length), out var consumed, out var written, isFinalBlock: false);
            raw = raw[consumed..];
            length += written;
            if (status != OperationStatus.Done) throw new InvalidOperationException($"compression stopped: {status}");
        }
        if (encoder.Flush(destination.AsSpan(length), out var flushed) != OperationStatus.Done)
            throw new InvalidOperationException("compression could not be flushed");
        return length + flushed;
    }

    private static int Format(long value, Span<byte> destination) =>
        Utf8Formatter.TryFormat(value, destination, out var written) ? written : throw new InvalidOperationException("a number did not fit its line");

    private Entry StreamOf(object terminal, out bool begins)
    {
        begins = false;
        Entry? oldest = null;
        foreach (var one in _streams)
        {
            if (ReferenceEquals(one.Terminal, terminal))
            {
                one.LastUsed = ++_uses;
                return one;
            }
            if (oldest is null || one.LastUsed < oldest.LastUsed) oldest = one;
        }

        begins = true;
        if (_streams.Count < CompressedOutput.MaxStreams)
        {
            _streams.Add(oldest = new Entry(terminal, _streams.Count));
        }
        else
        {
            oldest!.Encoder.Dispose();
            oldest.Encoder = new(CompressedOutput.Quality, CompressedOutput.WindowBits);
            oldest.Terminal = terminal;
        }
        oldest.LastUsed = ++_uses;
        return oldest;
    }

    private void WriteStart(int stream, string method, string idName, string id)
    {
        using (var w = new Utf8JsonWriter(_line))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc"u8, "2.0"u8);
            w.WriteString("method"u8, CompressedOutput.StreamMethod);
            w.WriteStartObject("params"u8);
            w.WriteNumber("stream"u8, stream);
            w.WriteString("method"u8, method);
            w.WriteString("idName"u8, idName);
            w.WriteString("id"u8, id);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        _line.Write("\n"u8);
    }

    public void Dispose()
    {
        foreach (var one in _streams) one.Encoder.Dispose();
        _streams.Clear();
    }
}

/// <summary>
/// The window's half, for one connection: turns the lines back into the notifications they stand for. Not thread-safe; its reader is
/// the only caller. A line it cannot read is an <see cref="InvalidDataException"/>: from there on the terminal would show something else.
/// </summary>
internal sealed class OutputDecompressor : IDisposable
{
    private sealed class Entry(string method, string idName, string id) : IDisposable
    {
        internal readonly string Method = method;
        internal readonly string IdName = idName;
        internal readonly string Id = id;
        internal BrotliDecoder Decoder;
        public void Dispose() => Decoder.Dispose();
    }

    private readonly Entry?[] _streams = new Entry?[CompressedOutput.MaxStreams];

    private bool _begun;

    /// <summary>
    /// Whether this is compressed output. Before the first stream it is not, whatever it looks like: a host's login shell may
    /// print a line of its own.
    /// </summary>
    internal bool IsLine(ReadOnlySpan<byte> line) => _begun && !line.IsEmpty && line[0] == CompressedOutput.LineMark;

    /// <summary>A stream begins (<see cref="CompressedOutput.StreamMethod"/>).</summary>
    internal void Begin(JsonElement? @params)
    {
        if (@params is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("stream"u8, out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var stream)
            || stream < 0 || stream >= _streams.Length
            || Text(p, "method") is not { } method || Text(p, "idName") is not { } idName || Text(p, "id") is not { } id)
            throw new InvalidDataException("an output stream begins without saying whose it is");
        _streams[stream]?.Dispose();
        _streams[stream] = new Entry(method, idName, id);
        _begun = true;
    }

    private static string? Text(JsonElement p, string name) =>
        p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The notification a line stands for, as the session server sends it to a window that did not ask for compression.</summary>
    internal (string Method, JsonElement Params) Decode(ReadOnlySpan<byte> line)
    {
        line = line[1..];
        var space = line.IndexOf((byte)' ');
        if (space <= 0 || !Utf8Parser.TryParse(line[..space], out int number, out var used) || used != space
            || number < 0 || number >= _streams.Length || _streams[number] is not { } stream)
            throw new InvalidDataException("compressed output of no stream");
        line = line[(space + 1)..];
        space = line.IndexOf((byte)' ');
        if (space <= 0) throw new InvalidDataException("compressed output without its number");
        long? seq = null;
        if (!line[..space].SequenceEqual("-"u8))
            seq = Utf8Parser.TryParse(line[..space], out long n, out used) && used == space ? n : throw new InvalidDataException("compressed output with a wrong number");
        line = line[(space + 1)..];

        var compressed = ArrayPool<byte>.Shared.Rent(Base64.GetMaxDecodedFromUtf8Length(line.Length) + 1);
        var raw = ArrayPool<byte>.Shared.Rent(Math.Clamp(line.Length * 8, 4096, CompressedOutput.MaxOutputBytes));
        try
        {
            if (Base64.DecodeFromUtf8(line, compressed, out _, out var length) != OperationStatus.Done)
                throw new InvalidDataException("compressed output that is not base64");
            var written = Decompress(ref stream.Decoder, compressed.AsSpan(0, length), ref raw);
            return (stream.Method, Notification(stream, raw.AsSpan(0, written), seq));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    private static int Decompress(ref BrotliDecoder decoder, ReadOnlySpan<byte> source, ref byte[] raw)
    {
        var length = 0;
        while (true)
        {
            var status = decoder.Decompress(source, raw.AsSpan(length), out var consumed, out var written);
            source = source[consumed..];
            length += written;
            if (length > CompressedOutput.MaxOutputBytes) throw new InvalidDataException("compressed output that is too long");
            // It also asks for more input when the room ran out just as the input did: then it may still hold output.
            if (status == OperationStatus.NeedMoreData && source.IsEmpty && length < raw.Length) return length;
            if (status != OperationStatus.DestinationTooSmall && !(status == OperationStatus.NeedMoreData && source.IsEmpty)) throw new InvalidDataException($"compressed output that cannot be read: {status}");
            // One byte past the limit, so that output of just the limit is told from more.
            var larger = ArrayPool<byte>.Shared.Rent(Math.Min(raw.Length * 2, CompressedOutput.MaxOutputBytes + 1));
            raw.AsSpan(0, length).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(raw);
            raw = larger;
        }
    }

    private static JsonElement Notification(Entry stream, ReadOnlySpan<byte> raw, long? seq)
    {
        var json = new ArrayBufferWriter<byte>(64 + stream.Id.Length + Base64.GetMaxEncodedToUtf8Length(raw.Length));
        using (var w = new Utf8JsonWriter(json))
        {
            w.WriteStartObject();
            w.WriteString(stream.IdName, stream.Id);
            w.WriteBase64String("data"u8, raw);
            if (seq is { } n) w.WriteNumber("seq"u8, n);
            w.WriteEndObject();
        }
        var reader = new Utf8JsonReader(json.WrittenSpan);
        return JsonElement.ParseValue(ref reader);
    }

    public void Dispose()
    {
        for (var i = 0; i < _streams.Length; i++)
        {
            _streams[i]?.Dispose();
            _streams[i] = null;
        }
    }
}
