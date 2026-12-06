using System.Buffers.Binary;
using System.Text;

namespace BeagleTerm.Web.Auth;

/// <summary>
/// The CBOR (RFC 8949) that WebAuthn hands a relying party, and nothing more: an attestation object
/// (<c>{fmt, attStmt, authData}</c>) and a COSE public key. Definite lengths only (WebAuthn requires CTAP2 canonical
/// CBOR, which has no indefinite items), integers, byte and text strings, arrays, maps, and the simple values
/// false / true / null. Anything else — tags, floats, indefinite lengths, a nesting deeper than
/// <see cref="MaxDepth"/>, a length past the end of the input — is refused as malformed, never guessed at.
///
/// <para>
/// Values come back as <see cref="long"/>, <c>byte[]</c>, <see cref="string"/>, <c>List&lt;object?&gt;</c>,
/// <c>Dictionary&lt;object, object?&gt;</c> (keys are <see cref="long"/> or <see cref="string"/>), <see cref="bool"/>
/// or null. Written by hand so the web host takes no new package for it.
/// </para>
/// </summary>
internal ref struct CborReader
{
    public const int MaxDepth = 8;
    /// <summary>Items in one array or map, at most: an attestation object has three, a COSE key five.</summary>
    public const int MaxItems = 64;

    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public CborReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _pos = 0;
    }

    /// <summary>How many bytes have been read (where the next item starts).</summary>
    public int Position => _pos;

    /// <summary>Reads one complete item. Throws <see cref="FormatException"/> on anything malformed or unsupported.</summary>
    public object? Read() => Read(0);

    private object? Read(int depth)
    {
        if (depth > MaxDepth) throw new FormatException("CBOR nested too deeply");
        var initial = Next();
        var major = initial >> 5;
        var info = initial & 0x1f;
        switch (major)
        {
            case 0:
                return checked((long)Argument(info));
            case 1:
                return checked(-1L - (long)Argument(info));
            case 2:
                return Take(Length(info)).ToArray();
            case 3:
                try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Take(Length(info))); }
                catch (DecoderFallbackException) { throw new FormatException("CBOR text is not UTF-8"); }
            case 4:
            {
                var n = Count(info);
                var list = new List<object?>(n);
                for (var i = 0; i < n; i++) list.Add(Read(depth + 1));
                return list;
            }
            case 5:
            {
                var n = Count(info);
                var map = new Dictionary<object, object?>(n);
                for (var i = 0; i < n; i++)
                {
                    var key = Read(depth + 1);
                    if (key is not (long or string)) throw new FormatException("CBOR map key is not an integer or text");
                    if (!map.TryAdd(key, Read(depth + 1))) throw new FormatException("CBOR map has a duplicate key");
                }
                return map;
            }
            case 7:
                return info switch
                {
                    20 => false,
                    21 => true,
                    22 => null,
                    _ => throw new FormatException("CBOR simple value or float not supported"),
                };
            default:
                throw new FormatException("CBOR tags are not supported");
        }
    }

    private byte Next()
    {
        if (_pos >= _data.Length) throw new FormatException("CBOR ends early");
        return _data[_pos++];
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || n > _data.Length - _pos) throw new FormatException("CBOR length runs past the end");
        var s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }

    private ulong Argument(int info) => info switch
    {
        < 24 => (ulong)info,
        24 => Next(),
        25 => BinaryPrimitives.ReadUInt16BigEndian(Take(2)),
        26 => BinaryPrimitives.ReadUInt32BigEndian(Take(4)),
        27 => BinaryPrimitives.ReadUInt64BigEndian(Take(8)),
        _ => throw new FormatException("CBOR indefinite or reserved length"),
    };

    private int Length(int info)
    {
        var n = Argument(info);
        if (n > (ulong)(_data.Length - _pos)) throw new FormatException("CBOR length runs past the end");
        return (int)n;
    }

    private int Count(int info)
    {
        var n = Argument(info);
        if (n > MaxItems) throw new FormatException("CBOR container too large");
        return (int)n;
    }

    /// <summary>Decodes exactly one item that fills <paramref name="data"/>; trailing bytes are malformed.</summary>
    public static object? DecodeWhole(ReadOnlySpan<byte> data)
    {
        var reader = new CborReader(data);
        var value = reader.Read();
        if (reader.Position != data.Length) throw new FormatException("CBOR has trailing bytes");
        return value;
    }
}
