using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace BeagleTerm.Mosh;

/// <summary>What the other end sent does not follow the protocol. Its message names the rule, never the bytes.</summary>
internal sealed class MoshFormatException(string message) : Exception(message);

/// <summary>
/// One message of the state synchronisation protocol: "this is how you get from your state <see cref="From"/> to my state
/// <see cref="To"/>, I have yours up to <see cref="Ack"/>, and I will never again start from one before <see cref="Forget"/>".
/// </summary>
internal sealed record MoshInstruction(ulong From, ulong To, ulong Ack, ulong Forget, byte[] Diff)
{
    public const uint Version = 2;

    /// <summary>The state number that says the sender is ending the session.</summary>
    public const ulong Shutdown = ulong.MaxValue;

    /// <summary>The largest message taken apart. A full screen of coloured text is far below it.</summary>
    internal const int MaxPacked = 1 << 20, MaxUnpacked = 4 << 20;

    public byte[] Pack()
    {
        var w = new ProtoWriter();
        w.Number(1, Version);
        w.Number(2, From);
        w.Number(3, To);
        w.Number(4, Ack);
        w.Number(5, Forget);
        if (Diff.Length > 0) w.Bytes(6, Diff);
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(w.Written);
        return packed.ToArray();
    }

    public static MoshInstruction Unpack(byte[] packed) => Unpack(packed, out _);

    /// <param name="size">What was unpacked, in bytes; <see cref="MaxUnpacked"/> when that failed.</param>
    public static MoshInstruction Unpack(byte[] packed, out int size)
    {
        size = MaxUnpacked;
        ulong version = 0, from = 0, to = 0, ack = 0, forget = 0;
        byte[] diff = [];
        var unpacked = Inflate(packed);
        size = unpacked.Length;
        var r = new ProtoReader(unpacked);
        while (r.Next(out var field))
        {
            switch (field)
            {
                case 1: version = r.Number(); break;
                case 2: from = r.Number(); break;
                case 3: to = r.Number(); break;
                case 4: ack = r.Number(); break;
                case 5: forget = r.Number(); break;
                case 6: diff = r.Bytes().ToArray(); break;
                default: r.Skip(); break;
            }
        }
        if (version != Version) throw new MoshFormatException("a protocol version this client does not speak");
        return new MoshInstruction(from, to, ack, forget, diff);
    }

    /// <summary>Stops at <see cref="MaxUnpacked"/> while unpacking, not after: a few bytes can stand for gigabytes.</summary>
    private static byte[] Inflate(byte[] packed)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var z = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
            using var all = new MemoryStream();
            for (int n; (n = z.Read(buffer)) > 0;)
            {
                if (all.Length + n > MaxUnpacked) throw new MoshFormatException("a message larger than allowed");
                all.Write(buffer, 0, n);
            }
            return all.ToArray();
        }
        // IOException: what zlib says of a stream that wants a dictionary.
        catch (Exception ex) when (ex is InvalidDataException or IOException) { throw new MoshFormatException("a message that can't be unpacked"); }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}

/// <summary>A datagram's text: <c>my clock (2) | your clock, sent back (2) | message id (8) | last flag and part number (2) | part</c>.</summary>
internal readonly record struct MoshPart(ushort Clock, ushort ClockBack, ulong Message, ushort Number, bool Last, ReadOnlyMemory<byte> Data)
{
    public const int Header = 14;

    /// <summary>In place of a clock: none to send back.</summary>
    public const ushort NoClock = 0xffff;

    /// <summary>
    /// So that a datagram, sealed and with its IP and UDP headers, is within 1280 bytes: what every IPv6 path carries whole, and
    /// tunnels and VPNs too.
    /// </summary>
    public const int MaxData = 1280 - 48 - MoshSealer.Overhead - Header;

    public byte[] Write()
    {
        var text = new byte[Header + Data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(text, Clock);
        BinaryPrimitives.WriteUInt16BigEndian(text.AsSpan(2), ClockBack);
        BinaryPrimitives.WriteUInt64BigEndian(text.AsSpan(4), Message);
        BinaryPrimitives.WriteUInt16BigEndian(text.AsSpan(12), (ushort)(Number | (Last ? 0x8000 : 0)));
        Data.CopyTo(text.AsMemory(Header));
        return text;
    }

    public static MoshPart Read(byte[] text)
    {
        if (text.Length < Header) throw new MoshFormatException("a datagram that is too short");
        var number = BinaryPrimitives.ReadUInt16BigEndian(text.AsSpan(12));
        return new MoshPart(BinaryPrimitives.ReadUInt16BigEndian(text), BinaryPrimitives.ReadUInt16BigEndian(text.AsSpan(2)),
            BinaryPrimitives.ReadUInt64BigEndian(text.AsSpan(4)), (ushort)(number & 0x7fff), (number & 0x8000) != 0, text.AsMemory(Header));
    }

    public static IEnumerable<MoshPart> Split(byte[] message, ulong id, ushort clock, ushort clockBack)
    {
        var parts = Math.Max(1, (message.Length + MaxData - 1) / MaxData);
        for (var i = 0; i < parts; i++)
        {
            var at = i * MaxData;
            yield return new MoshPart(clock, clockBack, id, (ushort)i, i == parts - 1,
                message.AsMemory(at, Math.Min(MaxData, message.Length - at)));
        }
    }
}

/// <summary>Puts a message together from its parts, one message at a time: a newer one drops what an older one still lacks.</summary>
internal sealed class MoshAssembler
{
    internal const int MaxParts = 2048;

    private readonly SortedDictionary<int, ReadOnlyMemory<byte>> _parts = [];
    private ulong _message;
    private int _size;
    private int? _count;

    public byte[]? Add(MoshPart part)
    {
        if (part.Message < _message) return null;
        if (part.Message > _message) Start(part.Message);
        if (part.Number >= MaxParts || part.Number >= _count) { Start(_message); throw new MoshFormatException("a part beyond the last one"); }
        if (part.Last)
        {
            if (_count is { } known && known != part.Number + 1 || _parts.Count > 0 && _parts.Keys.Last() > part.Number)
            {
                Start(_message);
                throw new MoshFormatException("two last parts");
            }
            _count = part.Number + 1;
        }
        if (_parts.TryAdd(part.Number, part.Data)) _size += part.Data.Length;
        if (_size > MoshInstruction.MaxPacked) { Start(_message); throw new MoshFormatException("a message larger than allowed"); }
        if (_parts.Count != _count) return null;

        var whole = new byte[_size];
        var at = 0;
        foreach (var data in _parts.Values) { data.Span.CopyTo(whole.AsSpan(at)); at += data.Length; }
        Start(_message); // the same message sent again is put together again: its sender wants its answer
        return whole;
    }

    private void Start(ulong message)
    {
        _message = message;
        _parts.Clear();
        _size = 0;
        _count = null;
    }
}

/// <summary>What the user did, as the host is told: typed bytes, or a new size (<see cref="Keys"/> null).</summary>
internal readonly record struct MoshInput(byte[]? Keys, int Cols = 0, int Rows = 0)
{
    public static byte[] Write(IEnumerable<MoshInput> inputs)
    {
        var message = new ProtoWriter();
        foreach (var input in inputs)
        {
            var inner = new ProtoWriter();
            if (input.Keys is { } keys) inner.Bytes(4, keys);
            else { inner.Number(5, (ulong)input.Cols); inner.Number(6, (ulong)input.Rows); }
            var one = new ProtoWriter();
            one.Bytes(input.Keys is null ? 3 : 2, inner.Written);
            message.Bytes(1, one.Written);
        }
        return message.Written.ToArray();
    }

    internal static List<MoshInput> Read(byte[] diff)
    {
        var inputs = new List<MoshInput>();
        var r = new ProtoReader(diff);
        while (r.Next(out var field))
        {
            if (field != 1) { r.Skip(); continue; }
            var one = new ProtoReader(r.Bytes());
            while (one.Next(out var kind))
            {
                if (kind is not (2 or 3)) { one.Skip(); continue; }
                var inner = new ProtoReader(one.Bytes());
                byte[]? keys = null;
                int cols = 0, rows = 0;
                while (inner.Next(out var f))
                {
                    if (f == 4) keys = inner.Bytes().ToArray();
                    else if (f == 5) cols = (int)inner.Number();
                    else if (f == 6) rows = (int)inner.Number();
                    else inner.Skip();
                }
                inputs.Add(new MoshInput(kind == 2 ? keys ?? [] : null, cols, rows));
            }
        }
        return inputs;
    }
}

/// <summary>
/// What a state of the host brings: terminal output, and up to which state of ours the screen shows what was typed.
/// <paramref name="Resized"/>: the two screens differ in size, so the output draws all of the new one.
/// </summary>
internal sealed record MoshHostChange(byte[] Output, ulong? Echoed, bool Resized = false)
{
    public static MoshHostChange Read(byte[] diff)
    {
        using var output = new MemoryStream();
        ulong? echoed = null;
        var resized = false;
        var r = new ProtoReader(diff);
        while (r.Next(out var field))
        {
            if (field != 1) { r.Skip(); continue; }
            var one = new ProtoReader(r.Bytes());
            while (one.Next(out var kind))
            {
                if (kind is not (2 or 3 or 7)) { one.Skip(); continue; }
                resized |= kind == 3;
                var inner = new ProtoReader(one.Bytes());
                while (inner.Next(out var f))
                {
                    if (kind == 2 && f == 4) output.Write(inner.Bytes());
                    else if (kind == 7 && f == 8) echoed = inner.Number();
                    else inner.Skip();
                }
            }
        }
        return new MoshHostChange(output.ToArray(), echoed, resized);
    }

    internal static byte[] Write(byte[] output, ulong? echoed, (int Cols, int Rows)? size = null)
    {
        var message = new ProtoWriter();
        void Add(int kind, ProtoWriter inner) { var one = new ProtoWriter(); one.Bytes(kind, inner.Written); message.Bytes(1, one.Written); }
        if (echoed is { } n) { var w = new ProtoWriter(); w.Number(8, n); Add(7, w); }
        if (size is { } s) { var w = new ProtoWriter(); w.Number(5, (ulong)s.Cols); w.Number(6, (ulong)s.Rows); Add(3, w); }
        if (output.Length > 0) { var w = new ProtoWriter(); w.Bytes(4, output); Add(2, w); }
        return message.Written.ToArray();
    }
}

/// <summary>The part of the protobuf encoding Mosh uses: numbers and length-prefixed bytes.</summary>
internal sealed class ProtoWriter
{
    private readonly ArrayBufferWriter<byte> _to = new();
    public ReadOnlySpan<byte> Written => _to.WrittenSpan;

    public void Number(int field, ulong value) { Varint((ulong)field << 3); Varint(value); }

    public void Bytes(int field, ReadOnlySpan<byte> value)
    {
        Varint((ulong)field << 3 | 2);
        Varint((ulong)value.Length);
        _to.Write(value);
    }

    private void Varint(ulong value)
    {
        var span = _to.GetSpan(10);
        var n = 0;
        for (; value >= 0x80; value >>= 7) span[n++] = (byte)(value | 0x80);
        span[n++] = (byte)value;
        _to.Advance(n);
    }
}

/// <summary>Reads what <see cref="ProtoWriter"/> writes, and steps over fields it does not know. Every length is checked against what is left.</summary>
internal ref struct ProtoReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _left = data;
    private int _type;

    public bool Next(out int field)
    {
        field = 0;
        if (_left.IsEmpty) return false;
        var tag = Varint();
        if (tag >> 3 is 0 or > 0x1fffffff) throw new MoshFormatException("a field number out of range");
        field = (int)(tag >> 3);
        _type = (int)(tag & 7);
        return true;
    }

    public ulong Number() => _type == 0 ? Varint() : throw new MoshFormatException("a number was expected");

    public ReadOnlySpan<byte> Bytes() => _type == 2 ? Take(Varint()) : throw new MoshFormatException("bytes were expected");

    public void Skip()
    {
        switch (_type)
        {
            case 0: Varint(); break;
            case 1: Take(8); break;
            case 2: Take(Varint()); break;
            case 5: Take(4); break;
            default: throw new MoshFormatException("a field of an unknown type");
        }
    }

    private ReadOnlySpan<byte> Take(ulong length)
    {
        if (length > (ulong)_left.Length) throw new MoshFormatException("a length beyond the end");
        var taken = _left[..(int)length];
        _left = _left[(int)length..];
        return taken;
    }

    private ulong Varint()
    {
        ulong value = 0;
        for (var i = 0; i < 10; i++)
        {
            if (i >= _left.Length) throw new MoshFormatException("a number that is cut off");
            var b = _left[i];
            if (i == 9 && b > 1) break;
            value |= (ulong)(b & 0x7f) << (7 * i);
            if (b >= 0x80) continue;
            _left = _left[(i + 1)..];
            return value;
        }
        throw new MoshFormatException("a number that is too long");
    }
}
