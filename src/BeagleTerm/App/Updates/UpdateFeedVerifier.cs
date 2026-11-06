using System.Security.Cryptography;

namespace BeagleTerm.App.Updates;

/// <summary>
/// The key every installed copy trusts. Rotating it strands installs that still hold the old one
/// (they can never accept another update), so it changes only with a release that ships both.
/// The matching private key lives in the release workflow's secret, never in the repository.
/// </summary>
internal static class UpdateTrust
{
    public const string PublicKeySpkiBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEUUUA4znQlwrQMmWCyLWTV6a4EN+OVM8KNpPOVi7PewKqsFbrq6tUlBvK0RRi5tthlrPxfCyQpLNsvZWeU8qMZw==";

    /// <summary>Where releases are published. Public, so a client needs no credentials.</summary>
    public const string DefaultFeedBase = "https://github.com/standardbeagle/beagle-term-releases/releases/latest/download/";
}

/// <summary>
/// Verifies the detached signature over a release feed (ECDSA P-256 / SHA-256, IEEE P1363).
/// Velopack checks each package against the SHA-256 the feed lists, so a feed that is authentic
/// makes every package it names authentic; this is the only link that needs a key.
/// </summary>
internal sealed class UpdateFeedVerifier
{
    private readonly ECDsa _key;

    public UpdateFeedVerifier(string publicKeySpkiBase64 = UpdateTrust.PublicKeySpkiBase64)
    {
        _key = ECDsa.Create();
        _key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
    }

    /// <summary>False for any malformed or non-matching signature; never throws on bad input.</summary>
    public bool Verify(ReadOnlySpan<byte> feed, string signatureBase64)
    {
        try
        {
            var sig = Convert.FromBase64String(signatureBase64.Trim());
            return _key.VerifyData(feed, sig, HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
