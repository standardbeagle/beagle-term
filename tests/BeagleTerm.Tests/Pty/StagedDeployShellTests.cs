using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The staged upgrade (<see cref="StagedDeploy"/>) RUN in a real POSIX <c>sh</c> against a temp
/// <c>$HOME</c>: a good payload replaces the install and leaves nothing behind; a corrupt one, a
/// payload that fails its check, or a host short of space leaves the previous install and its
/// marker exactly as they were. <c>HOME</c> is set on the child only (test-hygiene R1); no real
/// <c>~/.beagle-term*</c>, socket or daemon is touched — the swap's pid-file kill is pointed at a
/// socket path inside the temp home that nothing binds.
/// </summary>
public sealed class StagedDeployShellTests : IDisposable
{
    private const string Token = "tok";
    private static readonly RemoteHostLayout Layout = RemoteHostLayout.For(null);
    private readonly ShortSocketDir _homeTmp = ShortSocketDir.Create("staged"); // it binds $HOME/run/s.sock
    private string _home => _homeTmp.Path;

    private string Install => Path.Combine(_home, ".beagle-term");
    private string Upload => Path.Combine(_home, Layout.UploadFileName(Token));
    private string Posix(string path) => path.Replace('\\', '/');

    /// <summary>
    /// A path inside the temp home as a shell word relative to <c>$HOME</c> — never as this process
    /// spells it. On Windows the MSYS runtime converts <c>HOME</c> to its own form at startup
    /// (<c>C:/…/_temp/x</c> becomes <c>/tmp/x</c> under Git's <c>usertemp</c> mount) but leaves an
    /// argument alone, so a literal <c>C:/…</c> path both missed every comparison with a
    /// <c>$HOME</c>-built one (the sweep removed this deploy's own upload) and reached GNU tar, which
    /// reads <c>C:</c> as a remote host ("Cannot connect to C: resolve failed"). A real deploy hands
    /// the script the host's own absolute path, which is what <c>$HOME</c> is there.
    /// </summary>
    private string InHome(string path) =>
        "\"$HOME\"/" + PosixShell.Quote(Path.GetRelativePath(_home, path).Replace('\\', '/'));

    /// <summary>The temp home as the shell sees it (what the script reports as <c>path=</c>).</summary>
    private string ShellHome(string sh) => Run(sh, "printf '%s' \"$HOME\"");

    private readonly List<Process> _daemons = [];

    public void Dispose()
    {
        foreach (var d in _daemons)
        {
            try { if (!d.HasExited) d.Kill(); } catch { /* gone */ }
            d.Dispose();
        }
        _homeTmp.Dispose();
    }

    // ---- the mark of an early build ---------------------------------------------------------

    [SkippableTheory]
    [InlineData("early-hash {later}\n", "early-hash")]
    [InlineData("early-hash {later}", "early-hash")] // no newline at the end
    [InlineData("early-hash {week}\n", "early-hash")]
    [InlineData("early-hash {overAWeek}\n", null)]
    [InlineData("early-hash 99999999999999999999\n", null)]
    [InlineData("early-hash {earlier}\n", null)]
    [InlineData("early-hash\n", null)] // no end is no mark
    [InlineData("early-hash never\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task EarlyBuildMark_IsReportedByBothProbes_UntilItEnds(string? mark, string? expected)
    {
        Skip.If(OperatingSystem.IsWindows(), "file modes are the host's");
        var sh = RequireShell();
        Directory.CreateDirectory(Install);
        if (mark is not null)
        {
            await WriteMarkAsync(mark
                .Replace("{later}", InHours(1)).Replace("{earlier}", InHours(-1))
                .Replace("{week}", InHours(7 * 24 - 1)).Replace("{overAWeek}", InHours(7 * 24 + 1)));
        }

        var report = Run(sh, RemoteConnectionBase.EarlyBuildProbeScript + "echo SOCKET=RUNNING");

        Assert.Equal(expected, WslConnection.ParseProbeResult(report).EarlyBuild?.Build);
        Assert.Equal(expected, WorkspaceConnection.ParseSshProbeResult(report).EarlyBuild?.Build);
        if (expected is not null)
            Assert.InRange(WslConnection.ParseProbeResult(report).EarlyBuild!.Until, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7));
        Assert.True(WslConnection.ParseProbeResult(report).SocketRunning, "the probe stopped at the mark: " + report);
        Assert.Contains(RemoteConnectionBase.EarlyBuildProbeScript, WslConnection.ProbeScript);
        Assert.Contains(RemoteConnectionBase.EarlyBuildProbeScript, WorkspaceConnection.ProbeScript);
    }

    /// <summary>The doctor names it whichever flavor it is, and only while the mark is about an installed build.</summary>
    [SkippableTheory]
    [InlineData(".version", "early-hash", "MISSING", true)]
    [InlineData(".version-fd", "early-hash", "10.0.100", true)]
    [InlineData(".version-fd", "early-hash", "MISSING", false)] // a connect does not keep it either: it cannot be attached with
    [InlineData(".version-fd", "another", "10.0.100", false)]
    public async Task TheDoctor_NamesAnInstalledEarlyBuild(string stamp, string installed, string dotnet, bool named)
    {
        Skip.If(OperatingSystem.IsWindows(), "file modes are the host's");
        var sh = RequireShell();
        Directory.CreateDirectory(Install);
        await File.WriteAllTextAsync(Path.Combine(Install, stamp), installed + "\n");
        await WriteMarkAsync($"early-hash {InHours(1)}\n");

        var result = ConnectionDoctor.EarlyBuildResult(Run(sh, ConnectionDoctor.EarlyBuildScript), dotnet);

        Assert.Equal(named, result is not null);
        if (named) Assert.Contains("early build (early-ha)", result!.Message);
    }

    private static string InHours(int hours)
        => DateTimeOffset.UtcNow.AddHours(hours).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<string> WriteMarkAsync(string mark, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite)
    {
        var path = Path.Combine(Install, RemoteConnectionBase.EarlyBuildFileName);
        await File.WriteAllTextAsync(path, mark);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
        return path;
    }

    /// <summary>Only a plain file that its owner alone can read and write counts; a file of another user needs root to make, so it is not tried here.</summary>
    [SkippableTheory]
    [InlineData("0644")]
    [InlineData("0620")]
    [InlineData("link")]
    public async Task EarlyBuildMark_ThatOthersCouldHaveWritten_IsNoMark(string kind)
    {
        Skip.If(OperatingSystem.IsWindows(), "file modes are the host's");
        var sh = RequireShell();
        Directory.CreateDirectory(Install);
        const UnixFileMode own = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var path = await WriteMarkAsync($"early-hash {InHours(1)}\n",
            kind == "0644" ? own | UnixFileMode.GroupRead | UnixFileMode.OtherRead : kind == "0620" ? own | UnixFileMode.GroupWrite : own);
        if (kind == "link")
        {
            File.Move(path, path + ".real");
            File.CreateSymbolicLink(path, path + ".real");
        }

        var report = Run(sh, RemoteConnectionBase.EarlyBuildProbeScript + "echo SOCKET=RUNNING");

        Assert.DoesNotContain("EARLY_BUILD", report);
        Assert.Contains("SOCKET=RUNNING", report);
    }

    // ---- the happy path -------------------------------------------------------------------

    [SkippableFact]
    public async Task Upgrade_ReplacesTheInstall_KeepsItsLogs_AndLeavesNoStagingBackupOrUpload()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer), ("BeagleTerm.SessionServer.deps.json", "{\"sc\":true}"));

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + Swap(useFd: false, removeUpload: true));

        var prepare = StagedDeploy.Parse(output);
        Assert.True(prepare.Installed, output);
        Assert.Equal("sc-hash", (await File.ReadAllTextAsync(Path.Combine(Install, ".version"))).Trim());
        // The FD marker of the previous flavor is gone with the previous payload, as is its stale module.
        Assert.False(File.Exists(Path.Combine(Install, ".version-fd")));
        Assert.False(File.Exists(Path.Combine(Install, "Stale.Module.dll")));
        Assert.Equal("{\"sc\":true}", await File.ReadAllTextAsync(Path.Combine(Install, "BeagleTerm.SessionServer.deps.json")));
        Assert.True(File.Exists(Path.Combine(Install, "workspace-server")));
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(Install, "server.log")));
        Assert.Equal("rotated", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.1")));
        Assert.Equal("older", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.2")));
        AssertNoLeftovers();
    }

    [SkippableFact]
    public async Task FirstDeploy_WithNoPreviousInstall_Installs()
    {
        var sh = RequireShell();
        WritePayload(Upload, ("BeagleTerm.SessionServer.dll", "dll"), ("BeagleTerm.SessionServer", FakeServer));

        var output = Run(sh, Prepare(useFd: true, "fd-hash", dotnet: null) + "; " + Swap(useFd: true, removeUpload: true));

        Assert.True(StagedDeploy.Parse(output).Installed, output);
        Assert.Equal("fd-hash", (await File.ReadAllTextAsync(Path.Combine(Install, ".version-fd"))).Trim());
        AssertNoLeftovers();
    }

    // ---- failures leave the previous install --------------------------------------------------

    [SkippableFact]
    public async Task CorruptTar_LeavesTheOldInstallAndMarker_AndNoLeftovers()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        await File.WriteAllBytesAsync(Upload, Encoding.ASCII.GetBytes("this is not a gzip archive at all"));

        var output = Run(sh, Prepare(useFd: false, "sc-hash"));

        var report = StagedDeploy.Parse(output);
        Assert.Equal("extract", report.FailedStage);
        Assert.False(report.Staged);
        await AssertOldFdInstallIntactAsync();
        AssertNoLeftovers();
    }

    [SkippableFact]
    public async Task APayloadWithoutTheServerFile_FailsItsVerify_AndLeavesTheOldInstall()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("README", "no server here"));

        var output = Run(sh, Prepare(useFd: false, "sc-hash"));

        Assert.Equal("verify", StagedDeploy.Parse(output).FailedStage);
        await AssertOldFdInstallIntactAsync();
        AssertNoLeftovers();
    }

    [SkippableFact]
    public async Task AServerThatCrashesOnVersion_FailsItsVerify_AndLeavesTheOldInstall()
    {
        var sh = RequireShell();
        Skip.IfNot(HasTimeout(sh), "no `timeout` on this host, so the run check is skipped by design");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", "#!/bin/sh\necho 'Could not resolve CoreCLR path' >&2\nexit 131\n"));

        var output = Run(sh, Prepare(useFd: false, "sc-hash"));

        var report = StagedDeploy.Parse(output);
        Assert.Equal("verify", report.FailedStage);
        Assert.Contains("CoreCLR", report.FailedDetail);
        await AssertOldFdInstallIntactAsync();
        AssertNoLeftovers();
    }

    /// <summary>
    /// A host whose ICU .NET will not load (the report that started this: a stock Ubuntu 26.04 has none): the
    /// server is checked again in the fallback mode, installs, and the install remembers it. The fake server
    /// behaves as the runtime does, whatever this machine has: it aborts unless it is started in that mode.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatFindsNoUsableIcu_InstallsInTheFallbackMode()
    {
        var sh = RequireShell();
        Skip.IfNot(HasTimeout(sh), "no `timeout` on this host, so the run check is skipped by design");
        WritePayload(Upload, ("BeagleTerm.SessionServer", NeedsFallbackServer));

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + Swap(useFd: false, removeUpload: true) +
            "; echo \"HAS_ICU=$(_icu && echo yes || echo no)\"; " +
            HostIcu.LaunchWordsScript("$HOME/.beagle-term") + "echo \"GENV=$_GENV\"");

        var report = StagedDeploy.Parse(output);
        Assert.True(report.Installed, output);
        Assert.Contains(report.Warnings, w => w.Contains("no usable ICU"));
        // The daemon start that follows asks the same question and gets the same answer.
        Assert.Contains("GENV=" + GlobalizationFallback.LaunchWords, output);
        // Only a host that HAS an ICU the server refused needs the note in the install.
        Assert.Equal(output.Contains("HAS_ICU=yes"), File.Exists(Path.Combine(Install, HostIcu.UnusableMarkerFile)));
        AssertNoLeftovers();
        await Task.CompletedTask;
    }

    private const string NeedsFallbackServer =
        "#!/bin/sh\nif [ \"$DOTNET_SYSTEM_GLOBALIZATION_INVARIANT\" != 1 ]; then " +
        "echo \"Process terminated. Couldn't find a valid ICU package installed on the system.\" >&2; exit 134; fi\n" +
        "echo beagle-session-server 1.0\n";

    /// <summary>The probe, by where the loader looks: LD_LIBRARY_PATH holds a library it must find.</summary>
    [SkippableFact]
    public void TheIcuProbe_FindsALibraryOnTheLoadersPath()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "a deploy's host is Linux");
        var sh = RequireShell();
        Directory.CreateDirectory(Path.Combine(_home, "lib"));
        File.WriteAllText(Path.Combine(_home, "lib", "libicuuc.so.78"), "");
        var output = Run(sh, "LD_LIBRARY_PATH=\"/nowhere:$HOME/lib\"; " + HostIcu.DefineProbe + "_icu && echo FOUND");
        Assert.Contains("FOUND", output);
    }

    [SkippableFact]
    public async Task InsufficientSpace_FailsBeforeAnythingIsTouched_NamingTheShortfall()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var before = Snapshot(Install);

        // An exbibyte: more than any test machine has free.
        const long requiredKb = 1L << 40;
        var output = Run(sh, Prepare(useFd: false, "sc-hash", requiredKb: requiredKb));

        var report = StagedDeploy.Parse(output);
        Skip.If(report.Warnings.Any(w => w.Contains("free space")), "df is not readable here");
        Assert.Equal("space", report.FailedStage);
        Assert.Equal(requiredKb, report.NeedKb);
        Assert.True(report.FreeKb < requiredKb);
        var home = ShellHome(sh);
        Assert.Equal(home, report.Path);
        var phrase = report.UserPhrase();
        Assert.Contains("MB needed in " + home, phrase);
        Assert.Contains("short by", phrase);

        Assert.Equal(before, Snapshot(Install));
        Assert.False(Directory.Exists(Path.Combine(_home, Layout.StagingDirName(Token))));
        AssertNoLeftovers();
    }

    [SkippableFact]
    public async Task APreflightShortOfSpace_ReportsIt_WithoutStagingAnything()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();

        var output = Run(sh, StagedDeploy.PreflightScript(Layout, Token, 1L << 40, InHome(Upload)));
        var report = StagedDeploy.Parse(output);
        Skip.If(report.Warnings.Any(w => w.Contains("free space")), "df is not readable here");

        Assert.Equal("space", report.FailedStage);
        Assert.False(report.SpaceOk);
        Assert.True(StagedDeploy.Parse(Run(sh, StagedDeploy.PreflightScript(Layout, Token, 1, null))).SpaceOk);
        await AssertOldFdInstallIntactAsync();
    }

    [SkippableFact]
    public async Task ASwapWithNothingStaged_KeepsThePreviousInstall()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();

        var output = Run(sh, Swap(useFd: false, removeUpload: false));

        var report = StagedDeploy.Parse(output);
        Assert.Equal("swap", report.FailedStage);
        Assert.Equal("kept", report.Rollback);
        await AssertOldFdInstallIntactAsync();
    }

    // ---- leftovers ---------------------------------------------------------------------------

    [SkippableFact]
    public async Task EveryDeploy_SweepsStaleLeftovers_ButNotFreshOnes_OrAnotherInstancesOrItsOwnUpload()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        var old = DateTime.UtcNow - TimeSpan.FromMinutes(30);

        var staleStaging = MakeDir(Layout.StagingDirName("dead"), old);
        var stalePrevious = MakeDir(Layout.PreviousDirName("dead"), old);
        var staleUpload = MakeFile(Layout.UploadFileName("dead"), old);
        var staleLegacy = MakeFile(Path.Combine(".beagle-term", ".workspace-server-deploy.dead.tar.gz"), old);
        var freshStaging = MakeDir(Layout.StagingDirName("live"), DateTime.UtcNow);
        var otherInstance = MakeDir(RemoteHostLayout.For("dev").StagingDirName("dead"), old);
        var ownUpload = MakeFile(Layout.UploadFileName(Token), old);

        Run(sh, StagedDeploy.PreflightScript(Layout, Token, 1, InHome(ownUpload)));

        Assert.False(Directory.Exists(staleStaging));
        Assert.False(Directory.Exists(stalePrevious));
        Assert.False(File.Exists(staleUpload));
        Assert.False(File.Exists(staleLegacy));
        Assert.True(Directory.Exists(freshStaging), "a deploy younger than the stale bound was swept");
        Assert.True(Directory.Exists(otherInstance), "another instance's staging was swept");
        Assert.True(File.Exists(ownUpload), "this deploy's own upload was swept");
        await AssertOldFdInstallIntactAsync();
    }

    [SkippableFact]
    public async Task AnInstallAKilledDeployMovedAside_IsRestoredBeforeTheSweep()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        // Killed between the swap's two renames: no install, the old one under .previous-*.
        Directory.Move(Install, Path.Combine(_home, Layout.PreviousDirName("dead")));
        Directory.SetLastWriteTimeUtc(Path.Combine(_home, Layout.PreviousDirName("dead")), DateTime.UtcNow.AddHours(-1));

        var output = Run(sh, StagedDeploy.PreflightScript(Layout, Token, 1, null));

        Assert.Contains(StagedDeploy.Parse(output).Warnings, w => w.Contains("restored"));
        await AssertOldFdInstallIntactAsync();
    }

    // ---- keeping the previous server ------------------------------------------------------------

    [SkippableFact]
    public async Task StartPrevious_StartsAnInstallOfThisFlavor_AndRefusesTheOther()
    {
        var sh = RequireShell();
        await WriteOldFdInstallAsync();
        var sock = "SOCK=\"$HOME/run/s.sock\"; ";

        var fd = Run(sh, sock + StagedDeploy.StartPreviousScript(Layout, useFd: true, "echo STARTED"));
        Assert.Contains("STARTED", fd);

        var sc = Run(sh, sock + StagedDeploy.StartPreviousScript(Layout, useFd: false, "echo STARTED"));
        Assert.DoesNotContain("STARTED", sc);
        Assert.Contains("no previous session server is installed", sc);
    }

    // ---- pure helpers ------------------------------------------------------------------------

    [Fact]
    public void RequiredKb_AddsAMarginOfTenPercent_WithA64MbFloor()
    {
        Assert.Equal(64 * 1024 + 1, StagedDeploy.RequiredKb(1024));
        var gb = 1024L * 1024 * 1024;
        Assert.Equal((gb + gb / 10 + 1023) / 1024, StagedDeploy.RequiredKb(gb));
        Assert.Equal(StagedDeploy.RequiredKb(2 * gb), StagedDeploy.RequiredKb(gb, gb));
    }

    [Fact]
    public void UserPhrase_NeverEchoesHostOutput()
    {
        var report = StagedDeploy.Parse(
            StagedDeploy.FailedMarker + "extract tar: /home/u/secret: Cannot write: No space left on device\n");
        Assert.Equal("extract", report.FailedStage);
        Assert.DoesNotContain("secret", report.UserPhrase());

        var space = StagedDeploy.Parse(StagedDeploy.FailedMarker + "space need_kb=204800 free_kb=10240 path=relative\u0007x\n");
        Assert.Equal("not enough disk space on the host to stage the upgrade: 200 MB needed, 10 MB free (short by 190 MB)",
            space.UserPhrase());
    }

    [Fact]
    public void LocalTempTarSweep_RemovesOnlyStaleTarsWithItsPrefix()
    {
        using var dirTmp = TestTempDir.Create("temp-sweep");
        var dir = dirTmp.Path;
        var stale = Path.Combine(dir, "beagle-wsl-deploy-old.tar.gz");
        var fresh = Path.Combine(dir, "beagle-wsl-deploy-new.tar.gz");
        var other = Path.Combine(dir, "something-else.tar.gz");
        foreach (var f in new[] { stale, fresh, other }) File.WriteAllText(f, "x");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-1));

        StagedDeploy.SweepLocalTempTars("beagle-wsl-deploy-", _ => { }, dir);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(other));
    }

    // ---- live upgrade (docs/design/live-upgrade.md) ------------------------------------------

    /// <summary>
    /// With a live upgrade the swap does NOT stop a running daemon: it swaps the directories under it
    /// and runs the new build's <c>--upgrade-daemon</c> while the daemon is still alive. Here the "new
    /// build" is a script that records whether the daemon was alive when it was called, says OK, and ends
    /// the daemon as a donor does after its reply.
    /// </summary>
    [SkippableFact]
    public async Task LiveSwap_UpgradesTheRunningDaemon_InsteadOfStoppingIt()
    {
        var sh = RequireShell();
        Skip.IfNot(OperatingSystem.IsLinux(), "a live upgrade is Linux-only");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var daemon = FakeDaemon(out var socket);
        var upgrade = FakeUpgradeCommand("echo BEAGLE_UPGRADE=OK pid=1 moved=2", endsDaemon: true);

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + LiveSwap(useFd: false, upgrade));

        var report = StagedDeploy.Parse(output);
        Assert.True(report.Upgraded, output);
        Assert.True(report.Installed, output);
        Assert.Equal("alive", (await File.ReadAllTextAsync(Path.Combine(_home, "upgrade-called"))).Trim());
        Assert.Equal("sc-hash", (await File.ReadAllTextAsync(Path.Combine(Install, ".version"))).Trim());
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(Install, "server.log")));
        AssertNoLeftovers();
        GC.KeepAlive(socket);
    }

    /// <summary>
    /// The new daemon of a live upgrade opens <c>server.log</c> in the install as it starts, and keeps
    /// writing to it. The previous install's log used to be moved across AFTER that, renaming the old file
    /// over the one the new daemon held: the old text survived and everything the running daemon wrote
    /// from then on went into a deleted file (buildhost2, Dec 9). The log now moves across at the swap, so the
    /// new daemon appends to it and every line lands in the one file.
    /// </summary>
    [SkippableFact]
    public async Task LiveSwap_TheUpgradedDaemonKeepsWritingToTheLogThatSurvives()
    {
        var sh = RequireShell();
        Skip.IfNot(OperatingSystem.IsLinux(), "a live upgrade is Linux-only");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var daemon = FakeDaemon(out var socket);
        // The "new daemon": holds the install's server.log open and writes to it before and after the swap ends.
        var upgrade = FakeUpgradeCommand(
            "( exec 3>>\"$HOME/.beagle-term/server.log\"; echo 'new daemon started' >&3; " +
            "while [ ! -e \"$HOME/swap-done\" ]; do sleep 0.05; done; echo 'new daemon later' >&3; " +
            "echo done > \"$HOME/writer-done\" ) </dev/null >/dev/null 2>&1 &\n" +
            "echo BEAGLE_UPGRADE=OK pid=1 moved=2", endsDaemon: true);

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + LiveSwap(useFd: false, upgrade) + "; : > \"$HOME/swap-done\"");

        Assert.True(StagedDeploy.Parse(output).Upgraded, output);
        var writerDone = Path.Combine(_home, "writer-done");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!File.Exists(writerDone) && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.True(File.Exists(writerDone), "the new daemon's writer never finished");
        var log = await File.ReadAllTextAsync(Path.Combine(Install, "server.log"));
        Assert.StartsWith("keep me", log);
        Assert.Contains("new daemon started", log);
        Assert.Contains("new daemon later", log);
        Assert.Equal("rotated", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.1")));
        Assert.Equal("older", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.2")));
        AssertNoLeftovers();
        GC.KeepAlive(socket);
        GC.KeepAlive(daemon);
    }

    /// <summary>A daemon that cannot be upgraded live (an older build, a refusal) is stopped as before.</summary>
    [SkippableFact]
    public async Task LiveSwap_FallsBackToStoppingTheDaemon_WhenTheUpgradeIsRefused()
    {
        var sh = RequireShell();
        Skip.IfNot(OperatingSystem.IsLinux(), "a live upgrade is Linux-only");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var daemon = FakeDaemon(out var socket);
        var upgrade = FakeUpgradeCommand("echo 'BEAGLE_UPGRADE_FAILED=refused Method not found'", endsDaemon: false);

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + LiveSwap(useFd: false, upgrade));

        var report = StagedDeploy.Parse(output);
        Assert.False(report.Upgraded, output);
        Assert.True(report.Installed, output);
        Assert.Contains("restarting the server instead", output);
        Assert.True(daemon.WaitForExit(TestTimeouts.Hang), "the daemon is stopped when it was not upgraded");
        Assert.False(File.Exists(Path.Combine(_home, "run", "s.pid")));
        GC.KeepAlive(socket);
    }

    /// <summary>
    /// Live only (an automatic upgrade, or an Upgrade now the user was told keeps everything running): a refused upgrade
    /// is NOT a restart. The previous install goes back under the daemon, which keeps serving, and the report says
    /// <c>upgrade</c> failed with rollback <c>kept</c> — the window then asks.
    /// </summary>
    [SkippableFact]
    public async Task LiveOnlySwap_KeepsTheDaemonServing_AndPutsTheInstallBack_WhenTheUpgradeIsRefused()
    {
        var sh = RequireShell();
        Skip.IfNot(OperatingSystem.IsLinux(), "a live upgrade is Linux-only");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var daemon = FakeDaemon(out var socket);
        var upgrade = FakeUpgradeCommand("echo 'BEAGLE_UPGRADE_FAILED=preflight a terminal cannot move'", endsDaemon: false);

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + "SOCK=\"$HOME/run/s.sock\"; " +
            StagedDeploy.SwapScript(Layout, Token, useFd: false, InHome(Upload), upgrade, liveOnly: true));

        var report = StagedDeploy.Parse(output);
        Assert.False(report.Upgraded, output);
        Assert.False(report.Installed, output);
        Assert.True(report.LiveUpgradeRefused, output);
        Assert.Equal("kept", report.Rollback);
        Assert.DoesNotContain("restarting the server instead", output);
        Assert.False(daemon.HasExited, "a refused live-only upgrade never stops the daemon");
        Assert.True(File.Exists(Path.Combine(_home, "run", "s.pid")));
        // The previous (FD) install is back in place, and the staged one is gone.
        Assert.Equal("fd-hash", (await File.ReadAllTextAsync(Path.Combine(Install, ".version-fd"))).Trim());
        Assert.False(File.Exists(Path.Combine(Install, ".version")));
        // Its logs, moved across at the swap, came back with it.
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(Install, "server.log")));
        Assert.Equal("rotated", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.1")));
        Assert.Equal("older", await File.ReadAllTextAsync(Path.Combine(Install, "server.log.2")));
        Assert.Equal("the session server could not be upgraded live, so it was kept running", report.UserPhrase());
        GC.KeepAlive(socket);
    }

    /// <summary>With no daemon running there is nothing to upgrade: the plain swap, no upgrade call.</summary>
    [SkippableFact]
    public async Task LiveSwap_WithNoDaemon_IsThePlainSwap()
    {
        var sh = RequireShell();
        Skip.IfNot(OperatingSystem.IsLinux(), "a live upgrade is Linux-only");
        await WriteOldFdInstallAsync();
        WritePayload(Upload, ("BeagleTerm.SessionServer", FakeServer));
        var upgrade = FakeUpgradeCommand("echo BEAGLE_UPGRADE=OK", endsDaemon: false);

        var output = Run(sh, Prepare(useFd: false, "sc-hash") + "; " + LiveSwap(useFd: false, upgrade));

        var report = StagedDeploy.Parse(output);
        Assert.True(report.Installed, output);
        Assert.False(report.Upgraded, output);
        Assert.False(File.Exists(Path.Combine(_home, "upgrade-called")));
    }

    private string LiveSwap(bool useFd, string upgrade) =>
        "SOCK=\"$HOME/run/s.sock\"; " +
        StagedDeploy.SwapScript(Layout, Token, useFd, InHome(Upload), upgrade);

    /// <summary>A live "daemon": a sleep with a pid file beside a bound socket, as the swap reads them.</summary>
    private Process FakeDaemon(out System.Net.Sockets.Socket socket)
    {
        var run = Path.Combine(_home, "run");
        Directory.CreateDirectory(run);
        socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Path.Combine(run, "s.sock")));
        socket.Listen(1);
        var sleep = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("sleep"), "120") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false })!;
        _daemons.Add(sleep);
        File.WriteAllText(Path.Combine(run, "s.pid"), sleep.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return sleep;
    }

    /// <summary>The "new build's" <c>--upgrade-daemon</c>: records whether the daemon was alive, prints <paramref name="answer"/>, and (as a donor does on success) ends the daemon.</summary>
    private string FakeUpgradeCommand(string answer, bool endsDaemon)
    {
        var path = Path.Combine(_home, "fake-upgrade");
        File.WriteAllText(path,
            "#!/bin/sh\n" +
            "_P=$(cat \"$HOME/run/s.pid\" 2>/dev/null)\n" +
            "if [ -n \"$_P\" ] && kill -0 \"$_P\" 2>/dev/null; then echo alive > \"$HOME/upgrade-called\"; else echo dead > \"$HOME/upgrade-called\"; fi\n" +
            answer + "\n" +
            (endsDaemon ? "[ -n \"$_P\" ] && kill \"$_P\"\n" : "") +
            "exit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return InHome(path);
    }

    // ---- fixtures ----------------------------------------------------------------------------

    private const string FakeServer = "#!/bin/sh\necho 'beagle-session-server 9.9.9'\n";

    private string Prepare(bool useFd, string hash, long requiredKb = 1, string? dotnet = "dotnet") =>
        StagedDeploy.PrepareScript(new StagedDeploy.PrepareSpec(Layout, Token,
            TarSetup: $"_TAR={InHome(Upload)} && [ -f \"$_TAR\" ]", RemoveTar: true,
            UseFd: useFd, LocalHash: hash, RequiredKb: requiredKb, DotnetWord: useFd ? dotnet : null));

    private string Swap(bool useFd, bool removeUpload) =>
        "SOCK=\"$HOME/run/s.sock\"; " +
        StagedDeploy.SwapScript(Layout, Token, useFd, removeUpload ? InHome(Upload) : null);

    private async Task WriteOldFdInstallAsync()
    {
        Directory.CreateDirectory(Install);
        await File.WriteAllTextAsync(Path.Combine(Install, ".version-fd"), "fd-hash");
        await File.WriteAllTextAsync(Path.Combine(Install, "BeagleTerm.SessionServer.dll"), "old dll");
        await File.WriteAllTextAsync(Path.Combine(Install, "BeagleTerm.SessionServer.deps.json"), "{\"fd\":true}");
        await File.WriteAllTextAsync(Path.Combine(Install, "Stale.Module.dll"), "old");
        await File.WriteAllTextAsync(Path.Combine(Install, "server.log"), "keep me");
        await File.WriteAllTextAsync(Path.Combine(Install, "server.log.1"), "rotated");
        // ServerLog keeps several numbered backups; every one of them is history a redeploy must keep.
        await File.WriteAllTextAsync(Path.Combine(Install, "server.log.2"), "older");
    }

    private async Task AssertOldFdInstallIntactAsync()
    {
        Assert.Equal("fd-hash", await File.ReadAllTextAsync(Path.Combine(Install, ".version-fd")));
        Assert.Equal("old dll", await File.ReadAllTextAsync(Path.Combine(Install, "BeagleTerm.SessionServer.dll")));
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(Install, "server.log")));
        Assert.False(File.Exists(Path.Combine(Install, ".version")));
    }

    /// <summary>No staging directory, previous install or upload of this instance is left in the home directory.</summary>
    private void AssertNoLeftovers()
    {
        var left = Directory.EnumerateFileSystemEntries(_home)
            .Select(Path.GetFileName)
            .Where(n => n!.StartsWith(".beagle-term.", StringComparison.Ordinal))
            .ToList();
        Assert.True(left.Count == 0, "left behind: " + string.Join(", ", left));
    }

    private static string Snapshot(string dir) =>
        string.Join("\n", Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => $"{Path.GetFileName(f)}={File.ReadAllText(f)}@{File.GetLastWriteTimeUtc(f).Ticks}"));

    private string MakeDir(string name, DateTime mtime)
    {
        var path = Path.Combine(_home, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "x"), "x");
        Directory.SetLastWriteTimeUtc(path, mtime);
        return path;
    }

    private string MakeFile(string name, DateTime mtime)
    {
        var path = Path.Combine(_home, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "partial");
        File.SetLastWriteTimeUtc(path, mtime);
        return path;
    }

    private static void WritePayload(string path, params (string Name, string Content)[] files)
    {
        using var file = File.Create(path);
        using var gz = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax);
        foreach (var (name, content) in files)
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.ASCII.GetBytes(content)),
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            });
        }
    }

    private static string RequireShell()
    {
        var sh = FindPosixShWithCoreutils();
        Skip.If(sh is null, "no POSIX sh with find/tar/df on this machine");
        return sh!;
    }

    private bool HasTimeout(string sh) => Run(sh, "command -v timeout >/dev/null 2>&1 && echo YES").Contains("YES");

    /// <summary>A POSIX sh whose PATH reaches find/tar/gzip/df (Git's usr/bin on Windows).</summary>
    private static string? FindPosixShWithCoreutils()
    {
        if (!OperatingSystem.IsWindows()) return File.Exists("/bin/sh") ? "/bin/sh" : null;
        foreach (var root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            var candidate = Path.Combine(root, "Git", "usr", "bin", "sh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Runs <paramref name="script"/> with HOME pointed at the temp home; returns stdout + stderr.</summary>
    private string Run(string sh, string script)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(sh))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        // The child's own environment, never this process's (.claude/rules/test-hygiene R1).
        psi.Environment["HOME"] = Posix(_home);
        psi.Environment["PATH"] = Path.GetDirectoryName(sh) + Path.PathSeparator
            + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "the deploy script did not finish");
        return stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
    }
}
