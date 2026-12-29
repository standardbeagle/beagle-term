using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace BeagleTerm.Mosh;

/// <summary>
/// AES-128 in OCB3 mode with a 12-byte nonce, a 16-byte tag and no associated data: RFC 7253 (AEAD_AES_128_OCB_TAGLEN128),
/// written from the RFC and checked against its test vectors. .NET has no OCB. AES itself is the platform's.
///
/// <para>One nonce must never seal two messages: that breaks OCB completely. <see cref="MoshSealer"/> owns the counter.</para>
/// </summary>
internal sealed class Ocb3 : IDisposable
{
    public const int KeyBytes = 16, NonceBytes = 12, TagBytes = 16;
    private const int Block = 16;

    /// <summary>L_* (0), L_$ (1), then L_0, L_1, …: enough for any message a datagram can hold (2^12 blocks).</summary>
    private const int Masks = 2 + 13;
    public const int MaxMessage = Block << 12;

    private readonly Aes _aes = Aes.Create();
    private readonly byte[] _masks = GC.AllocateArray<byte>(Masks * Block, pinned: true);

    public Ocb3(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes) throw new ArgumentException("The key must be 16 bytes", nameof(key));
        _aes.SetKey(key);
        _aes.EncryptEcb(new byte[Block], Mask(0), PaddingMode.None);
        for (var i = 1; i < Masks; i++) Double(Mask(i - 1), Mask(i));
    }

    private Span<byte> Mask(int i) => _masks.AsSpan(i * Block, Block);

    /// <summary>Writes the sealed message and its tag: <c>plain.Length + TagBytes</c> bytes.</summary>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, Span<byte> output)
    {
        if (plain.Length > MaxMessage || output.Length != plain.Length + TagBytes) throw new ArgumentException("Bad length");
        Run(nonce, plain, output[..plain.Length], output[plain.Length..], seal: true);
    }

    /// <summary>False, and an output of zeros, when the message is not what the key's holder sealed under this nonce.</summary>
    public bool Open(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedMessage, Span<byte> plain)
    {
        var length = sealedMessage.Length - TagBytes;
        if (length < 0 || length > MaxMessage) return false;
        if (plain.Length != length) throw new ArgumentException("Bad length", nameof(plain));
        Span<byte> tag = stackalloc byte[TagBytes];
        Run(nonce, sealedMessage[..length], plain, tag, seal: false);
        if (CryptographicOperations.FixedTimeEquals(tag, sealedMessage[length..])) return true;
        CryptographicOperations.ZeroMemory(plain);
        return false;
    }

    /// <summary>
    /// All whole blocks go through AES in one call: the offsets are worked out first. <paramref name="input"/> is plain text
    /// when sealing and cipher text when opening.
    /// </summary>
    private void Run(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output, Span<byte> tag, bool seal)
    {
        Span<byte> offset = stackalloc byte[Block], checksum = stackalloc byte[Block], one = stackalloc byte[Block];
        FirstOffset(nonce, offset);
        checksum.Clear();

        var whole = input.Length / Block * Block;
        if (whole > 0)
        {
            var rented = ArrayPool<byte>.Shared.Rent(whole * 2);
            var offsets = rented.AsSpan(0, whole);
            var masked = rented.AsSpan(whole, whole);
            for (var at = 0; at < whole; at += Block)
            {
                Xor(offset, Mask(2 + BitOperations.TrailingZeroCount(at / Block + 1)));
                offset.CopyTo(offsets[at..]);
                input.Slice(at, Block).CopyTo(masked[at..]);
                if (seal) Xor(checksum, input.Slice(at, Block));
            }
            Xor(masked, offsets);
            if (seal) _aes.EncryptEcb(masked, output[..whole], PaddingMode.None);
            else _aes.DecryptEcb(masked, output[..whole], PaddingMode.None);
            Xor(output[..whole], offsets);
            if (!seal)
                for (var at = 0; at < whole; at += Block) Xor(checksum, output.Slice(at, Block));
            CryptographicOperations.ZeroMemory(rented.AsSpan(0, whole * 2));
            ArrayPool<byte>.Shared.Return(rented);
        }

        var rest = input[whole..];
        if (rest.Length > 0)
        {
            Xor(offset, Mask(0));
            _aes.EncryptEcb(offset, one, PaddingMode.None);
            for (var i = 0; i < rest.Length; i++) output[whole + i] = (byte)(rest[i] ^ one[i]);
            var plain = seal ? rest : output[whole..];
            for (var i = 0; i < plain.Length; i++) checksum[i] ^= plain[i];
            checksum[plain.Length] ^= 0x80;
        }

        Xor(checksum, offset);
        Xor(checksum, Mask(1));
        _aes.EncryptEcb(checksum, tag, PaddingMode.None);
    }

    /// <summary>RFC 7253, section 4.2: the nonce, all but its last six bits, through AES; those bits pick 128 of 192 bits.</summary>
    private void FirstOffset(ReadOnlySpan<byte> nonce, Span<byte> offset)
    {
        if (nonce.Length != NonceBytes) throw new ArgumentException("The nonce must be 12 bytes", nameof(nonce));
        Span<byte> top = stackalloc byte[Block], stretched = stackalloc byte[Block];
        top.Clear();
        top[Block - NonceBytes - 1] = 1; // the tag length, 128 mod 128, is the zero before it
        nonce.CopyTo(top[(Block - NonceBytes)..]);
        var shift = top[^1] & 0x3f;
        top[^1] &= 0xc0;
        _aes.EncryptEcb(top, stretched, PaddingMode.None);

        var high = BinaryPrimitives.ReadUInt64BigEndian(stretched);
        var middle = BinaryPrimitives.ReadUInt64BigEndian(stretched[8..]);
        var low = high ^ (high << 8 | middle >> 56);
        if (shift > 0)
        {
            high = high << shift | middle >> (64 - shift);
            middle = middle << shift | low >> (64 - shift);
        }
        BinaryPrimitives.WriteUInt64BigEndian(offset, high);
        BinaryPrimitives.WriteUInt64BigEndian(offset[8..], middle);
    }

    /// <summary>Times x in GF(2^128); without a branch on what is secret.</summary>
    private static void Double(ReadOnlySpan<byte> from, Span<byte> to)
    {
        var high = BinaryPrimitives.ReadUInt64BigEndian(from);
        var low = BinaryPrimitives.ReadUInt64BigEndian(from[8..]);
        BinaryPrimitives.WriteUInt64BigEndian(to, high << 1 | low >> 63);
        BinaryPrimitives.WriteUInt64BigEndian(to[8..], low << 1 ^ (0 - (high >> 63) & 0x87));
    }

    private static void Xor(Span<byte> to, ReadOnlySpan<byte> with)
    {
        for (; to.Length >= 8; to = to[8..], with = with[8..])
            BinaryPrimitives.WriteUInt64LittleEndian(to, BinaryPrimitives.ReadUInt64LittleEndian(to) ^ BinaryPrimitives.ReadUInt64LittleEndian(with));
        for (var i = 0; i < to.Length; i++) to[i] ^= with[i];
    }

    public void Dispose()
    {
        _aes.Dispose(); // clears its key
        CryptographicOperations.ZeroMemory(_masks);
    }
}
