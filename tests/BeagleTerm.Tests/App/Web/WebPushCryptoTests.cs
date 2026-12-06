using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Secrets;
using BeagleTerm.Web.Auth;
using BeagleTerm.Web.Push;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>A phone's side of Web Push, for tests: its key pair and auth secret, and RFC 8291 decryption.</summary>
internal sealed class TestPushReceiver : IDisposable
{
    private readonly ECDiffieHellman _key;

    public TestPushReceiver(ECParameters? key = null, byte[]? auth = null)
    {
        _key = key is { } k ? ECDiffieHellman.Create(k) : ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        Auth = auth ?? RandomNumberGenerator.GetBytes(16);
        PublicKey = WebPushCrypto.Uncompressed(_key.ExportParameters(false));
    }

    public byte[] PublicKey { get; }
    public byte[] Auth { get; }
    public string P256dh => Base64Url.Encode(PublicKey);
    public string AuthB64 => Base64Url.Encode(Auth);

    /// <summary>Decrypts an aes128gcm body (RFC 8188 header, one record) as a user agent does.</summary>
    public byte[] Decrypt(byte[] body)
    {
        var salt = body[..16];
        Assert.Equal((uint)WebPushCrypto.RecordSize, BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16, 4)));
        var idlen = body[20];
        var asPublic = body[21..(21 + idlen)];
        using var sender = WebPushCrypto.ImportPublic(asPublic)!;
        var ecdh = _key.DeriveRawSecretAgreement(sender.PublicKey);
        var (cek, nonce) = WebPushCrypto.DeriveKeys(ecdh, Auth, PublicKey, asPublic, salt);
        var record = body[(21 + idlen)..];
        var plain = new byte[record.Length - 16];
        using var gcm = new AesGcm(cek, 16);
        gcm.Decrypt(nonce, record[..^16], record[^16..], plain);
        Assert.Equal(0x02, plain[^1]);   // the last record's delimiter
        return plain[..^1];
    }

    public JsonElement DecryptJson(byte[] body) => JsonDocument.Parse(Decrypt(body)).RootElement.Clone();

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// RFC 8291 (Message Encryption for Web Push) Appendix A and RFC 8292 (VAPID) §2.4, byte for byte: the encryption
/// and the JWT are written by hand on System.Security.Cryptography, so the RFCs' own vectors are the proof.
/// </summary>
public sealed class WebPushCryptoTests
{
    private static byte[] B(string s) => WebPushCrypto.FromBase64Url(s.Replace(" ", ""));

    // RFC 8291 §5 / Appendix A.
    private const string Plaintext = "When I grow up, I want to be a watermelon";
    private const string AuthSecret = "BTBZMqHH6r4Tts7J_aSIgg";
    private const string UaPrivate = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
    private const string UaPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    private const string AsPrivate = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
    private const string AsPublic = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    private const string Salt = "DGv6ra1nlYgDCS1FRnbzlw";
    private const string Body =
        "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" +
        "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" +
        "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    private static ECParameters Key(string priv, string pub)
    {
        var q = B(pub);
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B(priv),
            Q = new ECPoint { X = q[1..33], Y = q[33..] },
        };
    }

    [Fact]
    public void Rfc8291_AppendixA_TheBodyIsTheRfcsByteForByte()
    {
        var body = WebPushCrypto.Encrypt(Encoding.ASCII.GetBytes(Plaintext), B(UaPublic), B(AuthSecret),
            Key(AsPrivate, AsPublic), B(Salt));
        Assert.Equal(Body, Base64Url.Encode(body));
    }

    [Fact]
    public void Rfc8291_AppendixA_TheIntermediateKeys()
    {
        var (cek, nonce) = WebPushCrypto.DeriveKeys(B("kyrL1jIIOHEzg3sM2ZWRHDRB62YACZhhSlknJ672kSs"), B(AuthSecret),
            B(UaPublic), B(AsPublic), B(Salt));
        Assert.Equal("oIhVW04MRdy2XN9CiKLxTg", Base64Url.Encode(cek));
        Assert.Equal("4h_95klXJ5E_qnoN", Base64Url.Encode(nonce));
    }

    [Fact]
    public void Rfc8291_TheRfcsReceiver_DecryptsTheRfcsBody()
    {
        using var receiver = new TestPushReceiver(Key(UaPrivate, UaPublic), B(AuthSecret));
        Assert.Equal(Plaintext, Encoding.ASCII.GetString(receiver.Decrypt(B(Body))));
    }

    [Fact]
    public void AFreshMessage_UsesAFreshSenderKeyAndSalt_AndDecrypts()
    {
        using var receiver = new TestPushReceiver();
        var a = WebPushCrypto.Encrypt("""{"kind":"needs-input"}"""u8, receiver.PublicKey, receiver.Auth);
        var b = WebPushCrypto.Encrypt("""{"kind":"needs-input"}"""u8, receiver.PublicKey, receiver.Auth);
        Assert.NotEqual(a[..16], b[..16]);          // salt
        Assert.NotEqual(a[21..86], b[21..86]);      // sender key
        Assert.Equal("""{"kind":"needs-input"}""", Encoding.UTF8.GetString(receiver.Decrypt(a)));
    }

    [Fact]
    public void BadInputs_AreRefused()
    {
        using var receiver = new TestPushReceiver();
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext + 1], receiver.PublicKey, receiver.Auth));
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt("x"u8, receiver.PublicKey, new byte[15]));
        var offCurve = (byte[])receiver.PublicKey.Clone();
        offCurve[40] ^= 0xFF;
        Assert.False(WebPushCrypto.IsPublicKey(offCurve));
        Assert.False(WebPushCrypto.IsPublicKey(receiver.PublicKey[..33]));
        Assert.True(WebPushCrypto.IsPublicKey(receiver.PublicKey));
    }

    // RFC 8292 §2.4.
    private const string RfcJwt =
        "eyJ0eXAiOiJKV1QiLCJhbGciOiJFUzI1NiJ9.eyJhdWQiOiJodHRwczovL3B1c2guZXhhbXBsZS5uZXQiLCJleHAiOjE0NTM1MjM3NjgsInN1YiI6Im1haWx0bzpwdXNoQGV4YW1wbGUuY29tIn0.i3CYb7t4xfxCDquptFOepC9GAu_HLGkMlMuCGSK2rpiUfnK9ojFwDXb1JrErtmysazNjjvW2L9OkSSHzvoD1oA";
    private const string RfcK = "BA1Hxzyi1RUM1b5wjxsn7nGxAszw2u61m164i3MrAIxHF6YK5h4SDYic-dRuU_RCPCfA5aq9ojSwk5Y2EmClBPs";

    [Fact]
    public void Rfc8292_TheExampleToken_VerifiesUnderTheExampleKey()
    {
        Assert.True(VapidKey.VerifyJwt(RfcJwt, B(RfcK)));
        var tampered = RfcJwt[..^2] + (RfcJwt[^2] == 'A' ? "B" : "A") + RfcJwt[^1];
        Assert.False(VapidKey.VerifyJwt(tampered, B(RfcK)));
    }

    [Fact]
    public void Rfc8292_OurTokenForTheExampleClaims_HasTheExampleHeaderAndClaims_AndVerifies()
    {
        using var key = VapidKey.Create();
        var jwt = key.CreateJwt("https://push.example.net", DateTimeOffset.FromUnixTimeSeconds(1453523768), "mailto:push@example.com");
        var parts = jwt.Split('.');
        var rfc = RfcJwt.Split('.');
        Assert.Equal(rfc[0], parts[0]);
        Assert.Equal(rfc[1], parts[1]);
        Assert.True(VapidKey.VerifyJwt(jwt, key.PublicKey));
        Assert.False(VapidKey.VerifyJwt(jwt, B(RfcK)));

        var auth = key.Authorization("https://push.example.net", DateTimeOffset.FromUnixTimeSeconds(1453523768), "mailto:push@example.com");
        Assert.StartsWith($"vapid t={parts[0]}.{parts[1]}.", auth);
        Assert.True(VapidKey.VerifyJwt(auth["vapid t=".Length..auth.IndexOf(',')], key.PublicKey));
        Assert.EndsWith($", k={key.PublicKeyB64}", auth);
    }

    [Fact]
    public void TheVapidKey_IsSealedUnderTheProtectorsKey_AndReopens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-vapid-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new MemoryKeyProtector();
            using var first = VapidKeyStore.LoadOrCreate(dir, protector);
            using var again = VapidKeyStore.LoadOrCreate(dir, protector);
            Assert.Equal(first.PublicKeyB64, again.PublicKeyB64);
            Assert.Equal(first.KeyId, again.KeyId);

            // The file holds no key in the clear: not the private scalar, nor anything that opens without the wrap key.
            var file = File.ReadAllBytes(Path.Combine(dir, VapidKeyStore.FileName));
            Assert.Null(VapidKeyStore.TryOpen(file, new byte[32]));
            Assert.DoesNotContain(Base64Url.Encode(first.ExportRaw()[..32]), Convert.ToBase64String(file));

            // A wrap key that no longer opens it: a new key is made (phones re-subscribe), the host still starts.
            using var replaced = VapidKeyStore.LoadOrCreate(dir, new MemoryKeyProtector());
            Assert.NotEqual(first.KeyId, replaced.KeyId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}

/// <summary>A key protector that keeps its key in memory: no test touches a real keyring or DPAPI.</summary>
internal sealed class MemoryKeyProtector : ISecretKeyProtector
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    public string Kind => "memory";
    public bool IsOsProtected => false;
    public byte[] LoadOrCreateKey(string vaultDirectory) => (byte[])_key.Clone();
}
