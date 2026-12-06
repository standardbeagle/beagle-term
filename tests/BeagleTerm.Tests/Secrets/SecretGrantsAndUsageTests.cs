using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;
using Xunit;

namespace BeagleTerm.Tests.Secrets;

/// <summary>
/// Which leases reach a host only through <c>hosts:*</c> (SPEC §6.2 — the ones the GUI asks about),
/// and the registry of which processes started with which secrets (§5.5, §8.2).
/// </summary>
public sealed class SecretGrantsAndUsageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-secret-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private SecretVault Open() => SecretVault.Open(_dir, new OwnerOnlyFileKeyProtector());

    [Fact]
    public void Grants_FlagOnlyTheLeasesTheWildcardAloneCovers()
    {
        var vault = Open();
        vault.Put("WILD", "value-wild-123456", scopes: ["hosts:*"]);
        vault.Put("NAMED", "value-named-123456", scopes: ["host:beagle@buildhost3:22"]);
        vault.Put("BOTH", "value-both-1234567", scopes: ["hosts:*", "host:BEAGLE@buildhost3:22"]);
        vault.Put("LOCAL", "value-local-123456", scopes: ["local"]);

        var grants = vault.GrantsFor("beagle@buildhost3:22", DateTimeOffset.MaxValue).ToDictionary(g => g.Lease.Name, g => g.ByWildcardOnly);

        Assert.Equal(new Dictionary<string, bool> { ["BOTH"] = false, ["NAMED"] = false, ["WILD"] = true }, grants);
        // Another host: the named one is not offered at all; BOTH reaches it only by the wildcard.
        var other = vault.GrantsFor("me@other:22", DateTimeOffset.MaxValue).ToDictionary(g => g.Lease.Name, g => g.ByWildcardOnly);
        Assert.Equal(new Dictionary<string, bool> { ["BOTH"] = true, ["WILD"] = true }, other);
        // Local is never a wildcard question.
        Assert.All(vault.GrantsFor("local", DateTimeOffset.MaxValue), g => Assert.False(g.ByWildcardOnly));
        // LeasesFor is the same set, unflagged.
        Assert.Equal(["BOTH", "NAMED", "WILD"], vault.LeasesFor("beagle@buildhost3:22", DateTimeOffset.MaxValue).Select(l => l.Name));
    }

    [Fact]
    public void AllowsExplicitly_IgnoresTheWildcard()
    {
        Assert.False(SecretPolicy.AllowsExplicitly(["hosts:*"], "a@b:22"));
        Assert.True(SecretPolicy.AllowsExplicitly(["hosts:*", "host:a@b:22"], "a@b:22"));
        Assert.True(SecretPolicy.AllowsExplicitly(["local"], "local"));
        Assert.False(SecretPolicy.AllowsExplicitly(["host:a@b:22"], "c@d:22"));
    }

    [Fact]
    public void Usage_RecordsNamesUntilForgotten_AndGroupsBySecret()
    {
        var usage = new SecretUsage();
        var t0 = DateTimeOffset.UtcNow;
        usage.Track("p1", ["A", "B"], t0);
        usage.Track("p2", ["B"], t0.AddMinutes(1));
        usage.Track("p3", [], t0); // nothing to record

        Assert.Equal(["A", "B"], usage.NamesFor("p1"));
        Assert.Empty(usage.NamesFor("p3"));
        var bySecret = usage.BySecret();
        Assert.Equal(["p1"], bySecret["A"].Select(u => u.ProcessId));
        Assert.Equal(["p1", "p2"], bySecret["B"].Select(u => u.ProcessId).Order());

        usage.Forget("p1");
        Assert.False(usage.BySecret().ContainsKey("A"));
        Assert.Equal(["p2"], usage.BySecret()["B"].Select(u => u.ProcessId));
    }

    [Fact]
    public void AutoNamesNow_IsTheAutoLeasesOnly()
    {
        var cache = new SecretLeaseCache();
        cache.Lease([
            new SecretLease("Z_AUTO", ["Z"], "value-z-1234567", SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease("A_AUTO", ["A"], "value-a-1234567", SecretDelivery.Auto, DateTimeOffset.MaxValue),
            new SecretLease("ASKED", ["Q"], "value-q-1234567", SecretDelivery.OnRequest, DateTimeOffset.MaxValue),
        ], replace: true);
        Assert.Equal(["A_AUTO", "Z_AUTO"], SecretUsage.AutoNamesNow(cache));
    }
}
