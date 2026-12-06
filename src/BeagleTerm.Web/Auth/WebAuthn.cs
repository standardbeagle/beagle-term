using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.Web.Auth;

/// <summary>
/// A WebAuthn credential's public key, read from its COSE form (RFC 9052 / 9053): ES256 (EC2, P-256, alg -7) or
/// RS256 (RSA, PKCS#1 v1.5 with SHA-256, alg -257, 2048–4096 bits). Nothing else is accepted. The COSE bytes are what
/// the store keeps (<see cref="Cose"/>), so a key is read back exactly as the authenticator wrote it.
/// </summary>
internal sealed class CoseKey
{
    public const int Es256 = -7;
    public const int Rs256 = -257;

    private readonly ECParameters? _ec;
    private readonly RSAParameters? _rsa;

    private CoseKey(int alg, byte[] cose, ECParameters? ec, RSAParameters? rsa)
    {
        Alg = alg;
        Cose = cose;
        _ec = ec;
        _rsa = rsa;
    }

    /// <summary>The COSE algorithm: <see cref="Es256"/> or <see cref="Rs256"/>.</summary>
    public int Alg { get; }

    /// <summary>The key exactly as the authenticator encoded it.</summary>
    public byte[] Cose { get; }

    /// <summary>The key a COSE map names, or null when it is malformed, not on the curve, or an algorithm we do not take.</summary>
    public static CoseKey? FromCose(byte[] cose)
    {
        Dictionary<object, object?> map;
        try
        {
            if (CborReader.DecodeWhole(cose) is not Dictionary<object, object?> m) return null;
            map = m;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
        long? Int(long key) => map.TryGetValue(key, out var v) && v is long l ? l : null;
        byte[]? Bytes(long key) => map.TryGetValue(key, out var v) && v is byte[] b ? b : null;

        var kty = Int(1);
        var alg = Int(3);
        try
        {
            if (kty == 2 && alg == Es256)
            {
                if (Int(-1) != 1 || Bytes(-2) is not { Length: 32 } x || Bytes(-3) is not { Length: 32 } y) return null;
                var p = new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } };
                using (var check = ECDsa.Create(p)) { }   // throws when the point is not on the curve
                return new CoseKey(Es256, cose, p, null);
            }
            if (kty == 3 && alg == Rs256)
            {
                if (Bytes(-1) is not { Length: >= 256 and <= 512 } n || Bytes(-2) is not { Length: >= 1 and <= 8 } e) return null;
                var p = new RSAParameters { Modulus = n, Exponent = e };
                using (var check = RSA.Create(p)) { }
                return new CoseKey(Rs256, cose, null, p);
            }
        }
        // Windows CNG refuses a point that is not on the curve with PlatformNotSupportedException ("curve
        // or its parameters are not valid"), not CryptographicException; both mean "not a key".
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return null;
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="signature"/> signs <paramref name="data"/>. An ES256 WebAuthn signature is ASN.1 DER
    /// (WebAuthn §6.5.6), unlike WebCrypto's raw r‖s; an RS256 one is PKCS#1 v1.5.
    /// </summary>
    public bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            if (_ec is { } ec)
            {
                using var ecdsa = ECDsa.Create(ec);
                return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
            if (_rsa is { } rp)
            {
                using var rsa = RSA.Create(rp);
                return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
        }
        // Windows CNG refuses a point that is not on the curve with PlatformNotSupportedException ("curve
        // or its parameters are not valid"), not CryptographicException; both mean "not a key".
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
        }
        return false;
    }
}

/// <summary>
/// An authenticator's data (WebAuthn §6.1): the RP ID hash, the flags, the signature counter, and — on registration —
/// the attested credential (its id and COSE key). Parsed strictly: a length that runs past the end, or bytes after
/// the last item the flags announce, is malformed.
/// </summary>
internal sealed record AuthenticatorData(byte[] RpIdHash, byte Flags, uint SignCount, byte[]? CredentialId, byte[]? CoseKey)
{
    public const byte UserPresent = 0x01;
    public const byte UserVerified = 0x04;
    public const byte AttestedCredential = 0x40;
    public const byte Extensions = 0x80;
    public const int MaxCredentialIdBytes = 1023;

    public bool Up => (Flags & UserPresent) != 0;
    public bool Uv => (Flags & UserVerified) != 0;

    public static AuthenticatorData? Parse(byte[] data)
    {
        if (data.Length < 37) return null;
        var rpIdHash = data[..32];
        var flags = data[32];
        var signCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(33, 4));
        var pos = 37;
        byte[]? credentialId = null, coseKey = null;
        try
        {
            if ((flags & AttestedCredential) != 0)
            {
                if (data.Length < pos + 18) return null;
                pos += 16;   // the AAGUID: attestation "none", so it is not read
                var idLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
                pos += 2;
                if (idLength is 0 or > MaxCredentialIdBytes || data.Length < pos + idLength) return null;
                credentialId = data[pos..(pos + idLength)];
                pos += idLength;
                var reader = new CborReader(data.AsSpan(pos));
                reader.Read();
                coseKey = data[pos..(pos + reader.Position)];
                pos += reader.Position;
            }
            if ((flags & Extensions) != 0)
            {
                var reader = new CborReader(data.AsSpan(pos));
                if (reader.Read() is not Dictionary<object, object?>) return null;
                pos += reader.Position;
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
        return pos == data.Length ? new AuthenticatorData(rpIdHash, flags, signCount, credentialId, coseKey) : null;
    }
}

/// <summary>A credential registered for a device (what the store keeps, and what an assertion is checked against).</summary>
internal sealed record WebAuthnCredential(byte[] CredentialId, CoseKey Key, uint SignCount, string RpId);

/// <summary>
/// The relying party's two checks, by hand on <c>System.Security.Cryptography</c> (WebAuthn Level 2 §7.1 and §7.2),
/// for platform authenticators asked for <c>userVerification: "required"</c> and <c>attestation: "none"</c>:
///
/// <list type="bullet">
/// <item><b>Registration</b>: <c>clientDataJSON</c> is a <c>webauthn.create</c> for the challenge we issued, from the
/// exact origin; the attestation object's authenticator data hashes our RP ID, has user presence AND user verification,
/// and carries an attested ES256 or RS256 key. The attestation statement is not verified (the conveyance we ask for is
/// "none": we need the key, not the make of the authenticator).</item>
/// <item><b>Assertion</b>: <c>clientDataJSON</c> is a <c>webauthn.get</c> for the expected challenge, from the exact
/// origin and not cross-origin; the authenticator data hashes the RP ID the credential was registered under, has UP
/// and UV; the signature over <c>authenticatorData ‖ SHA-256(clientDataJSON)</c> verifies under the stored key; and the
/// signature counter moved forward when either side is nonzero (a counter that did not is a cloned authenticator).</item>
/// </list>
///
/// Every refusal is a fixed word, so the API can say it without saying anything else. Nothing here logs.
/// </summary>
internal static class WebAuthnVerifier
{
    public const int MaxClientDataBytes = 2048;
    public const int MaxAttestationBytes = 4096;

    public readonly record struct Registration(string? Error, byte[]? CredentialId = null, CoseKey? Key = null, uint SignCount = 0);

    public readonly record struct Assertion(string? Error, uint SignCount = 0);

    public static Registration VerifyRegistration(byte[]? clientDataJson, byte[]? attestationObject,
        ReadOnlySpan<byte> expectedChallenge, string origin, string rpId)
    {
        if (CheckClientData(clientDataJson, "webauthn.create", expectedChallenge, origin) is { } bad) return new(bad);
        if (attestationObject is not { Length: > 0 and <= MaxAttestationBytes }) return new("bad-attestation");
        Dictionary<object, object?> att;
        try
        {
            if (CborReader.DecodeWhole(attestationObject) is not Dictionary<object, object?> m) return new("bad-attestation");
            att = m;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return new("bad-attestation");
        }
        if (!att.TryGetValue("fmt", out var fmt) || fmt is not string
            || !att.TryGetValue("attStmt", out var stmt) || stmt is not Dictionary<object, object?>
            || !att.TryGetValue("authData", out var ad) || ad is not byte[] authBytes)
            return new("bad-attestation");
        if (AuthenticatorData.Parse(authBytes) is not { } auth) return new("bad-attestation");
        if (CheckAuthData(auth, rpId) is { } refused) return new(refused);
        if (auth.CredentialId is not { } id || auth.CoseKey is not { } cose) return new("bad-attestation");
        if (CoseKey.FromCose(cose) is not { } key) return new("unsupported-key");
        return new(null, id, key, auth.SignCount);
    }

    public static Assertion VerifyAssertion(WebAuthnCredential credential, byte[]? clientDataJson, byte[]? authenticatorData,
        byte[]? signature, ReadOnlySpan<byte> expectedChallenge, string origin, string rpId)
    {
        if (!string.Equals(credential.RpId, rpId, StringComparison.Ordinal)) return new("bad-rp");
        if (CheckClientData(clientDataJson, "webauthn.get", expectedChallenge, origin) is { } bad) return new(bad);
        if (authenticatorData is not { Length: >= 37 and <= MaxAttestationBytes } || AuthenticatorData.Parse(authenticatorData) is not { } auth)
            return new("bad-authenticator-data");
        if (auth.CredentialId is not null) return new("bad-authenticator-data");   // an assertion attests no new credential
        if (CheckAuthData(auth, rpId) is { } refused) return new(refused);
        if (signature is not { Length: > 0 and <= 1024 }) return new("bad-signature");

        var signed = new byte[authenticatorData.Length + 32];
        authenticatorData.CopyTo(signed, 0);
        SHA256.HashData(clientDataJson!, signed.AsSpan(authenticatorData.Length));
        if (!credential.Key.Verify(signed, signature)) return new("bad-signature");

        // §7.2 step 21: a counter that does not move forward (when either side counts) is a possible clone.
        if ((auth.SignCount != 0 || credential.SignCount != 0) && auth.SignCount <= credential.SignCount)
            return new("sign-count");
        return new(null, auth.SignCount);
    }

    /// <summary>The RP ID hash, user presence and user verification; null when all hold.</summary>
    private static string? CheckAuthData(AuthenticatorData auth, string rpId)
    {
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(rpId));
        if (!CryptographicOperations.FixedTimeEquals(auth.RpIdHash, expected)) return "bad-rp";
        if (!auth.Up) return "no-user-presence";
        if (!auth.Uv) return "no-user-verification";
        return null;
    }

    /// <summary>clientDataJSON (§5.8.1): the type, the challenge, the exact origin, never cross-origin. Null when it holds.</summary>
    private static string? CheckClientData(byte[]? clientDataJson, string type, ReadOnlySpan<byte> expectedChallenge, string origin)
    {
        if (clientDataJson is not { Length: > 0 and <= MaxClientDataBytes }) return "bad-client-data";
        string? t, challenge, o;
        bool crossOrigin;
        try
        {
            using var doc = JsonDocument.Parse(clientDataJson, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "bad-client-data";
            static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            t = Str(root, "type");
            challenge = Str(root, "challenge");
            o = Str(root, "origin");
            crossOrigin = root.TryGetProperty("crossOrigin", out var c) && c.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return "bad-client-data";
        }
        if (t != type) return "bad-client-data";
        if (Base64Url.Decode(challenge) is not { } got || !CryptographicOperations.FixedTimeEquals(got, expectedChallenge)) return "bad-challenge";
        if (!string.Equals(o, origin, StringComparison.Ordinal) || crossOrigin) return "bad-origin";
        return null;
    }
}
