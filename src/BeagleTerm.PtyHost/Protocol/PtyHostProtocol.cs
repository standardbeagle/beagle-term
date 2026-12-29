using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.PtyHost.Protocol;

/// <summary>
/// The wire between a session server and the PTY host (docs/design/live-upgrade.md §10). Compiled into
/// both: the host's copy is whatever build started it, the daemon's is current, and the two must keep
/// understanding each other across builds — that is the point of the host.
///
/// <para><b>Versioning.</b> <see cref="Version"/> is the protocol a host speaks; a daemon accepts any
/// host whose version is in [<see cref="MinVersion"/>, <see cref="Version"/>]. Within a version, changes
/// are additive only: a new message or field is used by a daemon only when the host lists the matching
/// entry of <see cref="Features"/> in its <c>welcome</c>, and either side ignores fields it does not
/// know. A change that cannot be made that way is a new <see cref="Version"/> and a new pipe name
/// (<see cref="PipeName"/>), so an old host keeps its terminals until they end and a new one serves new
/// terminals: the rare full restart, whose cut-off work the shutdown ledger brings back.</para>
///
/// <para><b>Frames.</b> <c>u32 length (little endian, of what follows) | u8 kind | payload</c>.
/// <see cref="KindControl"/>: a UTF-8 JSON object with an <c>op</c>. <see cref="KindOutput"/>:
/// <c>u32 session | u64 offset | bytes</c>, the offset being the session's absolute output position of
/// the first byte. <see cref="KindInput"/>: <c>u32 session | bytes</c>.</para>
/// </summary>
public static class PtyHostProtocol
{
    /// <summary>The protocol this build's host speaks.</summary>
    public const int Version = 1;

    /// <summary>The oldest host protocol this build's daemon can drive.</summary>
    public const int MinVersion = 1;

    public const byte KindControl = 1;
    public const byte KindOutput = 2;
    public const byte KindInput = 3;

    /// <summary>A frame larger than this is a broken peer: the reader stops rather than allocate it.</summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>Output is forwarded in pieces of at most this many bytes.</summary>
    public const int MaxOutputChunk = 64 * 1024;

    /// <summary>The longest note a session keeps, in characters (a frame must carry it back in a <c>list</c>). A longer one is refused, and the last one stays.</summary>
    public const int MaxNoteChars = 1024 * 1024;

    /// <summary>What a version-1 host can do beyond the core (<c>hello/spawn/attach/input/resize/kill/close</c>).</summary>
    public static class Features
    {
        /// <summary><c>list</c>: every session the host holds, with whether a client has it.</summary>
        public const string List = "list";
        /// <summary><c>kill</c> with <c>tree: true</c> ends the child's whole process tree.</summary>
        public const string KillTree = "kill-tree";
        /// <summary><c>detach</c>: give a session up without ending it.</summary>
        public const string Detach = "detach";

        /// <summary>
        /// <c>spawn {stdio: true}</c>: a child over plain stdin/stdout/stderr pipes instead of a pseudoconsole (a
        /// line-protocol agent such as <c>/claude</c>). Its stdout is the session's output, with the same offsets,
        /// ring, <c>attach</c>/<c>gap</c>/<c>taken</c>/<c>detach</c>/<c>kill</c>; input frames go to its stdin; each
        /// stderr line goes to the holder as <c>{op: "stderr", session, line}</c>; <c>resize</c> does nothing. A host
        /// without it would start a PTY for the same request, so a daemon sends it only to a host that lists it.
        /// </summary>
        public const string Stdio = "stdio";

        /// <summary>
        /// <c>note {session, note}</c>: the holder leaves a string beside the session, replacing the one before it; and
        /// <c>list {notes: true}</c> returns it with <c>sent</c>, the offset up to which output was sent to the last
        /// holder. The host never reads it. It is how a session server that CRASHED hands its terminals on: what the
        /// next one needs to know about a terminal lives exactly as long as the terminal, in the process that has it,
        /// and is written to no disk (it carries the terminal's tokens). Docs: live-upgrade.md §10.7.
        /// </summary>
        public const string Note = "note";

        /// <summary>
        /// <c>spawn</c>/<c>attach {acks: true}</c>: the holder acknowledges this session's output with <c>ack {session,
        /// offset}</c> once it is in its screen. The offset is an absolute output position; one that was never sent, or lies
        /// behind the last, is ignored. The host then reads no further ahead than its ring holds, so a session server that
        /// goes away has lost nothing that is not still here, and <c>list {notes: true}</c> also returns <c>acked</c>. It says
        /// nothing about a window having shown the output. A holder that does not say <c>acks</c> is treated as before.
        /// </summary>
        public const string Ack = "ack";

        /// <summary>
        /// <c>spawn</c>/<c>resize {xPixels, yPixels}</c>: the terminal's size in pixels beside its cells, set before the
        /// program of a <c>spawn</c> runs. Absent or 0: not known. Nothing on Windows, whose pseudoconsole has none.
        /// </summary>
        public const string PixelSize = "pixel-size";

        public static readonly string[] All = [List, KillTree, Detach, Stdio, Note, Ack, PixelSize];
    }

    /// <summary>
    /// Whether an input frame of this many bytes is continued by the next one of its session: a full frame is, so a paste of many
    /// frames is still one input. One that ends with a full frame is ended by an empty one (<c>PtyHostClient.SendInput</c>).
    /// </summary>
    public static bool InputContinues(int bytes) => bytes == MaxOutputChunk;

    /// <summary>
    /// The host's pipe for one BeagleTerm instance and protocol version. Pipe names are machine-wide on
    /// Windows, so the user's name is part of it (the pipe is also created current-user-only).
    /// </summary>
    public static string PipeName(string instance, string user) =>
        $"beagle-ptyhost-{Sanitize(user)}-{Sanitize(instance)}-v{Version}";

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? char.ToLowerInvariant(c) : '_');
        return sb.Length == 0 ? "_" : sb.Length > 40 ? sb.ToString(0, 40) : sb.ToString();
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

/// <summary>One frame read off the wire.</summary>
public readonly record struct PtyHostFrame(byte Kind, byte[] Payload)
{
    public JsonObject Control() =>
        JsonNode.Parse(Payload)?.AsObject() ?? throw new InvalidDataException("empty control frame");

    /// <summary>The session, offset and data of an output frame.</summary>
    public (uint Session, long Offset, ReadOnlyMemory<byte> Data) Output() =>
        Payload.Length < 12
            ? throw new InvalidDataException("short output frame")
            : (BinaryPrimitives.ReadUInt32LittleEndian(Payload), (long)BinaryPrimitives.ReadUInt64LittleEndian(Payload.AsSpan(4)), Payload.AsMemory(12));

    /// <summary>The session and data of an input frame.</summary>
    public (uint Session, ReadOnlyMemory<byte> Data) Input() =>
        Payload.Length < 4
            ? throw new InvalidDataException("short input frame")
            : (BinaryPrimitives.ReadUInt32LittleEndian(Payload), Payload.AsMemory(4));
}

/// <summary>Reads and writes frames. Writing is not synchronised here: each side has one writer.</summary>
public static class PtyHostFrames
{
    public static async Task<PtyHostFrame?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        if (!await FillAsync(stream, header, ct).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < 1 || length > PtyHostProtocol.MaxFrameBytes) throw new InvalidDataException($"bad frame length {length}");
        var payload = new byte[length - 1];
        if (payload.Length > 0 && !await FillAsync(stream, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("the peer closed the pipe inside a frame");
        return new PtyHostFrame(header[4], payload);
    }

    private static async Task<bool> FillAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new EndOfStreamException("the peer closed the pipe inside a frame");
            }
            read += n;
        }
        return true;
    }

    public static byte[] Control(object message)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), PtyHostProtocol.Json);
        return Frame(PtyHostProtocol.KindControl, json, ReadOnlySpan<byte>.Empty);
    }

    public static byte[] Control(JsonObject message) =>
        Frame(PtyHostProtocol.KindControl, Encoding.UTF8.GetBytes(message.ToJsonString(PtyHostProtocol.Json)), ReadOnlySpan<byte>.Empty);

    public static byte[] Output(uint session, long offset, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(head, session);
        BinaryPrimitives.WriteUInt64LittleEndian(head[4..], (ulong)offset);
        return Frame(PtyHostProtocol.KindOutput, head, data);
    }

    public static byte[] Input(uint session, ReadOnlySpan<byte> data)
    {
        Span<byte> head = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(head, session);
        return Frame(PtyHostProtocol.KindInput, head, data);
    }

    private static byte[] Frame(byte kind, ReadOnlySpan<byte> head, ReadOnlySpan<byte> body)
    {
        var length = 1 + head.Length + body.Length;
        if (length > PtyHostProtocol.MaxFrameBytes) throw new ArgumentException("frame too large");
        var frame = new byte[4 + length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)length);
        frame[4] = kind;
        head.CopyTo(frame.AsSpan(5));
        body.CopyTo(frame.AsSpan(5 + head.Length));
        return frame;
    }
}
