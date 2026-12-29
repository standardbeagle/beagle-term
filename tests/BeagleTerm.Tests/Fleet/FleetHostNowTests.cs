using System.Globalization;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// How busy the fleet is (<see cref="FleetHostNow"/>, <see cref="FleetRunStats"/>): the whole machine now, beside a day that counts
/// the runs under way, over the machines that may take work and answer. What is not known is said, and never read as idle.
/// </summary>
public sealed class FleetHostNowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T02:00:00Z", CultureInfo.InvariantCulture);

    private const string Inventory = """
        machine "box"     { ssh "box";     role "runner"; host "box"; os "linux"; surface "wsl" }
        machine "box-win" { ssh "box-win"; role "e2e"; host "box"; os "windows"; surface "native"; host-cores 12; host-mem "64g" }
        machine "lone"    { ssh "lone"; role "runner"; host "lone"; os "linux"; surface "native" }
        machine "hub"     { ssh "hub"; role "hub"; host "hub"; os "linux"; surface "native" }
        machine "laptop"  { ssh "laptop"; role "dev"; host "laptop"; os "linux"; surface "native" }
        """;

    private static string T(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>A Linux surface whose own load is <paramref name="busy"/> cores, and what it read of its Windows side.</summary>
    private static MachinePoll Linux(int cores, double busy, string? peer = null, DateTimeOffset? at = null, params string[] runs)
    {
        var physical = peer is null ? "null" : $$"""{"name":"box","cores":12,"memMb":65536,"share":0.5,"peer":{{peer}}}""";
        var report = TmanJson.ParseQueue(FormattableString.Invariant($$"""
            {"schema":1,"host":{"cores":{{cores}},"memMb":32768,"physical":{{physical}}},
             "queues":[{"name":"default","budget":{"cores":{{cores}},"memMb":30000},"booked":{"cores":0,"memMb":0},"free":{"cores":{{cores}},"memMb":30000},
               "unattributed":{"cores":{{busy}},"memMb":2000},"measured":{"busyCores":{{busy}},"inUseMb":2000},"admittedCount":0,"waitingCount":0}]}
            """))!;
        return new MachinePoll("ok", null, at ?? Now, report, TmanJson.ParseLs("{\"runs\":[" + string.Join(",", runs) + "]}"), TmanCaps.From(report, true, false));
    }

    private static string Windows(double cores, long memMb, DateTimeOffset at, string reading = "fresh") => FormattableString.Invariant($$$"""
        {"reachable":true,"booked":{"cores":0,"memMb":0},"loadAt":"{{{T(at)}}}","reading":"{{{reading}}}",
         "measured":{"os":"windows","hostCores":{{{cores}}},"hostMemMb":{{{memMb}}},"at":"{{{T(at)}}}"}}
        """);

    private static string Live(string id, DateTimeOffset since, double? cpu, string more = "") => FormattableString.Invariant(
        $$"""{"id":"{{id}}","state":"running","queue":"default","admittedAt":"{{T(since)}}","admittedCores":4{{(cpu is { } c ? FormattableString.Invariant($",\"cpuSeconds\":{c}") : "")}}{{more}}}""");

    private static MachinePoll Gone => new("unreachable", "did not answer in time", Now, null, null, TmanCaps.Unknown);

    private static FleetRunStatsWire Stats(Dictionary<string, MachinePoll> polls, FleetRunHistory? history = null, int days = 1)
    {
        var specs = FleetInventory.Parse(Inventory, "elsewhere", "linux", isMe: _ => false).Machines;
        var hosts = FleetHostNow.Of(specs.Select(s => (s, polls.GetValueOrDefault(s.Name) ?? Gone)), Now);
        return FleetRunStats.Build((history ?? new FleetRunHistory()).Rows(), days, Now, TimeZoneInfo.Utc, hostsNow: hosts);
    }

    private static FleetRunHostStatsWire Host(FleetRunStatsWire s, string name) => Assert.Single(s.Hosts, h => h.Host == name);

    [Fact]
    public void AMachineWithOnlyWindowsWork_IsBusy_ThoughWslIsIdleAndNoRunIsCounted()
    {
        var s = Stats(new() { ["box"] = Linux(8, 0.2, Windows(9, 30000, Now.AddSeconds(-10))), ["box-win"] = Linux(12, 0) with { Queue = null } });
        var box = Host(s, "box");
        Assert.Equal(("measured", 9.0, 12.0, 0.75), (box.Busy!.State, box.Busy.Cores, box.Busy.CapacityCores, box.Busy.Share));
        Assert.Equal(Now.AddSeconds(-10).ToUnixTimeMilliseconds(), box.Busy.At);
        Assert.Equal((0, 12.0), (box.Total.Runs, box.CapacityCores));   // the machine's cores, not the 8 its WSL side was given
        Assert.Equal(0.75, s.Fleet.Busy!.Share);
    }

    [Theory]
    [InlineData("stale", 30000)]
    [InlineData("fresh", 0)]      // a tman that could not measure publishes zeros
    public void AReadingThatIsOldOrEmpty_IsUnknown_NeverAFigure(string reading, long memMb)
    {
        var peer = Windows(9, memMb, reading == "stale" ? Now.AddHours(-14) : Now, reading);
        var s = Stats(new() { ["box"] = Linux(8, 6, peer), ["lone"] = Linux(32, 16) });
        var box = Host(s, "box").Busy!;
        Assert.Equal(("unknown", (double?)null, (double?)null), (box.State, box.Cores, box.Share));
        Assert.Contains("box-win", box.Reason);
        // Neither its cores nor its use are in the fleet's figure, and it is named.
        Assert.Equal((16.0, 32.0, 0.5), (s.Fleet.Busy!.Cores, s.Fleet.Busy.CapacityCores, s.Fleet.Busy.Share));
        Assert.StartsWith("box (", s.Fleet.Busy.Reason);
    }

    [Fact]
    public void AnOldPoll_IsUnknown_AndSaysWhenItWasRead()
    {
        var at = Now - FleetPairs.StaleAfter - TimeSpan.FromSeconds(1);
        var busy = Host(Stats(new() { ["lone"] = Linux(32, 16, at: at) }), "lone").Busy!;
        Assert.Equal(("unknown", (double?)null, (long?)at.ToUnixTimeMilliseconds()), (busy.State, busy.Cores, busy.At));
    }

    [Fact]
    public void MachinesThatTakeNoWorkOrDoNotAnswer_AreNamed_AndAreNotIdleCores()
    {
        var h = new FleetRunHistory();
        h.Ingest("lone", "lone", 32, FleetRunHistoryTests.Records(FleetRunHistoryTests.Run("r", Now.AddMinutes(-30), wall: 3600, cpu: 32 * 3600)), Now);
        h.Ingest("hub", "hub", 8, FleetRunHistoryTests.Records(FleetRunHistoryTests.Run("small", Now.AddMinutes(-30), wall: 60, cpu: 60)), Now);
        h.Ingest("box", "box", 12, FleetRunHistoryTests.Records(FleetRunHistoryTests.Run("old", Now.AddHours(-10), wall: 3600, cpu: 12 * 3600)), Now);
        var s = Stats(new() { ["lone"] = Linux(32, 8), ["hub"] = Linux(8, 4), ["laptop"] = Linux(8, 0) }, h, days: 2);
        Assert.StartsWith("the hub", Host(s, "hub").LeftOut);
        Assert.StartsWith("a person's own machine", Host(s, "laptop").LeftOut);
        Assert.Equal("does not answer: did not answer in time", Host(s, "box").LeftOut);
        Assert.Null(Host(s, "lone").LeftOut);
        Assert.Equal((8.0, 32.0), (s.Fleet.Busy!.Cores, s.Fleet.Busy.CapacityCores));
        // Today is the one runner's; yesterday the box still counted, the hub on no day. Every run is counted all the same.
        Assert.Equal((32.0, 0.5), (s.Fleet.Days[1].CapacityCores, s.Fleet.Days[1].Utilisation));
        Assert.Equal(44, s.Fleet.Days[0].CapacityCores);
        Assert.Equal(3, s.Fleet.Total.Runs);
    }

    [Fact]
    public void ARunUnderWay_CountsToday_AndOnlyWhatItUsedSinceMidnight()
    {
        // Since 22:00, 16 cores throughout: half of it was yesterday.
        var s = Stats(new() { ["lone"] = Linux(32, 16, runs: Live("long", Now.AddHours(-4), 4 * 16 * 3600)) });
        var day = Assert.Single(Host(s, "lone").Days);
        Assert.Equal((16.0, 0.5, 1, 0), (day.UsedCores, day.Utilisation, day.UnderWayRuns, day.Runs));
        Assert.Equal(0.5, s.Fleet.Total.Utilisation);
    }

    [Fact]
    public void ThatRunOnceItEnded_IsSharedBetweenTheSameDays_AndNotCountedTwice()
    {
        var h = new FleetRunHistory();
        h.Ingest("lone", "lone", 32, FleetRunHistoryTests.Records(FleetRunHistoryTests.Run("long", Now, wall: 4 * 3600, cpu: 4 * 16 * 3600)), Now);
        // The last poll still lists it.
        var s = Stats(new() { ["lone"] = Linux(32, 16, runs: Live("long", Now.AddHours(-4), 4 * 16 * 3600)) }, h, days: 2);
        var days = Host(s, "lone").Days;
        Assert.Equal((0.5, 0), (days[1].Utilisation, days[1].UnderWayRuns));
        Assert.Equal(Math.Round(2 * 16 / (24 * 32.0), 4), days[0].Utilisation);
        Assert.Equal((0, 1, 64.0), (days[0].Runs, days[1].Runs, days[1].CpuHours));   // a run, and its bookings against its use, are the day's it ended in
    }

    [Fact]
    public void WhatIsNoWorkOfItsOwn_IsNotUnderWay_AndWorkTmanCannotSee_IsSaid()
    {
        var since = Now.AddHours(-1);
        var s = Stats(new()
        {
            ["lone"] = Linux(32, 1, null, null,
                Live("work", since, 3600), Live("nested", since, 3600, ",\"parentId\":\"work\""), Live("server", since, 3600, ",\"service\":true"),
                Live("agent", since, 3600, ",\"labels\":{\"kind\":\"agent\"}"),
                Live("wrapper", since, 3600), Live("inner", since, 3600, ",\"wrapperId\":\"wrapper\""),
                Live("win-ci", since, 3, ",\"hold\":true,\"labels\":{\"on\":\"peer\",\"kind\":\"ci\"}"), Live("unread", since, null)),
        });
        var day = Assert.Single(Host(s, "lone").Days);
        Assert.Equal((2, 2, 1.0), (day.UnderWayRuns, day.UnderWayUnmeasured, day.UsedCores));
    }

    [Fact]
    public void WithNoMachineToCount_TheFleetIsUnknown_NotIdle()
    {
        var s = Stats([]);
        Assert.Equal(("unknown", (double?)null), (s.Fleet.Busy!.State, s.Fleet.Busy.Share));
        Assert.Null(s.Fleet.Total.Utilisation);
    }
}
