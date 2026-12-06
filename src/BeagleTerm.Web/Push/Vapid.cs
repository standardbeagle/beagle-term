using BeagleTerm.App;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.Web.Auth;

namespace BeagleTerm.Web.Push;

/// <summary>
/// The web host's VAPID identity (RFC 8292): one ECDSA P-256 key per instance. Its public half is the
/// <c>applicationServerKey</c> a phone subscribes with, so a push service takes messages for that subscription only
/// from the holder of the private half. The private key never leaves this class and is never logged.
/// </summary>
internal sealed class VapidKey : IDisposable
{
    private readonly ECDsa _key;

    private VapidKey(ECDsa key)
    {
        _key = key;
        PublicKey = WebPushCrypto.Uncompressed(key.ExportParameters(includePrivateParameters: false));
        PublicKeyB64 = Base64Url.Encode(PublicKey);
        KeyId = Convert.ToHexString(SHA256.HashData(PublicKey))[..16].ToLowerInvariant();
    }

    /// <summary>The uncompressed public point (the <c>applicationServerKey</c>).</summary>
    public byte[] PublicKey { get; }

    public string PublicKeyB64 { get; }

    /// <summary>A short id of the public key: a subscription records it, so one made under an older key is known stale.</summary>
    public string KeyId { get; }

    public static VapidKey Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>A key from its private scalar and public point (stored form; the RFC 8292 vector's key).</summary>
    public static VapidKey FromParameters(ECParameters p) => new(ECDsa.Create(p));

    /// <summary>The private scalar ‖ X ‖ Y, for the protected key file only.</summary>
    internal byte[] ExportRaw()
    {
        var p = _key.ExportParameters(includePrivateParameters: true);
        var raw = new byte[96];
        p.D!.CopyTo(raw, 0);
        p.Q.X!.CopyTo(raw, 32);
        p.Q.Y!.CopyTo(raw, 64);
        CryptographicOperations.ZeroMemory(p.D);
        return raw;
    }

    internal static VapidKey FromRaw(byte[] raw) => FromParameters(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        D = raw[..32],
        Q = new ECPoint { X = raw[32..64], Y = raw[64..96] },
    });

    /// <summary>
    /// The signed JWT for a push service (RFC 8292 §2): <c>aud</c> the endpoint's origin, <c>exp</c> (at most 24 h
    /// out), <c>sub</c> a contact URI. Header and claims are serialized in a fixed member order, as the RFC's example.
    /// </summary>
    public string CreateJwt(string audience, DateTimeOffset expires, string subject)
    {
        var header = Base64Url.Encode("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"u8);
        var claims = Base64Url.Encode(Encoding.UTF8.GetBytes(
            "{\"aud\":" + JsonSerializer.Serialize(audience) + ",\"exp\":" + expires.ToUnixTimeSeconds()
            + ",\"sub\":" + JsonSerializer.Serialize(subject) + "}"));
        var signingInput = header + "." + claims;
        var signature = _key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + Base64Url.Encode(signature);
    }

    /// <summary>The <c>Authorization</c> header value (RFC 8292 §3): <c>vapid t=&lt;jwt&gt;, k=&lt;public key&gt;</c>.</summary>
    public string Authorization(string audience, DateTimeOffset expires, string subject) =>
        $"vapid t={CreateJwt(audience, expires, subject)}, k={PublicKeyB64}";

    /// <summary>Whether <paramref name="jwt"/> is an ES256 JWT signed by <paramref name="publicKey"/> (tests, and the RFC vector).</summary>
    public static bool VerifyJwt(string jwt, byte[] publicKey)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3 || Base64Url.Decode(parts[2]) is not { Length: 64 } sig) return false;
        if (publicKey is not { Length: 65 } || publicKey[0] != 0x04) return false;
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..] },
        });
        return key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), sig, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// Where the VAPID key is kept: <c>vapid.key.enc</c> in the instance's web-push directory (owner-only), the key
/// sealed with AES-256-GCM under a wrapping key that <see cref="ISecretKeyProtector"/> keeps — DPAPI on Windows,
/// the keychain or keyring where there is one, else an owner-only file (the secrets vault's protection, the same
/// implementation, its own key). A file that cannot be opened is replaced by a new key: the subscriptions made
/// under the old one then read as stale (<see cref="VapidKey.KeyId"/>), and each phone subscribes again when it
/// next opens the inbox — losing push for a while is better than refusing to start.
/// </summary>
internal static class VapidKeyStore
{
    public const string FileName = "vapid.key.enc";
    private static readonly byte[] AssociatedData = "beagleterm-vapid-v1"u8.ToArray();

    public static VapidKey LoadOrCreate(string directory, ISecretKeyProtector protector)
    {
        BeagleTerm.Utilities.PrivateDirectory.Ensure(directory);
        var wrap = protector.LoadOrCreateKey(directory);
        try
        {
            var path = Path.Combine(directory, FileName);
            if (File.Exists(path))
            {
                if (TryOpen(File.ReadAllBytes(path), wrap) is { } existing) return existing;
                DiagnosticLog.Log("[WebPush] the push key could not be opened; making a new one (phones re-subscribe)");
            }
            var key = VapidKey.Create();
            var raw = key.ExportRaw();
            try { SecretKeyProtectors.WriteAtomically(path, Seal(raw, wrap)); }
            finally { CryptographicOperations.ZeroMemory(raw); }
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrap);
        }
    }

    internal static byte[] Seal(byte[] raw, byte[] wrap)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var sealedBytes = new byte[12 + 16 + raw.Length];
        nonce.CopyTo(sealedBytes, 0);
        using var gcm = new AesGcm(wrap, 16);
        gcm.Encrypt(nonce, raw, sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16), AssociatedData);
        return sealedBytes;
    }

    internal static VapidKey? TryOpen(byte[] sealedBytes, byte[] wrap)
    {
        if (sealedBytes.Length != 12 + 16 + 96) return null;
        var raw = new byte[96];
        try
        {
            using var gcm = new AesGcm(wrap, 16);
            gcm.Decrypt(sealedBytes.AsSpan(0, 12), sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16), raw, AssociatedData);
            return VapidKey.FromRaw(raw);
        }
        // Windows CNG refuses a point that is not on the curve with PlatformNotSupportedException ("curve
        // or its parameters are not valid"), not CryptographicException; both mean "not a key".
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }
}
