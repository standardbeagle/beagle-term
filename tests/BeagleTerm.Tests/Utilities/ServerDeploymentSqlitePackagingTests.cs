using System.Security.Cryptography;
using BeagleTerm.Pty.Transport;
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
    [InlineData("11.4.2", false)]
    [InlineData("9.0.9", false)]
    [InlineData("MISSING", false)]
    [InlineData("", false)]
    public void ServerDeployment_SelectsFdVsSc_FromRuntimeVersionOnly(string versionOutput, bool expectFd)
        => Assert.Equal(expectFd, ServerDeployment.IsDotNetCompatible(versionOutput));

    [Fact]
    public void ServerDeployment_SqliteDependencyChange_FlipsHash_ButNotSelectionRules()
    {
        // The property under test is that the payload hash COVERS the native SQLite asset, so a
        // bumped dependency redeploys. It used to copy the whole 140 MB SC payload and hash it
        // twice (16-23 s, the fast gate's slowest test) to prove that about one 1.6 MB file. A
        // small payload holding the real libe_sqlite3.so proves the same thing: the hash is a
        // manifest over every file, so the other files only add bytes, not coverage. That the
        // real payload's manifest INCLUDES the asset is asserted separately, by enumeration alone
        // (EmbeddedLinuxLayout_HashManifest_CoversNativeSqliteAsset).
        var layout = FindEmbeddedLinuxLayout(frameworkDependent: false);
        var realNative = layout is null ? null : Path.Combine(layout, LinuxNativeAsset);

        using var copyTmp = TestTempDir.Create("sqlite-hash");
        var copy = copyTmp.Path;
        File.WriteAllBytes(Path.Combine(copy, "BeagleTerm.SessionServer"), [0x7F, 0x45, 0x4C, 0x46]);
        File.WriteAllText(Path.Combine(copy, "BeagleTerm.SessionServer.dll"), "server");
        File.WriteAllText(Path.Combine(copy, ManagedProvider), "managed-provider");
        var native = Path.Combine(copy, LinuxNativeAsset);
        if (realNative is not null && File.Exists(realNative)) File.Copy(realNative, native);
        else File.WriteAllBytes(native, [0x7F, 0x45, 0x4C, 0x46, 0x02, 0x01, 0x01, 0x00]);

        var before = ServerVersionHash.ComputeDirectory(copy);

        var bytes = File.ReadAllBytes(native);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(native, bytes);
        var after = ServerVersionHash.ComputeDirectory(copy);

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

    /// <summary>
    /// The other half of the SQLite redeploy guarantee, on the REAL built payloads: the asset is
    /// in the manifest the hash is computed over (not excluded the way <c>*.pdb</c> is).
    /// Enumeration only — no bytes are read.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddedLinuxLayout_HashManifest_CoversNativeSqliteAsset(bool frameworkDependent)
    {
        var layout = FindEmbeddedLinuxLayout(frameworkDependent);
        Skip.If(layout is null,
            "No built session-server layout found (run scripts/build.sh or build the BeagleTerm app first).");

        Assert.Contains(ServerVersionHash.EnumerateManifestFiles(layout!),
            f => f.Relative == LinuxNativeAsset);
    }

    /// <summary>
    /// A dev build writes the <c>.hash</c> sidecars that release builds ship (BeagleTerm.csproj's
    /// PublishSessionServer), so <see cref="ServerDeployment.ResolveLocalVersionHash"/> resolves
    /// from the sidecar instead of hashing the payload on every connect. That is only safe while
    /// the sidecar is exactly what <see cref="ServerVersionHash.ComputeDirectory"/> computes: a
    /// sidecar that disagreed would make every connect redeploy, or none. Checked on the FD
    /// payload only: both sidecars come from the same target and the same CLI call, and the SC
    /// payload is 140 MB of freshly written files that a cold disk cache (and the virus scanner)
    /// made cost 13 s right after a build.
    /// </summary>
    [SkippableFact]
    public void BuiltHashSidecar_EqualsTheComputedPayloadHash()
    {
        var layout = FindEmbeddedLinuxLayout(frameworkDependent: true);
        var sidecar = layout is null ? null : layout + ".hash";
        Skip.If(sidecar is null || !File.Exists(sidecar),
            "No built session-server payload with a .hash sidecar (build the BeagleTerm app first).");

        Assert.Equal(ServerVersionHash.ComputeDirectory(layout!), File.ReadAllText(sidecar!).Trim());
    }

    [Fact]
    public void PublishSessionServerTarget_WritesSidecars_ThroughTheOneHashImplementation()
    {
        var csproj = File.ReadAllText(RepoRelative("src/BeagleTerm/BeagleTerm.csproj"));

        Assert.Contains("--hash-dir", csproj);
        Assert.Contains("linux-x64.hash", csproj);
        Assert.Contains("linux-x64-fd.hash", csproj);
    }

    /// <summary>
    /// Without a sidecar, the fallback hash is computed once per payload per process: a second
    /// connect must not re-read the payload. Proven by holding a payload file open exclusively —
    /// a re-hash would have to open it and fail.
    /// </summary>
    [Fact]
    public void ResolveLocalVersionHash_WithoutSidecar_DoesNotReReadAnUnchangedPayload()
    {
        var rid = NewRid();
        var dir = CreateEmbeddedLayout(rid, frameworkDependent: true, [1, 2, 3, 4], hashFileContent: null);
        try
        {
            var first = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: true);
            Assert.Equal(ServerVersionHash.ComputeDirectory(dir), first);

            using (new FileStream(Path.Combine(dir, "BeagleTerm.SessionServer.dll"),
                       FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var second = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: true);
                Assert.Equal(first, second);
            }
        }
        finally { CleanupRid(rid); }
    }

    /// <summary>The memo must never answer a CHANGED payload with the old hash.</summary>
    [Fact]
    public void ResolveLocalVersionHash_WithoutSidecar_RecomputesWhenThePayloadChanges()
    {
        var rid = NewRid();
        var dir = CreateEmbeddedLayout(rid, frameworkDependent: false, [1, 2, 3, 4], hashFileContent: null);
        try
        {
            var first = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: false);

            File.WriteAllBytes(Path.Combine(dir, "BeagleTerm.SessionServer.dll"), [1, 2, 3, 4, 5]);
            var afterRewrite = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: false);
            Assert.NotEqual(first, afterRewrite);
            Assert.Equal(ServerVersionHash.ComputeDirectory(dir), afterRewrite);

            File.WriteAllText(Path.Combine(dir, "BeagleTerm.Core.dll"), "added");
            var afterAdd = ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent: false);
            Assert.NotEqual(afterRewrite, afterAdd);
            Assert.Equal(ServerVersionHash.ComputeDirectory(dir), afterAdd);
        }
        finally { CleanupRid(rid); }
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

    /// <summary>A package carries each server once: the archive, its hash and its file list, and no folder.</summary>
    [Theory]
    [InlineData(true, "10.0.0")]
    [InlineData(false, "MISSING")]
    public void SelectEmbeddedServer_TakesAPackedServerWithoutAFolder(bool frameworkDependent, string dotnet)
    {
        var rid = NewRid();
        var payload = CreatePackedServer(rid, frameworkDependent, "5\tBeagleTerm.SessionServer.dll\n");
        try
        {
            Assert.Equal((payload, frameworkDependent), ServerDeployment.SelectEmbeddedServer(rid, dotnet));
            Assert.Equal("the-hash", ServerDeployment.ResolveLocalVersionHash(rid, frameworkDependent));
        }
        finally { CleanupRid(rid); }
    }

    /// <summary>Without one of the three a server can not be deployed or judged, so it does not count as shipped.</summary>
    [Theory]
    [InlineData(".tar.gz")]
    [InlineData(".hash")]
    [InlineData(".list")]
    public void FindEmbeddedServerDir_RefusesAPackedServerThatLacksAPart(string part)
    {
        var rid = NewRid();
        var payload = CreatePackedServer(rid, frameworkDependent: false, "5\tBeagleTerm.SessionServer.dll\n");
        try
        {
            File.Delete(payload + part);
            Assert.Null(ServerDeployment.FindEmbeddedServerDir(rid));
        }
        finally { CleanupRid(rid); }
    }

    /// <summary>The room check asks for the same space from the list as from the folder the list was made of.</summary>
    [Fact]
    public void MeasureUnpackedBytes_IsTheSame_FromTheListAndFromTheFolder()
    {
        var rid = NewRid();
        var payload = CreateEmbeddedLayout(rid, frameworkDependent: false, new byte[5000], hashFileContent: null);
        try
        {
            Directory.CreateDirectory(Path.Combine(payload, "a", "b"));
            File.WriteAllBytes(Path.Combine(payload, "a", "b", "empty"), []);
            // Blocks of 4 KiB: 1 + 2 for the files, 3 for the folders, none for the empty file.
            Assert.Equal(6 * 4096, StagedDeploy.MeasureUnpackedBytes(payload));

            Directory.Delete(payload, recursive: true);
            CreatePackedServer(rid, frameworkDependent: false,
                "4\tBeagleTerm.SessionServer\n5000\tBeagleTerm.SessionServer.dll\n0\ta/b/empty\n");
            Assert.Equal(6 * 4096, StagedDeploy.MeasureUnpackedBytes(payload));
        }
        finally { CleanupRid(rid); }
    }

    /// <summary>What <c>--list-dir</c> writes is read back as the folder's files: those the version hash covers, in its order.</summary>
    [Fact]
    public void EmbeddedServerFiles_AreTheSame_FromTheListAndFromTheFolder()
    {
        var rid = NewRid();
        var payload = CreateEmbeddedLayout(rid, frameworkDependent: false, [1, 2, 3], hashFileContent: null);
        try
        {
            Directory.CreateDirectory(Path.Combine(payload, "sub"));
            File.WriteAllText(Path.Combine(payload, "sub", "with space.json"), "{}");
            File.WriteAllText(Path.Combine(payload, "BeagleTerm.Core.pdb"), "symbols");
            var fromFolder = ServerDeployment.EmbeddedServerFiles(payload);
            Assert.Equal([("BeagleTerm.SessionServer", 4L), ("BeagleTerm.SessionServer.dll", 3L), ("sub/with space.json", 2L)], fromFolder);

            var list = ServerDeployment.ListDirectory(payload);
            Directory.Delete(payload, recursive: true);
            CreatePackedServer(rid, frameworkDependent: false, list);
            Assert.Equal(fromFolder, ServerDeployment.EmbeddedServerFiles(payload));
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

    /// <summary>A server as a package carries it: no folder. Returns the path the three files share.</summary>
    private static string CreatePackedServer(string rid, bool frameworkDependent, string list)
    {
        var payload = Path.Combine(SessionServerRoot, frameworkDependent ? $"{rid}-fd" : rid);
        Directory.CreateDirectory(SessionServerRoot);
        File.WriteAllText(payload + ".tar.gz", "archive");
        File.WriteAllText(payload + ".hash", "the-hash\n");
        File.WriteAllText(payload + ".list", list);
        return payload;
    }

    private static void CleanupRid(string rid)
    {
        foreach (var name in new[] { rid, $"{rid}-fd" })
        {
            try { Directory.Delete(Path.Combine(SessionServerRoot, name), recursive: true); } catch { }
            foreach (var part in new[] { ".tar.gz", ".hash", ".list" })
                try { File.Delete(Path.Combine(SessionServerRoot, name + part)); } catch { }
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
                return Path.GetFullPath(candidate);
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
            // A worktree's .git is a FILE. Testing for a directory walked a worktree's tests up
            // into the main checkout and examined that checkout's build instead of their own.
            if (Path.Exists(Path.Combine(dir, ".git"))) return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }
}
