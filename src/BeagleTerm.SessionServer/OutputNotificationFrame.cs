using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The wire frame of one PTY output notification —
/// <c>{"jsonrpc":"2.0","method":M,"params":{ID_NAME:ID,"data":"&lt;base64&gt;"}}\n</c> — written as
/// UTF-8 straight from the chunk's raw bytes.
///
/// <para>
/// This is the hottest write the daemon makes (one per PTY read), and it used to cost, per 4 KB
/// chunk: a base64 string (~11 KB), an anonymous object and a dictionary serialized by reflection
/// into a JSON string (~11 KB more), a closure, a <see cref="CancellationTokenSource"/> and its
/// timer, and a <see cref="StreamWriter"/> pass that transcoded the string back to UTF-8 in 1 KB
/// pieces — about eleven socket writes for one line. Here everything but the base64 is the same
/// for every chunk of a PTY, so it is serialized once, at construction, with the protocol's own
/// encoder (<see cref="Utf8JsonWriter"/> with default options, as <c>JsonRpcProtocol</c> uses), and
/// a frame is <c>prefix + base64(raw) + suffix</c> in one pooled buffer, sized exactly.
/// </para>
/// <para>
/// Param names, values and order are what <c>JsonRpcProtocol.SerializeNotification(method, new
/// { idName = id, data })</c> produced; <c>OutputNotificationFrameGoldenTests</c> pins that the
/// two parse to the same JSON. The only textual difference is that base64's <c>+</c> is written
/// literally where the serializer escaped it as <c>+</c> — the same JSON string.
/// </para>
/// </summary>
internal sealed class OutputNotificationFrame
{
    private static readonly byte[] Suffix = "\"}}\n"u8.ToArray();

    private readonly byte[] _prefix;

    /// <param name="method">The notification method (<c>process.output</c>, <c>output</c>).</param>
    /// <param name="idName">The id's param name (<c>processId</c>, <c>sessionId</c>).</param>
    /// <param name="id">The PTY's id.</param>
    public OutputNotificationFrame(string method, string idName, string id)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc"u8, "2.0"u8);
            w.WriteString("method"u8, method);
            w.WritePropertyName("params"u8);
            w.WriteStartObject();
            w.WriteString(idName, id);
            w.WritePropertyName("data"u8);
            w.Flush(); // ...,"data":  — the value is written per frame
        }
        _prefix = [.. buffer.WrittenSpan, (byte)'"'];
    }

    /// <summary>The exact frame length for <paramref name="rawLength"/> bytes of output.</summary>
    public int FrameLength(int rawLength) =>
        checked(_prefix.Length + Base64.GetMaxEncodedToUtf8Length(rawLength) + Suffix.Length);

    /// <summary>
    /// The frame for <paramref name="raw"/> in a buffer rented from <see cref="ArrayPool{T}.Shared"/>:
    /// the first <paramref name="length"/> bytes, newline-terminated. The caller returns the buffer
    /// once the write has completed.
    /// </summary>
    public byte[] Rent(ReadOnlySpan<byte> raw, out int length)
    {
        length = FrameLength(raw.Length);
        var frame = ArrayPool<byte>.Shared.Rent(length);
        Write(raw, frame);
        return frame;
    }

    /// <summary>Writes the frame for <paramref name="raw"/> into <paramref name="destination"/>; returns its length.</summary>
    public int Write(ReadOnlySpan<byte> raw, Span<byte> destination)
    {
        _prefix.CopyTo(destination);
        var at = _prefix.Length;
        var status = Base64.EncodeToUtf8(raw, destination[at..], out _, out var written);
        if (status != OperationStatus.Done)
            throw new InvalidOperationException($"base64 encoding stopped: {status}");
        at += written;
        Suffix.CopyTo(destination[at..]);
        return at + Suffix.Length;
    }

    /// <summary>The frame as a fresh array, exactly sized. Tests and cold paths.</summary>
    public byte[] ToArray(ReadOnlySpan<byte> raw)
    {
        var frame = new byte[FrameLength(raw.Length)];
        Write(raw, frame);
        return frame;
    }
}
