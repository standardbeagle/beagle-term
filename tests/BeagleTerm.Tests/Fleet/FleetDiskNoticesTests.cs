using BeagleTerm.Formatting;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Provenance;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The notice of a disk that is almost full (FleetDiskNotices). Its life is the model's (tests/Statewalk/models/disk-notice.kdl); here
/// are the cases it leaves out: files, the temporary folder, what it says, a surface that refuses.
/// </summary>
public sealed class FleetDiskNoticesTests
{
    private const long Gb = 1024;

    private sealed class Host : IFleetDiskNoticesHost
    {
        public Dictionary<string, FleetDiskReading?> Now { get; } = [];
        public List<OveruseQuestion> Open { get; } = [];
        public IReadOnlyList<(string, long)> Largest { get; set; } = [];
        public int LargestReads { get; private set; }
        public bool Refuses { get; set; }
        /// <summary>The machine is polled again, but its disk is not read again.</summary>
        public bool SameReading { get; set; }
        public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() => Now.Select(d => (d.Key, SameReading || d.Value is null ? d.Value : d.Value with { })).ToList();
        public Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct)
        {
            LargestReads++;
            return Task.FromResult(Largest);
        }
        public bool Ask(OveruseQuestion question) { if (Refuses) return false; Withdraw("", question.Id); Open.Add(question); return true; }
        public void Withdraw(string ownerProcessId, string questionId) => Open.RemoveAll(q => q.Id == questionId);
        public Func<(FleetFixer? Fixer, string? Problem)> Setting { get; set; } = () => (null, null);
        public List<string> Findings { get; } = [];
        public TaskCompletionSource<int> Call { get; } = new();
        public (FleetFixer? Fixer, string? Problem) Fixer() => Setting();
        public Task<int>? StartFixer(FleetFixer fixer, string finding) { Findings.Add(finding); return Call.Task; }
    }

    private readonly Host _host = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UnixEpoch.AddYears(56));

    private async Task RunAsync(FleetDiskNotices check, int minutes = 4)
    {
        for (var i = 0; i < minutes * 2; i++)
        {
            _time.Advance(FleetDiskNotices.TickEvery);
            await check.TickAsync(CancellationToken.None);
        }
    }

    private FleetDiskNotices Check(string locale = "en-US") =>
        new(_host, HostHealthThresholds.Default, _time, startTimer: false, formats: () => new ViewerFormats(locale, "UTC", "h12", 7));

    /// <summary>A home with room, and a temporary folder that is full.</summary>
    private static FleetDiskReading TempFull(long homeFreeGb = 300) =>
        new("/", 500 * Gb, homeFreeGb * Gb, 1_000_000, 900_000, Temp: new FleetDiskReading("/scratch", 16 * Gb, 10, InMemory: true), TempRead: true);

    [Fact]
    public void TheScriptsOutput_HasBothFilesystemsWithTheirFiles()
    {
        const string output = """
            Filesystem     1024-blocks      Used Available Capacity Mounted on
            /dev/sda1        104857600  52428800  52428800      50% /
            ==
            Filesystem       Inodes   IUsed    IFree IUse% Mounted on
            /dev/sda1       1000000  900000   100000   90% /
            ==
            Filesystem     1024-blocks    Used Available Capacity Mounted on
            tmpfs             16777216 1048576  15728640       7% /scratch
            ==
            Filesystem      Inodes   IUsed  IFree IUse% Mounted on
            tmpfs          1048576 1038576  10000  100% /scratch
            ==
            tmpfs
            """;
        Assert.Equal(new FleetDiskReading("/", 100 * Gb, 50 * Gb, 1_000_000, 100_000,
            Temp: new FleetDiskReading("/scratch", 16 * Gb, 15 * Gb, 1_048_576, 10_000, InMemory: true), TempRead: true), FleetDisk.ParseAll(output));
        // The name of the filesystem need not say that it is in memory.
        Assert.True(FleetDisk.ParseAll(output.Replace("tmpfs    ", "none     ", StringComparison.Ordinal))!.Temp!.InMemory);
    }

    [Theory]
    [InlineData("/dev/sda1 0 0 0 - /")]                                                      // no limit (btrfs)
    [InlineData("/dev/disk1s1 209715200 104857600 104857600 50% 1234 5678 18% /")]            // macOS: blocks first
    [InlineData("")]
    public void FilesNobodyCounts_AreNotKnown_AndNeverShort(string files)
    {
        // As df prints it: a call that fails prints no line at all.
        if (files.Length > 0) files += "\n";
        var disk = FleetDisk.ParseAll("/dev/sda1 104857600 52428800 52428800 50% /\n==\n" + files + "==\n/dev/sda1 104857600 52428800 52428800 50% /\n==\n" + files + "==\n");
        Assert.Equal(new FleetDiskReading("/", 100 * Gb, 50 * Gb, TempRead: true), disk);
        Assert.Empty(FleetDisk.Shortages(disk!, HostHealthThresholds.Default));
    }

    [Fact]
    public void AnotherDaemonsAnswer_CarriesAllOfIt_AndAnOlderOnesIsReadAsBefore()
    {
        var disk = new FleetDiskReading("/", 100 * Gb, 50 * Gb, 1000, 500, Temp: new FleetDiskReading("/scratch", Gb, 5, InMemory: true), TempRead: true);
        Assert.Equal(disk, FleetHostRead.DiskOf(System.Text.Json.JsonSerializer.SerializeToElement(FleetHostRead.DiskWire(disk))));
        Assert.Equal(new FleetDiskReading("/", 10, 5),
            FleetHostRead.DiskOf(System.Text.Json.JsonSerializer.SerializeToElement(new { mount = "/", totalMb = 10, freeMb = 5 })));
    }

    [Fact]
    public async Task ATemporaryFolderWithNoFilesLeft_IsSaid_WithWhatUsesTheMost()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, 1_000_000, 900_000,
            Temp: new FleetDiskReading("/scratch", 16 * Gb, 15 * Gb, 1_000_000, 9_000, InMemory: true));
        _host.Largest = FleetDisk.ParseLargest("/scratch\n990000\t/scratch\n700000\t/scratch/old `builds`\n1\t/scratch/x\n");
        using var check = Check();
        await RunAsync(check);

        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no room for new files in /scratch", said.Title);
        Assert.Contains("9,000 of 1,000,000 files can still be created. This folder is kept in memory.", said.Markdown);
        Assert.Contains("Uses the most in the temporary folder: `/scratch/old builds` (700,000 files), `/scratch/x` (1 file).", said.Markdown);
        Assert.Equal(1, _host.LargestReads);

        // The fleet view says the same.
        var alert = Assert.Single(FleetDisk.Alerts(_host.Now["runner-a"]!, HostHealthThresholds.Default));
        Assert.Equal(("disk", "error", "/scratch almost no room for new files"), (alert.Kind, alert.Level, alert.Reason));
    }

    [Fact]
    public async Task ASmallTemporaryFolderInMemory_IsNotShortForBeingSmall()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, Temp: new FleetDiskReading("/scratch", 8 * Gb, Gb, InMemory: true));
        using var check = Check();
        await RunAsync(check);
        Assert.Empty(_host.Open);
        _host.Now["runner-a"] = _host.Now["runner-a"]! with { Temp = new FleetDiskReading("/scratch", 8 * Gb, 100, InMemory: true) };
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /scratch", Assert.Single(_host.Open).Title);
    }

    [Fact]
    public async Task OneNoticePerMachine_AboutTheHomeFirst_ThenAboutWhatIsLeft()
    {
        var full = new FleetDiskReading("/scratch", 16 * Gb, 10, InMemory: true);
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 3 * Gb, Temp: full, TempRead: true);
        _host.Now["runner-b"] = new FleetDiskReading("/home", 500 * Gb, 300 * Gb);
        using var check = Check();
        await RunAsync(check, 10);
        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /", said.Title);
        Assert.Contains("3 GB of 500 GB left.", said.Markdown);
        Assert.Contains("What uses the most in the home folder is not known.", said.Markdown);
        Assert.Contains("Also almost no space left in /scratch: 10 MB of 16 GB left.", said.Markdown);

        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, Temp: full, TempRead: true);
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /scratch", Assert.Single(_host.Open).Title);

        // A machine that left the fleet takes its notice with it.
        _host.Now.Remove("runner-a");
        await RunAsync(check, 1);
        Assert.Empty(_host.Open);
    }

    [Fact]
    public async Task ANoticeThatCouldNotBeShown_IsTriedAgain_WithoutReadingTheFoldersAgain()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb);
        _host.Refuses = true;
        using var check = Check();
        await RunAsync(check);
        Assert.Empty(_host.Open);
        _host.Refuses = false;
        await RunAsync(check, 1);
        Assert.Single(_host.Open);
        Assert.Equal(1, _host.LargestReads);
    }

    [Fact]
    public async Task WhatTheUserHasRead_HidesNothingElse()
    {
        _host.Now["runner-a"] = TempFull();
        using var check = Check();
        await RunAsync(check);
        Assert.True(check.TryAnswer(FleetOveruse.WindowOwner, Assert.Single(_host.Open).Id, null));
        await RunAsync(check, 10);
        Assert.Empty(_host.Open);

        _host.Now["runner-a"] = TempFull(homeFreeGb: 1);
        await RunAsync(check);
        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /", said.Title);
        Assert.DoesNotContain("/scratch", said.Markdown);
        Assert.True(check.TryAnswer(FleetOveruse.WindowOwner, said.Id, FleetDiskNotices.LeaveChoice));

        // The home has room again and runs short once more: said again. The temporary folder never had room: still read.
        _host.Now["runner-a"] = TempFull();
        await RunAsync(check);
        Assert.Empty(_host.Open);
        _host.Now["runner-a"] = TempFull(homeFreeGb: 1);
        await RunAsync(check);
        Assert.DoesNotContain("/scratch", Assert.Single(_host.Open).Markdown);
    }

    [Fact]
    public async Task ANoticeThatIsUp_AlsoSaysWhatRunsShortLater()
    {
        _host.Now["runner-a"] = TempFull();
        using var check = Check();
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /scratch", Assert.Single(_host.Open).Title);
        _host.Now["runner-a"] = TempFull(homeFreeGb: 1);
        _host.Refuses = true;
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /scratch", Assert.Single(_host.Open).Title);
        _host.Refuses = false;
        await RunAsync(check, 1);
        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /", said.Title);
        Assert.Contains("Also almost no space left in /scratch", said.Markdown);
    }

    private static readonly FleetFixer MakeRoom = new("make-room", [], TimeSpan.FromMinutes(30));

    [Fact]
    public async Task AFixer_GetsTheFindingFirst_AndTheUserIsToldOfWhatItWasNotToldOf()
    {
        _host.Setting = () => (MakeRoom, null);
        _host.Largest = [("/home/me/old \"builds\"\n", 4096)];
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb, TempRead: true);
        using var check = Check();
        await RunAsync(check);
        Assert.Empty(_host.Open);
        using (var finding = System.Text.Json.JsonDocument.Parse(Assert.Single(_host.Findings)))
        {
            var root = finding.RootElement;
            Assert.Equal("runner-a", root.GetProperty("machine").GetString());
            var what = Assert.Single(root.GetProperty("shortOf").EnumerateArray());
            Assert.Equal(("/", "space", 1024L, "MB"), (what.GetProperty("folder").GetString(), what.GetProperty("what").GetString(),
                what.GetProperty("free").GetInt64(), what.GetProperty("unit").GetString()));
            Assert.Equal("/home/me/old \"builds\"\n", Assert.Single(root.GetProperty("largest").EnumerateArray()).GetProperty("path").GetString());
        }

        // The temporary folder runs short while the fixer works on the home: said at once, and of the home nothing yet.
        _host.Now["runner-a"] = TempFull(homeFreeGb: 1);
        await RunAsync(check);
        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /scratch", said.Title);
        Assert.DoesNotContain("fixer", said.Markdown);

        await RunAsync(check, 30);
        said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /", said.Title);
        Assert.Contains("The fixer you set, `make-room`, has had 30 minutes and is still running.", said.Markdown);
        Assert.Contains("Also almost no space left in /scratch", said.Markdown);
        Assert.Single(_host.Findings);
    }

    [Theory]
    [InlineData(0, 30, "has ended, and there is still not enough room.")]
    [InlineData(3, 1, "failed (exit code 3).")]
    public async Task WhatBecameOfTheFixer_IsSaid(int exitCode, int minutes, string outcome)
    {
        _host.Setting = () => (MakeRoom, null);
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb);
        using var check = Check();
        await RunAsync(check);
        _host.Call.SetResult(exitCode);
        await RunAsync(check, minutes);
        Assert.Contains("The fixer you set, `make-room`, " + outcome, Assert.Single(_host.Open).Markdown);
    }

    [Fact]
    public async Task AMachineThatFallsSilentWhileTheFixerWorks_IsSaidAllTheSame()
    {
        _host.Setting = () => (MakeRoom, null);
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb);
        using var check = Check();
        await RunAsync(check);
        _host.Now["runner-a"] = null;
        await RunAsync(check, 29);
        Assert.Empty(_host.Open);
        await RunAsync(check, 1);
        Assert.Equal("runner-a: almost no space left in /", Assert.Single(_host.Open).Title);
    }

    [Fact]
    public async Task ASettingThatCannotBeUsed_NeverHidesTheDisk()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb);
        _host.Setting = () => (null, "fleet-fixer.kdl: the fixer has no command");
        using var check = Check();
        await RunAsync(check);
        Assert.Contains("The fixer you set was not used: fleet-fixer.kdl: the fixer has no command.", Assert.Single(_host.Open).Markdown);

        _host.Setting = () => throw new NotSupportedException();
        _host.Now["runner-b"] = new FleetDiskReading("/", 500 * Gb, Gb);
        await RunAsync(check);
        Assert.Equal(2, _host.Open.Count);
        Assert.Empty(_host.Findings);
    }

    [Fact]
    public async Task NothingIsSaidBeforeThreeMinutes_NorFromOneReadingAlone()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, Gb);
        using var check = Check();
        await RunAsync(check, 3);
        Assert.Empty(_host.Open);
        await RunAsync(check, 1);
        Assert.Single(_host.Open);

        _host.Now["runner-b"] = new FleetDiskReading("/", 500 * Gb, Gb);
        _host.SameReading = true;
        await RunAsync(check, 9);
        Assert.Single(_host.Open);
        _host.SameReading = false;
        await RunAsync(check, 1);
        Assert.Equal(2, _host.Open.Count);
    }

    [Fact]
    public async Task APartThatWasNotRead_IsNoRoomAgain()
    {
        var noFiles = TempFull() with { Temp = new FleetDiskReading("/scratch", 16 * Gb, 15 * Gb, 1_000_000, 9_000, InMemory: true) };
        _host.Now["runner-a"] = noFiles;
        using var check = Check();
        await RunAsync(check);
        // The number of files was not read; the temporary folder was not read.
        foreach (var part in new[] { noFiles with { Temp = noFiles.Temp! with { Files = null, FilesFree = null } }, noFiles with { Temp = null, TempRead = false } })
        {
            _host.Now["runner-a"] = part;
            await RunAsync(check);
            Assert.Equal("runner-a: almost no room for new files in /scratch", Assert.Single(_host.Open).Title);
        }
        // It was read, and is on the home's filesystem now.
        _host.Now["runner-a"] = noFiles with { Temp = null };
        await RunAsync(check, 1);
        Assert.Empty(_host.Open);
    }

    [Fact]
    public async Task Numbers_AreWrittenAsTheReaderWritesThem()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 3 * Gb + 200, 1_000_000, 9_000);
        using var check = Check("de-DE");
        await RunAsync(check);
        var said = Assert.Single(_host.Open).Markdown;
        Assert.Contains("3,2 GB of 500 GB left.", said);
        Assert.Contains("Also almost no room for new files in /: 9.000 of 1.000.000 files can still be created.", said);
    }

    [Fact]
    public async Task AnOlderDaemonsAnswer_IsUsedOnlyWhenTheMachineCannotBeReadDirectly()
    {
        FleetDiskReading old = new("/", 10, 5), full = new("/", 10, 5, TempRead: true);
        static Func<CancellationToken, Task<FleetDiskReading?>> Says(FleetDiskReading? d) => _ => Task.FromResult(d);
        static Func<CancellationToken, Task<FleetDiskReading?>> Never() => _ => throw new InvalidOperationException("read twice");
        Assert.Same(full, await FleetDisk.HeldOrDirectAsync(Says(old), Says(full), windows: false, CancellationToken.None));
        Assert.Same(old, await FleetDisk.HeldOrDirectAsync(Says(old), Says(null), windows: false, CancellationToken.None));
        Assert.Same(full, await FleetDisk.HeldOrDirectAsync(Says(null), Says(full), windows: false, CancellationToken.None));
        Assert.Same(full, await FleetDisk.HeldOrDirectAsync(Says(full), Never(), windows: false, CancellationToken.None));
        Assert.Same(old, await FleetDisk.HeldOrDirectAsync(Says(old), Never(), windows: true, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyAMachineThatAnswersNow_HasADisk()
    {
        using var alloc = new FleetAllocations(aggregates: true, inventoryPath: null, new FleetAllocationRpcTests.FakeLauncher(), time: _time,
            transportOf: s => new FleetAllocationRpcTests.FakeTransport(s.Name), startPolling: false, localName: "testbox");
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var answers = true;
        poller.ReadDisk = _ => Task.FromResult<FleetDiskReading?>(new FleetDiskReading("/", 10, 5));
        poller.Run = (_, args, _, _) => Task.FromResult(!answers ? new TmanResult(-1, "", "", TimedOut: true, StartFailed: false)
            : new TmanResult(0, args[0] == "ls" ? "{\"runs\":[],\"holds\":[]}" : """{"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384}}]}""", "", false, false));
        var host = new FleetDiskNoticesHost(alloc, null!);
        Assert.Null(Assert.Single(host.Disks()).Disk);
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal("ok", poller.Last!.State);
        Assert.NotNull(Assert.Single(host.Disks()).Disk);
        answers = false;
        _time.Advance(TimeSpan.FromMinutes(1));
        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Null(Assert.Single(host.Disks()).Disk);
    }

    [SkippableFact]
    public async Task TheScripts_ReadThisMachine()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the scripts are for a POSIX shell; du and timeout as on Linux");
        using var dir = TestTempDir.Create("disk-largest");
        await File.WriteAllBytesAsync(dir.File("dump.log"), new byte[3 << 20]);
        Directory.CreateDirectory(dir.File("sub"));
        await File.WriteAllBytesAsync(Path.Combine(dir.File("sub"), "a"), new byte[1 << 20]);
        await File.WriteAllBytesAsync(Path.Combine(dir.File("sub"), "b"), new byte[1]);
        var env = new Dictionary<string, string> { ["TMPDIR"] = dir.Path };

        var disk = FleetDisk.ParseAll(await ProcChain.RunShAsync("sh", ["-s"], FleetDisk.Script, TestTimeouts.Hang, CancellationToken.None, env));
        Assert.True(disk is { TempRead: true, TotalMb: > 0 });

        async Task<IReadOnlyList<(string Path, long Size)>> LargestAsync(string what) => FleetDisk.ParseLargest(
            await ProcChain.RunShAsync("sh", ["-s", "--", "temp", what], FleetDisk.LargestScript, TestTimeouts.Hang, CancellationToken.None, env));
        // A file that lies there itself counts, and the folder all of it is in does not.
        Assert.Equal(new[] { dir.File("dump.log"), dir.File("sub") }, (await LargestAsync("space")).Select(l => l.Path));
        Assert.Equal(new[] { (dir.File("sub"), 3L), (dir.File("dump.log"), 1L) }, await LargestAsync("files"));
        Assert.Empty(FleetDisk.ParseLargest("/scratch\n999999999999999999\t\n5\t/scratch/x\n"));
    }

    [Fact]
    public void OnlyItsOwnNotices_AreAnswered()
    {
        using var check = Check();
        Assert.False(check.TryAnswer(FleetOveruse.WindowOwner, FleetDiskNotices.QuestionId("runner-a"), null));
        Assert.Equal("beagle-disk-my-runner", FleetDiskNotices.QuestionId("My Runner"));
    }
}
