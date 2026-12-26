using System.Globalization;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The live view of the fleet's builds, tests and CI (<see cref="FleetLiveRuns"/>) and the efficiency view
/// (<see cref="FleetRunStats"/>): which allocations are runs, their groups, when a wait is <c>stalled</c>,
/// and the history summed per host per day with its trend.
/// </summary>
public sealed class FleetLiveRunsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly TimeSpan Stall = TimeSpan.FromMinutes(15);

    private static FleetAllocationWire A(string id, string machine, string kind, string state, int waitedMinutes = 0,
        string source = "tman", string? queue = "default", bool service = false, Dictionary<string, string>? labels = null)
    {
        long? queued = Now.AddMinutes(-waitedMinutes - 1).ToUnixTimeMilliseconds();
        long? admitted = state == "waiting" ? null : Now.AddMinutes(-1).ToUnixTimeMilliseconds();
        if (state == "waiting") queued = Now.AddMinutes(-waitedMinutes).ToUnixTimeMilliseconds();
        return new FleetAllocationWire(id, machine, queue, kind, state, null, null, labels ?? new Dictionary<string, string> { ["kind"] = kind },
            null, "agent-" + id, null, null, 2, 2048, null, null, null, queued, admitted, null,
            Hold: false, Service: service, Exclusive: false, source);
    }

    private static string? HostOf(string machine) => machine switch
    {
        "box-win" or "box-wsl" => "box",
        "buildhost3" => "buildhost3",
        _ => null,
    };

    [Fact]
    public void Runs_AreGroupedBuildTestCiOther_AndSummedPerHost()
    {
        var (allocations, hosts) = FleetLiveRuns.Apply([
            A("b1", "buildhost3", "build", "running"),
            A("t1", "buildhost3", "test", "running"),
            A("l1", "buildhost3", "lint", "running"),
            A("e1", "box-win", "e2e", "held"),
            A("c1", "box-wsl", "ci", "running"),
            A("j1", "box-wsl", "job", "waiting", 3, labels: new() { ["kind"] = "job", ["runner"] = "box-1", ["job"] = "org/repo:build" }),
            A("o1", "box-wsl", "other", "waiting", 1),
        ], HostOf, Now, Stall);

        string? G(string id) => allocations.Single(a => a.Id == id).Group;
        Assert.Equal(["build", "test", "test", "test", "ci", "ci", "other"], new[] { "b1", "t1", "l1", "e1", "c1", "j1", "o1" }.Select(G));

        var b3 = hosts["buildhost3"];
        Assert.Equal(new FleetRunCountsWire(Build: 1, Test: 2), b3.Running);
        Assert.Equal(0, b3.Waiting.Total);
        Assert.Null(b3.OldestWaitSince);

        var box = hosts["box"];
        Assert.Equal(new FleetRunCountsWire(Test: 1, Ci: 1), box.Running);
        Assert.Equal(new FleetRunCountsWire(Ci: 1, Other: 1), box.Waiting);
        Assert.Equal(Now.AddMinutes(-3).ToUnixTimeMilliseconds(), box.OldestWaitSince);
        Assert.Null(box.Attention);
        Assert.Equal(15, box.StalledAfterMinutes);
    }

    [Fact]
    public void AgentSlots_Leases_Services_AndEndedRuns_AreNotRuns()
    {
        var (allocations, hosts) = FleetLiveRuns.Apply([
            A("agent", "buildhost3", "agent", "held", source: "beagleterm", queue: "agents"),
            A("sub", "buildhost3", "subagent", "waiting", 30, source: "beagleterm"),
            A("slot", "buildhost3", "other", "waiting", 30, queue: "agents"),
            A("lease", "buildhost3", "e2e", "held", source: "lease", queue: null),
            A("dev", "buildhost3", "other", "running", service: true),
            A("gone", "buildhost3", "build", "exited"),
        ], HostOf, Now, Stall);
        Assert.All(allocations, a => { Assert.Null(a.Group); Assert.Null(a.Attention); });
        Assert.Empty(hosts);
    }

    [Fact]
    public void WhatRunsInsideARun_IsThatRunsWork_AndIsCountedOnce()
    {
        // fleet-run -- tman gate: tman lists the fleet-run, the gate, and the gate's own dotnet test.
        var (allocations, hosts) = FleetLiveRuns.Apply([
            A("outer", "buildhost3", "test", "running"),
            A("gate", "buildhost3", "test", "running") with { TmanParentId = "outer" },
            A("dotnet", "buildhost3", "other", "running") with { TmanParentId = "gate" },
            // The same id on another machine is another run's; a parent tman no longer lists is nobody's.
            A("elsewhere", "box-wsl", "test", "running") with { TmanParentId = "outer" },
            A("orphan", "box-wsl", "test", "running") with { TmanParentId = "ended" },
            // An agent's slot is no run, so the work in it counts; and a nested run that waits is waited for.
            A("slot", "box-wsl", "agent", "held"),
            A("in-slot", "box-wsl", "build", "running") with { TmanParentId = "slot" },
            A("nested-wait", "box-wsl", "test", "waiting", 20) with { TmanParentId = "orphan" },
            // Through a service a run started; and a tman whose parents go round in a circle ends the search.
            A("server", "buildhost3", "other", "running", service: true) with { TmanParentId = "gate" },
            A("asked", "buildhost3", "test", "running") with { TmanParentId = "server" },
            A("round", "buildhost3", "other", "running", service: true) with { TmanParentId = "round" },
        ], HostOf, Now, Stall);

        Assert.Equal(["outer", "elsewhere", "orphan", "in-slot", "nested-wait"], allocations.Where(a => a.Group is not null).Select(a => a.Id));
        Assert.Equal(new FleetRunCountsWire(Test: 1), hosts["buildhost3"].Running);
        Assert.Equal(new FleetRunCountsWire(Build: 1, Test: 2), hosts["box"].Running);
        Assert.Equal("stalled", hosts["box"].Attention);
    }

    [Fact]
    public void AContainersStandingHold_IsNoRun()
    {
        var container = new Dictionary<string, string> { ["kind"] = "container", ["container"] = "app-postgres", ["holder"] = "container-holds" };
        var (allocations, hosts) = FleetLiveRuns.Apply([
            A("db", "buildhost3", "other", "held", labels: container) with { Hold = true },
            A("job", "buildhost3", "other", "held", labels: new() { ["kind"] = "job" }) with { Hold = true },
        ], HostOf, Now, Stall);
        Assert.Null(allocations.Single(a => a.Id == "db").Group);
        Assert.Equal(new FleetRunCountsWire(Other: 1), hosts["buildhost3"].Running);
    }

    [Fact]
    public void AWaitPastTheThreshold_IsStalled_OnTheRunAndItsHost()
    {
        var (allocations, hosts) = FleetLiveRuns.Apply([
            A("young", "buildhost3", "test", "waiting", 14),
            A("old", "buildhost3", "build", "waiting", 40),
            A("running", "buildhost3", "build", "running", 90),   // waited long once, runs now: not stalled
        ], HostOf, Now, Stall);
        Assert.Null(allocations.Single(a => a.Id == "young").Attention);
        Assert.Equal("stalled", allocations.Single(a => a.Id == "old").Attention);
        Assert.Null(allocations.Single(a => a.Id == "running").Attention);
        Assert.Equal("stalled", hosts["buildhost3"].Attention);
        Assert.Equal(Now.AddMinutes(-40).ToUnixTimeMilliseconds(), hosts["buildhost3"].OldestWaitSince);
    }

    [Fact]
    public void TheSnapshot_CarriesTheGroupsAndEachHostsRuns()
    {
        var snap = FleetSnapshotContractTests.Build();
        Assert.Equal("test", snap.Allocations.Single(a => a.Id == "r-test").Group);
        Assert.Null(snap.Allocations.Single(a => a.Id == "fa-gate000001").Group);
        var desk = snap.Hosts.Single(h => h.Name == "desk").Runs!;
        Assert.Equal(2, desk.Running.Total);
        Assert.Null(snap.Hosts.Single(h => h.Name == "basebox").Runs);   // only a lease there
    }

    [Fact]
    public void ARunsRepo_IsItsLabel_ElseItsProjectRootsLastSegment()
    {
        Assert.Equal("beagle-term", TmanJson.RepoOf(new Dictionary<string, string> { ["repo"] = "beagle-term" }, "/x/y"));
        Assert.Equal("dev-setup", TmanJson.RepoOf(new Dictionary<string, string>(), "/home/u/work/core/dev-setup/"));
        Assert.Equal("proj", TmanJson.RepoOf(new Dictionary<string, string>(), @"C:\src\proj"));
        Assert.Null(TmanJson.RepoOf(new Dictionary<string, string>(), null));
        Assert.Null(TmanJson.RepoOf(new Dictionary<string, string> { ["agentkind"] = "claude" }, "/home/u"));
        Assert.Null(TmanJson.RepoOf(new Dictionary<string, string> { ["kind"] = "agent", ["owner"] = "beagleterm" }, "/home/u"));   // our own hold for one
        Assert.False(TmanJson.NamesRepo(new Dictionary<string, string> { ["repo"] = "" }));
    }

    // ---- the efficiency view ---------------------------------------------------------------------------

    private static FleetRunHour Hour(string machine, string host, DateTimeOffset hour, int runs, double cpuHours, double cap,
        double waitSeconds = 0, int failures = 0)
    {
        var h = new FleetRunHour
        {
            Machine = machine, Host = host, Hour = FleetRunHistory.HourOf(hour), Runs = runs, Failures = failures,
            CpuSeconds = cpuHours * 3600, WallSeconds = runs * 60, BookedCoreSeconds = cpuHours * 7200, CapacityCores = cap,
            Waited = runs, WaitMax = waitSeconds, WaitP50 = waitSeconds, WaitP90 = waitSeconds,
        };
        h.Kinds["build"] = runs;
        h.WaitHist[FleetRunWaits.BucketOf(waitSeconds)] = runs;
        return h;
    }

    [Fact]
    public void Stats_SumEachHostsDays_InTheDaemonsZone_WithUtilisationOfItsCores()
    {
        var rows = new List<FleetRunHour>
        {
            Hour("buildhost3", "buildhost3", Now.AddDays(-1).AddHours(-2), runs: 10, cpuHours: 48, cap: 32),   // yesterday 10:00Z
            Hour("buildhost3", "buildhost3", Now.AddDays(-1).AddHours(1), runs: 5, cpuHours: 48, cap: 32),     // yesterday 13:00Z
            Hour("box-wsl", "box", Now.AddHours(-1), runs: 4, cpuHours: 6, cap: 12, waitSeconds: 600),
            Hour("box-win", "box", Now.AddHours(-1), runs: 2, cpuHours: 0, cap: 12),
        };
        var s = FleetRunStats.Build(rows, 2, Now, TimeZoneInfo.Utc);
        Assert.Equal("2026-12-03", s.From);
        Assert.Equal("2026-12-04", s.To);

        var b3 = s.Hosts.Single(h => h.Host == "buildhost3");
        Assert.Equal(["2026-12-03", "2026-12-04"], b3.Days.Select(d => d.Date));
        Assert.Equal(15, b3.Days[0].Runs);
        Assert.Equal(96, b3.Days[0].CpuHours);
        Assert.Equal(4, b3.Days[0].UsedCores);                 // 96 cpu-hours over 24 hours
        Assert.Equal(0.125, b3.Days[0].Utilisation);           // of 32 cores
        Assert.Equal(0, b3.Days[1].Runs);
        Assert.Equal(32, b3.Days[1].CapacityCores);            // an idle day still had its cores
        Assert.Equal(0, b3.Days[1].Utilisation);

        var box = s.Hosts.Single(h => h.Host == "box");
        Assert.Equal(["box-win", "box-wsl"], box.Machines);
        Assert.Equal(12, box.CapacityCores);                   // the WSL distro and Windows share the cores: not 24
        Assert.Equal(6, box.Days[1].Runs);
        Assert.Equal(0.5, box.Days[1].UsedCores);              // 6 cpu-hours over the 12 hours of today so far
        Assert.Equal(6, box.Days[1].Waited);
        Assert.Equal(600, box.Days[1].WaitP50Seconds);         // two did not wait, four waited 10 minutes: the median waited
        Assert.Equal(600, box.Days[1].WaitP90Seconds);
        Assert.Equal(600, box.Days[1].WaitMaxSeconds);

        Assert.Equal(21, s.Fleet.Total.Runs);
        Assert.Equal(44, s.Fleet.CapacityCores);
        Assert.Equal(44, s.Fleet.Days[0].CapacityCores);
        Assert.Equal(4, s.StoredHours);
    }

    [Fact]
    public void Stats_ReportCancelledRuns_InTheirOwnColumn_ApartFromRunsAndFailures()
    {
        var a = Hour("buildhost3", "buildhost3", Now.AddHours(-3), runs: 4, cpuHours: 2, cap: 32, failures: 1);
        a.Cancelled = 3;
        var b = Hour("box-wsl", "box", Now.AddHours(-2), runs: 0, cpuHours: 0, cap: 12);
        b.Cancelled = 2;
        var s = FleetRunStats.Build([a, b], 1, Now, TimeZoneInfo.Utc);

        var b3 = s.Hosts.Single(h => h.Host == "buildhost3");
        Assert.Equal(4, b3.Days[0].Runs);
        Assert.Equal(1, b3.Days[0].Failures);
        Assert.Equal(3, b3.Days[0].Cancelled);
        Assert.Equal(3, b3.Total.Cancelled);
        Assert.Equal(2, s.Hosts.Single(h => h.Host == "box").Total.Cancelled);
        Assert.Equal(5, s.Fleet.Total.Cancelled);
        Assert.Equal(1, s.Fleet.Total.Failures);
        Assert.Equal(4, s.Fleet.Total.Runs);
    }

    [Fact]
    public void TheTrend_IsMoreEfficient_WhenMoreWorkIsDoneAtTheSameWait()
    {
        var rows = new List<FleetRunHour>();
        for (var d = 1; d <= 6; d++)
            rows.Add(Hour("buildhost3", "buildhost3", Now.AddDays(-d), runs: d <= 3 ? 40 : 20, cpuHours: 10, cap: 32, waitSeconds: 30));
        var s = FleetRunStats.Build(rows, 7, Now, TimeZoneInfo.Utc);
        Assert.Equal("more-efficient", s.Trend.Verdict);
        Assert.Equal(3, s.Trend.WindowDays);
        Assert.Equal(20, s.Trend.RunsPerDayBefore);
        Assert.Equal(40, s.Trend.RunsPerDayRecent);

        var worse = rows.Select(r => r.Copy()).ToList();
        foreach (var r in worse.Where(r => r.Runs == 40))
        {
            r.Runs = 10;
            Array.Clear(r.WaitHist);
            r.WaitHist[FleetRunWaits.BucketOf(3000)] = 10;
            r.WaitMax = 3000;
        }
        Assert.Equal("less-efficient", FleetRunStats.Build(worse, 7, Now, TimeZoneInfo.Utc).Trend.Verdict);
    }

    // Before: 20 runs a day that waited, and 300 holds counted as runs without a wait. Recent: 40 runs a day that waited as long.
    private static List<FleetRunHour> HoldsCountedBefore(bool holdsLeftOut)
    {
        var rows = new List<FleetRunHour>();
        for (var d = 1; d <= 6; d++)
        {
            var h = Hour("buildhost3", "buildhost3", Now.AddDays(-d), runs: d <= 3 ? 40 : 20, cpuHours: 10, cap: 32, waitSeconds: 600);
            h.HoldsLeftOut = d <= 3 || holdsLeftOut;
            if (d > 3)
            {
                h.Runs += 300;
                h.Waited += 300;
                h.Kinds["other"] = 300;
                h.WaitHist[0] += 300;
            }
            rows.Add(h);
        }
        return rows;
    }

    [Fact]
    public void TheTrend_GivesNoVerdict_WhenItHangsOnHoldsThatOlderHoursCountedAsRuns()
    {
        Assert.Equal("not-comparable", FleetRunStats.Build(HoldsCountedBefore(holdsLeftOut: false), 7, Now, TimeZoneInfo.Utc).Trend.Verdict);
        // The same figures from hours that left holds out are real runs: less work and longer waits.
        Assert.Equal("less-efficient", FleetRunStats.Build(HoldsCountedBefore(holdsLeftOut: true), 7, Now, TimeZoneInfo.Utc).Trend.Verdict);
    }

    [Fact]
    public void TheTrend_KeepsItsVerdict_WhenPossibleHoldsDoNotChangeIt()
    {
        var rows = new List<FleetRunHour>();
        for (var d = 1; d <= 6; d++)
        {
            var h = Hour("buildhost3", "buildhost3", Now.AddDays(-d), runs: d <= 3 ? 40 : 20, cpuHours: 10, cap: 32);
            h.Runs += 2;
            h.Kinds["other"] = 2;
            rows.Add(h);
        }
        Assert.Equal("more-efficient", FleetRunStats.Build(rows, 7, Now, TimeZoneInfo.Utc).Trend.Verdict);
    }

    [Fact]
    public void TheTrend_CountsAnOlderRunThatWaited_AsNoHold()
    {
        var rows = new List<FleetRunHour>();
        for (var d = 1; d <= 6; d++)
        {
            var h = Hour("buildhost3", "buildhost3", Now.AddDays(-d), runs: 40, cpuHours: 10, cap: 32, waitSeconds: 600);
            h.HoldsLeftOut = d <= 3;
            h.Kinds.Clear();
            h.Kinds["other"] = 40;
            rows.Add(h);
        }
        Assert.Equal("steady", FleetRunStats.Build(rows, 7, Now, TimeZoneInfo.Utc).Trend.Verdict);
    }

    [Fact]
    public void TheTrend_SaysWhenThereIsNotEnoughHistory()
    {
        var s = FleetRunStats.Build([Hour("buildhost3", "buildhost3", Now.AddDays(-1), 10, 1, 32)], 14, Now, TimeZoneInfo.Utc);
        Assert.Equal("not-enough-data", s.Trend.Verdict);
        Assert.Equal(14, s.Fleet.Days.Count);
        Assert.Equal(400, FleetRunStats.ClampDays(5000));
        Assert.Equal(1, FleetRunStats.ClampDays(0));
        Assert.Equal(14, FleetRunStats.ClampDays(null));
    }
}
