using System.Net;
using System.Net.WebSockets;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A platform authenticator, by hand (ES256): it registers with attestation "none" and signs assertions over
/// <c>authenticatorData ‖ SHA-256(clientDataJSON)</c> exactly as WebAuthn §6.3.3 says, so the web host's verifier and
/// API can be driven end to end. <see cref="Uv"/> off emulates an authenticator that only tested presence.
/// </summary>
internal sealed class TestAuthenticator : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);
    public uint Count { get; set; }
    public bool Uv { get; set; } = true;
    /// <summary>Counts up on every assertion (true), or always reports zero (false), as many platform authenticators do.</summary>
    public bool Counts { get; set; } = true;

    public byte[] Cose
    {
        get
        {
            var p = _key.ExportParameters(false);
            return Cbor(new Dictionary<object, object?> { [1L] = 2L, [3L] = -7L, [-1L] = 1L, [-2L] = p.Q.X, [-3L] = p.Q.Y });
        }
    }

    public static byte[] ClientData(string type, string challenge, string origin) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin, crossOrigin = false }));

    private byte Flags(bool attested) => (byte)(0x01 | (Uv ? 0x04 : 0) | (attested ? 0x40 : 0));

    /// <summary>The answer to <c>navigator.credentials.create</c>: <c>{clientDataJSON, attestationObject}</c>.</summary>
    public object Create(string challenge, string origin, string rpId)
    {
        var auth = new List<byte>();
        auth.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        auth.Add(Flags(attested: true));
        auth.AddRange(new byte[4]);
        auth.AddRange(new byte[16]);
        auth.Add((byte)(CredentialId.Length >> 8));
        auth.Add((byte)CredentialId.Length);
        auth.AddRange(CredentialId);
        auth.AddRange(Cose);
        var att = Cbor(new Dictionary<object, object?> { ["fmt"] = "none", ["attStmt"] = new Dictionary<object, object?>(), ["authData"] = auth.ToArray() });
        return new
        {
            clientDataJSON = Base64Url.Encode(ClientData("webauthn.create", challenge, origin)),
            attestationObject = Base64Url.Encode(att),
        };
    }

    /// <summary>The answer to <c>navigator.credentials.get</c>, ready for <c>/api/consent/answer</c> (with the question added).</summary>
    public Dictionary<string, object?> Get(string challenge, string origin, string rpId)
    {
        if (Counts) Count++;
        var auth = new List<byte>();
        auth.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)));
        auth.Add(Flags(attested: false));
        auth.Add((byte)(Count >> 24)); auth.Add((byte)(Count >> 16)); auth.Add((byte)(Count >> 8)); auth.Add((byte)Count);
        var clientData = ClientData("webauthn.get", challenge, origin);
        var signed = auth.Concat(SHA256.HashData(clientData)).ToArray();
        var sig = _key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new Dictionary<string, object?>
        {
            ["credentialId"] = Base64Url.Encode(CredentialId),
            ["clientDataJSON"] = Base64Url.Encode(clientData),
            ["authenticatorData"] = Base64Url.Encode(auth.ToArray()),
            ["signature"] = Base64Url.Encode(sig),
        };
    }

    /// <summary>Canonical-enough CBOR for the test's own encodings: integers, bytes, text, maps, arrays, booleans.</summary>
    public static byte[] Cbor(object? value)
    {
        var o = new List<byte>();
        Write(o, value);
        return o.ToArray();

        static void Head(List<byte> o, int major, ulong n)
        {
            var m = (byte)(major << 5);
            if (n < 24) o.Add((byte)(m | (byte)n));
            else if (n < 256) { o.Add((byte)(m | 24)); o.Add((byte)n); }
            else if (n < 65536) { o.Add((byte)(m | 25)); o.Add((byte)(n >> 8)); o.Add((byte)n); }
            else { o.Add((byte)(m | 26)); for (var i = 3; i >= 0; i--) o.Add((byte)(n >> (8 * i))); }
        }
        static void Write(List<byte> o, object? v)
        {
            switch (v)
            {
                case null: o.Add(0xf6); break;
                case bool b: o.Add(b ? (byte)0xf5 : (byte)0xf4); break;
                case long l when l >= 0: Head(o, 0, (ulong)l); break;
                case long l: Head(o, 1, (ulong)(-1 - l)); break;
                case byte[] bytes: Head(o, 2, (ulong)bytes.Length); o.AddRange(bytes); break;
                case string s: var u = Encoding.UTF8.GetBytes(s); Head(o, 3, (ulong)u.Length); o.AddRange(u); break;
                case Dictionary<object, object?> map:
                    Head(o, 5, (ulong)map.Count);
                    foreach (var (k, x) in map) { Write(o, k); Write(o, x); }
                    break;
                case IEnumerable<object?> list:
                    var items = list.ToList();
                    Head(o, 4, (ulong)items.Count);
                    foreach (var x in items) Write(o, x);
                    break;
                default: throw new ArgumentException(v.GetType().Name);
            }
        }
    }

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// The relying party's checks against FIXED vectors (generated once by an independent implementation — Python's
/// <c>cryptography</c> — and pasted here): an ES256 registration with attestation "none", ES256 and RS256 assertions
/// over a consent challenge bound to one question and one decision, and an assertion whose authenticator did not
/// verify the user. Then every way each must be refused.
/// </summary>
public sealed class WebAuthnVectorTests
{
    private const string Rp = "box.tailnet.ts.net";
    private const string Origin = "https://box.tailnet.ts.net:8443";
    private const string Device = "d_0123456789abcdefghjkmnpqrs";
    private const string Owner = "proc-42";
    private const string ConsentId = "beagle-consent-7";

    private const string EsCose =
        "a501020326200121582079334a15fe84824de45f96ebfabaace6347d8f4667f4221e6ec6f780110ce4192258207f542b9b02" +
        "61ada4ac06867f437c0db9d3d87b7c9ecac42583ed4f66a877f6f7";
    private const string EsCred = "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf";
    private const string RegChallenge = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
    private const string EsAtt =
        "a363666d74646e6f6e656761747453746d74a0686175746844617461589458d689a3b3dea2858b5c750a88071eaad1fb3c7f" +
        "9868588600ea4de66bfaea764500000000000000000000000000000000000000000010a0a1a2a3a4a5a6a7a8a9aaabacadae" +
        "afa501020326200121582079334a15fe84824de45f96ebfabaace6347d8f4667f4221e6ec6f780110ce4192258207f542b9b" +
        "0261ada4ac06867f437c0db9d3d87b7c9ecac42583ed4f66a877f6f7";
    private const string EsCdReg =
        "7b2274797065223a22776562617574686e2e637265617465222c226368616c6c656e6765223a224141454341775146426763" +
        "4943516f4c4441304f4478415245684d554652595847426b6147787764486838222c226f726967696e223a2268747470733a" +
        "2f2f626f782e7461696c6e65742e74732e6e65743a38343433222c2263726f73734f726967696e223a66616c73657d";
    private const string Nonce = "101112131415161718191a1b1c1d1e1f";
    private const string EsChallenge = "101112131415161718191a1b1c1d1e1f1c3b52e8bf17876047bdb9f12c4587c2be98435a37f5ff7b303e15f624f0d697";
    private const string EsCd =
        "7b2274797065223a22776562617574686e2e676574222c226368616c6c656e6765223a224542455345785156466863594752" +
        "6f6248423065487877375575695f46346467523732353853784668384b2d6d454e614e5f585f657a412d4666596b384e6158" +
        "222c226f726967696e223a2268747470733a2f2f626f782e7461696c6e65742e74732e6e65743a38343433222c2263726f73" +
        "734f726967696e223a66616c73657d";
    private const string EsAd = "58d689a3b3dea2858b5c750a88071eaad1fb3c7f9868588600ea4de66bfaea760500000001";
    private const string EsSig =
        "30440220473760c1b94a3064c505732d38f6398b6c7f05fab9a7d7a18e422833764b20eb02201795365ce372dc585ee34fa4" +
        "09659854653ab8060e265abc06e9a97946a93ec5";
    private const string EsNouvCd =
        "7b2274797065223a22776562617574686e2e676574222c226368616c6c656e6765223a224542455345785156466863594752" +
        "6f6248423065487877375575695f46346467523732353853784668384b2d6d454e614e5f585f657a412d4666596b384e6158" +
        "222c226f726967696e223a2268747470733a2f2f626f782e7461696c6e65742e74732e6e65743a38343433222c2263726f73" +
        "734f726967696e223a66616c73657d";
    private const string EsNouvAd = "58d689a3b3dea2858b5c750a88071eaad1fb3c7f9868588600ea4de66bfaea760100000002";
    private const string EsNouvSig =
        "304502200d3b27bd31c3272c4299ad059540f777f91067d994c45389ce8dc7be62dd6a28022100a83116a2a5db4bbb7f001c" +
        "06484fad52113757134f83ea14dd39737b6a0025f3";
    private const string RsCose =
        "a401030339010020590100bf81c1f3015a8ec5731f5ae34c500605e0c54ad344f5e4b8e2d3e432553f7e3d15ef507ecf7a69" +
        "6e7491b0938842ee3439b4c9aa5b25d9a0226f4962b6a242d6a5022953d4e3f007537887fb9dc6cdfaf49b7c54e31feb6aa0" +
        "0ab774c8db2cf1feb3db68f1187aaba1974d5ac6e1e2771d7c058f751ca3dea4dd3bd3d0b107e9fbbb3fc6c2fc3451298308" +
        "f82a1673631999280ce2fb7879fa14bab056bbf6fac169fa488ad3538318bcbe1a0de2cc94f4d3f0e8a0967e55a5a09b00cc" +
        "03978b2bc320cad112124ec6cc08910ad8cec73f827e6acbdd5d8e297ff14b289fbf6db132925029774b653de85f1018e8fc" +
        "ad111c153f98344265a456ceeca6e383cb2143010001";
    private const string RsChallenge = "101112131415161718191a1b1c1d1e1f543a81721a8f7eebcf3bd31d50db181f5420074dc96aa47d694c84a8f786d72e";
    private const string RsCd =
        "7b2274797065223a22776562617574686e2e676574222c226368616c6c656e6765223a224542455345785156466863594752" +
        "6f624842306548315136675849616a3337727a7a765448564462474239554941644e7957716b66576c4d684b6a3368746375" +
        "222c226f726967696e223a2268747470733a2f2f626f782e7461696c6e65742e74732e6e65743a38343433222c2263726f73" +
        "734f726967696e223a66616c73657d";
    private const string RsAd = "58d689a3b3dea2858b5c750a88071eaad1fb3c7f9868588600ea4de66bfaea760500000000";
    private const string RsSig =
        "b88573b38d8f415408f1f76dce4e8fe48a4731560d986c313e0fe94b36b2c97adf8bed3602f0d2c54fa17b71d6654a6ee7d3" +
        "ab8526bd772fd8e5ef73f756c6ff28fed5231e0243ab028c34ecf81da7412fc378ce13e79c795ffd70e5d93a3729649af812" +
        "053dadfc7733afcb19921191397689d7d8b51a3f6448ba32166ade7378af064ca0b82cfc8fd9fd8eb8ad941bb2d18e8127e3" +
        "11187e6b5f20dfe0804dc18d402cf4e76286bc247a99c140cb5508a1888c81b7e0ce8d77f01a187fd531ab1ea247625ebfaf" +
        "d987a4533a5641b6afe54e64954a4530df387d4728de4d1ec8af5f43e691218b182cdd615ee54978a4de826d08a33193c4f0" +
        "b7849f30ff28";

    private static byte[] H(string hex) => Convert.FromHexString(hex);

    private static WebAuthnCredential Credential(string cose, uint count = 0) =>
        new(H(EsCred), CoseKey.FromCose(H(cose))!, count, Rp);

    [Fact]
    public void TheConsentChallenge_IsTheNonce_ThenTheBindingOfDeviceQuestionAndDecision()
    {
        Assert.Equal(H(EsChallenge), WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, ConsentId, "allow"));
        Assert.Equal(H(RsChallenge), WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, ConsentId, "deny"));
        Assert.NotEqual(H(EsChallenge), WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, "beagle-consent-8", "allow"));
        Assert.NotEqual(H(EsChallenge), WebApprovals.ConsentChallengeBytes(H(Nonce), "d_zzzzzzzzzzzzzzzzzzzzzzzzzz", Owner, ConsentId, "allow"));
    }

    [Fact]
    public void ARegistration_WithAttestationNone_YieldsTheCredentialIdAndItsCoseKey()
    {
        var r = WebAuthnVerifier.VerifyRegistration(H(EsCdReg), H(EsAtt), H(RegChallenge), Origin, Rp);
        Assert.Null(r.Error);
        Assert.Equal(H(EsCred), r.CredentialId);
        Assert.Equal(H(EsCose), r.Key!.Cose);
        Assert.Equal(CoseKey.Es256, r.Key.Alg);
        Assert.Equal(0u, r.SignCount);
    }

    [Fact]
    public void ARegistration_IsRefused_ForAnotherChallengeOriginOrRpId()
    {
        Assert.Equal("bad-challenge", WebAuthnVerifier.VerifyRegistration(H(EsCdReg), H(EsAtt), new byte[32], Origin, Rp).Error);
        Assert.Equal("bad-origin", WebAuthnVerifier.VerifyRegistration(H(EsCdReg), H(EsAtt), H(RegChallenge), "https://evil.example", Rp).Error);
        Assert.Equal("bad-rp", WebAuthnVerifier.VerifyRegistration(H(EsCdReg), H(EsAtt), H(RegChallenge), Origin, "evil.example").Error);
        // An assertion's clientData (webauthn.get) is not a registration.
        Assert.Equal("bad-client-data", WebAuthnVerifier.VerifyRegistration(H(EsCd), H(EsAtt), H(EsChallenge), Origin, Rp).Error);
        Assert.Equal("bad-attestation", WebAuthnVerifier.VerifyRegistration(H(EsCdReg), H(EsAtt)[..^1], H(RegChallenge), Origin, Rp).Error);
    }

    [Fact]
    public void AnEs256Assertion_Verifies_AndReportsItsCounter()
    {
        var a = WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), H(EsAd), H(EsSig), H(EsChallenge), Origin, Rp);
        Assert.Null(a.Error);
        Assert.Equal(1u, a.SignCount);
    }

    [Fact]
    public void AnRs256Assertion_Verifies_WithACounterThatStaysZero()
    {
        var rsa = new WebAuthnCredential(H(EsCred), CoseKey.FromCose(H(RsCose))!, 0, Rp);
        Assert.Equal(CoseKey.Rs256, rsa.Key.Alg);
        var a = WebAuthnVerifier.VerifyAssertion(rsa, H(RsCd), H(RsAd), H(RsSig), H(RsChallenge), Origin, Rp);
        Assert.Null(a.Error);
        Assert.Equal(0u, a.SignCount);
    }

    [Fact]
    public void AnAssertion_ForAnotherQuestionOrDecision_IsRefused()
    {
        var otherQuestion = WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, "beagle-consent-8", "allow");
        var otherDecision = WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, ConsentId, "deny");
        var otherTerminal = WebApprovals.ConsentChallengeBytes(H(Nonce), Device, "proc-43", ConsentId, "allow");
        foreach (var expected in new[] { otherQuestion, otherDecision, otherTerminal })
            Assert.Equal("bad-challenge", WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), H(EsAd), H(EsSig), expected, Origin, Rp).Error);
    }

    [Fact]
    public void AnAssertion_WithoutUserVerification_IsRefused_ThoughItsSignatureIsGood()
    {
        var expected = WebApprovals.ConsentChallengeBytes(H(Nonce), Device, Owner, ConsentId, "allow");
        Assert.Equal("no-user-verification",
            WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsNouvCd), H(EsNouvAd), H(EsNouvSig), expected, Origin, Rp).Error);
    }

    [Fact]
    public void AnAssertion_IsRefused_ForATamperedSignatureDataOriginRpOrKey()
    {
        var sig = H(EsSig);
        sig[^1] ^= 1;
        Assert.Equal("bad-signature", WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), H(EsAd), sig, H(EsChallenge), Origin, Rp).Error);
        var ad = H(EsAd);
        ad[^1] ^= 2;   // the counter, which the signature covers
        Assert.Equal("bad-signature", WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), ad, H(EsSig), H(EsChallenge), Origin, Rp).Error);
        Assert.Equal("bad-origin", WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), H(EsAd), H(EsSig), H(EsChallenge), "https://box.tailnet.ts.net", Rp).Error);
        Assert.Equal("bad-rp", WebAuthnVerifier.VerifyAssertion(Credential(EsCose), H(EsCd), H(EsAd), H(EsSig), H(EsChallenge), Origin, "other.ts.net").Error);
        var rsaKeyed = new WebAuthnCredential(H(EsCred), CoseKey.FromCose(H(RsCose))!, 0, Rp);
        Assert.Equal("bad-signature", WebAuthnVerifier.VerifyAssertion(rsaKeyed, H(EsCd), H(EsAd), H(EsSig), H(EsChallenge), Origin, Rp).Error);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(5u)]
    public void ACounterThatDidNotMoveForward_IsRefused_AsAPossibleClone(uint stored)
    {
        Assert.Equal("sign-count",
            WebAuthnVerifier.VerifyAssertion(Credential(EsCose, stored), H(EsCd), H(EsAd), H(EsSig), H(EsChallenge), Origin, Rp).Error);
    }

    [Fact]
    public void CoseKeys_OfOtherAlgorithms_OrOffTheCurve_AreNotTaken()
    {
        var ed25519 = TestAuthenticator.Cbor(new Dictionary<object, object?> { [1L] = 1L, [3L] = -8L, [-1L] = 6L, [-2L] = new byte[32] });
        Assert.Null(CoseKey.FromCose(ed25519));
        var offCurve = TestAuthenticator.Cbor(new Dictionary<object, object?> { [1L] = 2L, [3L] = -7L, [-1L] = 1L, [-2L] = new byte[32], [-3L] = new byte[32] });
        Assert.Null(CoseKey.FromCose(offCurve));
        var shortRsa = TestAuthenticator.Cbor(new Dictionary<object, object?> { [1L] = 3L, [3L] = -257L, [-1L] = new byte[128], [-2L] = new byte[] { 1, 0, 1 } });
        Assert.Null(CoseKey.FromCose(shortRsa));
    }

    [Theory]
    [InlineData("9f01ff")]          // an indefinite-length array
    [InlineData("a10101a10101")]    // trailing bytes
    [InlineData("5a00010000")]      // a byte string longer than the input
    [InlineData("c11a514b67b0")]    // a tag
    [InlineData("fb3ff0000000000000")] // a float
    [InlineData("a201010101")]      // a duplicate map key
    [InlineData("818181818181818181818100")] // nested too deep
    public void MalformedCbor_IsRefused(string hex)
    {
        Assert.Throws<FormatException>(() => CborReader.DecodeWhole(Convert.FromHexString(hex)));
    }
}

/// <summary>
/// <c>/api/webauthn*</c> and <c>/api/consent/*</c> against a real web host on loopback, with a hand-written platform
/// authenticator (<see cref="TestAuthenticator"/>) and a fake session server (<see cref="FakeRelay"/>): a phone with the
/// approve scope and a registered credential answers one consent card with one fresh assertion, and every other way
/// in is refused before anything reaches the session server.
/// </summary>
public sealed class WebApprovalsApiTests : IAsyncLifetime
{
    private readonly TestTempDir _dirTmp = TestTempDir.Create("webauthn");
    private string _dir => _dirTmp.Path;
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly FakeRelay _relay = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private WebHost? _host;

    private sealed class FakeRelay : IConsentRelay
    {
        public readonly List<(string Owner, string Id, bool Allow, string Device)> Answers = [];
        public readonly List<(string PromptId, IReadOnlyDictionary<string, string>? Values, string Device)> PromptAnswers = [];
        public string? Refuse { get; set; }
        public Task<ConsentRelayResult> AnswerPromptAsync(string promptId, IReadOnlyDictionary<string, string>? values,
            IReadOnlyList<int>? choices, string deviceId, CancellationToken ct)
        {
            lock (PromptAnswers) PromptAnswers.Add((promptId, values, deviceId));
            return Task.FromResult(Refuse is null ? new ConsentRelayResult(true) : new ConsentRelayResult(false, Refuse));
        }
        public Task<ConsentRelayResult> AnswerAsync(string ownerProcessId, string consentId, bool allow, string deviceId, CancellationToken ct)
        {
            lock (Answers) Answers.Add((ownerProcessId, consentId, allow, deviceId));
            return Task.FromResult(Refuse is null ? new ConsentRelayResult(true) : new ConsentRelayResult(false, Refuse));
        }
    }

    private string Origin => $"http://127.0.0.1:{_host!.Port}";
    private const string RpId = "127.0.0.1";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var auth = new WebAuth(_store, new FakeApprover { Fixed = "allowed" }, _time);
        auth.Approvals.Relay = _relay;
        _host = new WebHost(new WebHostOptions(0, [], _dir), auth);
        using var cts = TestTimeouts.HangToken();
        await _host.StartAsync(cts.Token);
        _http.BaseAddress = new Uri(Origin);
        _http.Timeout = TestTimeouts.Hang;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        _dirTmp.Dispose();
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static string Error(JsonElement body) => body.GetProperty("error").GetString()!;

    private async Task<(string DeviceId, string Cookie)> PairAsync(bool approve, bool terminal = false)
    {
        using var device = new TestDevice();
        var code = _host!.Auth.Pairing.CreateCode()!.Value.Code;
        var (_, pair) = await SendAsync(HttpMethod.Post, "/api/pair", new { code, publicKeyJwk = device.Jwk, label = "Phone" });
        await _host.Auth.Pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var (_, state) = await SendAsync(HttpMethod.Post, "/api/pair/status", new { pairingId = pair.GetProperty("pairingId").GetString() });
        var id = state.GetProperty("deviceId").GetString()!;
        if (approve || terminal)
            Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond,
                .. approve ? [DeviceGate.Approve] : Array.Empty<string>(), .. terminal ? [DeviceGate.Terminal] : Array.Empty<string>()]));
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/session/challenge", new { deviceId = id });
        var nonce = challenge.GetProperty("nonce").GetString()!;
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/session")
        {
            Content = JsonContent.Create(new { deviceId = id, nonce, signature = device.Sign(nonce, Origin) }),
        };
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (id, response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }

    private async Task RegisterAsync(TestAuthenticator authenticator, string cookie)
    {
        var (s, options) = await SendAsync(HttpMethod.Post, "/api/webauthn/register/options", new { }, cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.Equal(RpId, options.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal("required", options.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString());
        Assert.Equal("platform", options.GetProperty("authenticatorSelection").GetProperty("authenticatorAttachment").GetString());
        Assert.Equal("none", options.GetProperty("attestation").GetString());
        var (r, registered) = await SendAsync(HttpMethod.Post, "/api/webauthn/register",
            authenticator.Create(options.GetProperty("challenge").GetString()!, Origin, RpId), cookie);
        Assert.Equal(HttpStatusCode.OK, r);
        Assert.True(registered.GetProperty("registered").GetBoolean());
    }

    private static object Question(string decision, string id = "beagle-consent-3", string owner = "proc-1") =>
        new { ownerProcessId = owner, id, decision };

    /// <summary>A challenge for <paramref name="ask"/>, answered by <paramref name="authenticator"/> as <paramref name="answer"/> claims.</summary>
    private async Task<(HttpStatusCode Status, JsonElement Body)> AnswerAsync(TestAuthenticator authenticator, string cookie,
        object ask, object? answer = null)
    {
        var (s, challenge) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", ask, cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        var assertion = authenticator.Get(challenge.GetProperty("challenge").GetString()!, Origin, challenge.GetProperty("rpId").GetString()!);
        return await SendAsync(HttpMethod.Post, "/api/consent/answer", With(answer ?? ask, assertion), cookie);
    }

    private static Dictionary<string, object?> With(object ask, Dictionary<string, object?> assertion)
    {
        var body = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(ask))!;
        foreach (var (k, v) in assertion) body[k] = v;
        return body;
    }

    [Fact]
    public async Task AVerifiedAnswer_IsRelayedOnce_NamingTheDevice()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: true);
        var (_, before) = await SendAsync(HttpMethod.Get, "/api/webauthn", cookie: cookie);
        Assert.False(before.GetProperty("registered").GetBoolean());
        Assert.True(before.GetProperty("approve").GetBoolean());
        await RegisterAsync(phone, cookie);
        Assert.Equal(Base64Url.Encode(phone.CredentialId), _store.GetWebDeviceCredential(id)!.CredentialId);

        var (s, body) = await AnswerAsync(phone, cookie, Question("allow"));
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.True(body.GetProperty("delivered").GetBoolean());
        Assert.Equal([("proc-1", "beagle-consent-3", true, id)], _relay.Answers);
        Assert.Equal(1, _store.GetWebDeviceCredential(id)!.SignCount);

        var (d, _) = await AnswerAsync(phone, cookie, Question("deny"));
        Assert.Equal(HttpStatusCode.OK, d);
        Assert.False(_relay.Answers[^1].Allow);
    }

    [Fact]
    public async Task AReplayedAssertion_IsRefused_TheChallengeIsSingleUse()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        var body = With(Question("allow"), phone.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/consent/answer", body, cookie)).Status);
        var (again, error) = await SendAsync(HttpMethod.Post, "/api/consent/answer", body, cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, again);
        Assert.Equal("bad-challenge", Error(error));
        Assert.Single(_relay.Answers);
    }

    [Fact]
    public async Task AnAssertion_ForOneQuestionOrDecision_AnswersNoOther()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);

        var (s1, e1) = await AnswerAsync(phone, cookie, Question("deny"), answer: Question("allow"));
        Assert.Equal(HttpStatusCode.Unauthorized, s1);
        Assert.Equal("bad-challenge", Error(e1));
        var (s2, e2) = await AnswerAsync(phone, cookie, Question("allow", id: "beagle-consent-3"), answer: Question("allow", id: "beagle-consent-4"));
        Assert.Equal(HttpStatusCode.Unauthorized, s2);
        Assert.Equal("bad-challenge", Error(e2));
        var (s3, e3) = await AnswerAsync(phone, cookie, Question("allow", owner: "proc-1"), answer: Question("allow", owner: "proc-2"));
        Assert.Equal(HttpStatusCode.Unauthorized, s3);
        Assert.Equal("bad-challenge", Error(e3));
        Assert.Empty(_relay.Answers);
    }

    [Fact]
    public async Task AnExpiredChallenge_IsRefused()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        _time.Advance(WebApprovals.ChallengeLifetime + TimeSpan.FromSeconds(1));
        var body = With(Question("allow"), phone.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId));
        var (s, error) = await SendAsync(HttpMethod.Post, "/api/consent/answer", body, cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.True(Error(error) is "expired" or "bad-challenge", Error(error));
        Assert.Empty(_relay.Answers);
    }

    [Fact]
    public async Task AnAssertion_WithoutUserVerification_IsRefused()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        phone.Uv = false;
        var (s, error) = await AnswerAsync(phone, cookie, Question("allow"));
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.Equal("no-user-verification", Error(error));
        Assert.Empty(_relay.Answers);
    }

    [Fact]
    public async Task ARegistration_WithoutUserVerification_IsRefused()
    {
        using var phone = new TestAuthenticator { Uv = false };
        var (id, cookie) = await PairAsync(approve: true);
        var (_, options) = await SendAsync(HttpMethod.Post, "/api/webauthn/register/options", new { }, cookie);
        var (s, error) = await SendAsync(HttpMethod.Post, "/api/webauthn/register",
            phone.Create(options.GetProperty("challenge").GetString()!, Origin, RpId), cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.Equal("no-user-verification", Error(error));
        Assert.Null(_store.GetWebDeviceCredential(id));
    }

    [Fact]
    public async Task WithTheScopeOff_OrTurnedOff_OrTheDeviceRevoked_NothingIsAnswered()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: false);
        await RegisterAsync(phone, cookie);   // registering grants nothing
        var (off, e0) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        Assert.Equal(HttpStatusCode.Forbidden, off);
        Assert.Equal("forbidden", Error(e0));

        // Given, a challenge taken, then turned off at the computer before the answer: refused on that very request.
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve]));
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond]));
        var body = With(Question("allow"), phone.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId));
        var (revoked, e1) = await SendAsync(HttpMethod.Post, "/api/consent/answer", body, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, revoked);
        Assert.Equal("forbidden", Error(e1));

        // The device revoked: no session at all, and its credential went with it.
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve]));
        _host!.Auth.Revoke(id);
        var (gone, e2) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, gone);
        Assert.Equal("no-session", Error(e2));
        Assert.Null(_store.GetWebDeviceCredential(id));
        Assert.Empty(_relay.Answers);
    }

    [Fact]
    public async Task ARemoteHostsCard_AndAnythingButAUserConsentCard_IsNeverAnswered()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        var remote = new { ownerProcessId = "proc-1", id = "beagle-consent-3", decision = "allow", sessionManagerId = "host:me@box:22" };
        var (s, e) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", remote, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, s);
        Assert.Equal("remote-host", Error(e));
        foreach (var id in new[] { "beagle-overuse-1", "beagle-autocontinue-1", "beagle-secret-1", "agent-plan", "beagle-consent-" })
        {
            var (ns, ne) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow", id: id), cookie);
            Assert.Equal(HttpStatusCode.Forbidden, ns);
            Assert.Equal("not-consent", Error(ne));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("maybe"), cookie)).Status);

        // A good assertion for a real consent card, presented for something else, is still refused.
        var (_, challenge) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        var assertion = phone.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId);
        var (os, oe) = await SendAsync(HttpMethod.Post, "/api/consent/answer", With(Question("allow", id: "beagle-overuse-1"), assertion), cookie);
        Assert.Equal(HttpStatusCode.Forbidden, os);
        Assert.Equal("not-consent", Error(oe));
        Assert.Empty(_relay.Answers);
    }

    /// <summary>Secrets and SSH credential prompts are not consent cards: no scope and no assertion reaches them.</summary>
    [Theory]
    [InlineData("secret:list")]
    [InlineData("secret:answerStore")]
    [InlineData("secret:takeStore")]
    [InlineData("auth:respond")]
    [InlineData("auth:passphrase")]
    [InlineData("webdevice:answer")]
    [InlineData("remote:setApprove")]
    public void AnApproveDevice_StillSendsNoSecretCredentialOrDeviceApproval(string type)
    {
        string[] all = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve, DeviceGate.Terminal, DeviceGate.Agents];
        Assert.NotNull(DeviceGate.Refuse(all, type, JsonSerializer.SerializeToElement(new { })));
        Assert.False(WebHost.Gate.Allows(type));
        Assert.False(DeviceGate.MaySend(type));
    }

    [Fact]
    public async Task ACounterThatGoesBack_IsRefused_AndTheRelayIsNotAsked()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(phone, cookie, Question("allow"))).Status);
        phone.Count = 0;   // a clone that starts again from where the original was
        var (s, e) = await AnswerAsync(phone, cookie, Question("allow"));
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.Equal("sign-count", Error(e));
        Assert.Single(_relay.Answers);
    }

    [Fact]
    public async Task AnAnswerTheSessionServerNoLongerHas_IsGone()
    {
        using var phone = new TestAuthenticator { Counts = false };
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        _relay.Refuse = "no-surface";
        var (s, e) = await AnswerAsync(phone, cookie, Question("allow"));
        Assert.Equal(HttpStatusCode.Gone, s);
        Assert.Equal("gone", Error(e));
    }

    [Fact]
    public async Task WithoutASession_NothingIsServed()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/webauthn")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/webauthn/register/options", new { })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/consent/answer", Question("allow"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/scope/challenge", new { scope = "chats" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/scope/grant", new { scope = "chats" })).Status);
    }

    [Fact]
    public async Task ThePairingCard_GrantsApprove_OnlyWhenTicked()
    {
        foreach (var ticked in new[] { false, true })
        {
            var pairing = new Pairing(_store, new FakeApprover { Fixed = "allowed", Approve = ticked }, _time);
            using var device = new TestDevice();
            var start = pairing.Start(pairing.CreateCode()!.Value.Code, device.Key, "Phone", "a:" + ticked);
            await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
            var scopes = _store.GetWebDevice(pairing.Status(start.PairingId)!.Value.DeviceId!)!.Scopes;
            Assert.Equal(ticked ? ["observe", "respond", "approve"] : ["observe", "respond"], scopes);
        }
    }

    // ---- turning agent chats on from the phone --------------------------------------------------------------------

    private async Task<Dictionary<string, object?>> ScopeAssertionAsync(TestAuthenticator authenticator, string cookie, string scope = "chats")
    {
        var (s, challenge) = await SendAsync(HttpMethod.Post, "/api/scope/challenge", new { scope }, cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        return With(new { scope }, authenticator.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId));
    }

    private IReadOnlyList<string> ScopesOf(string id) => _store.GetWebDevice(id)!.Scopes;

    [Fact]
    public async Task APhoneWithApprove_TurnsOnItsOwnAgentChats_WithAFreshAssertion_AndNothingElse()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);

        var (s, body) = await SendAsync(HttpMethod.Post, "/api/scope/grant", await ScopeAssertionAsync(phone, cookie), cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.True(body.GetProperty("granted").GetBoolean());
        Assert.Equal([DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve, DeviceGate.Chats], ScopesOf(id));
        Assert.Empty(_relay.Answers);
        // The session has it at once: no signing in again.
        var (_, session) = await SendAsync(HttpMethod.Get, "/api/session", cookie: cookie);
        Assert.Contains(session.GetProperty("scopes").EnumerateArray(), x => x.GetString() == DeviceGate.Chats);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("agents")]
    [InlineData("files")]
    [InlineData("approve")]
    [InlineData("chats,terminal")]
    [InlineData("")]
    public async Task EveryOtherScope_IsTurnedOnAtTheComputerOnly(string scope)
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        var (s, e) = await SendAsync(HttpMethod.Post, "/api/scope/challenge", new { scope }, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, s);
        Assert.Equal("not-grantable", Error(e));

        // A good assertion for agent chats turns on nothing else either.
        var body = await ScopeAssertionAsync(phone, cookie);
        body["scope"] = scope;
        var (g, ge) = await SendAsync(HttpMethod.Post, "/api/scope/grant", body, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, g);
        Assert.Equal("not-grantable", Error(ge));
        Assert.Equal([DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve], ScopesOf(id));
    }

    [Fact]
    public async Task WithoutApprove_OrOnceItIsTakenAway_AgentChatsStayOff()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: false);
        await RegisterAsync(phone, cookie);
        var (off, e0) = await SendAsync(HttpMethod.Post, "/api/scope/challenge", new { scope = "chats" }, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, off);
        Assert.Equal("forbidden", Error(e0));

        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve]));
        var body = await ScopeAssertionAsync(phone, cookie);
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond]));
        var (gone, e1) = await SendAsync(HttpMethod.Post, "/api/scope/grant", body, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, gone);
        Assert.Equal("forbidden", Error(e1));
        Assert.Equal([DeviceGate.Observe, DeviceGate.Respond], ScopesOf(id));
    }

    [Fact]
    public async Task TurnedOffAtTheComputer_AnOldAnswerDoesNotTurnAgentChatsOnAgain()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        var body = await ScopeAssertionAsync(phone, cookie);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/scope/grant", body, cookie)).Status);
        Assert.True(_store.SetWebDeviceScopes(id, [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve]));

        var (s, e) = await SendAsync(HttpMethod.Post, "/api/scope/grant", body, cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.Equal("bad-challenge", Error(e));
        Assert.DoesNotContain(DeviceGate.Chats, ScopesOf(id));
    }

    [Fact]
    public async Task AnAnswerToAConsentCard_OrWithoutUserVerification_OrTooLate_TurnsNothingOn()
    {
        using var phone = new TestAuthenticator { Counts = false };
        var (id, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);

        var (_, card) = await SendAsync(HttpMethod.Post, "/api/consent/challenge", Question("allow"), cookie);
        var forCard = With(new { scope = "chats" }, phone.Get(card.GetProperty("challenge").GetString()!, Origin, RpId));
        var (s1, e1) = await SendAsync(HttpMethod.Post, "/api/scope/grant", forCard, cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s1);
        Assert.Equal("bad-challenge", Error(e1));

        phone.Uv = false;
        var (s2, e2) = await SendAsync(HttpMethod.Post, "/api/scope/grant", await ScopeAssertionAsync(phone, cookie), cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s2);
        Assert.Equal("no-user-verification", Error(e2));
        phone.Uv = true;

        var late = await ScopeAssertionAsync(phone, cookie);
        _time.Advance(WebApprovals.ChallengeLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/scope/grant", late, cookie)).Status);
        Assert.DoesNotContain(DeviceGate.Chats, ScopesOf(id));
    }

    [Fact]
    public async Task AnAnswerForOneOfTheThree_CountsForNoOther()
    {
        using var phone = new TestAuthenticator { Counts = false };
        var (id, cookie) = await PairAsync(approve: true, terminal: true);
        await RegisterAsync(phone, cookie);
        object prompt = new { promptId = PromptId, values = new Dictionary<string, string> { ["token"] = PromptSecret } };
        async Task<Dictionary<string, object?>> Assertion(string path, object ask)
        {
            var (s, challenge) = await SendAsync(HttpMethod.Post, path, ask, cookie);
            Assert.Equal(HttpStatusCode.OK, s);
            return phone.Get(challenge.GetProperty("challenge").GetString()!, Origin, RpId);
        }
        async Task Refused(string path, object ask, Dictionary<string, object?> assertion)
        {
            var (s, e) = await SendAsync(HttpMethod.Post, path, With(ask, assertion), cookie);
            Assert.Equal(HttpStatusCode.Unauthorized, s);
            Assert.Equal("bad-challenge", Error(e));
        }

        await Refused("/api/consent/answer", Question("allow"), await Assertion("/api/scope/challenge", new { scope = "chats" }));
        await Refused("/api/prompt/answer", prompt, await Assertion("/api/scope/challenge", new { scope = "chats" }));
        await Refused("/api/scope/grant", new { scope = "chats" }, await Assertion("/api/prompt/challenge", new { promptId = PromptId }));
        await Refused("/api/consent/answer", Question("allow"), await Assertion("/api/prompt/challenge", new { promptId = PromptId }));
        await Refused("/api/prompt/answer", prompt, await Assertion("/api/consent/challenge", Question("allow")));
        Assert.Empty(_relay.Answers);
        Assert.Empty(_relay.PromptAnswers);
        Assert.DoesNotContain(DeviceGate.Chats, ScopesOf(id));
    }

    [Fact]
    public async Task ARevokedDevice_OrAnotherDevicesAnswer_TurnsNothingOn()
    {
        using var phone = new TestAuthenticator();
        using var tablet = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: true);
        var (other, otherCookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        await RegisterAsync(tablet, otherCookie);

        var body = await ScopeAssertionAsync(phone, cookie);
        var (s, e) = await SendAsync(HttpMethod.Post, "/api/scope/grant", body, otherCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, s);
        Assert.Equal("bad-challenge", Error(e));
        Assert.DoesNotContain(DeviceGate.Chats, ScopesOf(other));

        body = await ScopeAssertionAsync(phone, cookie);
        _host!.Auth.Revoke(id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/api/scope/grant", body, cookie)).Status);
        Assert.DoesNotContain(DeviceGate.Chats, _store.GetWebDevice(id)?.Scopes ?? []);
    }

    [Fact]
    public async Task ASocketAlreadyOpen_MayListTheChats_OnceTheyAreTurnedOn()
    {
        using var phone = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: true);
        await RegisterAsync(phone, cookie);
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", Origin);
        ws.Options.SetRequestHeader("Cookie", cookie);
        using var cts = TestTimeouts.HangToken();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_host!.Port}/ws"), cts.Token);

        // secret:list is refused to every device, so its refusal marks where the answers to what came before it end.
        async Task<bool> ListRefusedAsync(string mark)
        {
            foreach (var (type, cid) in new[] { ("chat:list", "list-" + mark), ("secret:list", "end-" + mark) })
                await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, payload = new { correlationId = cid } })),
                    WebSocketMessageType.Text, true, cts.Token);
            var refused = false;
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var got = await ws.ReceiveAsync(buffer, cts.Token);
                Assert.Equal(WebSocketMessageType.Text, got.MessageType);
                using var doc = JsonDocument.Parse(buffer.AsMemory(0, got.Count));
                if (!doc.RootElement.TryGetProperty("payload", out var p) || !p.TryGetProperty("correlationId", out var c)) continue;
                if (c.GetString() == "end-" + mark) return refused;
                if (c.GetString() == "list-" + mark) refused = p.TryGetProperty("code", out var code) && code.GetString() == "forbidden";
            }
        }

        Assert.True(await ListRefusedAsync("before"));
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(HttpMethod.Post, "/api/scope/grant", await ScopeAssertionAsync(phone, cookie), cookie)).Status);
        Assert.False(await ListRefusedAsync("after"));
    }

    // ---- console prompts whose answer is a secret -----------------------------------------------------------------

    private const string PromptId = "0123456789abcdef0123456789abcdef";
    private const string PromptSecret = "hunter2-PROMPT-SECRET";

    private async Task<(HttpStatusCode Status, JsonElement Body)> AnswerPromptAsync(TestAuthenticator authenticator, string cookie,
        string promptId = PromptId, string? answerFor = null)
    {
        var (s, challenge) = await SendAsync(HttpMethod.Post, "/api/prompt/challenge", new { promptId }, cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        var assertion = authenticator.Get(challenge.GetProperty("challenge").GetString()!, Origin, challenge.GetProperty("rpId").GetString()!);
        return await SendAsync(HttpMethod.Post, "/api/prompt/answer",
            With(new { promptId = answerFor ?? promptId, values = new Dictionary<string, string> { ["token"] = PromptSecret } }, assertion), cookie);
    }

    [Fact]
    public async Task ASecretPromptAnswer_WithFullTerminalAndAFreshAssertion_IsRelayedOnce_AndNeverEchoed()
    {
        using var phone = new TestAuthenticator();
        var (id, cookie) = await PairAsync(approve: false, terminal: true);
        await RegisterAsync(phone, cookie);

        var (s, body) = await AnswerPromptAsync(phone, cookie);
        Assert.Equal(HttpStatusCode.OK, s);
        Assert.True(body.GetProperty("delivered").GetBoolean());
        Assert.DoesNotContain(PromptSecret, body.GetRawText());
        var relayed = Assert.Single(_relay.PromptAnswers);
        Assert.Equal(PromptId, relayed.PromptId);
        Assert.Equal(id, relayed.Device);
        Assert.Equal(PromptSecret, relayed.Values!["token"]);
        Assert.Empty(_relay.Answers);
    }

    [Fact]
    public async Task ASecretPromptAnswer_IsRefused_WithoutFullTerminal_OrForAnotherPrompt_OrOnceItWasAnswered()
    {
        using var phone = new TestAuthenticator();
        var (_, plain) = await PairAsync(approve: true);
        await RegisterAsync(phone, plain);
        // The approve scope is consent's; answering a shell's prompt is typing into it.
        var (s, e) = await SendAsync(HttpMethod.Post, "/api/prompt/challenge", new { promptId = PromptId }, plain);
        Assert.Equal(HttpStatusCode.Forbidden, s);
        Assert.Equal("forbidden", Error(e));

        using var typer = new TestAuthenticator();
        var (_, cookie) = await PairAsync(approve: false, terminal: true);
        await RegisterAsync(typer, cookie);
        var (r, remote) = await SendAsync(HttpMethod.Post, "/api/prompt/challenge", new { promptId = PromptId, sessionManagerId = "host:me@box:22" }, cookie);
        Assert.Equal(HttpStatusCode.Forbidden, r);
        Assert.Equal("remote-host", Error(remote));

        var (o, other) = await AnswerPromptAsync(typer, cookie, answerFor: "fedcba9876543210fedcba9876543210");
        Assert.Equal(HttpStatusCode.Unauthorized, o);
        Assert.Equal("bad-challenge", Error(other));
        Assert.Empty(_relay.PromptAnswers);

        _relay.Refuse = "answered";
        var (a, answered) = await AnswerPromptAsync(typer, cookie);
        Assert.Equal(HttpStatusCode.Conflict, a);
        Assert.Equal("answered", Error(answered));
    }
}

