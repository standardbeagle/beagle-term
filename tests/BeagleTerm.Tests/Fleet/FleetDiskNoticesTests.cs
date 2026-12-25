using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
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
        public IReadOnlyList<(string Machine, FleetDiskReading? Disk)> Disks() => Now.Select(d => (d.Key, d.Value)).ToList();
        public Task<IReadOnlyList<(string Folder, long Size)>> LargestAsync(string machine, DiskShortage shortage, CancellationToken ct)
        {
            LargestReads++;
            return Task.FromResult(Largest);
        }
        public bool Ask(OveruseQuestion question) { if (!Refuses) Open.Add(question); return !Refuses; }
        public void Withdraw(string ownerProcessId, string questionId) => Open.RemoveAll(q => q.Id == questionId);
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

    private FleetDiskNotices Check() => new(_host, HostHealthThresholds.Default, _time, startTimer: false);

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
            tmpfs             16777216 1048576  15728640       7% /tmp
            ==
            Filesystem      Inodes   IUsed  IFree IUse% Mounted on
            tmpfs          1048576 1038576  10000  100% /tmp
            """;
        Assert.Equal(new FleetDiskReading("/", 100 * Gb, 50 * Gb, 1_000_000, 100_000,
            Temp: new FleetDiskReading("/tmp", 16 * Gb, 15 * Gb, 1_048_576, 10_000, InMemory: true)), FleetDisk.ParseAll(output));
    }

    [Theory]
    [InlineData("/dev/sda1 0 0 0 - /")]                                                      // no limit (btrfs)
    [InlineData("/dev/disk1s1 209715200 104857600 104857600 50% 1234 5678 18% /")]            // macOS: blocks first
    [InlineData("")]
    public void FilesNobodyCounts_AreNotKnown_AndNeverShort(string files)
    {
        var disk = FleetDisk.ParseAll("/dev/sda1 104857600 52428800 52428800 50% /\n==\n" + files + "\n==\n/dev/sda1 104857600 52428800 52428800 50% /\n==\n" + files + "\n");
        Assert.Equal(new FleetDiskReading("/", 100 * Gb, 50 * Gb), disk);
        Assert.Empty(FleetDisk.Shortages(disk!, HostHealthThresholds.Default));
    }

    [Fact]
    public void AnotherDaemonsAnswer_CarriesAllOfIt_AndAnOlderOnesIsReadAsBefore()
    {
        var disk = new FleetDiskReading("/", 100 * Gb, 50 * Gb, 1000, 500, Temp: new FleetDiskReading("/tmp", Gb, 5, InMemory: true));
        Assert.Equal(disk, FleetHostRead.DiskOf(System.Text.Json.JsonSerializer.SerializeToElement(FleetHostRead.DiskWire(disk))));
        Assert.Equal(new FleetDiskReading("/", 10, 5),
            FleetHostRead.DiskOf(System.Text.Json.JsonSerializer.SerializeToElement(new { mount = "/", totalMb = 10, freeMb = 5 })));
    }

    [Fact]
    public async Task ATemporaryFolderWithNoFilesLeft_IsSaid_WithWhatUsesTheMost()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, 1_000_000, 900_000,
            Temp: new FleetDiskReading("/tmp", 16 * Gb, 15 * Gb, 1_000_000, 9_000, InMemory: true));
        _host.Largest = FleetDisk.ParseLargest("990000\t/tmp\n700000\t/tmp/old `builds`\n5\t/tmp/x\n");
        using var check = Check();
        await RunAsync(check);

        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no room for new files in /tmp", said.Title);
        Assert.Contains("Less than 1% of the files it can hold can still be created. This folder is kept in memory.", said.Markdown);
        Assert.Contains("Uses the most in the temporary folder: `/tmp/old builds` (700000 files), `/tmp/x` (5 files).", said.Markdown);
        Assert.Equal(1, _host.LargestReads);

        // The fleet view says the same.
        var alert = Assert.Single(FleetDisk.Alerts(_host.Now["runner-a"]!, HostHealthThresholds.Default));
        Assert.Equal(("disk", "error", "/tmp almost no room for new files"), (alert.Kind, alert.Level, alert.Reason));
    }

    [Fact]
    public async Task ASmallTemporaryFolderInMemory_IsNotShortForBeingSmall()
    {
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, Temp: new FleetDiskReading("/tmp", 8 * Gb, Gb, InMemory: true));
        using var check = Check();
        await RunAsync(check);
        Assert.Empty(_host.Open);
        _host.Now["runner-a"] = _host.Now["runner-a"]! with { Temp = new FleetDiskReading("/tmp", 8 * Gb, 100, InMemory: true) };
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /tmp", Assert.Single(_host.Open).Title);
    }

    [Fact]
    public async Task OneNoticePerMachine_AboutTheHomeFirst_AndTheNextOneOnlyWhenThatIsOver()
    {
        var full = new FleetDiskReading("/tmp", 16 * Gb, 10, InMemory: true);
        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 3 * Gb, Temp: full);
        _host.Now["runner-b"] = new FleetDiskReading("/home", 500 * Gb, 300 * Gb);
        using var check = Check();
        await RunAsync(check, 10);
        var said = Assert.Single(_host.Open);
        Assert.Equal("runner-a: almost no space left in /", said.Title);
        Assert.Contains("3 GB of 500 GB left.", said.Markdown);
        Assert.Contains("What uses the most in the home folder is not known.", said.Markdown);

        _host.Now["runner-a"] = new FleetDiskReading("/", 500 * Gb, 300 * Gb, Temp: full);
        await RunAsync(check);
        Assert.Equal("runner-a: almost no space left in /tmp", Assert.Single(_host.Open).Title);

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
    public void OnlyItsOwnNotices_AreAnswered()
    {
        using var check = Check();
        Assert.False(check.TryAnswer(FleetOveruse.WindowOwner, FleetDiskNotices.QuestionId("runner-a"), null));
        Assert.Equal("beagle-disk-my-runner", FleetDiskNotices.QuestionId("My Runner"));
    }
}
