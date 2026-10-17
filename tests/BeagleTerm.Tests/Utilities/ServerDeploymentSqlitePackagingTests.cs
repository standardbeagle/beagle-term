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

    [SkippableFact]
    public void ServerDeployment_SqliteDependencyChange_FlipsHash_ButNotSelectionRules()
    {
        // Hash the REAL built SC payload, then the same payload with only its native SQLite asset
        // changed (a bumped dependency). Hashing two hand-made byte arrays proved nothing about
        // whether the payload hash actually covers libe_sqlite3.so.
        var layout = FindEmbeddedLinuxLayout(frameworkDependent: false);
        Skip.If(layout is null,
            "No built session-server layout found (run scripts/build.sh or build the BeagleTerm app first).");

        var copy = Path.Combine(Path.GetTempPath(), $"beagle-sqlite-hash-{Guid.NewGuid():N}");
        try
        {
            // Every file but the native asset is hard-linked, not copied: the payload is ~560
            // files / ~140 MB, and copying it was ~30s of every gate. The hash reads the same
            // bytes either way. The native asset is a real copy, since it is the one mutated.
            LinkDirectory(layout!, copy, realCopy: LinuxNativeAsset);
            var before = ServerVersionHash.ComputeDirectory(copy);

            var native = Path.Combine(copy, LinuxNativeAsset);
            var bytes = File.ReadAllBytes(native);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(native, bytes);
            var after = ServerVersionHash.ComputeDirectory(copy);
            // The mutation landed in the copy only — a link here would have corrupted the build.
            Assert.NotEqual(bytes[^1], File.ReadAllBytes(Path.Combine(layout!, LinuxNativeAsset))[^1]);

            Assert.NotNull(before);
            Assert.NotEqual(before, after);

            // The flipped hash is what the connect compares against the host's recorded one:
            // a host still on the old SQLite asset must be redeployed, even with its daemon live.
            var decision = ServerDeployment.Evaluate(copy, after, before,
                socketRunning: true, daemonProcessAlive: true);
            Assert.True(decision.NeedsDeploy);

            // Selection is orthogonal: it reads the remote runtime, never the payload bytes.
            Assert.True(ServerDeployment.IsDotNetCompatible("10.0.0"));
            Assert.False(ServerDeployment.IsDotNetCompatible("MISSING"));
        }
        finally
        {
            try { Directory.Delete(copy, recursive: true); } catch { }
        }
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

    // ── FD/SC selection + local-hash resolution are the single judge for every caller ──
    // (ConnectionDoctor and the WSL/SSH connections all route through these two helpers,
    //  so the doctor can no longer disagree with what the connection will actually do.)

    [Fact]
    public void SelectEmbeddedServer_PrefersFd_WhenRuntimeCompatibleAndFdLayoutPresent()
    {
        var rid = NewRid();
        var fdDir = CreateEmbeddedLayout(rid, frameworkDependent: true, [1, 2, 3], hashFileContent: null);
        var scDir = CreateEmbeddedLayout(rid, frameworkDependent: false, [4, 5, 6], hashFileContent: null);
        try
        {
            var (dir, useFd) = ServerDeployment.SelectEmbeddedServer(rid, "10.0.100+build.7");

            Assert.True(useFd);
            Assert.Equal(fdDir, dir);
            Assert.NotEqual(scDir, dir);
        }
        finally { CleanupRid(rid); }
    }

    [Fact]
    public void SelectEmbeddedServer_FallsBackToSelfContained_WhenRuntimeIncompatible()
    {
        var rid = NewRid();
        CreateEmbeddedLayout(rid, frameworkDependent: true, [1, 2, 3], hashFileContent: null);
        var scDir = CreateEmbeddedLayout(rid, frameworkDependent: false, [4, 5, 6], hashFileContent: null);
        try
        {
            // FD layout exists, but the remote runtime cannot run it — SC is the only valid choice.
            var (dir, useFd) = ServerDeployment.SelectEmbeddedServer(rid, "9.0.9");

            Assert.False(useFd);
            Assert.Equal(scDir, dir);
        }
        finally { CleanupRid(rid); }
    }

    [Fact]
    public void SelectEmbeddedServer_FallsBackToSelfContained_WhenNoFdLayoutShipped()
    {
        var rid = NewRid();
        var scDir = CreateEmbeddedLayout(rid, frameworkDependent: false, [4, 5, 6], hashFileContent: null);
        try
        {
            var (dir, useFd) = ServerDeployment.SelectEmbeddedServer(rid, "10.0.0");

            Assert.False(useFd);
            Assert.Equal(scDir, dir);
        }
        finally { CleanupRid(rid); }
    }

    [Fact]
    public void SelectEmbeddedServer_ReportsNoDir_WhenNothingEmbedded()
    {
        var (dir, useFd) = ServerDeployment.SelectEmbeddedServer(NewRid(), "10.0.0");

        Assert.Null(dir);
        Assert.False(useFd);
    }

    /// <summary>
    /// Regression guard for the doctor/connection hash split: build.sh's .hash file wins over a
    /// runtime recompute. The doctor used to always recompute, so a stale .hash made it predict
    /// "up to date" while the connection redeployed (or vice versa).
    /// </summary>
    [Fact]
    public void ResolveLocalVersionHash_PrefersBuiltHashFile_OverComputedDllHash()
    {
        var rid = NewRid();
        byte[] dllBytes = [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65];
        var staleHash = "0000000000000000000000000000000000000000000000000000000000000000";
        CreateEmbeddedLayout(rid, frameworkDependent: true, dllBytes, hashFileContent: staleHash);
        try
        {
            var resolved = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: true);

            Assert.Equal(staleHash, resolved);
            Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(dllBytes)), resolved);
        }
        finally { CleanupRid(rid); }
    }

    /// <summary>
    /// With no shipped sidecar the fallback hashes the whole payload directory, not the server
    /// DLL. It asserted the single-DLL hash before, which is the behaviour that let a release
    /// changing only Core/Services/Capabilities ship an unchanged version and leave every remote
    /// host on the old server — see <see cref="ServerVersionHash.ComputeDirectory"/>.
    /// </summary>
    [Fact]
    public void ResolveLocalVersionHash_HashesTheWholePayload_WhenNoHashFileShipped()
    {
        var rid = NewRid();
        byte[] dllBytes = [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65, 0x33];
        CreateEmbeddedLayout(rid, frameworkDependent: false, dllBytes, hashFileContent: null);
        try
        {
            var dir = ServerDeployment.FindEmbeddedServerDir(rid);
            Assert.NotNull(dir);

            var resolved = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: false);

            Assert.Equal(ServerVersionHash.ComputeDirectory(dir!), resolved);
            // Explicitly NOT the server DLL's own hash — that is the regression.
            Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(dllBytes)), resolved);
        }
        finally { CleanupRid(rid); }
    }

    // ── helpers ──

    /// <summary>
    /// Mirrors <paramref name="source"/> into <paramref name="destination"/> with hard links
    /// (falling back to a copy where a link cannot be made, e.g. across volumes), except the file
    /// named <paramref name="realCopy"/>, which is always copied so it can be changed safely.
    /// </summary>
    private static void LinkDirectory(string source, string destination, string realCopy)
    {
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            if (relative == realCopy || !TryHardLink(file, target))
                File.Copy(file, target);
        }
    }

    private static bool TryHardLink(string existing, string link)
    {
        try
        {
            return OperatingSystem.IsWindows()
                ? CreateHardLinkW(link, existing, IntPtr.Zero)
                : HardLinkUnix(existing, link) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int HardLinkUnix(string oldpath, string newpath);

    private static string NewRid() => $"testrid-{Guid.NewGuid():N}";

    private static string SessionServerRoot => Path.Combine(AppContext.BaseDirectory, "session-server");

    /// <summary>
    /// Materialises a real embedded layout the production lookups will find:
    /// <c>{AppDir}/session-server/{rid}[-fd]/</c> with the apphost marker + DLL, and optionally
    /// build.sh's <c>{rid}[-fd].hash</c> sidecar.
    /// </summary>
    private static string CreateEmbeddedLayout(
        string rid, bool frameworkDependent, byte[] dllBytes, string? hashFileContent)
    {
        var name = frameworkDependent ? $"{rid}-fd" : rid;
        var dir = Path.Combine(SessionServerRoot, name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "BeagleTerm.SessionServer"), [0x7F, 0x45, 0x4C, 0x46]);
        File.WriteAllBytes(Path.Combine(dir, "BeagleTerm.SessionServer.dll"), dllBytes);
        if (hashFileContent is not null)
            File.WriteAllText(Path.Combine(SessionServerRoot, $"{name}.hash"), hashFileContent + "\n");
        return dir;
    }

    private static void CleanupRid(string rid)
    {
        foreach (var name in new[] { rid, $"{rid}-fd" })
        {
            try { Directory.Delete(Path.Combine(SessionServerRoot, name), recursive: true); } catch { }
            try { File.Delete(Path.Combine(SessionServerRoot, $"{name}.hash")); } catch { }
        }
    }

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
            // A worktree's .git is a FILE; testing only for a directory resolved a worktree to the
            // main checkout and tested ITS build instead of this one.
            var dotGit = Path.Combine(dir, ".git");
            if (Directory.Exists(dotGit) || File.Exists(dotGit)) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }
}
