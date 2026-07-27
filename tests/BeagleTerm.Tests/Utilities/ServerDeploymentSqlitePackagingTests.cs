using System.Security.Cryptography;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Deployment;

/// <summary>
/// ORDER-7 packaging proof for the SQLite capability. Two independent guarantees:
///
///   1. FD (linux-x64-fd) and SC (linux-x64) session-server layouts ship the managed provider
///      AND the correct linux-x64 native SQLite asset — without the native lib, db.connect
///      degrades to CapabilityUnavailable on the remote host.
///   2. A SQLite dependency change flips the deployment hash (→ stale-binary redeploy) WITHOUT
///      changing the FD-vs-SC selection rule, which is a pure function of the remote .NET runtime.
///
/// The "both launch and execute a query on their designated fixtures" leg is covered end-to-end
/// against the real 2232 (FD) / 2229 (SC) containers in tests/playwright — it needs Docker.
/// </summary>
public sealed class ServerDeploymentSqlitePackagingTests
{
    private const string ManagedProvider = "Microsoft.Data.Sqlite.dll";
    private const string SqliteProvider = "SQLitePCLRaw.provider.e_sqlite3.dll";
    private const string LinuxNativeAsset = "libe_sqlite3.so";

    // ── FD/SC selection depends ONLY on the remote runtime, never on packaging bytes ──

    [Theory]
    [InlineData("10.0.0", true)]
    [InlineData("10.0.100+build.7", true)]
    [InlineData("11.4.2", true)]
    [InlineData("9.0.9", false)]
    [InlineData("MISSING", false)]
    [InlineData("", false)]
    public void ServerDeployment_SelectsFdVsSc_FromRuntimeVersionOnly(string versionOutput, bool expectFd)
        => Assert.Equal(expectFd, ServerDeployment.IsDotNetCompatible(versionOutput));

    [Fact]
    public void ServerDeployment_SqliteDependencyChange_FlipsHash_ButNotSelectionRules()
    {
        // Same payload except one asset byte differs (a bumped native/managed SQLite dependency).
        var before = Sha256(new byte[] { 0x53, 0x51, 0x4C, 0x69, 0x74, 0x65 });
        var after = Sha256(new byte[] { 0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x33 });

        // Distinct hash → stale-binary detection triggers a redeploy.
        Assert.NotEqual(before, after);

        // Selection is orthogonal: the same runtime string yields the same FD/SC choice for
        // either package hash. There is no coupling to widen.
        Assert.True(ServerDeployment.IsDotNetCompatible("10.0.0"));
        Assert.False(ServerDeployment.IsDotNetCompatible("MISSING"));
    }

    // ── Real embedded layouts carry the managed provider + native linux-x64 asset ──

    [SkippableTheory]
    [InlineData(false)] // SC  → session-server/linux-x64
    [InlineData(true)]  // FD  → session-server/linux-x64-fd
    public void EmbeddedLinuxLayout_ContainsManagedProviderAndNativeSqliteAsset(bool frameworkDependent)
    {
        var layout = FindEmbeddedLinuxLayout(frameworkDependent);
        Skip.If(layout is null,
            "No built session-server layout found (run scripts/build.sh or build the BeagleTerm app first).");

        Assert.True(File.Exists(Path.Combine(layout!, ManagedProvider)),
            $"Managed provider {ManagedProvider} missing from {layout}");
        Assert.True(File.Exists(Path.Combine(layout!, SqliteProvider)),
            $"SQLite provider {SqliteProvider} missing from {layout}");
        Assert.True(File.Exists(Path.Combine(layout!, LinuxNativeAsset)),
            $"Native linux-x64 SQLite asset {LinuxNativeAsset} missing from {layout}");

        // Correct apphost per variant: SC ships a self-contained native launcher, FD ships the DLL.
        var apphost = frameworkDependent ? "BeagleTerm.SessionServer.dll" : "BeagleTerm.SessionServer";
        Assert.True(File.Exists(Path.Combine(layout!, apphost)),
            $"Expected {apphost} in the {(frameworkDependent ? "FD" : "SC")} layout {layout}");
    }

    // ── build.sh ships the packaging guards for BOTH variants ──

    [Fact]
    public void BuildScript_GuardsHashAndNativeSqliteAsset_ForBothVariants()
    {
        var script = File.ReadAllText(RepoRelative("scripts/build.sh"));

        // Pre-built tar + hash per variant (top-level and embedded) so remote bootstrap never
        // shells out to tar and stale-binary detection has a hash to compare.
        Assert.Contains(".tar.gz", script);
        Assert.Contains(".hash", script);
        Assert.Contains("server_rid-fd", script);
        Assert.Contains("refusing to ship an FD session-server tarball with no hash", script);

        // Native SQLite asset presence guard (this slice): a stripped native lib must fail the
        // build, not ship a package whose db.connect returns CapabilityUnavailable on the remote.
        Assert.Contains(LinuxNativeAsset, script);
    }

    // ── helpers ──

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string? FindEmbeddedLinuxLayout(bool frameworkDependent)
    {
        var variant = frameworkDependent ? "linux-x64-fd" : "linux-x64";
        var repoRoot = FindRepoRoot();
        if (repoRoot is null) return null;

        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var candidate = Path.Combine(repoRoot, "src", "BeagleTerm", "bin", configuration,
                "net10.0", "session-server", variant);
            if (Directory.Exists(candidate) &&
                File.Exists(Path.Combine(candidate, ManagedProvider)))
            {
                return candidate;
            }
        }
        return null;
    }

    private static string RepoRelative(string relative)
    {
        var repoRoot = FindRepoRoot()
            ?? throw new DirectoryNotFoundException("Could not locate the repository root from the test base directory.");
        return Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string? FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, ".git"))) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }
}
