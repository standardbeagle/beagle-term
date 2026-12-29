using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BeagleTerm.Mosh;

/// <summary>
/// One end of a Mosh session's sealed datagrams: <c>direction and sequence number (8) | sealed text | tag (16)</c>. Numbers what
/// it seals, never twice the same, and takes each datagram of the other end once.
/// </summary>
internal sealed class MoshSealer : IDisposable
{
    private const ulong FromServer = 1UL << 63;
    private const int NumberBytes = 8;
    public const int Overhead = NumberBytes + Ocb3.TagBytes;

    /// <summary>
    /// RFC 7253, section 5, allows 2^48 blocks under one key; this many datagrams of ours hold fewer than 2^47. Mosh has no new
    /// key within a session, so one that gets there (no typing ever does) ends rather than go on weakened.
    /// </summary>
    internal const ulong MaxDatagrams = 1UL << 40;

    private readonly Ocb3 _cipher;
    private readonly ulong _sendBit;
    private ulong _next;
    private ulong _highest;
    private ulong _seen; // bit n: number _highest - n was taken
    private bool _any;

    /// <param name="server">The other end of a client; for tests.</param>
    public MoshSealer(ReadOnlySpan<byte> key, bool server = false)
    {
        _cipher = new Ocb3(key);
        _sendBit = server ? FromServer : 0;
    }

    internal ulong Sealed { get => _next; set => _next = value; }

    public byte[] Seal(ReadOnlySpan<byte> plain)
    {
        if (_next >= MaxDatagrams) throw new InvalidOperationException("The session's key is used up");
        var datagram = new byte[plain.Length + Overhead];
        Span<byte> nonce = stackalloc byte[Ocb3.NonceBytes];
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(datagram, _next++ | _sendBit);
        datagram.AsSpan(0, NumberBytes).CopyTo(nonce[4..]);
        _cipher.Seal(nonce, plain, datagram.AsSpan(NumberBytes));
        return datagram;
    }

    /// <summary>
    /// The text of a datagram; null when it is not one of the other end's, or was taken before. Nothing is remembered of a
    /// datagram before its tag was checked, so a stranger can neither use up numbers nor learn which are taken.
    /// </summary>
    /// <param name="newest">Whether it is the newest so far: only such a one may move the peer's address or the clocks.</param>
    public byte[]? Open(ReadOnlySpan<byte> datagram, out bool newest)
    {
        newest = false;
        if (datagram.Length < Overhead || datagram.Length - Overhead > Ocb3.MaxMessage) return null;
        var number = BinaryPrimitives.ReadUInt64BigEndian(datagram);
        if ((number & FromServer) == _sendBit) return null; // our own, sent back to us
        Span<byte> nonce = stackalloc byte[Ocb3.NonceBytes];
        nonce.Clear();
        datagram[..NumberBytes].CopyTo(nonce[4..]);
        var plain = new byte[datagram.Length - Overhead];
        if (!_cipher.Open(nonce, datagram[NumberBytes..], plain)) return null;

        number &= ~FromServer;
        newest = !_any || number > _highest;
        if (newest)
        {
            var by = _any ? number - _highest : 64;
            _seen = (by >= 64 ? 0 : _seen << (int)by) | 1;
            _highest = number;
            _any = true;
            return plain;
        }
        var behind = _highest - number;
        if (behind >= 64 || (_seen >> (int)behind & 1) != 0) return null;
        _seen |= 1UL << (int)behind;
        return plain;
    }

    public void Dispose() => _cipher.Dispose();

    /// <summary>The key as mosh-server prints it: 22 base64 characters. False for anything else.</summary>
    public static bool TryReadKey(ReadOnlySpan<char> text, Span<byte> key)
    {
        if (text.Length != 22 || key.Length != Ocb3.KeyBytes) return false;
        Span<char> padded = stackalloc char[24];
        text.CopyTo(padded);
        padded[22..].Fill('=');
        var ok = Convert.TryFromBase64Chars(padded, key, out var n) && n == Ocb3.KeyBytes;
        CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(padded));
        return ok;
    }
}
