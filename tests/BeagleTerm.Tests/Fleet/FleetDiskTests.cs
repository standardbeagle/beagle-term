using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// Free disk per fleet machine (FleetDisk): <c>df -Pk</c> read into a figure, the figure judged by HostHealth's bars
/// into a volume level and a <c>disk</c> alert on the snapshot, and unknown kept unknown — no reading is never drawn
/// as fine, and a failed read never keeps the figure before it.
/// </summary>
public sealed class FleetDiskTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T03:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Df_IsReadByItsCapacityColumn_InMb()
    {
        const string output = """
            Filesystem     1024-blocks      Used Available Capacity Mounted on
            /dev/nvme0n1p2   490617784 465012340   691220     100% /
            """;
        Assert.Equal(new FleetDiskReading("/", 479118, 675), FleetDisk.Parse(output));
    }

    [Fact]
    public void Df_WithSpacesInTheNames_StillParses_AndTheLastFilesystemWins()
    {
        const string output = "Filesystem 1024-blocks Used Available Capacity Mounted on\n"
            + "tmpfs 1024 0 1024 0% /run\n"
            + "My Volume 2097152 1048576 1048576 50% /mnt/work disk\n";
        Assert.Equal(new FleetDiskReading("/mnt/work disk", 2048, 1024), FleetDisk.Parse(output));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("'sh' is not recognized as an internal or external command,")]
    [InlineData("Filesystem 1024-blocks Used Available Capacity Mounted on\n")]
    [InlineData("/dev/sda1 0 0 0 0% /")]
    public void AnythingThatIsNotDf_IsUnknown(string? output) => Assert.Null(FleetDisk.Parse(output));

    [Theory]
    [InlineData(500 * 1024L, 200 * 1024L, "ok", null)]
    [InlineData(500 * 1024L, 15 * 1024L, "warning", "warning")]     // under 20 GB
    [InlineData(500 * 1024L, 2 * 1024L, "error", "error")]          // under 5 GB
    [InlineData(479118L, 675L, "error", "error")]                   // the full root of the incident
    public void TheLevelAndAlert_AreHostHealths(long totalMb, long freeMb, string level, string? alert)
    {
        var v = FleetDisk.Volume(new FleetDiskReading("/", totalMb, freeMb), HostHealthThresholds.Default);
        Assert.Equal(level, v.Level);
        var alerts = FleetDisk.Alerts(v, HostHealthThresholds.Default);
        if (alert is null) { Assert.Empty(alerts); return; }
        var a = Assert.Single(alerts);
        Assert.Equal(("disk", alert), (a.Kind, a.Level));
        Assert.StartsWith("/ ", a.Reason, StringComparison.Ordinal);
    }

    private static FleetSnapshotWire Snapshot(params (string Name, MachinePoll Poll)[] machines) =>
        FleetAggregator.Build(new FleetFacts("inst", Now, "hub",
            machines.Select(m => (new FleetMachineSpec(m.Name, "ssh", m.Name, null, "runner", "cpu", null, m.Name, "linux", "native", null), m.Poll)).ToList(),
            [], [], [], [], new Dictionary<string, string>()), 1);

    private static MachinePoll Ok(FleetDiskReading? disk) => new("ok", null, Now, null, null, TmanCaps.Unknown, disk);

    [Fact]
    public void TheSnapshot_CarriesEachMachinesDisk_AndADiskAlertUnderTheFloor_AndNothingWhereItIsUnknown()
    {
        var snap = Snapshot(
            ("runner-a", Ok(new FleetDiskReading("/", 479118, 675))),
            ("runner-b", Ok(new FleetDiskReading("/home", 1024 * 1024, 600 * 1024))),
            ("runner-c", Ok(null)));

        var a = snap.Machines.Single(m => m.Name == "runner-a");
        Assert.Equal(("/", 479118L, 675L, "error"), (a.Volumes![0].Mount, a.Volumes[0].TotalMb, a.Volumes[0].FreeMb, a.Volumes[0].Level));
        Assert.Equal("error", Assert.Single(a.Alerts!).Level);

        var b = snap.Machines.Single(m => m.Name == "runner-b");
        Assert.Equal("ok", Assert.Single(b.Volumes!).Level);
        Assert.Null(b.Alerts);

        // Unknown is absent, never an ok volume or an alert.
        var c = snap.Machines.Single(m => m.Name == "runner-c");
        Assert.Null(c.Volumes);
        Assert.Null(c.Alerts);
    }

    [Fact]
    public void TheThresholds_AreTheDaemons()
    {
        var bars = HostHealthThresholds.Default with { DiskLowGb = 700 };
        var snap = FleetAggregator.Build(new FleetFacts("inst", Now, "hub",
            [(new FleetMachineSpec("runner-b", "ssh", "runner-b", null, "runner", "cpu", null, "runner-b", "linux", "native", null),
              Ok(new FleetDiskReading("/home", 4 * 1024 * 1024, 600 * 1024)))],
            [], [], [], [], new Dictionary<string, string>(), DiskThresholds: bars), 1);
        Assert.Equal("warning", Assert.Single(snap.Machines[0].Alerts!).Level);
    }

    private sealed class FakeTransport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => true;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    [Fact]
    public async Task ThePoller_ReadsTheDiskOnItsOwnCadence_AFailedReadIsUnknown_AndAnUnreachableMachineHasNone()
    {
        var time = new FakeTimeProvider(Now);
        var queue = new TmanResult(0, """{"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}""", "", false, false);
        var answer = queue;
        var reads = 0;
        FleetDiskReading? next = new("/", 1000, 900);
        var changed = 0;
        using var poller = new FleetMachinePoller(new FakeTransport("runner-a"), TimeSpan.FromSeconds(15), time)
        {
            Run = (_, args, _, _) => Task.FromResult(args[0] == "queue" ? answer : new TmanResult(0, args[0] == "ls" ? "{\"runs\":[]}" : "", "", false, false)),
            ReadDisk = _ => { reads++; return Task.FromResult(next); },
            Changed = () => changed++,
        };

        Assert.Equal(new FleetDiskReading("/", 1000, 900), (await poller.PollOnceAsync(CancellationToken.None)).Disk);
        next = new FleetDiskReading("/", 1000, 10);
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(900, (await poller.PollOnceAsync(CancellationToken.None)).Disk!.FreeMb); // not due yet
        Assert.Equal(1, reads);

        time.Advance(FleetMachinePoller.DiskEvery);
        var low = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(10, low.Disk!.FreeMb);
        Assert.Equal(2, reads);
        Assert.Equal(2, changed); // the first poll, and the disk moving: a change the panel must hear about

        // A read that fails: unknown, not the last figure.
        next = null;
        time.Advance(FleetMachinePoller.DiskEvery + TimeSpan.FromSeconds(1));
        Assert.Null((await poller.PollOnceAsync(CancellationToken.None)).Disk);

        // A machine that stops answering: once it is unreachable it has no disk figure at all.
        answer = new TmanResult(-1, "", "", TimedOut: true, StartFailed: false);
        time.Advance(TimeSpan.FromMinutes(5));
        var gone = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("unreachable", gone.State);
        Assert.Null(gone.Disk);
    }

    [Fact]
    public void AWindowsMachinesAnswer_IsItsProfilesDrive()
    {
        Assert.Equal(new FleetDiskReading(@"C:\", 975702, 41507), FleetDisk.Parse("home 999119172 956615808 42503364 0% C:\\\r\n"));
        // Nothing in the line may need quoting: cmd and PowerShell read quotes differently.
        Assert.Matches("^powershell -NoProfile -NonInteractive -EncodedCommand [A-Za-z0-9+/=]+$", FleetDisk.WindowsLine);
    }

    [Fact]
    public async Task AReadingIsKeptAsLongAsItsMachineSays_AndAFailedReadIsTriedAgainSooner()
    {
        var time = new FakeTimeProvider(Now);
        var reads = 0;
        FleetDiskReading? next = null;
        using var poller = new FleetMachinePoller(new FakeTransport("runner-win"), TimeSpan.FromSeconds(15), time)
        {
            Run = (_, args, _, _) => Task.FromResult(new TmanResult(0, args[0] == "queue" ? "{\"queues\":[]}" : args[0] == "ls" ? "{\"runs\":[]}" : "", "", false, false)),
            ReadDisk = _ => { reads++; return Task.FromResult(next); },
            DiskGoodFor = FleetMachinePoller.WindowsDiskEvery,
        };
        await poller.PollOnceAsync(CancellationToken.None);
        next = new FleetDiskReading(@"C:\", 1000, 900);
        time.Advance(FleetMachinePoller.DiskEvery + TimeSpan.FromSeconds(1));
        Assert.Equal(next, (await poller.PollOnceAsync(CancellationToken.None)).Disk);
        time.Advance(FleetMachinePoller.DiskEvery + TimeSpan.FromSeconds(1));
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, reads);
        time.Advance(FleetMachinePoller.WindowsDiskEvery);
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(3, reads);
    }

    private static Task<TmanResult> Idle(IReadOnlyList<string> args) =>
        Task.FromResult(new TmanResult(0, args[0] == "queue" ? "{\"queues\":[]}" : args[0] == "ls" ? "{\"runs\":[]}" : "", "", false, false));

    [Fact]
    public async Task AReadThatNeverWorks_RunsNoMoreOftenThanOneThatDoes()
    {
        var time = new FakeTimeProvider(Now);
        var reads = new List<int>();
        var minute = 0;
        using var poller = new FleetMachinePoller(new FakeTransport("runner-win"), TimeSpan.FromSeconds(15), time)
        {
            Run = (_, args, _, _) => Idle(args),
            ReadDisk = _ => { reads.Add(minute); return Task.FromResult<FleetDiskReading?>(null); },
            DiskGoodFor = FleetMachinePoller.WindowsDiskEvery,
        };
        for (; minute < 50; minute++)
        {
            await poller.PollOnceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromMinutes(1));
        }
        // Due once MORE than 2, 4, 8 and then always 10 minutes have passed, and polled every minute.
        Assert.Equal([0, 3, 8, 17, 28, 39], reads);
    }

    [Fact]
    public async Task ASlowDiskRead_DoesNotHoldThePollBack_AndTheNextPollShowsIt()
    {
        var time = new FakeTimeProvider(Now);
        var slow = new TaskCompletionSource<FleetDiskReading?>();
        var published = new TaskCompletionSource<MachinePoll>();
        using var poller = new FleetMachinePoller(new FakeTransport("runner-win"), TimeSpan.FromSeconds(15), time)
        {
            Run = (_, args, _, _) => Idle(args),
            ReadDisk = _ => slow.Task,
            DiskAfterPoll = true,
            Polled = p => published.TrySetResult(p),
        };
        var first = poller.PollOnceAsync(CancellationToken.None);
        Assert.Null((await published.Task.WaitAsync(TestTimeouts.Hang)).Disk);
        Assert.False(first.IsCompleted);
        var reading = new FleetDiskReading(@"C:\", 1000, 900);
        slow.SetResult(reading);
        await first.WaitAsync(TestTimeouts.Hang);
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(reading, (await poller.PollOnceAsync(CancellationToken.None)).Disk);
    }

    [Fact]
    public async Task AWindowsMachineOverSsh_IsReadSeldom_AndApartFromItsPoll()
    {
        using var dir = TestTempDir.Create("disk-inv");
        var inv = dir.File("fleet.kdl");
        await File.WriteAllTextAsync(inv, "machine \"runner-win\" { ssh \"runner-win\"; role \"e2e\"; host \"runner-win\"; os \"windows\"; surface \"native\" }\n"
            + "machine \"runner-a\" { ssh \"runner-a\"; role \"runner\"; host \"runner-a\"; os \"linux\"; surface \"native\" }\n");
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: inv, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new FakeTransport(s.Name), startPolling: false, localName: "testbox", isMe: _ => false);
        (TimeSpan, bool)? How(string machine) => alloc.Poller(machine) is { } p ? (p.DiskGoodFor, p.DiskAfterPoll) : null;
        Assert.Equal((FleetMachinePoller.WindowsDiskEvery, true), How("runner-win"));
        Assert.Equal((FleetMachinePoller.DiskEvery, false), How("runner-a"));
    }

    [Theory]
    [InlineData("windows", "", true)]
    [InlineData("windows", "disk-read \"off\"", false)]
    [InlineData("windows", "disk-read #false", false)]
    [InlineData("windows", "inventory-copy \"off\"", false)]   // a side that gets nothing of ours, before the file knows disk-read
    [InlineData("linux", "", true)]
    [InlineData("linux", "disk-read \"off\"", false)]
    [InlineData("linux", "inventory-copy \"off\"", true)]
    public async Task AMachineWhoseDiskIsNotToBeRead_GetsNoReader_AndIsShownAsNotMeasured(string os, string setting, bool read)
    {
        using var dir = TestTempDir.Create("disk-off");
        var inv = dir.File("fleet.kdl");
        await File.WriteAllTextAsync(inv, Box(os, setting));
        // A real daemon's pollers, made with their readers. Nothing starts: the closed tool gate refuses tman, and a disk is read only after its answer.
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: inv, new FleetAllocationRpcTests.FakeLauncher(),
            transportOf: s => new SshTmanTransport(s.Name, s.Name, s.Os == "windows"), startPolling: true, localName: "testbox", isMe: _ => false,
            runHistoryPath: dir.File("runs.json"));
        await alloc.InventoryLoaded.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(read, alloc.Poller("box")!.ReadDisk is not null);
        Assert.Equal(read ? null : true, alloc.Snapshot().Machines.Single(m => m.Name == "box").DiskNotMeasured);

        // Switched the other way in the file: counts without a restart.
        await File.WriteAllTextAsync(inv, Box(os, read ? "disk-read \"off\"" : ""));
        await alloc.ReloadInventoryAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(!read, alloc.Poller("box")!.ReadDisk is not null);

        static string Box(string os, string setting) =>
            $"machine \"box\" {{ ssh \"box\"; role \"dev\"; host \"box\"; os \"{os}\"; surface \"native\"\n    {setting}\n}}\n";
    }

    [Fact]
    public void AMachinesOwnDaemon_StillReadsItsOwnDrive()
    {
        const string file = "machine \"box\" { ssh \"box\"; role \"dev\"; os \"windows\"; disk-read \"off\" }";
        FleetMachineSpec Read(bool here) => Assert.Single(FleetInventory.Parse(file, "testbox", "windows", _ => here).Machines);
        Assert.False(Read(here: false).ReadsDisk);
        Assert.True(Read(here: true).ReadsDisk);
    }

    [SkippableFact]
    public async Task TheWindowsLine_SaysTheDriveOfTheProfile()
    {
        var words = FleetDisk.WindowsLine.Split(' ');
        var info = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? words[0] : "pwsh")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var w in words[1..]) info.ArgumentList.Add(w);
        System.Diagnostics.Process? shell = null;
        try { shell = System.Diagnostics.Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { }
        Skip.If(shell is null, "no PowerShell here");
        using (shell)
        {
            var errors = shell!.StandardError.ReadToEndAsync();
            var said = await shell.StandardOutput.ReadToEndAsync().WaitAsync(TestTimeouts.Hang);
            await shell.WaitForExitAsync().WaitAsync(TestTimeouts.Hang);
            var disk = FleetDisk.Parse(said);
            Assert.True(disk is not null, said + await errors);
            Assert.Equal(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), disk!.Mount);
            Assert.InRange(disk.FreeMb, 0, disk.TotalMb);
        }
    }

    [Fact]
    public void AMachineOverSsh_HasAReader_WhateverItsSystem()
    {
        var win = new FleetMachineSpec("runner-win", "ssh", "runner-win", null, "e2e", null, null, "runner-win", "windows", "native", null);
        Assert.NotNull(FleetDisk.ReaderFor(new SshTmanTransport("runner-win", "runner-win", windows: true), win));
        var linux = win with { Os = "linux" };
        Assert.NotNull(FleetDisk.ReaderFor(new SshTmanTransport("runner-a", "runner-a"), linux));
    }
}
