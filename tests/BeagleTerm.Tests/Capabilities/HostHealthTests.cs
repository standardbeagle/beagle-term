using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.SessionServer.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// The host's verdicts (HostHealth): overloaded CPU or memory, saturated IO, low and near-full drives — and the readings
/// behind them (PSI, diskstats, the volumes that matter). Nothing unreadable is ever an alarm.
/// </summary>
public sealed class HostHealthTests
{
    private static readonly HostHealthThresholds T = HostHealthThresholds.Default;

    [Fact]
    public void AnIdleHost_HasNoAlerts_AndUnreadableFiguresAreNeverAnAlarm()
    {
        Assert.Empty(HostHealth.Evaluate(8, 1.2, 16000, 6000, new HostPressure(CpuSome: 3, MemorySome: 0, IoSome: 1), [new HostDiskIo("sda", 12)],
            [new HostVolume("/", 500_000, 200_000, "ok")], T));
        Assert.Empty(HostHealth.Evaluate(8, null, null, null, null, null, null, T));
    }

    [Fact]
    public void Cpu_IsOverloaded_WhenSaturated_OrUnderPressure_OrQueuedUp_SayingWhich()
    {
        var both = Assert.Single(HostHealth.Evaluate(8, 7.7, null, null, new HostPressure(CpuSome: 57), null, null, T));
        Assert.Equal(("cpu", "warning", "CPU 96% / PSI 57"), (both.Kind, both.Level, both.Reason));
        // 89% busy and PSI 39: under both bars.
        Assert.Empty(HostHealth.Evaluate(10, 8.9, null, null, new HostPressure(CpuSome: 39.9), null, null, T));
        // Windows: a run queue of two per core.
        Assert.Equal("run queue 16 for 8 cores", Assert.Single(HostHealth.Evaluate(8, 2, null, null, new HostPressure(ProcessorQueue: 16), null, null, T)).Reason);
    }

    [Fact]
    public void Memory_IsPressure_OrNearlyAllInUse_AndAnErrorWhenAlmostFull()
    {
        var used = Assert.Single(HostHealth.Evaluate(8, 0, 16000, 15400, null, null, null, T));
        Assert.Equal(("memory", "warning"), (used.Kind, used.Level));
        Assert.Contains("96% used", used.Reason);
        Assert.Equal("error", Assert.Single(HostHealth.Evaluate(8, 0, 16000, 15800, null, null, null, T)).Level);
        var psi = Assert.Single(HostHealth.Evaluate(8, 0, 16000, 4000, new HostPressure(MemorySome: 5, MemoryFull: 12), null, null, T));
        Assert.Contains("memory pressure", psi.Reason);
    }

    [Fact]
    public void Io_IsSaturated_ByPressure_OrABusyDisk_OrAWindowsDiskQueue()
    {
        var a = HostHealth.Evaluate(8, 0, null, null, new HostPressure(IoSome: 55, IoFull: 21), [new HostDiskIo("nvme0n1", 97.4), new HostDiskIo("sda", 10)], null, T);
        var io = Assert.Single(a);
        Assert.Equal("io", io.Kind);
        Assert.Contains("IO pressure", io.Reason);
        Assert.Contains("nvme0n1 97% busy", io.Reason);
        Assert.DoesNotContain("sda", io.Reason);
        Assert.Contains("queue 3.1", Assert.Single(HostHealth.Evaluate(8, 0, null, null, null, [new HostDiskIo("0 C:", 40, 3.1)], null, T)).Reason);
    }

    [Fact]
    public void DriveSpace_IsLowUnderTenPercentOrTwentyGb_AndAnErrorNearFull_ButASmallVolumeIsNotLowForBeingSmall()
    {
        // The hub's 492 GB root: 0 bytes free is an error; 15 GB free (3%) is low; 60 GB free (12%) is fine.
        Assert.Equal("error", HostHealth.VolumeLevel(503_808, 0, T));
        Assert.Equal("warning", HostHealth.VolumeLevel(503_808, 15_360, T));
        Assert.Equal("ok", HostHealth.VolumeLevel(503_808, 61_440, T));
        // 8% free of a big disk is low even with 80 GB left.
        Assert.Equal("warning", HostHealth.VolumeLevel(1_048_576, 83_886, T));
        // A 16 GB volume half empty is not "under 20 GB": the absolute bar is at most a quarter of the volume.
        Assert.Equal("ok", HostHealth.VolumeLevel(16_384, 8_192, T));

        var alert = Assert.Single(HostHealth.Evaluate(8, 0, null, null, null, null,
            [new HostVolume("/", 503_808, 0, "error"), new HostVolume("/home", 900_000, 50_000, "warning"), new HostVolume("/data", 900_000, 400_000, "ok")], T));
        Assert.Equal(("disk", "error"), (alert.Kind, alert.Level));
        Assert.StartsWith("/ 0 MB free", alert.Reason);
        Assert.Contains("/home", alert.Reason);
        Assert.DoesNotContain("/data", alert.Reason);
    }

    [Fact]
    public void Thresholds_MoveWithTheEnvironment_IgnoringNonsense()
    {
        var vars = new Dictionary<string, string> { ["BEAGLE_DISK_LOW_GB"] = "50", ["BEAGLE_DISK_CRITICAL_PERCENT"] = "-1", ["BEAGLE_HOST_PSI_BUSY"] = "x" };
        var t = ServerSettings.FromVariables(n => vars.GetValueOrDefault(n)).Health;
        Assert.Equal((50.0, 3.0, 40.0, 10.0), (t.DiskLowGb, t.DiskCriticalPercent, t.PsiBusy, t.DiskLowPercent));
    }

    [Fact]
    public void Psi_ReadsTheAvg60OfSomeAndFull()
    {
        var (some, full) = HostLoadSignals.ParsePsi("some avg10=1.00 avg60=57.25 avg300=3.00 total=123\nfull avg10=0.00 avg60=12.50 avg300=0.00 total=9\n");
        Assert.Equal((57.25, 12.5), (some!.Value, full!.Value));
        Assert.Equal((null, null), HostLoadSignals.ParsePsi(""));
    }

    [Fact]
    public void Psi_ReadsTheAverageItIsAskedFor() =>
        Assert.Equal((3.5, null), HostLoadSignals.ParsePsi("some avg10=1.00 avg60=57.25 avg300=3.50 total=123\n", "avg300"));

    [Fact]
    public void BusyCores_AreTheShareOfTheTimeBetweenTwoSamples()
    {
        Assert.Equal(6.0, HostResourceMeter.BusyCores(new(1000, 500), new(1400, 600), 8));
        Assert.Null(HostResourceMeter.BusyCores(new(1000, 500), new(1000, 500), 8));
        Assert.Null(HostResourceMeter.BusyCores(null, new(1000, 500), 8));
    }

    [Fact]
    public void Diskstats_KeepsWholeDisks_AndTheirBusyShareOfTheWindow()
    {
        const string a = """
               8       0 sda 100 0 0 0 0 0 0 0 0 1000 0 0 0 0 0
               8       1 sda1 100 0 0 0 0 0 0 0 0 900 0 0 0 0 0
               7       0 loop0 1 0 0 0 0 0 0 0 0 5 0 0 0 0 0
             259       0 nvme0n1 1 0 0 0 0 0 0 0 0 2000 0 0 0 0 0
            """;
        var before = HostLoadSignals.ParseDiskstats(a);
        Assert.Equal(["nvme0n1", "sda"], before.Keys.Order().ToList());
        var after = new Dictionary<string, ulong> { ["sda"] = 1490, ["nvme0n1"] = 2050 };
        var busy = HostLoadSignals.DiskBusy(before, after, 500);
        Assert.Equal([("nvme0n1", (double?)10), ("sda", 98)], busy.Select(d => (d.Name, d.BusyPercent)).ToList());
    }

    [Fact]
    public void TheVolumesThatMatter_AreTheMountsHoldingRootHomeCacheTempAndWatchedPaths_EachOnce()
    {
        var env = new Dictionary<string, string> { ["HOME"] = "/home/u", ["BEAGLE_DISK_WATCH"] = "/srv/work:/mnt/c/runner" };
        var paths = HostLoadSignals.WatchedPaths(n => env.GetValueOrDefault(n), windows: false);
        Assert.Equal(["/", "/home/u", "/home/u/.cache", "/tmp", "/srv/work", "/mnt/c/runner"], paths);
        var mounts = HostLoadSignals.MountsFor(paths, ["/", "/home", "/srv", "/mnt/c", "/mnt/d", "/homework"], windows: false);
        Assert.Equal(["/", "/home", "/srv", "/mnt/c"], mounts);
        Assert.Equal([@"C:\", @"D:\"], HostLoadSignals.MountsFor([@"C:\Windows", @"d:\runner\_work", @"C:\Users\u"], [@"C:\", @"D:\"], windows: true));
    }
}
