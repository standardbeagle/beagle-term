using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The whole inventory in the snapshot (an unreachable surface shown with why, never dropped), and each
/// physical host's split between its WSL and Windows surfaces: the combined cap, each side's share, what it
/// booked, what it measurably uses — or that this is unknown and since when — and starvation.
/// </summary>
public sealed class FleetPairsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T22:00:00Z");

    private const string Inventory = """
        machine "box"     { ssh "box";     role "runner"; host "box"; os "linux"; surface "wsl"
            ci-runner { dir "~/actions-runner-org"; cores 4; mem "8g" }
            ci-runner { dir "~/actions-runner-linux"; cores 2; mem "1g" }
        }
        machine "box-win" { ssh "box-win"; role "e2e"; kind "win-e2e"; host "box"; os "windows"; surface "native"; host-cores 12; host-mem "64g"
            ci-runner { dir "C:/sb-runner"; cores 6; mem "8g" }
        }
        machine "lone"    { ssh "lone"; role "runner"; host "lone"; os "linux"; surface "native" }
        machine "ghost"   { role "dev"; host "ghost"; os "linux"; surface "native" }
        """;

    /// <summary>A WSL surface's queue report: its own load measured (unattributed), and what it read of Windows.</summary>
    private static string WslQueue(string peer) => """
        {"schema":1,"host":{"cores":12,"memMb":48174,"userReserve":{"cores":2,"memMb":8192},
          "physical":{"name":"box","cores":12,"memMb":65536,"share":0.5,"peerStore":"/mnt/c/Users/u/.tman","peer":PEER,
            "surface":{"cores":10,"memMb":48174}}},
         "queues":[
          {"name":"default","budget":{"cores":10,"memMb":38540},"booked":{"cores":4,"memMb":6144},"free":{"cores":6,"memMb":29854},
           "unattributed":{"cores":1,"memMb":6000},"admittedCount":1,"waitingCount":0},
          {"name":"agents","budget":{"cores":10,"memMb":48174,"slots":2},"booked":{"cores":0,"memMb":0,"slots":0},"free":{"cores":10,"memMb":39488,"slots":2},
           "unattributed":{"cores":1,"memMb":12000},"admittedCount":0,"waitingCount":0}]}
        """.Replace("PEER", peer, StringComparison.Ordinal);

    /// <summary>A Windows surface's report: tman there measures nothing of its own (no unattributed).</summary>
    private const string WinQueue = """
        {"schema":1,"host":{"cores":12,"memMb":65434,"userReserve":{"cores":2,"memMb":8192},
          "physical":{"name":"box","cores":12,"memMb":65536,"share":0.5,"peer":{"reachable":true,"booked":{"cores":4,"memMb":6144},
            "vmMemMb":23990,"outside":null,"loadAt":"2026-12-05T21:59:30Z","error":null},"surface":{"cores":6,"memMb":33354}}},
         "queues":[{"name":"default","budget":{"cores":6,"memMb":33354},"booked":{"cores":1,"memMb":2048},"free":{"cores":5,"memMb":31306},
           "unattributed":null,"admittedCount":1,"waitingCount":0}]}
        """;

    private const string FreshWindowsPeer =
        """{"reachable":true,"booked":{"cores":1,"memMb":2048},"vmMemMb":null,"outside":{"cores":7,"memMb":20000},"loadAt":"2026-12-05T21:59:20Z","error":null}""";

    private const string StaleWindowsPeer =
        """{"reachable":true,"booked":{"cores":1,"memMb":2048},"vmMemMb":null,"outside":null,"loadAt":"2026-12-04T19:00:00Z","error":null}""";

    private static IReadOnlyList<FleetMachineSpec> Specs() => FleetInventory.Parse(Inventory, "elsewhere", "linux", isMe: _ => false).Machines;

    private static MachinePoll Ok(string json)
    {
        var report = TmanJson.ParseQueue(json)!;
        return new MachinePoll("ok", null, Now, report, [], TmanCaps.From(report, true, false));
    }

    private static FleetSnapshotWire Snapshot(Func<FleetMachineSpec, MachinePoll> pollOf)
    {
        var machines = Specs().Select(s => (s, pollOf(s))).ToList();
        return FleetAggregator.Build(new FleetFacts("inst", Now, "elsewhere", machines, [], [], [], [], new Dictionary<string, string>()), 1);
    }

    private static MachinePoll PollFor(FleetMachineSpec s, string wslPeer) => s.Name switch
    {
        "box" => Ok(WslQueue(wslPeer)),
        "box-win" => Ok(WinQueue),
        "ghost" => FleetAllocations.Unpolled(s),
        _ => new MachinePoll("unreachable", "did not answer in time", Now, null, null, TmanCaps.Unknown),
    };

    [Fact]
    public void Inventory_ReadsHostCapacityShareAndCiRunners_AndKeepsAnEntryItCannotReach()
    {
        var specs = Specs();
        var win = specs.Single(m => m.Name == "box-win");
        Assert.Equal(((double?)12, (long?)(64 * 1024)), (win.HostCores, win.HostMemMb));
        var wsl = specs.Single(m => m.Name == "box");
        Assert.Equal(2, wsl.CiRunners.Count);
        Assert.Equal(((double?)4, (long?)8192), (wsl.CiRunners[0].Cores, wsl.CiRunners[0].MemMb));
        var ghost = specs.Single(m => m.Name == "ghost");
        Assert.Equal("none", ghost.Reach);
        Assert.Contains("no ssh or wsl target", ghost.Unreachable);
        Assert.Equal(0.25, FleetInventory.Parse("""machine "a" { ssh "a"; share "25%" }""", "x", "linux", isMe: _ => false).Machines[0].Share);
    }

    [Fact]
    public void EveryInventorySurface_IsInTheSnapshot_AnUnreachableOneMarkedWithWhy()
    {
        var snap = Snapshot(s => PollFor(s, FreshWindowsPeer));
        Assert.Equal(new[] { "box", "box-win", "ghost", "lone" }, snap.Machines.Select(m => m.Name).Order());
        var ghost = snap.Machines.Single(m => m.Name == "ghost");
        Assert.Equal("unreachable", ghost.State);
        Assert.Contains("no ssh or wsl target", ghost.Error);
        Assert.Equal("did not answer in time", snap.Machines.Single(m => m.Name == "lone").Error);
    }

    [Fact]
    public void APairedHost_IsSplitBetweenItsSides_WithTheCombinedCapEachShareBookedAndMeasured()
    {
        var snap = Snapshot(s => PollFor(s, FreshWindowsPeer));
        var host = snap.Hosts.Single(h => h.Name == "box");
        var split = host.Split!;
        Assert.Equal((12.0, 65536L, "tman"), (split.Cores!.Value, split.MemMb!.Value, split.CapSource));
        Assert.Equal(new[] { "box", "box-win" }, split.Sides.Select(s => s.Machine).ToArray());

        var wsl = split.Sides[0];
        // (12 cores − 2 reserved) × 0.5; (64g − 8g) × 0.5.
        Assert.Equal((5.0, (65536L - 8192) / 2), (wsl.ShareCap!.Cores, wsl.ShareCap.MemMb));
        Assert.Equal((4.0, 6144L), (wsl.Booked.Cores, wsl.Booked.MemMb));
        // The fullest queue's booked + unattributed is the host's whole load (FleetUsageSample): default's 4+1 cores, 6144+6000 MB.
        Assert.Equal(("measured", 5.0, 12144L), (wsl.Measured.State, wsl.Measured.Cores!.Value, wsl.Measured.MemMb!.Value));
        Assert.Equal((1.0, 6000L), (wsl.Measured.Background!.Cores, wsl.Measured.Background.MemMb));
        Assert.Equal((2, 6.0), (wsl.CiRunners!.Value, wsl.CiBooked!.Cores));
        Assert.Null(wsl.Over);

        // Windows' load comes from its WSL sibling's reading of host-load.json: outside + Windows' bookings.
        var win = split.Sides[1];
        Assert.Equal(("measured", 8.0, 22048L), (win.Measured.State, win.Measured.Cores!.Value, win.Measured.MemMb!.Value));
        Assert.Contains("host-load", win.Measured.Source);
        Assert.Equal(7.0, win.Measured.Background!.Cores);
        // 8 cores in use against a 5-core share: Windows is starving the WSL side, and the host says so.
        Assert.Equal(new[] { "cores" }, win.Over);
        Assert.True(split.Imbalanced);

        // A host with one surface has no split.
        Assert.Null(snap.Hosts.Single(h => h.Name == "lone").Split);
    }

    [Fact]
    public void AStaleWindowsReading_IsUnknownWithItsAge_NeverZero()
    {
        var snap = Snapshot(s => PollFor(s, StaleWindowsPeer));
        var win = snap.Hosts.Single(h => h.Name == "box").Split!.Sides.Single(s => s.Machine == "box-win");
        Assert.Equal("unknown", win.Measured.State);
        Assert.Null(win.Measured.Cores);
        Assert.Null(win.Measured.MemMb);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T19:00:00Z").ToUnixTimeMilliseconds(), win.Measured.At);
        Assert.Contains("too old", win.Measured.Reason);
        Assert.Null(win.Over);
        Assert.False(snap.Hosts.Single(h => h.Name == "box").Split!.Imbalanced);
        // What it booked is still shown.
        Assert.Equal(1.0, win.Booked.Cores);
    }

    [Fact]
    public void AWindowsSideWhoseSiblingIsDown_IsUnknownSayingWhy_AndAPeerStoreItCannotReadIsNamed()
    {
        var snap = Snapshot(s => s.Name == "box"
            ? new MachinePoll("unreachable", "could not be reached", Now, null, null, TmanCaps.Unknown)
            : s.Name == "box-win"
                ? Ok(WinQueue.Replace("\"reachable\":true", "\"reachable\":false").Replace("\"error\":null", "\"error\":\"runs does not exist\""))
                : PollFor(s, FreshWindowsPeer));
        var split = snap.Hosts.Single(h => h.Name == "box").Split!;
        var wsl = split.Sides.Single(s => s.Machine == "box");
        Assert.Equal(("unreachable", "unknown"), (wsl.State, wsl.Measured.State));
        Assert.Equal("could not be reached", wsl.Measured.Reason);
        var win = split.Sides.Single(s => s.Machine == "box-win");
        Assert.Equal("unknown", win.Measured.State);
        Assert.Contains("box is unreachable", win.Measured.Reason);
        Assert.Equal("runs does not exist", win.PeerError);
    }

    [Fact]
    public void APeerReadFromPeerLoadJson_IsFreshButSecondhand_WithTmansExplanation_AndNotAnError()
    {
        // The sibling's store could not be listed in time (9P over ~12.7k run records, or no \\wsl.localhost from a
        // service session), so tman read the peer-load.json the sibling writes: reachable, with an error explaining it.
        const string why = "listing the peer's runs timed out after 2s; read peer-load.json instead";
        var secondhandPeer = FreshWindowsPeer.Replace("\"error\":null", $"\"error\":\"{why}\"", StringComparison.Ordinal);
        var winSecondhand = WinQueue.Replace("\"error\":null", $"\"error\":\"{why}\"", StringComparison.Ordinal);
        Assert.NotEqual(FreshWindowsPeer, secondhandPeer);
        var snap = Snapshot(s => s.Name == "box-win" ? Ok(winSecondhand) : PollFor(s, secondhandPeer));
        var split = snap.Hosts.Single(h => h.Name == "box").Split!;

        var win = split.Sides.Single(x => x.Machine == "box-win");
        Assert.Equal(("measured", (double?)8, true), (win.Measured.State, win.Measured.Cores, win.Measured.Secondhand));
        Assert.Equal(why, win.Measured.Detail);
        Assert.Contains("secondhand", win.Measured.Source);
        // Its own peer was reachable: a note, never a peer error.
        Assert.Null(win.PeerError);
        Assert.Equal(why, win.PeerNote);
        Assert.Null(split.Sides.Single(x => x.Machine == "box").PeerError);
    }

    [Fact]
    public void TheMachinesTotal_IsEverySideSummed_WhenEachIsKnown()
    {
        var total = Snapshot(s => PollFor(s, FreshWindowsPeer)).Hosts.Single(h => h.Name == "box").Split!.Total!;
        // WSL measures itself (5 cores, 12144 MB); Windows without the VM is its peer reading (8, 22048).
        Assert.Equal(("measured", (double?)13, (long?)34192), (total.State, total.Cores, total.MemMb));
        Assert.Null(total.Missing);
    }

    [Fact]
    public void TheMachinesTotal_WithASideUnknown_IsPartial_TheKnownSum_NamingWhatIsMissing()
    {
        var total = Snapshot(s => PollFor(s, StaleWindowsPeer)).Hosts.Single(h => h.Name == "box").Split!.Total!;
        Assert.Equal(("partial", (double?)5, (long?)12144), (total.State, total.Cores, total.MemMb));
        Assert.Equal(["box-win"], total.Missing!);
        Assert.Contains("box-win unknown", total.Source);
    }

    [Fact]
    public void TheMachinesTotal_IsAWindowsSidesSystemWideReading_WhenItMeasuresItself()
    {
        // A Windows tman that reports physical.measured: its counters already hold the WSL VM, so that is the machine.
        var selfMeasured = WinQueue.Replace("\"physical\":{\"name\":\"box\",", "\"physical\":{\"name\":\"box\",\"measured\":{\"cores\":9.5,\"memMb\":40000},",
            StringComparison.Ordinal);
        Assert.NotEqual(WinQueue, selfMeasured);
        var total = Snapshot(s => s.Name == "box-win" ? Ok(selfMeasured) : PollFor(s, StaleWindowsPeer)).Hosts.Single(h => h.Name == "box").Split!.Total!;
        Assert.Equal(("measured", (double?)9.5, (long?)40000), (total.State, total.Cores, total.MemMb));
        Assert.Contains("system-wide", total.Source);
    }

    [Fact]
    public void TheMachinesTotal_WithNothingKnown_IsUnknown_NeverZero()
    {
        var down = new MachinePoll("unreachable", "could not be reached", Now, null, null, TmanCaps.Unknown);
        var total = Snapshot(s => s.Name is "box" or "box-win" ? down : PollFor(s, FreshWindowsPeer)).Hosts.Single(h => h.Name == "box").Split!.Total!;
        Assert.Equal(("unknown", (double?)null, (long?)null), (total.State, total.Cores, total.MemMb));
        Assert.Equal(["box", "box-win"], total.Missing!);
    }

    /// <summary>A Windows box whose WSL side has the machine reads "0/0": broken, or full? It says which.</summary>
    [Theory]
    [InlineData(0, 8.6, 2.4, "box has 11 of the machine's 12 cores")]
    [InlineData(0.04, 9, 1, "box has 10 of the machine's 12 cores")]
    [InlineData(0, 10, 2, "box has all 12 of the machine's cores")]
    [InlineData(0, 12, 2.4, "box has all 12 of the machine's cores")]   // booked past the hardware: never "14 of 12"
    [InlineData(6, 4, 0, null)]                    // it has cores to give
    [InlineData(0, 0, 0, null)]                    // nobody else has them: its own config says none
    public void AQueueWithNoCoresToGive_SaysWhoHasThem(double budget, double booked, double outside, string? why)
    {
        var win = WinQueue.Replace("\"booked\":{\"cores\":4,\"memMb\":6144}", FormattableString.Invariant($"\"booked\":{{\"cores\":{booked},\"memMb\":6144}}"))
            .Replace("\"outside\":null", FormattableString.Invariant($"\"outside\":{{\"cores\":{outside},\"memMb\":10}}"))
            .Replace("\"budget\":{\"cores\":6,", FormattableString.Invariant($"\"budget\":{{\"cores\":{budget},"));
        var snap = Snapshot(s => s.Name == "box-win" ? Ok(win) : PollFor(s, FreshWindowsPeer));
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(snap.Machines.Single(m => m.Name == "box-win"), JsonRpcProtocol.SerializerOptions);
        Assert.Equal(why, wire.TryGetProperty("noCoresWhy", out var w) ? w.GetString() : null);
    }

    // ---- what tman 0.26+ measures (a WSL runner and the Windows beside it, 2026-12-22) ------------------------------------

    /// <summary>
    /// A WSL runner whose bookings are far over its use: 12 cores booked — 6 of them for a Windows CI job that runs on the other
    /// side (<c>on=peer</c>) — while the distro uses 5.87 and the whole machine, by Windows' own counters, 7.92 of 8.
    /// </summary>
    private const string BookedOverUse = """
        {"schema":1,"host":{"cores":6,"memMb":15996,"userReserve":{"cores":2,"memMb":6144},
          "physical":{"name":"box","cores":8,"memMb":32768,"share":0.5,"measured":{"cores":5.87,"memMb":7451},
            "peer":{"reachable":true,"booked":{"cores":0,"memMb":0},"vmMemMb":null,"outside":{"cores":0,"memMb":0},"loadAt":"2026-12-05T21:59:20Z","reading":"fresh",
              "measured":{"os":"windows","hostCores":7.92,"hostMemMb":21968,"bookedCores":0,"bookedMemMb":0,"at":"2026-12-05T21:59:20Z","ageSeconds":20},"error":null}}},
         "queues":[{"name":"default","budget":{"cores":6,"memMb":14396},"booked":{"cores":12,"memMb":16896},"free":{"cores":-6,"memMb":-2500},
           "unattributed":{"cores":2.2,"memMb":0},"measured":{"mode":"observe","busyCores":4.87,"reserveCores":1,"inUseMb":3092,"reserveMb":0},
           "admitted":[
            {"id":"t1","name":"suite","cores":6,"memMb":3840,"labels":{"kind":"test"}},
            {"id":"c1","name":"hold","cores":6,"memMb":13056,"hold":true,"labels":{"kind":"ci","on":"peer"}}],"waiting":[]}]}
        """;

    private const string UnmeasuredWindows = """
        {"schema":1,"host":{"cores":8,"memMb":32506,"physical":{"name":"box","cores":8,"memMb":32768,"share":0.5,"measured":null,
            "peer":{"reachable":true,"booked":{"cores":12,"memMb":16896},"vmMemMb":9173,"reading":"fresh"}}},
         "queues":[{"name":"default","budget":{"cores":0,"memMb":4395},"booked":{"cores":0,"memMb":0},"free":{"cores":0,"memMb":4395},"unattributed":null,
           "measured":{"mode":"observe","busyCores":0,"reserveCores":0,"inUseMb":0,"reserveMb":0,"closed":"this host's use is not measured here"}}]}
        """;

    private static FleetHostWire MeasuredBox() =>
        Snapshot(s => s.Name switch { "box" => Ok(BookedOverUse), "box-win" => Ok(UnmeasuredWindows), _ => PollFor(s, FreshWindowsPeer) }).Hosts.Single(h => h.Name == "box");

    [Fact]
    public void ASideIsMeasuredByWhatTmanMeasured_NotByItsBookings()
    {
        var sides = MeasuredBox().Split!.Sides;
        var wsl = sides.Single(x => x.Machine == "box").Measured;
        Assert.Equal(("measured", (double?)5.87, (long?)3092), (wsl.State, wsl.Cores, wsl.MemMb));   // not 12 + 2.2 cores and 16.5 GB
        var win = sides.Single(x => x.Machine == "box-win").Measured;
        // Windows' counters hold the VM: 7.92 less the distro's 5.87, and its memory less the VM's 9173 MB. Not 0.
        Assert.Equal(("measured", 2.05, (long?)12795), (win.State, Math.Round(win.Cores!.Value, 2), win.MemMb));
    }

    [Fact]
    public void TheMachinesTotal_IsWindowsOwnCounters_WhenItsSiblingReadThem()
    {
        var total = MeasuredBox().Split!.Total!;
        Assert.Equal(("measured", (double?)7.92, (long?)21968), (total.State, total.Cores, total.MemMb));
    }

    /// <summary>Windows' counters read an hour ago are an hour old, whatever the poll that carried them says.</summary>
    [Fact]
    public void AnOldReadingOfTheWholeMachine_IsStale()
    {
        var old = BookedOverUse.Replace("\"loadAt\":\"2026-12-05T21:59:20Z\"", "\"loadAt\":\"2026-12-05T20:58:00Z\"");
        var split = Snapshot(s => s.Name switch { "box" => Ok(old), "box-win" => Ok(UnmeasuredWindows), _ => PollFor(s, FreshWindowsPeer) }).Hosts.Single(h => h.Name == "box").Split!;
        Assert.Equal(("stale", "stale"), (split.Total!.State, split.Sides.Single(x => x.Machine == "box-win").Measured.State));
    }

    [Fact]
    public void WorkBookedHereThatRunsOnTheOtherSide_IsBookedToTheOtherSide()
    {
        var snap = Snapshot(s => s.Name switch { "box" => Ok(BookedOverUse), "box-win" => Ok(UnmeasuredWindows), _ => PollFor(s, FreshWindowsPeer) });
        var sides = snap.Hosts.Single(h => h.Name == "box").Split!.Sides;
        Assert.Equal((6, 3840), (sides.Single(x => x.Machine == "box").Booked.Cores, sides.Single(x => x.Machine == "box").Booked.MemMb));
        Assert.Equal((6, 13056), (sides.Single(x => x.Machine == "box-win").Booked.Cores, sides.Single(x => x.Machine == "box-win").Booked.MemMb));
        // Said on the wire too, for whoever draws the queue: its 12 booked are 6 here and 6 for the sibling.
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(snap, JsonRpcProtocol.SerializerOptions).GetProperty("machines").EnumerateArray().ToList();
        Assert.Equal(6, wire.Single(m => m.GetProperty("name").GetString() == "box").GetProperty("queues")[0].GetProperty("forPeer").GetProperty("cores").GetDouble());
        Assert.Equal(6, wire.Single(m => m.GetProperty("name").GetString() == "box-win").GetProperty("fromPeer").GetProperty("cores").GetDouble());
    }

    [Fact]
    public void TheHostsLine_IsThatMeasureToo()
    {
        var machines = Specs().Select(s => (s, s.Name switch { "box" => Ok(BookedOverUse), "box-win" => Ok(UnmeasuredWindows), _ => PollFor(s, FreshWindowsPeer) })).ToList();
        var usage = new FleetUsageHistory();
        foreach (var (s, p) in machines) usage.Record(s.Name, p);
        var snap = FleetAggregator.Build(new FleetFacts("inst", Now, "elsewhere", machines, [], [], [], [], new Dictionary<string, string>(), Usage: usage), 1);
        var box = snap.Usage!.Hosts.Single(u => u.Name == "box");
        Assert.Equal((99, 68, null, null), (box.CpuNow, box.MemNow, box.BookedOnly, box.Partial));   // 7.92 of 8 cores, 21968 of 32506 MB: it was 178%
        Assert.Equal(98, snap.Usage.Machines.Single(u => u.Name == "box").CpuNow);                    // 5.87 of the distro's 6
    }

    /// <summary>A minute in which only some polls had Windows' reading: its peak is the largest of them all, and "now" is as old as what it says.</summary>
    [Fact]
    public void AMinuteWithAndWithoutTheWholeReading_KeepsItsPeak_AndNowIsAsOldAsItsReading()
    {
        FleetMachineSpec Spec(string n) => Specs().Single(s => s.Name == n);
        MachinePoll At(string json, int second) => Ok(json) with { PolledAt = Now.AddSeconds(second - 60) };
        var usage = new FleetUsageHistory();
        usage.Record("box", At(BookedOverUse.Replace("\"hostCores\":7.92", "\"hostCores\":2").Replace("\"busyCores\":4.87", "\"busyCores\":0.5"), 1));
        usage.Record("box", At(BookedOverUse.Replace("\"reading\":\"fresh\"", "\"reading\":\"stale\"").Replace("\"busyCores\":4.87", "\"busyCores\":5"), 10));
        usage.Record("box", At(BookedOverUse, 20));
        usage.Record("box-win", At(UnmeasuredWindows, 40));
        var machines = new[] { (Spec("box"), At(BookedOverUse, 20)), (Spec("box-win"), At(UnmeasuredWindows, 40)) };
        var box = FleetAggregator.Build(new FleetFacts("inst", Now, "elsewhere", machines, [], [], [], [], new Dictionary<string, string>(), Usage: usage), 1).Usage!.Hosts.Single();
        Assert.Equal(99, box.Cpu.Max());
        Assert.Equal((99, Now.AddSeconds(-40).ToUnixTimeMilliseconds()), (box.CpuNow, box.NowAt!.Value));

        var lone = new FleetUsageHistory();
        lone.Record("box", At(BookedOverUse.Replace("\"hostCores\":7.92", "\"hostCores\":2").Replace("\"busyCores\":4.87", "\"busyCores\":0.5"), 1));
        lone.Record("box", At(BookedOverUse.Replace("\"reading\":\"fresh\"", "\"reading\":\"stale\"").Replace("\"busyCores\":4.87", "\"busyCores\":5"), 10));
        Assert.Equal(75, FleetAggregator.Build(new FleetFacts("inst", Now, "elsewhere", machines, [], [], [], [], new Dictionary<string, string>(), Usage: lone), 1).Usage!.Hosts.Single().Cpu.Max());   // 6 of 8, not the 2 the first poll read
    }

    [Fact]
    public void AQueueWithNoSiblingInTheInventory_KeepsItsWholeBooking()
    {
        var spec = Specs().Single(s => s.Name == "box");
        var q = FleetAggregator.Build(new FleetFacts("inst", Now, "elsewhere", [(spec, Ok(BookedOverUse))], [], [], [], [], new Dictionary<string, string>()), 1).Machines.Single().Queues.Single();
        Assert.Equal((12.0, null), (q.Booked.Cores, q.ForPeer));
    }

    [Fact]
    public void AnOlderTman_WithoutTheMeasure_IsStillReadByItsBookingsAndTheLoadBesideThem()
    {
        var old = TmanJson.ParseQueue(WslQueue(FreshWindowsPeer))!;
        Assert.Equal((5.0, 12144L), (FleetUsageSample.From(Now, old)!.Value.Cores, FleetUsageSample.From(Now, old)!.Value.MemMb));
    }

    [Fact]
    public void WithoutTmansPhysicalHost_TheInventorysCapacityAndShareSplitTheHost()
    {
        var plain = """
            {"schema":1,"host":{"cores":8,"memMb":24000},"queues":[{"name":"default","budget":{"cores":8,"memMb":24000},
              "booked":{"cores":0,"memMb":0},"free":{"cores":8,"memMb":24000},"unattributed":{"cores":2,"memMb":4000}}]}
            """;
        var specs = FleetInventory.Parse("""
            machine "b"     { ssh "b"; host "b"; os "linux"; surface "wsl"; share "75%" }
            machine "b-win" { ssh "b-win"; host "b"; os "windows"; surface "native"; host-cores 8; host-mem "32g" }
            """, "x", "linux", isMe: _ => false).Machines;
        // The Windows tman measures nothing of its own (no unattributed).
        var winPlain = plain.Replace(",\"unattributed\":{\"cores\":2,\"memMb\":4000}", "", StringComparison.Ordinal);
        Assert.NotEqual(plain, winPlain);
        var split = FleetPairs.Split(specs.Select(s => (s, Ok(s.Os == "windows" ? winPlain : plain))).ToList(), null, Now)!;
        Assert.Equal((8.0, 32768L, "inventory"), (split.Cores!.Value, split.MemMb!.Value, split.CapSource));
        Assert.Equal((0.75, 6.0), (split.Sides[0].Share, split.Sides[0].ShareCap!.Cores));
        Assert.Equal((0.25, 2.0), (split.Sides[1].Share, split.Sides[1].ShareCap!.Cores));
        // The plain report has no physical peer: Windows' load cannot be read, and says so.
        Assert.Equal("unknown", split.Sides[1].Measured.State);
    }

    [Fact]
    public void ANewerTmansPeerReading_StaleOrMissing_IsUnknown_EvenWithAnOutsideFigure()
    {
        // tman after 0.10 says outright whether the reading counts (peer.reading) and carries the reading itself.
        var newer = """
            {"reachable":true,"booked":{"cores":1,"memMb":2048},"outside":{"cores":7,"memMb":20000},"reading":"stale",
             "measured":{"os":"windows","hostCores":9,"hostMemMb":30000,"bookedCores":1,"bookedMemMb":2048,"at":"2026-12-05T20:00:00Z","ageSeconds":7200}}
            """;
        var report = TmanJson.ParseQueue(WslQueue(newer))!;
        Assert.Equal(("stale", (double?)9), (report.Physical!.Peer!.Reading, report.Physical.Peer.Measured!.HostCores));
        // No loadAt in the newer shape: the reading's own time stands in for it.
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T20:00:00Z"), report.Physical.Peer.LoadAt);

        var win = Snapshot(s => PollFor(s, newer)).Hosts.Single(h => h.Name == "box").Split!.Sides.Single(x => x.Machine == "box-win");
        Assert.Equal(("unknown", (double?)null), (win.Measured.State, win.Measured.Cores));
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T20:00:00Z").ToUnixTimeMilliseconds(), win.Measured.At);
    }

    [Fact]
    public void QueueJson_ReadsThePhysicalHostAndItsPeer()
    {
        var r = TmanJson.ParseQueue(WinQueue)!;
        var p = r.Physical!;
        Assert.Equal(("box", 12.0, 65536L, 0.5), (p.Name, p.Cores!.Value, p.MemMb!.Value, p.Share!.Value));
        Assert.Equal((6.0, 33354L), (p.Surface!.Cores, p.Surface.MemMb));
        Assert.Equal((true, 4.0, (long?)23990), (p.Peer!.Reachable, p.Peer.Booked!.Cores, p.Peer.VmMemMb));
        Assert.Null(p.Peer.Outside);
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T21:59:30Z"), p.Peer.LoadAt);
        Assert.Null(TmanJson.ParseQueue("""{"queues":[]}""")!.Physical);
    }
}
