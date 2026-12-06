using BeagleTerm.App;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web.Push;

/// <summary>
/// Message encryption for Web Push, RFC 8291 over the <c>aes128gcm</c> content coding of RFC 8188, written on
/// <c>System.Security.Cryptography</c> alone (no dependency: the add-on stays one framework reference). One record:
/// a push message is a few hundred bytes, far under the 4096-byte record size it declares.
///
/// <para>
/// Tested against RFC 8291 Appendix A (<c>WebPushCryptoTests</c>): with the RFC's sender key and salt it produces the
/// RFC's body byte for byte. Nothing here logs; the inputs (a subscription's <c>auth</c> secret, the ECDH secret)
/// never leave this class.
/// </para>
/// </summary>
internal static class WebPushCrypto
{
    /// <summary>The record size every message declares (RFC 8291 §4: a push service accepts 4096).</summary>
    public const int RecordSize = 4096;

    /// <summary>The largest plaintext one record carries: the record size less the delimiter and the GCM tag.</summary>
    public const int MaxPlaintext = RecordSize - 1 - 16;

    public const int PublicKeyLength = 65;
    public const int AuthSecretLength = 16;
    public const int SaltLength = 16;

    private static readonly byte[] KeyInfoPrefix = "WebPush: info\0"u8.ToArray();
    private static readonly byte[] CekInfo = "Content-Encoding: aes128gcm\0"u8.ToArray();
    private static readonly byte[] NonceInfo = "Content-Encoding: nonce\0"u8.ToArray();

    /// <summary>
    /// The <c>aes128gcm</c> body for <paramref name="plaintext"/>, to the subscription's <paramref name="uaPublic"/>
    /// (<c>p256dh</c>, an uncompressed P-256 point) and <paramref name="authSecret"/> (<c>auth</c>, 16 bytes). The
    /// sender key and salt are fresh unless given (the RFC vector gives them).
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] uaPublic, byte[] authSecret,
        ECParameters? senderKey = null, byte[]? salt = null)
    {
        if (plaintext.Length > MaxPlaintext) throw new ArgumentException("push payload too large", nameof(plaintext));
        if (authSecret.Length != AuthSecretLength) throw new ArgumentException("auth secret must be 16 bytes", nameof(authSecret));
        salt ??= RandomNumberGenerator.GetBytes(SaltLength);
        if (salt.Length != SaltLength) throw new ArgumentException("salt must be 16 bytes", nameof(salt));

        using var receiver = ImportPublic(uaPublic) ?? throw new ArgumentException("not a P-256 public key", nameof(uaPublic));
        using var sender = senderKey is { } k ? ECDiffieHellman.Create(k) : ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var asPublic = Uncompressed(sender.ExportParameters(includePrivateParameters: false));
        var ecdhSecret = sender.DeriveRawSecretAgreement(receiver.PublicKey);
        try
        {
            var (cek, nonce) = DeriveKeys(ecdhSecret, authSecret, uaPublic, asPublic, salt);

            // One record, and it is the last: the plaintext, then the 0x02 delimiter (RFC 8188 §2), no padding.
            var record = new byte[plaintext.Length + 1];
            plaintext.CopyTo(record);
            record[^1] = 0x02;

            var body = new byte[SaltLength + 4 + 1 + asPublic.Length + record.Length + 16];
            salt.CopyTo(body, 0);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(SaltLength, 4), RecordSize);
            body[SaltLength + 4] = (byte)asPublic.Length;
            asPublic.CopyTo(body, SaltLength + 5);
            var offset = SaltLength + 5 + asPublic.Length;
            using var gcm = new AesGcm(cek, 16);
            gcm.Encrypt(nonce, record, body.AsSpan(offset, record.Length), body.AsSpan(offset + record.Length, 16));
            CryptographicOperations.ZeroMemory(cek);
            return body;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdhSecret);
        }
    }

    /// <summary>The content encryption key and nonce (RFC 8291 §3.3–3.4, RFC 8188 §2.2–2.3).</summary>
    internal static (byte[] Cek, byte[] Nonce) DeriveKeys(byte[] ecdhSecret, byte[] authSecret, byte[] uaPublic, byte[] asPublic, byte[] salt)
    {
        var keyInfo = new byte[KeyInfoPrefix.Length + uaPublic.Length + asPublic.Length];
        KeyInfoPrefix.CopyTo(keyInfo, 0);
        uaPublic.CopyTo(keyInfo, KeyInfoPrefix.Length);
        asPublic.CopyTo(keyInfo, KeyInfoPrefix.Length + uaPublic.Length);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, CekInfo);
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, NonceInfo);
        CryptographicOperations.ZeroMemory(prkKey);
        CryptographicOperations.ZeroMemory(ikm);
        CryptographicOperations.ZeroMemory(prk);
        return (cek, nonce);
    }

    /// <summary>An uncompressed P-256 point (<c>0x04 ‖ X ‖ Y</c>) as a key, or null when it is not one on the curve.</summary>
    public static ECDiffieHellman? ImportPublic(byte[]? point)
    {
        if (point is not { Length: PublicKeyLength } || point[0] != 0x04) return null;
        try
        {
            return ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..] },
            });
        }
        // Windows CNG refuses a point that is not on the curve with PlatformNotSupportedException ("curve
        // or its parameters are not valid"), not CryptographicException; both mean "not a key".
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="point"/> is a P-256 public key a subscription may name.</summary>
    public static bool IsPublicKey(byte[]? point)
    {
        using var key = ImportPublic(point);
        return key is not null;
    }

    public static byte[] Uncompressed(ECParameters p)
    {
        var point = new byte[PublicKeyLength];
        point[0] = 0x04;
        p.Q.X!.CopyTo(point, 1);
        p.Q.Y!.CopyTo(point, 33);
        return point;
    }

    /// <summary>The payload a device is pushed: compact JSON, as UTF-8.</summary>
    public static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>For the test vector's base64url strings.</summary>
    internal static byte[] FromBase64Url(string s) => Base64Url.Decode(s) ?? throw new FormatException("not base64url");
}
