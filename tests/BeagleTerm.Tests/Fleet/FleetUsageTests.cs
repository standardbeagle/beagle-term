using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The usage history behind the dock's sparklines (<see cref="FleetUsageHistory"/>): bounded per machine,
/// bucketed per minute with gaps where no poll answered, and combined per physical host.
/// </summary>
public sealed class FleetUsageTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A tman queue report: one or two queues, with `unattributed` when <paramref name="measured"/>.</summary>
    private static TmanQueueReport Report(double cores, long mem, double booked = 0, long bookedMem = 0, bool measured = true,
        double hostCores = 8, long hostMem = 16384)
    {
        var u = measured ? FormattableString.Invariant($",\"unattributed\":{{\"cores\":{cores},\"memMb\":{mem}}}") : "";
        var json = FormattableString.Invariant($$"""
            {"schema":1,"host":{"cores":{{hostCores}},"memMb":{{hostMem}}},
             "queues":[{"name":"default","budget":{"cores":8,"memMb":16384},"booked":{"cores":{{booked}},"memMb":{{bookedMem}}},"free":{"cores":0,"memMb":0}{{u}}},
                       {"name":"agents","budget":{"cores":8,"memMb":16384,"slots":5},"booked":{"cores":0,"memMb":0,"slots":2},"free":{"cores":0,"memMb":0}{{(measured ? FormattableString.Invariant($",\"unattributed\":{{\"cores\":{cores + booked},\"memMb\":{mem + bookedMem}}}") : "")}}}]}
            """);
        return TmanJson.ParseQueue(json)!;
    }

    private static MachinePoll Ok(DateTimeOffset at, TmanQueueReport r) => new("ok", null, at, r, [], TmanCaps.From(r, false, false));

    private static FleetMachineWire Machine(string name, string host, double cores = 8, long mem = 16384) =>
        new(name, "dev", "ssh", "ok", null, null, host, "linux", "native", null, null, new FleetCostWire(cores, mem), null, [], null);

    [Fact]
    public void ASample_IsBookedPlusUnattributed_TakingTheFullestQueue()
    {
        // default: 4 booked + 2 outside = 6 of 8; agents: 0 booked + 6 outside (the host less ITS admissions) = 6.
        var s = FleetUsageSample.From(T0, Report(2, 4096, booked: 4, bookedMem: 4096))!.Value;
        Assert.Equal(6, s.Cores);
        Assert.Equal(8192, s.MemMb);
        Assert.True(s.Measured);

        // Where tman cannot measure the host (Windows), the sample is the bookings alone, and says so.
        var w = FleetUsageSample.From(T0, Report(0, 0, booked: 3, bookedMem: 1024, measured: false))!.Value;
        Assert.Equal((3d, 1024L, false), (w.Cores, w.MemMb, w.Measured));
    }

    [Fact]
    public void TheRing_IsBoundedByCountAndAge_AndRecordsEachPollOnce()
    {
        var h = new FleetUsageHistory();
        for (var i = 0; i < FleetUsageHistory.MaxSamples + 50; i++)
            Assert.True(h.Record("m", Ok(T0.AddSeconds(i), Report(1, 1024))));
        Assert.Equal(FleetUsageHistory.MaxSamples, h.Samples("m").Count);

        // The same poll seen twice (a stale report keeps its time) is one sample.
        var last = T0.AddSeconds(FleetUsageHistory.MaxSamples + 49);
        Assert.False(h.Record("m", Ok(last, Report(1, 1024))));

        // Thirty minutes later, everything older than the window is gone.
        Assert.True(h.Record("m", Ok(last + FleetUsageHistory.Window + TimeSpan.FromSeconds(1), Report(1, 1024))));
        Assert.Single(h.Samples("m"));
    }

    [Fact]
    public void APollThatDidNotAnswer_AddsNothing()
    {
        var h = new FleetUsageHistory();
        var r = Report(1, 1024);
        Assert.False(h.Record("m", new MachinePoll("stale", "did not answer in time", T0, r, [], TmanCaps.Unknown)));
        Assert.False(h.Record("m", new MachinePoll("unreachable", "x", T0, null, null, TmanCaps.Unknown)));
        Assert.False(h.Record("m", new MachinePoll("no-tman", "x", T0, null, null, TmanCaps.NoTman)));
        Assert.Empty(h.Samples("m"));
    }

    [Fact]
    public void UnevenPolls_AreBucketedPerMinute_AsThePeak_WithHonestGaps()
    {
        var h = new FleetUsageHistory();
        var now = T0.AddMinutes(29).AddSeconds(30); // the last of the 30 buckets is 10:29
        // Fast polls in minute 0 (the peak, 6 of 8 cores, counts), then nobody looking: one poll every
        // 5 minutes, and nothing at all for the last ten.
        h.Record("m", Ok(T0.AddSeconds(5), Report(2, 4096)));
        h.Record("m", Ok(T0.AddSeconds(20), Report(6, 8192)));
        h.Record("m", Ok(T0.AddSeconds(35), Report(4, 4096)));
        for (var min = 5; min <= 15; min += 5) h.Record("m", Ok(T0.AddMinutes(min).AddSeconds(1), Report(2, 2048)));
        var last = T0.AddMinutes(19).AddSeconds(50);
        h.Record("m", Ok(last, Report(8, 16384)));

        var wire = h.Wire(now, [Machine("m", "m")], [new FleetHostWire("m", 8, 16384, null, ["m"])])!;
        Assert.Equal(T0.ToUnixTimeMilliseconds(), wire.Start);
        Assert.Equal(60_000, wire.Step);
        var m = Assert.Single(wire.Machines);
        Assert.Equal(FleetUsageHistory.Buckets, m.Cpu.Count);
        Assert.Equal(75, m.Cpu[0]);   // the peak of the minute, not its last poll
        Assert.Equal(50, m.Mem[0]);
        Assert.Null(m.Cpu[1]);        // nobody asked: a gap, never an interpolated value
        Assert.Equal(25, m.Cpu[5]);
        Assert.Equal(100, m.Cpu[19]);
        Assert.All(m.Cpu.Skip(20), v => Assert.Null(v));
        Assert.Equal(((int?)100, (int?)100, (long?)last.ToUnixTimeMilliseconds()), (m.CpuNow, m.MemNow, m.NowAt));
        Assert.Null(m.BookedOnly);
    }

    [Fact]
    public void AHost_IsItsLargestMeasuredSurface_PlusTheBookingsOfTheOnesTmanCannotMeasure()
    {
        // basebox: a Windows surface (tman cannot measure it: bookings only, 4 cores) and its WSL distro
        // (measured: 6 of the VM's 16 cores, 8 GB of its 16). The host has 16 cores and 32 GB.
        var h = new FleetUsageHistory();
        h.Record("ab-win", Ok(T0.AddSeconds(1), Report(0, 0, booked: 4, bookedMem: 4096, measured: false, hostCores: 16, hostMem: 32768)));
        h.Record("ab-wsl", Ok(T0.AddSeconds(2), Report(6, 8192, hostCores: 16, hostMem: 16384)));
        var machines = new[] { Machine("ab-win", "basebox", 16, 32768), Machine("ab-wsl", "basebox", 16, 16384) };
        var host = new FleetHostWire("basebox", 16, 32768, null, ["ab-win", "ab-wsl"]);

        var wire = h.Wire(T0.AddSeconds(10), machines, [host])!;
        var hw = Assert.Single(wire.Hosts);
        Assert.Equal("basebox", hw.Name);
        Assert.Equal(63, hw.Cpu[^1]);   // (6 + 4) / 16
        Assert.Equal(38, hw.Mem[^1]);   // (8 + 4) GB / 32 GB
        Assert.Equal(((int?)63, (int?)38), (hw.CpuNow, hw.MemNow));
        Assert.Null(hw.BookedOnly);
        Assert.True(hw.Partial);        // the Windows side's unbooked load is not in it, and the host says so

        // Per surface, each against its own capacity; the Windows side says it is bookings alone.
        Assert.Equal(new int?[] { 25, 38 }, wire.Machines.Select(m => m.Cpu[^1]).ToArray());
        Assert.True(wire.Machines[0].BookedOnly);

        // Two measured surfaces of one machine see each other's load: the larger one is the host's, never the sum.
        h.Record("ab-win", Ok(T0.AddSeconds(3), Report(12, 20480, hostCores: 16, hostMem: 32768)));
        var both = h.Wire(T0.AddSeconds(10), machines, [host])!.Hosts[0];
        Assert.Equal(75, both.Cpu[^1]);
        Assert.Null(both.Partial);
    }

    [Fact]
    public void ABucketNoSurfaceAnsweredIn_StaysAGapOnTheHost_AndOverCapacityReadsAbove100()
    {
        var h = new FleetUsageHistory();
        h.Record("a", Ok(T0, Report(12, 1024)));                  // 12 of 8 cores: over
        h.Record("b", Ok(T0.AddMinutes(2), Report(1, 1024)));
        var wire = h.Wire(T0.AddMinutes(2), [Machine("a", "h"), Machine("b", "h")], [new FleetHostWire("h", 8, 16384, null, ["a", "b"])])!;
        var host = wire.Hosts[0].Cpu;
        Assert.Equal(new int?[] { 150, null, 13 }, host.Skip(27).ToArray());
    }

    [Fact]
    public void NoSamples_MeansNoUsageField()
    {
        Assert.Null(new FleetUsageHistory().Wire(T0, [Machine("a", "a")], []));
    }

    [Fact]
    public void APushCarryingAFullHourOfAWideFleet_StaysSmall()
    {
        // Twelve machines on eight hosts, every bucket filled: what one fleet.allocationChanged adds.
        var machines = Enumerable.Range(0, 12).Select(i => Machine($"machine-{i}", $"host-{i % 8}")).ToList();
        var hosts = Enumerable.Range(0, 8).Select(i => new FleetHostWire($"host-{i}", 8, 16384, null,
            machines.Where(m => m.Host == $"host-{i}").Select(m => m.Name).ToList())).ToList();
        var now = T0.AddMinutes(30);
        var h2 = new FleetUsageHistory();
        for (var s = 359; s >= 0; s--)
            foreach (var m in machines) h2.Record(m.Name, Ok(now.AddSeconds(-5 * s).AddSeconds(-1), Report(3.37 + s % 5, 9000 + s)));
        var json = JsonRpcProtocol.SerializeValue(h2.Wire(now, machines, hosts));
        Assert.True(json.Length < 8 * 1024, $"usage was {json.Length} bytes");
        Assert.DoesNotContain(".", json.Replace("machine-", "").Replace("host-", ""), StringComparison.Ordinal); // whole percents only
    }

    [Fact]
    public async Task ThePoller_ReportsEveryPoll_EvenOneThatChangedNothing()
    {
        var time = new FakeTimeProvider(T0);
        var queue = """
            {"schema":1,"host":{"cores":8,"memMb":16384},"queues":[{"name":"default","budget":{"cores":8,"memMb":16384},
             "booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":16384},"unattributed":{"cores":2,"memMb":4096}}]}
            """;
        var history = new FleetUsageHistory();
        var changed = 0;
        using var poller = new FleetMachinePoller(new FleetAllocationRpcTests.FakeTransport("m"), TimeSpan.FromSeconds(5), time)
        {
            Run = (_, args, _, _) => Task.FromResult(args[0] == "queue" ? new TmanResult(0, queue, "", false, false)
                : new TmanResult(0, args[0] == "ls" ? "{\"runs\":[]}" : "", "", false, false)),
            Polled = p => history.Record("m", p),
            Changed = () => changed++,
        };
        for (var i = 0; i < 3; i++)
        {
            await poller.PollOnceAsync(CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, changed);                 // the report never moved...
        Assert.Equal(3, history.Samples("m").Count); // ...and every poll is a sample all the same
    }
}
