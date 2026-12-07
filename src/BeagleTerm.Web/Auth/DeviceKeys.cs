using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.Web.Auth;

/// <summary>Crockford base32 (no padding), the alphabet of pairing codes, device ids and fingerprints.</summary>
internal static class Crockford
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>A fresh random value of <paramref name="bytes"/> bytes, lowercase.</summary>
    public static string Random(int bytes) => Encode(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static bool IsLowercase(string s, int length) =>
        s.Length == length && s.All(c => Alphabet.Contains(char.ToUpperInvariant(c)) && !char.IsUpper(c));
}

/// <summary>Base64url without padding (RFC 4648 §5), as WebCrypto's JWK and our nonces use it.</summary>
internal static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? Decode(string? s, int maxChars = 4096)
    {
        if (string.IsNullOrEmpty(s) || s.Length > maxChars) return null;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        var b = s.Replace('-', '+').Replace('_', '/');
        b += (b.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => "!" };
        try { return Convert.FromBase64String(b); }
        catch (FormatException) { return null; }
    }
}

/// <summary>
/// A device's public key: a WebCrypto ECDSA P-256 key as a JWK. Only <c>kty</c>, <c>crv</c>, <c>x</c>, <c>y</c>
/// are read; the point must be on the curve. <see cref="Canonical"/> is the RFC 7638 thumbprint input, and is
/// also what the device table stores.
/// </summary>
internal sealed class DeviceKey
{
    /// <summary>What a device signs to open a session (contract §2.3).</summary>
    public const string SessionDomain = "beagleterm-session-v1";

    private readonly byte[] _x;
    private readonly byte[] _y;

    private DeviceKey(byte[] x, byte[] y)
    {
        _x = x;
        _y = y;
        Canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Base64Url.Encode(x)}\",\"y\":\"{Base64Url.Encode(y)}\"}}";
        Thumbprint = SHA256.HashData(Encoding.UTF8.GetBytes(Canonical));
    }

    public string Canonical { get; }

    /// <summary>The RFC 7638 JWK thumbprint (SHA-256).</summary>
    public byte[] Thumbprint { get; }

    /// <summary>The short fingerprint both screens show: the thumbprint's first 5 bytes, <c>XXXX-XXXX</c>.</summary>
    public string Fingerprint
    {
        get
        {
            var s = Crockford.Encode(Thumbprint.AsSpan(0, 5));
            return s[..4] + "-" + s[4..];
        }
    }

    /// <summary>The key a JWK names, or null when it is not a valid P-256 public key.</summary>
    public static DeviceKey? FromJwk(JsonElement jwk)
    {
        if (jwk.ValueKind != JsonValueKind.Object) return null;
        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Str(jwk, "kty") != "EC" || Str(jwk, "crv") != "P-256") return null;
        if (jwk.TryGetProperty("d", out _)) return null;   // a private key was sent: refuse it, never store it
        var x = Base64Url.Decode(Str(jwk, "x"));
        var y = Base64Url.Decode(Str(jwk, "y"));
        if (x is not { Length: 32 } || y is not { Length: 32 }) return null;
        var key = new DeviceKey(x, y);
        try
        {
            using var _ = key.CreateEcdsa();   // validates that the point is on the curve
        }
        // Windows CNG refuses a point that is not on the curve with PlatformNotSupportedException ("curve
        // or its parameters are not valid"), not CryptographicException; both mean "not a key".
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
        return key;
    }

    /// <summary>Reads back what <see cref="Canonical"/> wrote (the device table's column).</summary>
    public static DeviceKey? FromCanonical(string canonical)
    {
        try
        {
            using var doc = JsonDocument.Parse(canonical);
            return FromJwk(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private ECDsa CreateEcdsa() => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = new ECPoint { X = _x, Y = _y },
    });

    /// <summary>The exact bytes a device signs for <paramref name="nonce"/> on <paramref name="origin"/>.</summary>
    public static byte[] SessionMessage(string nonce, string origin) =>
        Encoding.UTF8.GetBytes(SessionDomain + "\n" + nonce + "\n" + origin);

    /// <summary>Whether <paramref name="signature"/> (WebCrypto's raw r‖s, 64 bytes) signs <paramref name="message"/>.</summary>
    public bool Verify(byte[] message, byte[]? signature)
    {
        if (signature is not { Length: 64 }) return false;
        using var ecdsa = CreateEcdsa();
        return ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
