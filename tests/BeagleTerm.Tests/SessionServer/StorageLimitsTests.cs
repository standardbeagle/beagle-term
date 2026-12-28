using System.Text;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

// BeagleTerm.Tests.SessionServer would shadow the real BeagleTerm.SessionServer namespace.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Incidental files the daemon leaves on a host (logs, temp leftovers, unused install copies) have
/// a retention rule, a size cap, and a low-disk answer; core data (transcripts, databases) is never
/// capped or evicted by these. These pin the free-space floor, the server log's hard cap, the
/// transcript store's leftover-temp sweep, and the sweep of named instances' install directories
/// nobody has run in a month.
/// </summary>
public sealed class StorageLimitsTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("storage");
    private string _root => _temp.Path;

    public void Dispose()
    {
        _temp.Dispose();
    }

    // ---- DiskSpaceGuard --------------------------------------------------------------------

    [Theory]
    [InlineData(null, DiskSpaceGuard.DefaultFloorBytes)]
    [InlineData("", DiskSpaceGuard.DefaultFloorBytes)]
    [InlineData("junk", DiskSpaceGuard.DefaultFloorBytes)]
    [InlineData("-5", DiskSpaceGuard.DefaultFloorBytes)]
    [InlineData("0", 0L)]
    [InlineData("1024", 1024L * 1024 * 1024)]
    public void DiskFloor_ParsesMegabytes_ZeroSwitchesItOff(string? raw, long expected)
        => Assert.Equal(expected, ServerSettings.FromVariables(n => n == DiskSpaceGuard.FloorEnvVar ? raw : null).MinFreeDiskBytes);

    [Fact]
    public void DiskGuard_SaysNoBelowTheFloor_AndReportsEachTransitionOnce()
    {
        long free = 100;
        var guard = new DiskSpaceGuard(_root, floorBytes: 50, "test writes", _ => free, recheck: TimeSpan.Zero);

        Assert.True(guard.HasRoom(out var t0));
        Assert.Null(t0);

        free = 10;
        Assert.False(guard.HasRoom(out var down));
        Assert.Contains("skipping test writes", down);
        Assert.False(guard.HasRoom(out var again));
        Assert.Null(again); // one line on the way down, not one per write

        free = 500;
        Assert.True(guard.HasRoom(out var up));
        Assert.Contains("resuming test writes", up);
    }

    [Fact]
    public void DiskGuard_AnUnknownProbe_NeverStopsAWrite()
    {
        var guard = new DiskSpaceGuard(_root, floorBytes: long.MaxValue, "w", _ => null, recheck: TimeSpan.Zero);
        Assert.True(guard.HasRoom(out _));
        var throwing = new DiskSpaceGuard(_root, floorBytes: long.MaxValue, "w", _ => throw new IOException(), recheck: TimeSpan.Zero);
        Assert.True(throwing.HasRoom(out _));
    }

    [Fact]
    public void DiskGuard_ReusesOneProbeWithinTheRecheckInterval()
    {
        var probes = 0;
        var guard = new DiskSpaceGuard(_root, floorBytes: 1, "w", _ => { probes++; return 100; }, recheck: TimeSpan.FromHours(1));
        for (var i = 0; i < 50; i++) guard.HasRoom(out _);
        Assert.Equal(1, probes);
    }

    [Fact]
    public void DiskGuard_MeasuresAPathThatDoesNotExistYet_OnItsNearestAncestor()
    {
        Assert.NotNull(DiskSpaceGuard.QueryFreeBytes(Path.Combine(_root, "not", "yet", "there.log")));
    }

    // ---- ServerLog hard cap ----------------------------------------------------------------

    [Fact]
    public void ServerLog_StopsWritingAtTheHardCap_OnlyWhileRotationIsBackingOff()
    {
        var now = DateTime.UtcNow;
        var backoff = new ServerLog.RotateBackoff(TimeSpan.FromMinutes(1), growth: 10 * ServerLog.HardCapBytes);

        // No failure on record: the next write rotates, it is never dropped.
        Assert.False(ServerLog.ExceedsHardCap(ServerLog.HardCapBytes * 2, backoff, now));

        backoff.RecordFailure(now, LogFiles.MaxBytes);
        Assert.False(ServerLog.ExceedsHardCap(ServerLog.HardCapBytes - 1, backoff, now));
        Assert.True(ServerLog.ExceedsHardCap(ServerLog.HardCapBytes, backoff, now));
        // Once the cooldown is over a rotation is tried again instead.
        Assert.False(ServerLog.ExceedsHardCap(ServerLog.HardCapBytes, backoff, now + TimeSpan.FromMinutes(2)));
        Assert.True(ServerLog.HardCapBytes > LogFiles.MaxBytes);
    }

    // ---- TranscriptStore leftovers ------------------------------------------------------------
    // Transcripts are core data: no total cap and no low-disk skip. Only incidental leftovers go.

    [Fact]
    public async Task TranscriptSweep_RemovesAnOldLeftoverTempFile_ButNotAFreshOne()
    {
        var root = Path.Combine(_root, "transcripts");
        await using var store = new TranscriptStore(root);
        var dir = Path.Combine(root, "console");
        Directory.CreateDirectory(dir);
        var old = Path.Combine(dir, "a.jsonl.tmp");
        var fresh = Path.Combine(dir, "b.jsonl.tmp");
        await File.WriteAllTextAsync(old, "x");
        await File.WriteAllTextAsync(fresh, "x");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - TranscriptStore.LeftoverTempAge - TimeSpan.FromMinutes(5));

        store.SweepLeftovers();

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    // ---- InstanceDirSweeper ----------------------------------------------------------------

    private static readonly DateTime Now = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private string MakeInstall(string home, string dirName, DateTime lastUse, bool install = true)
    {
        var dir = Path.Combine(home, dirName);
        Directory.CreateDirectory(dir);
        if (install)
        {
            foreach (var f in new[] { ".version", "server.log", "workspace-server" })
            {
                var p = Path.Combine(dir, f);
                File.WriteAllText(p, "x");
                File.SetLastWriteTimeUtc(p, lastUse);
            }
        }
        Directory.SetLastWriteTimeUtc(dir, lastUse);
        return dir;
    }

    [Fact]
    public void InstanceSweep_RemovesOnlyAnOldIdleNamedInstance()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var old = Now - TimeSpan.FromDays(60);
        var defaultDir = MakeInstall(home, ".beagle-term", old);
        var idle = MakeInstall(home, ".beagle-term-oldrun", old);
        var recent = MakeInstall(home, ".beagle-term-recent", Now - TimeSpan.FromDays(3));
        var live = MakeInstall(home, ".beagle-term-busy", old);
        var own = MakeInstall(home, ".beagle-term-me", old);
        var notInstall = MakeInstall(home, ".beagle-term-stuff", old, install: false);
        var lockDir = MakeInstall(home, ".beagle-term-oldrun.deploy.lock", old, install: false);
        var odd = MakeInstall(home, ".beagle-term-Upper", old);

        var log = new List<string>();
        var extras = new List<string>();
        var result = InstanceDirSweeper.Sweep(home, "me", TimeSpan.FromDays(30), Now,
            isLive: (name, _) => name == "busy", log.Add, (name, _) => extras.Add(name));

        Assert.False(Directory.Exists(idle));
        Assert.True(Directory.Exists(defaultDir));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(own));
        Assert.True(Directory.Exists(notInstall));
        Assert.True(Directory.Exists(lockDir));
        Assert.True(Directory.Exists(odd));
        Assert.Equal(["oldrun"], extras);
        Assert.Equal(1, result.Removed);
        Assert.Equal(1, result.KeptRecent);
        Assert.Equal(1, result.KeptLive);
        Assert.Contains(log, l => l.Contains("removed", StringComparison.Ordinal) && l.Contains(idle, StringComparison.Ordinal));
    }

    [Fact]
    public void InstanceSweep_ARecentServerLog_KeepsAnOtherwiseOldInstall()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        var dir = MakeInstall(home, ".beagle-term-logging", Now - TimeSpan.FromDays(90));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "server.log"), Now - TimeSpan.FromDays(1));
        Directory.SetLastWriteTimeUtc(dir, Now - TimeSpan.FromDays(90));

        var result = InstanceDirSweeper.Sweep(home, "me", TimeSpan.FromDays(30), Now, (_, _) => false, _ => { });

        Assert.True(Directory.Exists(dir));
        Assert.Equal(1, result.KeptRecent);
    }

    [Fact]
    public void InstanceSweep_TheLivenessCheckIsNotAskedAboutARecentInstall()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        MakeInstall(home, ".beagle-term-fresh", Now);
        var asked = 0;

        InstanceDirSweeper.Sweep(home, "me", TimeSpan.FromDays(30), Now, (_, _) => { asked++; return false; }, _ => { });

        Assert.Equal(0, asked);
    }

    [Theory]
    [InlineData(".beagle-term", null)]
    [InlineData(".beagle-term-", null)]
    [InlineData(".beagle-term-default", null)]
    [InlineData(".beagle-term-dev", "dev")]
    [InlineData(".beagle-term-e2e", "e2e")]
    [InlineData(".beagle-term-dev.deploy.lock", null)]
    [InlineData(".beagle-term-Dev", null)]
    [InlineData(".beagle-termx", null)]
    public void InstanceSweep_RecognisesOnlyNamedInstanceDirectories(string dirName, string? expected)
        => Assert.Equal(expected, InstanceDirSweeper.InstanceOf(dirName));

    [Theory]
    [InlineData(null, 30)]
    [InlineData("junk", 30)]
    [InlineData("0", 30)]
    [InlineData("7", 7)]
    public void InstanceSweep_RetentionDays(string? raw, int days)
        => Assert.Equal(TimeSpan.FromDays(days), InstanceDirSweeper.ParseRetention(raw));

    [Theory]
    [InlineData("off", false)]
    [InlineData("OFF", false)]
    [InlineData(null, true)]
    [InlineData("on", true)]
    public void InstanceSweep_CanBeSwitchedOff(string? value, bool enabled)
        => Assert.Equal(enabled, InstanceDirSweeper.IsEnabled(value));

    [Fact]
    public void InstanceSweep_ProcessMatch_IsScopedToTheExactInstallDirectory()
    {
        var proc = Path.Combine(_root, "proc");
        void Proc(int pid, string cmdline)
        {
            var d = Path.Combine(proc, pid.ToString());
            Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(d, "cmdline"), Encoding.UTF8.GetBytes(cmdline.Replace(' ', '\0')));
        }
        Proc(100, "/usr/bin/dotnet /home/u/.beagle-term-dev2/BeagleTerm.SessionServer.dll --daemon");
        Proc(101, "/home/u/.beagle-term/workspace-server --daemon");
        Directory.CreateDirectory(Path.Combine(proc, "self"));

        Assert.False(InstanceDirSweeper.AnyProcessNames("/home/u/.beagle-term-dev/", proc));

        Proc(102, "/home/u/.beagle-term-dev/workspace-server --attach");
        Assert.True(InstanceDirSweeper.AnyProcessNames("/home/u/.beagle-term-dev/", proc));
    }
}
