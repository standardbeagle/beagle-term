using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// The vault's recovery key (SPEC §4.4): 256 random bits the user keeps, written for a person as
/// eight groups of seven Crockford base32 characters with a 24-bit check in the last group.
/// </summary>
/// <remarks>
/// The check is caught before anything is decrypted, so a typo reads "has a typo" rather than "wrong
/// key". Parsing ignores case, spaces and dashes, and reads <c>I</c>/<c>L</c> as 1 and <c>O</c> as 0,
/// the usual misreadings of a printed or handwritten key.
/// </remarks>
internal static class RecoveryKey
{
    public const int KeyBytes = 32;
    private const int CheckBytes = 3;
    private const int TotalBytes = KeyBytes + CheckBytes; // 35 bytes = 280 bits = 56 characters
    public const int Characters = TotalBytes * 8 / 5;
    public const int GroupLength = 7;
    public const int Groups = Characters / GroupLength;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly byte[] CheckDomain = "BeagleTerm recovery key check v1"u8.ToArray();
    private static readonly byte[] IdInfo = "BeagleTerm recovery key id v1"u8.ToArray();

    public static byte[] Generate() => RandomNumberGenerator.GetBytes(KeyBytes);

    /// <summary>The key as the user writes it down: <c>XXXXXXX-XXXXXXX-…</c> (8 groups of 7).</summary>
    public static string Format(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes) throw new ArgumentException("a recovery key is 32 bytes");
        Span<byte> all = stackalloc byte[TotalBytes];
        key.CopyTo(all);
        Check(key).CopyTo(all[KeyBytes..]);
        var chars = Encode(all);
        all.Clear();
        var sb = new StringBuilder(Characters + Groups - 1);
        for (var g = 0; g < Groups; g++)
        {
            if (g > 0) sb.Append('-');
            sb.Append(chars, g * GroupLength, GroupLength);
        }
        Array.Clear(chars);
        return sb.ToString();
    }

    /// <summary>The last group, normalised — what the user retypes to prove they saved the key.</summary>
    public static string LastGroup(string formatted) => formatted[^GroupLength..];

    /// <summary>Why <paramref name="text"/> is not a recovery key, or null and the key's bytes.</summary>
    public static string? TryParse(string? text, out byte[] key)
    {
        key = [];
        if (text is null) return "Enter the recovery key";
        if (text.Length > 256) return "That is not a recovery key";
        var chars = Normalize(text);
        if (chars is null) return "A recovery key has only letters, digits and dashes";
        if (chars.Length != Characters)
            return $"A recovery key has {Characters} characters (8 groups of {GroupLength}); this has {chars.Length}";
        var all = Decode(chars);
        try
        {
            var body = all.AsSpan(0, KeyBytes);
            if (!CryptographicOperations.FixedTimeEquals(Check(body), all.AsSpan(KeyBytes)))
                return "That recovery key has a typo: its check does not match. Compare it with the copy you saved";
            key = body.ToArray();
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(all);
        }
    }

    /// <summary>
    /// The user's retyped last group against the key's, in constant time, normalised the same way
    /// as a whole key (case, the I/L/O misreadings).
    /// </summary>
    public static bool LastGroupMatches(string formatted, string? typed)
    {
        if (typed is null || typed.Length > 64) return false;
        var want = Encoding.ASCII.GetBytes(LastGroup(formatted));
        var got = Normalize(typed) is { Length: GroupLength } n ? Encoding.ASCII.GetBytes(n) : new byte[GroupLength + 1];
        return got.Length == want.Length && CryptographicOperations.FixedTimeEquals(want, got);
    }

    /// <summary>
    /// A fingerprint of the key (16 hex characters): which key a backup needs, without revealing
    /// anything about it — a different HKDF output from the same 256 bits.
    /// </summary>
    public static string IdOf(ReadOnlySpan<byte> key)
    {
        Span<byte> id = stackalloc byte[8];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, id, [], IdInfo);
        return Convert.ToHexString(id).ToLowerInvariant();
    }

    /// <summary><c>1A2B-3C4D</c>: the first half of an id, as Settings shows it.</summary>
    public static string ShortId(string? id) =>
        id is { Length: >= 8 } ? $"{id[..4].ToUpperInvariant()}-{id[4..8].ToUpperInvariant()}" : "";

    private static byte[] Check(ReadOnlySpan<byte> key)
    {
        var input = new byte[CheckDomain.Length + key.Length];
        CheckDomain.CopyTo(input, 0);
        key.CopyTo(input.AsSpan(CheckDomain.Length));
        var hash = SHA256.HashData(input);
        CryptographicOperations.ZeroMemory(input);
        return hash[..CheckBytes];
    }

    private static string? Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            if (raw is '-' or ' ' or '\t' or '\r' or '\n') continue;
            var c = char.ToUpperInvariant(raw);
            c = c switch { 'I' or 'L' => '1', 'O' => '0', _ => c };
            if (Alphabet.IndexOf(c) < 0) return null;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static char[] Encode(ReadOnlySpan<byte> data)
    {
        var chars = new char[data.Length * 8 / 5];
        int buffer = 0, bits = 0, o = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars[o++] = Alphabet[(buffer >> (bits - 5)) & 31];
                bits -= 5;
            }
        }
        return chars;
    }

    private static byte[] Decode(string chars)
    {
        var bytes = new byte[chars.Length * 5 / 8];
        int buffer = 0, bits = 0, o = 0;
        foreach (var c in chars)
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8)
            {
                bytes[o++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
            }
        }
        return bytes;
    }
}

/// <summary>
/// The vault key sealed under a recovery key (SPEC §4.4) — the second wrap, beside the OS one. Kept in
/// <c>vault.recovery.json</c> and copied into every backup. Base64 fields; nothing here is secret
/// without the recovery key.
/// </summary>
internal sealed class RecoveryWrap
{
    public const int Version = 1;
    private const int SaltBytes = 16;
    private static readonly byte[] KekInfo = "BeagleTerm vault recovery wrap v1"u8.ToArray();

    [JsonPropertyName("version")] public int FormatVersion { get; set; } = Version;
    public string KeyId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Salt { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Wrapped { get; set; } = "";
    public string Tag { get; set; } = "";

    public static RecoveryWrap Create(ReadOnlySpan<byte> vaultKey, ReadOnlySpan<byte> recoveryKey, DateTimeOffset createdAt)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var wrapped = new byte[vaultKey.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        var id = RecoveryKey.IdOf(recoveryKey);
        var kek = Kek(recoveryKey, salt);
        try
        {
            using var aes = new AesGcm(kek, tag.Length);
            aes.Encrypt(nonce, vaultKey, wrapped, tag, Aad(id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
        return new RecoveryWrap
        {
            KeyId = id,
            CreatedAt = createdAt,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Wrapped = Convert.ToBase64String(wrapped),
            Tag = Convert.ToBase64String(tag),
        };
    }

    /// <summary>Whether the shape is one this build reads, every field within its expected length.</summary>
    public bool IsWellFormed() =>
        FormatVersion == Version
        && KeyId.Length == 16 && KeyId.All(Uri.IsHexDigit)
        && IsBase64Of(Salt, SaltBytes) && IsBase64Of(Nonce, AesGcm.NonceByteSizes.MaxSize)
        && IsBase64Of(Wrapped, RecoveryKey.KeyBytes) && IsBase64Of(Tag, AesGcm.TagByteSizes.MaxSize);

    /// <summary>Whether <paramref name="recoveryKey"/> is the key this wrap was made with (constant time).</summary>
    public bool IsFor(ReadOnlySpan<byte> recoveryKey) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(KeyId), Encoding.ASCII.GetBytes(RecoveryKey.IdOf(recoveryKey)));

    /// <summary>The vault key, or null when the tag fails (a changed file, or — the id having matched — a damaged one).</summary>
    public byte[]? TryUnwrap(ReadOnlySpan<byte> recoveryKey)
    {
        if (!IsWellFormed()) return null;
        var kek = Kek(recoveryKey, Convert.FromBase64String(Salt));
        var key = new byte[RecoveryKey.KeyBytes];
        try
        {
            using var aes = new AesGcm(kek, AesGcm.TagByteSizes.MaxSize);
            aes.Decrypt(Convert.FromBase64String(Nonce), Convert.FromBase64String(Wrapped), Convert.FromBase64String(Tag), key, Aad(KeyId));
            return key;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(key);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public bool SameAs(RecoveryWrap? other) => other is not null && other.KeyId == KeyId && other.Salt == Salt
        && other.Nonce == Nonce && other.Wrapped == Wrapped && other.Tag == Tag && other.CreatedAt == CreatedAt;

    /// <summary>The fields in a fixed order, for a backup's associated data.</summary>
    internal string Canonical() => $"{FormatVersion}|{KeyId}|{CreatedAt.UtcDateTime:O}|{Salt}|{Nonce}|{Wrapped}|{Tag}";

    private static byte[] Kek(ReadOnlySpan<byte> recoveryKey, byte[] salt)
    {
        var kek = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, recoveryKey, kek, salt, KekInfo);
        return kek;
    }

    private static byte[] Aad(string id) => Encoding.ASCII.GetBytes("BeagleTerm recovery wrap v1|" + id);

    internal static bool IsBase64Of(string? s, int bytes)
    {
        if (s is null || s.Length != (bytes + 2) / 3 * 4) return false;
        Span<byte> buf = stackalloc byte[bytes + 3];
        return Convert.TryFromBase64String(s, buf, out var n) && n == bytes;
    }
}
