using System.Globalization;
using System.Text;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's run history (<see cref="FleetRunHistory"/>, <see cref="TmanRunRecords"/>, <see cref="FleetRunWaits"/>):
/// tman's finished runs read into an hourly rollup that counts each run once however often it is read,
/// whatever tman has pruned, and that keeps to its age bounds.
/// </summary>
public sealed class FleetRunHistoryTests
{
    internal static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-04T12:00:00Z", CultureInfo.InvariantCulture);

    /// <summary>A finished run as <c>tman ls --all --json</c> prints it.</summary>
    internal static string Run(string id, DateTimeOffset ended, string kind = "build", double wait = 0, double wall = 60, double cpu = 30,
        double cores = 2, int? exit = 0, string endReason = "exit", string queue = "default", bool service = false, string? parentId = null,
        string? extraLabels = null, string state = "exited", string? wrapperId = null, bool neverStarted = false, string? killReason = null)
    {
        var queued = ended.AddSeconds(-(wall + wait));
        var admitted = queued.AddSeconds(wait);
        string T(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var labels = $"\"kind\":\"{kind}\",\"agent\":\"a-{id}\"" + (extraLabels is null ? "" : "," + extraLabels);
        return FormattableString.Invariant($$"""
            {"id":"{{id}}","state":"{{state}}","labels":{{{labels}}},"queue":"{{queue}}","command":"dotnet","args":["test","--token=SECRET"],
             "queuedAt":"{{T(queued)}}","admittedAt":"{{T(admitted)}}","startedAt":{{(neverStarted ? "null" : $"\"{T(admitted)}\"")}},"endedAt":"{{T(ended)}}",
             "queuedSeconds":{{wait}},"wallSeconds":{{wall}},"cpuSeconds":{{cpu}},"admittedCores":{{cores}},"exitCode":{{(exit is { } x ? x.ToString(CultureInfo.InvariantCulture) : "null")}},
             "endReason":"{{endReason}}","hold":false,"service":{{(service ? "true" : "false")}},"parentId":{{(parentId is null ? "null" : $"\"{parentId}\"")}},
             "wrapperId":{{(wrapperId is null ? "null" : $"\"{wrapperId}\"")}},"killReason":{{(killReason is null ? "null" : $"\"{killReason}\"")}}}
            """);
    }

    internal static string Listing(params string[] runs) => "{\"schema\":1,\"runs\":[" + string.Join(",", runs) + "]}";

    internal static IReadOnlyList<TmanRunRecord> Records(params string[] runs) => TmanRunRecords.Parse(Listing(runs))!;

    private static FleetRunHour Only(FleetRunHistory h) => Assert.Single(h.Rows());

    // ---- reading tman's records ----------------------------------------------------------------------

    [Fact]
    public void AListing_YieldsOnlyFinishedRuns_WithTheirWaitWallAndCpu()
    {
        var records = Records(
            Run("r1", T0, wait: 12.5, wall: 100, cpu: 250, cores: 4),
            Run("live", T0, state: "running"));
        var r = Assert.Single(records);
        Assert.Equal("r1", r.Id);
        Assert.Equal(12.5, r.WaitSeconds);
        Assert.Equal(100, r.Wall);
        Assert.Equal(250, r.CpuSeconds);
        Assert.Equal(4, r.AdmittedCores);
        Assert.Equal("build", r.Kind);
    }

    [Fact]
    public void TmansOwnRecordFile_Schema2PascalCase_ReadsTheSame()
    {
        // A hold's record: no wall, no endedAt — its end is its last heartbeat, its wall started → heartbeat.
        const string file = """
            [{"Schema":2,"Id":"8ece3875dd24b819","Labels":{"agent":"wp-update:site:check","kind":"job"},"Queue":"default",
              "StartedUtc":"2026-12-04T11:00:15Z","HeartbeatUtc":"2026-12-04T11:01:21Z","QueuedUtc":"2026-12-04T11:00:15Z",
              "AdmittedUtc":"2026-12-04T11:00:16Z","QueuedSeconds":0.04,"WallSeconds":null,"CpuSeconds":0,"ExitCode":0,
              "AdmittedCores":1,"Hold":true,"Service":false,"IsNested":false,"IsFinished":true,"State":1}]
            """;
        var r = Assert.Single(TmanRunRecords.Parse(file)!);
        Assert.Equal("job", r.Kind);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T11:01:21Z", CultureInfo.InvariantCulture), r.EndedAt);
        Assert.Equal(66, r.Wall);
        Assert.Equal(0.04, r.WaitSeconds);
        Assert.True(r.Hold);
    }

    [Fact]
    public void SomethingThatIsNotAListing_IsNull()
    {
        Assert.Null(TmanRunRecords.Parse("usage: tman list [--all]"));
        Assert.Null(TmanRunRecords.Parse(""));
        Assert.Empty(TmanRunRecords.Parse("{\"schema\":1,\"runs\":[]}")!);
    }

    // ---- bookings whose work nobody measured ------------------------------------------------------------

    /// <summary>A hold as tman lists it: no wall of its own, and what its owner's process used (or nothing, when tman could not see the work).</summary>
    private static string Hold(string id, double cores, double hours, double cpu, long peakMb = 0, bool onPeer = false, bool reported = false) =>
        Run(id, T0.AddMinutes(-10), kind: "ci", wall: hours * 3600, cpu: cpu, cores: cores, extraLabels: onPeer ? "\"on\":\"peer\"" : null)
            .Replace("\"hold\":false", FormattableString.Invariant($"\"hold\":true,\"usageReported\":{(reported ? "true" : "false")},\"admittedMemMb\":4096,\"peakMemMb\":{peakMb}"));

    /// <summary>
    /// A Windows CI job is booked by a hold on the WSL queue, whose tman sees only the few seconds of the process that waits for it.
    /// Counted as use, that made a build box's bookings 62 times its CPU: a figure about what tman can see, read as waste.
    /// </summary>
    [Fact]
    public void WorkTmanCouldNotMeasure_IsBooked_ButNotHeldAgainstWhatWasUsed()
    {
        var h = new FleetRunHistory();
        h.Ingest("box", "box", 8, Records(
            Hold("win-ci", cores: 4, hours: 2, cpu: 12, peakMb: 10, onPeer: true),   // the process that waits: 10 MB
            Hold("unseen", cores: 1, hours: 1, cpu: 0),
            Hold("memory-only", cores: 1, hours: 1, cpu: 0, peakMb: 500, onPeer: true, reported: true),
            Hold("reported", cores: 2, hours: 1, cpu: 3600, peakMb: 2048, onPeer: true, reported: true),   // its caller said what the work used
            Run("t1", T0.AddMinutes(-5), kind: "test", wall: 3600, cpu: 7200, cores: 4)), T0);
        var day = FleetRunStats.Build(h.Rows(), 1, T0, TimeZoneInfo.Utc).Fleet.Total;
        Assert.Equal((5, 16.0, 10.0), (day.Runs, day.BookedCoreHours, day.UnmeasuredCoreHours));
        Assert.Equal(3, day.CpuHours);
        Assert.Equal(2, day.BookedOverUsedCores);     // (2 + 4) booked over (1 + 2) used, not 16 over 3
        Assert.Equal(2, day.BookedOverPeakMem);       // the reported hold's 4096 over 2048
        Assert.Equal(3, day.UnmeasuredRuns);
    }

    [Fact]
    public void AHostWhereNothingWasMeasured_HasNoRatio()
    {
        var h = new FleetRunHistory();
        h.Ingest("box", "box", 8, Records(Hold("win-ci", cores: 4, hours: 2, cpu: 12, onPeer: true)), T0);
        var day = FleetRunStats.Build(h.Rows(), 1, T0, TimeZoneInfo.Utc).Fleet.Total;
        Assert.Null(day.BookedOverUsedCores);
        Assert.Null(day.BookedOverPeakMem);
    }

    /// <summary>Hours counted before the split are put right by the next listing that still holds their runs, once.</summary>
    [Fact]
    public void HoursCountedBeforeTheSplit_AreSplitByTheNextReading_Once()
    {
        var h = new FleetRunHistory();
        var records = Records(Hold("win-ci", cores: 4, hours: 2, cpu: 12, onPeer: true), Run("t1", T0.AddMinutes(-5), kind: "test", wall: 3600, cpu: 7200, cores: 4));
        h.Ingest("box", "box", 8, records, T0);
        var old = h.Rows();
        foreach (var row in old) { row.CpuSeconds += 12; row.UnmeasuredCoreSeconds = 0; row.UnmeasuredRuns = 0; row.Open = row.Open!.Select(o => new FleetRunSeen(o.Id, o.Wait)).ToList(); }
        var restarted = new FleetRunHistory();
        restarted.Load(old, T0);
        for (var i = 0; i < 2; i++)
        {
            var r = restarted.Ingest("box", "box", 8, records, T0);
            Assert.Equal((0, i == 0), (r.Added, r.Changed));
            var day = FleetRunStats.Build(restarted.Rows(), 1, T0, TimeZoneInfo.Utc).Fleet.Total;
            Assert.Equal((2, 8.0, 2.0), (day.Runs, day.UnmeasuredCoreHours, day.CpuHours));
            Assert.Equal(2, day.BookedOverUsedCores);
        }
    }

    // ---- percentiles ------------------------------------------------------------------------------------

    [Fact]
    public void ExactPercentiles_AreNearestRank()
    {
        var waits = new List<double> { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        Assert.Equal(5, FleetRunWaits.Percentile(waits, 50));
        Assert.Equal(9, FleetRunWaits.Percentile(waits, 90));
        Assert.Equal(10, FleetRunWaits.Percentile(waits, 100));
        Assert.Equal(1, FleetRunWaits.Percentile(waits, 1));
        Assert.Equal(7, FleetRunWaits.Percentile([7], 90));
        Assert.Equal(0, FleetRunWaits.Percentile([], 50));
    }

    [Fact]
    public void HistogramPercentiles_LandInTheRightBucket_NeverAboveTheMax()
    {
        // Nine runs that did not wait and one that waited 40 minutes.
        var hist = new int[FleetRunWaits.Buckets];
        hist[FleetRunWaits.BucketOf(0)] += 9;
        hist[FleetRunWaits.BucketOf(2400)] += 1;
        Assert.Equal(0, FleetRunWaits.Percentile(hist, 50, 2400));
        Assert.Equal(0, FleetRunWaits.Percentile(hist, 90, 2400));
        var p95 = FleetRunWaits.Percentile(hist, 95, 2400);
        Assert.InRange(p95, 1800, 2400);                 // the 30m-1h bucket, capped at the 40m seen
        Assert.Equal(0, FleetRunWaits.Percentile(new int[FleetRunWaits.Buckets], 50, 0));

        // Spread evenly in one bucket: interpolated across it.
        var even = new int[FleetRunWaits.Buckets];
        even[FleetRunWaits.BucketOf(400)] = 10;          // 300-600s
        Assert.Equal(450, FleetRunWaits.Percentile(even, 50, 600));
        Assert.Equal(570, FleetRunWaits.Percentile(even, 90, 600));
    }

    // ---- the rollup ----------------------------------------------------------------------------------

    [Fact]
    public void AContainersStandingHold_IsNotCounted_WhenItEnds()
    {
        const string file = """
            [{"Schema":2,"Id":"db1","Labels":{"agent":"container:app-postgres","container":"app-postgres","holder":"container-holds","kind":"container"},
              "Queue":"default","StartedUtc":"2026-12-01T11:00:15Z","HeartbeatUtc":"2026-12-04T11:01:21Z","QueuedUtc":"2026-12-01T11:00:15Z",
              "AdmittedUtc":"2026-12-01T11:00:16Z","QueuedSeconds":0,"CpuSeconds":0,"ExitCode":0,"AdmittedCores":1,"Hold":true,"Service":false,
              "IsNested":false,"IsFinished":true,"State":1}]
            """;
        var h = new FleetRunHistory();
        Assert.Equal(0, h.Ingest("buildhost3", "buildhost3", 32, TmanRunRecords.Parse(file)!, T0).Added);
        Assert.Empty(h.Rows());
    }

    [Fact]
    public void AnHour_SumsItsRuns_ByKindWithFailuresAndBookedVersusUsed()
    {
        var h = new FleetRunHistory();
        var hour = T0.AddMinutes(-30);
        var result = h.Ingest("buildhost3", "buildhost3", 32, Records(
            Run("b1", hour, kind: "build", wait: 0, wall: 600, cpu: 1200, cores: 4),
            Run("t1", hour.AddMinutes(5), kind: "test", wait: 300, wall: 300, cpu: 600, cores: 2, exit: 1),
            Run("c1", hour.AddMinutes(10), kind: "ci", wait: 60, wall: 100, cpu: 50, cores: 1),
            Run("j1", hour.AddMinutes(11), kind: "job", extraLabels: "\"runner\":\"buildhost3-1\",\"job\":\"build\""),
            Run("k1", hour.AddMinutes(12), kind: "lint", endReason: "max-time", exit: 0)), T0);
        Assert.Equal(5, result.Added);
        var row = Only(h);
        Assert.Equal(FleetRunHistory.HourOf(hour), row.Hour);
        Assert.Equal(5, row.Runs);
        Assert.Equal(new Dictionary<string, int> { ["build"] = 1, ["test"] = 1, ["ci"] = 2, ["lint"] = 1 }, row.Kinds);
        // t1's exit 1 is the code's verdict, a success for the fleet; k1's max-time is the fleet's fault
        Assert.Equal(1, row.Failures);
        Assert.Equal(1, row.Verdicts);
        Assert.Equal(1, row.InfraFailures);
        Assert.Equal(new Dictionary<string, int> { ["limit-max-time"] = 1 }, row.InfraCauses);
        Assert.Equal(3, row.Passed);
        Assert.Equal(1, row.OutcomeVersion);
        Assert.Equal(1200 + 600 + 50 + 30 + 30, row.CpuSeconds);
        Assert.Equal(600 * 4 + 300 * 2 + 100 * 1 + 60 * 2 + 60 * 2, row.BookedCoreSeconds);
        Assert.Equal(32, row.CapacityCores);
        Assert.Equal(5, row.Waited);
        Assert.Equal(0, row.WaitP50);                       // waits 0, 0, 0, 60, 300 → nearest rank 3 = 0
        Assert.Equal(300, row.WaitP90);
        Assert.Equal(300, row.WaitMax);
    }

    [Fact]
    public void AgentSlots_Services_TheAgentsQueue_AndNestedRuns_AreNotWork()
    {
        var h = new FleetRunHistory();
        var result = h.Ingest("hub", "hub", 8, Records(
            Run("agent", T0.AddMinutes(-5), kind: "agent"),
            Run("sub", T0.AddMinutes(-5), kind: "subagent"),
            Run("slot", T0.AddMinutes(-5), kind: "other", queue: "agents"),
            Run("dev", T0.AddMinutes(-5), service: true),
            Run("inner", T0.AddMinutes(-5), parentId: "outer"),
            Run("work", T0.AddMinutes(-5))), T0);
        Assert.Equal(1, result.Added);
        Assert.Equal(1, Only(h).Runs);
    }

    // ---- cancelled runs and wrapped runs -------------------------------------------------------------

    [Fact]
    public void ARunCancelledWhileQueued_IsCountedApart_NotAsAFailureOrARun()
    {
        var h = new FleetRunHistory();
        var at = T0.AddMinutes(-20);
        var result = h.Ingest("buildhost3", "buildhost3", 32, Records(
            Run("work", at, kind: "test", wait: 30, cpu: 100),
            // tman 0.23: withdrawn by fleet-run while it waited
            Run("moved", at.AddMinutes(1), kind: "test", wait: 600, cpu: 0, exit: null, endReason: "cancelled", neverStarted: true),
            // an older tman: "runner died while queued" reads killed, with no child and no exit code
            Run("died", at.AddMinutes(2), kind: "build", wait: 900, cpu: 0, exit: null, endReason: "killed", neverStarted: true),
            // a run whose child started and was killed by nobody it names proves nothing either way
            Run("killed", at.AddMinutes(3), kind: "build", cpu: 10, exit: null, endReason: "killed")), T0);

        Assert.Equal(2, result.Added);
        Assert.Equal(2, result.Cancelled);
        Assert.True(result.Changed);
        var row = Only(h);
        Assert.Equal(2, row.Runs);
        Assert.Equal(2, row.Cancelled);
        Assert.Equal(0, row.Failures);
        Assert.Equal(1, row.Unknown);                       // "killed"
        Assert.Equal(2, row.CancelledByOwner);              // neither names who ended it
        Assert.Equal(new Dictionary<string, int> { ["test"] = 1, ["build"] = 1 }, row.Kinds);
        Assert.Equal(2, row.Waited);                        // the cancelled runs' waits are not the queue's answer to work
        Assert.Equal(30, row.WaitMax);

        // read again: nothing counted twice
        var again = h.Ingest("buildhost3", "buildhost3", 32, Records(
            Run("moved", at.AddMinutes(1), exit: null, endReason: "cancelled", neverStarted: true)), T0.AddMinutes(10));
        Assert.Equal(0, again.Cancelled);
        Assert.Equal(1, again.AlreadyCounted);
        Assert.Equal(2, Only(h).Cancelled);
    }

    [Fact]
    public void AnHourOfOnlyCancelledRuns_IsKept_SoTheyAreNotCountedAgain()
    {
        var h = new FleetRunHistory();
        var listing = Records(Run("moved", T0.AddMinutes(-5), exit: null, endReason: "cancelled", neverStarted: true));
        Assert.Equal(1, h.Ingest("hub", "hub", 8, listing, T0).Cancelled);
        var row = Only(h);
        Assert.Equal(0, row.Runs);
        Assert.Equal(1, row.Cancelled);
        Assert.Equal(0, h.Ingest("hub", "hub", 8, listing, T0.AddMinutes(10)).Cancelled);
    }

    [Fact]
    public void AWrapperNamedByItsInnerRun_IsNotCounted_TheInnerRunIs()
    {
        var h = new FleetRunHistory();
        var at = T0.AddMinutes(-20);
        // five's ./test: the wrapper "test" books nothing and starts "test-run" un-nested, which names it.
        // Both reported failing tests; one piece of work is one verdict, and a verdict is not a fleet failure.
        var listing = Records(
            Run("wrapper", at.AddMinutes(2), kind: "test", wait: 0, wall: 400, cpu: 900, cores: 0, exit: 1),
            Run("inner", at, kind: "test", wait: 120, wall: 280, cpu: 880, cores: 4, exit: 1, wrapperId: "wrapper"));
        var result = h.Ingest("buildhost3", "buildhost3", 32, listing, T0);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Wrapped);
        var row = Only(h);
        Assert.Equal(1, row.Runs);
        Assert.Equal(0, row.Failures);
        Assert.Equal(1, row.Verdicts);
        Assert.Equal(880, row.CpuSeconds);
        Assert.Equal(120, row.WaitMax);

        // tman pruned the inner record first (it ended first); the wrapper, read alone, is already accounted for
        var later = h.Ingest("buildhost3", "buildhost3", 32, Records(
            Run("wrapper", at.AddMinutes(2), kind: "test", exit: 1)), T0.AddHours(20));
        Assert.Equal(0, later.Added);
        Assert.Equal(1, later.AlreadyCounted);
        Assert.Equal(1, Only(h).Runs);
    }

    [Fact]
    public void AWrapperWhoseWorkIsStillRunning_WaitsForIt_AndOneThatIsNamedByNoneIsCounted()
    {
        var h = new FleetRunHistory();
        var at = T0.AddMinutes(-10);
        // the wrapper was killed while its un-nested work runs on: the live listing still names it
        var listing = TmanListingReader.Read(Listing(
            Run("wrapper", at, kind: "test", exit: null, endReason: "killed"),
            Run("inner", T0, kind: "test", state: "running", wrapperId: "wrapper"),
            Run("alone", at, kind: "build")))!;
        Assert.Equal("wrapper", Assert.Single(listing.WrappersNamedByLiveRuns));
        var first = h.Ingest("buildhost3", "buildhost3", 32, listing.Finished, T0, listing.WrappersNamedByLiveRuns);
        Assert.Equal(1, first.Added);                       // "alone"
        Assert.Equal(1, Only(h).Runs);

        // the work ended: it is counted, and the wrapper is accounted for under it
        var done = TmanListingReader.Read(Listing(
            Run("wrapper", at, kind: "test", exit: null, endReason: "killed"),
            Run("inner", T0.AddMinutes(5), kind: "test", wrapperId: "wrapper"),
            Run("alone", at, kind: "build")))!;
        var second = h.Ingest("buildhost3", "buildhost3", 32, done.Finished, T0.AddMinutes(10), done.WrappersNamedByLiveRuns);
        Assert.Equal(1, second.Added);
        Assert.Equal(1, second.Wrapped);
        Assert.Equal(2, h.Rows().Sum(r => r.Runs));
        Assert.Equal(0, h.Rows().Sum(r => r.Failures));
    }

    [Fact]
    public void ACancelledInnerRun_LeavesItsWrapperCounted()
    {
        var h = new FleetRunHistory();
        var at = T0.AddMinutes(-10);
        var result = h.Ingest("buildhost3", "buildhost3", 32, Records(
            Run("inner", at, kind: "test", exit: null, endReason: "cancelled", neverStarted: true, wrapperId: "wrapper"),
            Run("wrapper", at.AddMinutes(1), kind: "test", exit: null, endReason: "stall")), T0);
        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Cancelled);
        Assert.Equal(0, result.Wrapped);
        var row = Only(h);
        Assert.Equal(1, row.Runs);
        Assert.Equal(1, row.Failures);                      // the wrapper's limit, which tman saw
        Assert.Equal(new Dictionary<string, int> { ["limit-stall"] = 1 }, row.InfraCauses);
        Assert.Equal(1, row.Cancelled);
    }

    [Fact]
    public void ReadingTheSameRecordsAgain_CountsNothingTwice()
    {
        var h = new FleetRunHistory();
        var listing = Records(Run("r1", T0.AddMinutes(-50)), Run("r2", T0.AddMinutes(-40), cpu: 90), Run("r3", T0.AddMinutes(-10)));
        Assert.Equal(3, h.Ingest("buildhost3", "buildhost3", 32, listing, T0).Added);
        var before = h.Rows();

        var again = h.Ingest("buildhost3", "buildhost3", 32, listing, T0.AddMinutes(10));
        Assert.Equal(0, again.Added);
        Assert.Equal(3, again.AlreadyCounted);
        Assert.False(again.Changed);
        var after = h.Rows();
        Assert.Equal(before.Sum(r => r.Runs), after.Sum(r => r.Runs));
        Assert.Equal(before.Sum(r => r.CpuSeconds), after.Sum(r => r.CpuSeconds));
    }

    [Fact]
    public void RecordsTmanPruned_KeepTheirCount_AndNewOnesAreAdded()
    {
        var h = new FleetRunHistory();
        h.Ingest("buildhost3", "buildhost3", 32, Records(Run("old1", T0.AddMinutes(-50)), Run("old2", T0.AddMinutes(-45)), Run("kept", T0.AddMinutes(-20))), T0);

        // tman pruned old1 and old2; kept is listed again beside a new run.
        var result = h.Ingest("buildhost3", "buildhost3", 32, Records(Run("kept", T0.AddMinutes(-20)), Run("new", T0.AddMinutes(5))), T0.AddMinutes(10));
        Assert.Equal(1, result.Added);
        Assert.Equal(4, h.Rows().Sum(r => r.Runs));
    }

    [Fact]
    public void ARunTooOldToCount_IsNeverCounted_EvenWhenATmanKeepsItForWeeks()
    {
        var h = new FleetRunHistory();
        var ended = T0.AddHours(-2);
        Assert.Equal(1, h.Ingest("hub", "hub", 8, Records(Run("r1", ended)), T0).Added);
        Assert.NotNull(Only(h).Open);

        // Eight days later the hour has dropped its ids: the same record, still listed, is too old to count.
        var later = T0.AddDays(8);
        var result = h.Ingest("hub", "hub", 8, Records(Run("r1", ended)), later);
        Assert.Equal(0, result.Added);
        Assert.Equal(1, result.TooOld);
        var row = Only(h);
        Assert.Equal(1, row.Runs);
        Assert.Null(row.Open);
        // A record that first shows up past the window is not counted either.
        Assert.Equal(0, h.Ingest("hub", "hub", 8, Records(Run("late", T0.AddDays(-1))), later).Added);
    }

    [Fact]
    public void ARunFromABrokenClock_FarInTheFuture_IsNotCounted()
    {
        var h = new FleetRunHistory();
        Assert.Equal(0, h.Ingest("hub", "hub", 8, Records(Run("r1", T0.AddHours(3))), T0).Added);
        Assert.Equal(0, h.Count);
    }

    [Fact]
    public void ALateRun_ReopensNothing_ButJoinsItsOpenHour_AndItsPercentilesAreRecomputed()
    {
        var h = new FleetRunHistory();
        var hour = T0.AddHours(-3);
        h.Ingest("hub", "hub", 8, Records(Run("a", hour, wait: 10), Run("b", hour.AddSeconds(1), wait: 20)), T0);
        Assert.Equal(20, Only(h).WaitP90);
        // The daemon was away; the run that ended in that hour is read hours later.
        h.Ingest("hub", "hub", 8, Records(Run("c", hour.AddSeconds(2), wait: 900)), T0.AddHours(5));
        var row = Only(h);
        Assert.Equal(3, row.Runs);
        Assert.Equal(900, row.WaitP90);
        Assert.Equal(900, row.WaitMax);
        Assert.Equal(20, row.WaitP50);
    }

    [Fact]
    public void HoursPastRetention_AreDropped()
    {
        var h = new FleetRunHistory();
        h.Ingest("hub", "hub", 8, Records(Run("r1", T0.AddMinutes(-5))), T0);
        h.Maintain(T0.AddDays(399));
        Assert.Equal(1, h.Count);
        h.Maintain(T0.AddDays(401));
        Assert.Equal(0, h.Count);
    }

    [Fact]
    public void Load_KeepsTheSavedHours_AndDropsMalformedOnes()
    {
        var h = new FleetRunHistory();
        h.Ingest("hub", "hub", 8, Records(Run("r1", T0.AddMinutes(-5))), T0);
        var rows = h.Rows();
        rows.Add(new FleetRunHour { Machine = "", Hour = 1 });
        rows.Add(new FleetRunHour { Machine = "bad", Hour = 2, WaitHist = new int[3] });
        var loaded = new FleetRunHistory();
        loaded.Load(rows, T0);
        Assert.Equal(1, loaded.Count);
        // And it still knows what it counted.
        Assert.Equal(0, loaded.Ingest("hub", "hub", 8, Records(Run("r1", T0.AddMinutes(-5))), T0).Added);
    }
}

/// <summary>The run history on disk (<see cref="FleetRunHistoryFile"/>): staged, verified, bounded, and never lost to a bad read.</summary>
public sealed class FleetRunHistoryFileTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("fleet-history");
    private string _dir => _dirTemp.Path;
    private string PathOf => Path.Combine(_dir, "fleet-run-history.json");

    private static List<FleetRunHour> SomeHours()
    {
        var h = new FleetRunHistory();
        h.Ingest("buildhost3", "buildhost3", 32, FleetRunHistoryTests.Records(
            FleetRunHistoryTests.Run("r1", FleetRunHistoryTests.T0.AddMinutes(-70), wait: 5),
            FleetRunHistoryTests.Run("r2", FleetRunHistoryTests.T0.AddMinutes(-10), kind: "ci", wait: 120)), FleetRunHistoryTests.T0);
        return h.Rows();
    }

    [Fact]
    public void SavedHours_LoadBack_WithTheRunsTheyCounted()
    {
        var file = new FleetRunHistoryFile(PathOf, _ => long.MaxValue);
        var hours = SomeHours();
        Assert.True(file.Save(hours));
        Assert.False(File.Exists(FleetFiles.StagePath(PathOf)));
        var loaded = new FleetRunHistoryFile(PathOf, _ => long.MaxValue).Load();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(hours.Select(h => (h.Machine, h.Hour, h.Runs, h.WaitP90)), loaded.Select(h => (h.Machine, h.Hour, h.Runs, h.WaitP90)));
        Assert.Equal(["r1"], loaded[0].Open!.Select(o => o.Id));
        Assert.Equal(hours[1].WaitHist, loaded[1].WaitHist);
        Assert.DoesNotContain("SECRET", File.ReadAllText(PathOf), StringComparison.Ordinal);
    }

    [Fact]
    public void BelowTheFreeSpaceFloor_NothingIsWritten_AndTheOldFileStays()
    {
        Assert.True(new FleetRunHistoryFile(PathOf, _ => long.MaxValue).Save(SomeHours()));
        var before = File.ReadAllText(PathOf);
        var low = new FleetRunHistoryFile(PathOf, _ => 1);
        Assert.False(low.Save([]));
        Assert.Equal(before, File.ReadAllText(PathOf));
        Assert.False(File.Exists(FleetFiles.StagePath(PathOf)));
    }

    [Fact]
    public void AnotherDaemonsStage_IsNeitherTruncatedNorRenamedNorDeleted()
    {
        // A live upgrade: the outgoing daemon is mid-write on its stage while this one saves and loads. Every build before
        // this one staged at <file>.tmp, so that is where an outgoing daemon of the last build writes.
        Directory.CreateDirectory(_dir);
        var theirs = PathOf + ".tmp";
        File.WriteAllText(theirs, "the other daemon's half-written stage", Encoding.UTF8);
        var file = new FleetRunHistoryFile(PathOf, _ => long.MaxValue);
        Assert.True(file.Save(SomeHours()));
        Assert.Equal(2, new FleetRunHistoryFile(PathOf, _ => long.MaxValue).Load().Count);
        Assert.Equal("the other daemon's half-written stage", File.ReadAllText(theirs));
        Assert.NotEqual(theirs, FleetFiles.StagePath(PathOf));
    }

    [Fact]
    public void AFileThatCannotBeRead_IsMovedAside_NotOverwritten()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(PathOf, "{ not json", Encoding.UTF8);
        File.WriteAllText(FleetFiles.StagePath(PathOf), "left by a crash", Encoding.UTF8);
        var file = new FleetRunHistoryFile(PathOf, _ => long.MaxValue);
        Assert.Empty(file.Load());
        Assert.Equal("{ not json", File.ReadAllText(PathOf + ".unreadable"));
        Assert.False(File.Exists(PathOf));
        Assert.False(File.Exists(FleetFiles.StagePath(PathOf)));
    }

    [Fact]
    public void AFileOfAnotherVersion_IsSetAside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(PathOf, "{\"version\":99,\"hours\":[]}", Encoding.UTF8);
        Assert.Empty(new FleetRunHistoryFile(PathOf, _ => long.MaxValue).Load());
        Assert.True(File.Exists(PathOf + ".unreadable"));
    }

    public void Dispose()
    {
        _dirTemp.Dispose();
    }
}

/// <summary>Reading a machine's records (<see cref="FleetRunCollector"/>): counted once, saved, a failure said and not counted.</summary>
public sealed class FleetRunCollectorTests : IDisposable
{
    private readonly TestTempDir _dirTemp = TestTempDir.Create("fleet-collect");
    private string _dir => _dirTemp.Path;

    private sealed class Transport(string machine) : ITmanTransport
    {
        public string Machine { get; } = machine;
        public bool ViaSsh => true;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("tman", tmanArgs);
    }

    /// <summary>The machine's tman answers <paramref name="answer"/> to every listing.</summary>
    private static void Answers(FleetRunCollector c, TmanResult answer, List<string>? asked = null) =>
        c.Run = async (_, args, read, ct) =>
        {
            asked?.Add(string.Join(' ', args));
            await read(new MemoryStream(Encoding.UTF8.GetBytes(answer.Stdout)), ct);
            return answer with { Stdout = "" };
        };

    /// <summary>
    /// The busiest runner's listing passed 32 MB (12,700 records, 2026-12-21) and every one of its runs was then left out of
    /// the fleet's figures. However large the listing, every run in it is counted.
    /// </summary>
    [Fact]
    public async Task AListingOfAnySize_IsCountedWhole()
    {
        const int runs = 3600;
        var filler = "\"pad\":\"" + new string('x', 10_000) + "\"";
        var listing = FleetRunHistoryTests.Listing(Enumerable.Range(0, runs)
            .Select(i => FleetRunHistoryTests.Run("r" + i, FleetRunHistoryTests.T0.AddMinutes(-(i % 600)), extraLabels: filler)).ToArray());
        Assert.True(listing.Length > 32 * 1024 * 1024);
        using var c = new FleetRunCollector(null, new FakeTimeProvider(FleetRunHistoryTests.T0));
        Answers(c, new TmanResult(0, listing, "", false, false));
        Assert.Equal(runs, await c.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None));
        Assert.Null(Assert.Single(c.Collection()).Error);
    }

    [Fact]
    public void NoRunOfAListing_IsLeftOut_HoweverManyItHas()
    {
        const int runs = 50_010;
        var records = TmanRunRecords.Parse("{\"schema\":1,\"runs\":[" + string.Join(",", Enumerable.Range(0, runs)
            .Select(i => $"{{\"id\":\"r{i}\",\"state\":\"exited\",\"endedAt\":\"2026-12-04T11:00:00Z\"}}")) + "]}");
        Assert.Equal(runs, records!.Count);
    }

    [Fact]
    public async Task ACollection_CountsAndSaves_AndAReadAgainCountsNothing()
    {
        var time = new FakeTimeProvider(FleetRunHistoryTests.T0);
        var path = Path.Combine(_dir, "h.json");
        var asked = new List<string>();
        var listing = FleetRunHistoryTests.Listing(
            FleetRunHistoryTests.Run("r1", FleetRunHistoryTests.T0.AddMinutes(-30)),
            FleetRunHistoryTests.Run("r2", FleetRunHistoryTests.T0.AddMinutes(-20)));
        using var c = new FleetRunCollector(new FleetRunHistoryFile(path, _ => long.MaxValue), time);
        Answers(c, new TmanResult(0, listing, "", false, false), asked);
        Assert.Equal(2, await c.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None));
        Assert.Equal("ls --all --json", Assert.Single(asked));
        Assert.True(File.Exists(path));
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, await c.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None));

        // A new daemon reads the file back and knows what was counted.
        using var restarted = new FleetRunCollector(new FleetRunHistoryFile(path, _ => long.MaxValue), time);
        Answers(restarted, new TmanResult(0, listing, "", false, false));
        Assert.Equal(0, await restarted.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None));
        var stats = restarted.Stats(1, TimeZoneInfo.Utc);
        Assert.Equal(2, stats.Fleet.Total.Runs);
        var col = Assert.Single(stats.Collection);
        Assert.Null(col.Error);
        Assert.NotNull(col.CollectedAt);
    }

    [Fact]
    public async Task AMachineThatCannotList_IsSaid_AndNothingIsCounted()
    {
        var time = new FakeTimeProvider(FleetRunHistoryTests.T0);
        using var c = new FleetRunCollector(null, time);
        Answers(c, new TmanResult(2, "", "tman: unknown flag --all", false, false));
        Assert.Equal(0, await c.CollectAsync("old", "old", new Transport("old"), 8, CancellationToken.None));
        var col = Assert.Single(c.Collection());
        Assert.Equal("tman: unknown flag --all", col.Error);
        Assert.Null(col.CollectedAt);

        Answers(c, new TmanResult(0, "not json", "", false, false));
        await c.CollectAsync("old", "old", new Transport("old"), 8, CancellationToken.None);
        Assert.Equal("tman answered something that is not a run listing", Assert.Single(c.Collection()).Error);
    }

    [Fact]
    public async Task AMachineThatStoppedAnswering_OrNeverDid_IsSaidToBeBehind()
    {
        var time = new FakeTimeProvider(FleetRunHistoryTests.T0);
        using var c = new FleetRunCollector(null, time) { Expected = () => ["buildhost4", "buildhost3"] };
        Answers(c, new TmanResult(0, FleetRunHistoryTests.Listing(), "", false, false));
        await c.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None);
        Assert.Equal([("buildhost3", null), ("buildhost4", (bool?)true)], c.Collection().Select(x => (x.Machine, x.Behind)));
        time.Advance(FleetRunCollector.BehindAfter + TimeSpan.FromSeconds(1));   // no poll of it answered, so nothing was read, and no read failed
        var late = c.Collection()[0];
        Assert.Equal((true, (string?)null), (late.Behind, late.Error));
    }

    /// <summary>A run that ends hours from now is a wrong clock's. It is not counted, and the machine says so: its day was empty without a word.</summary>
    [Fact]
    public async Task RunsThatEndInTheFuture_AreSaid()
    {
        using var c = new FleetRunCollector(null, new FakeTimeProvider(FleetRunHistoryTests.T0));
        Answers(c, new TmanResult(0, FleetRunHistoryTests.Listing(
            FleetRunHistoryTests.Run("ok", FleetRunHistoryTests.T0.AddMinutes(-5)),
            FleetRunHistoryTests.Run("f1", FleetRunHistoryTests.T0.AddHours(3)),
            FleetRunHistoryTests.Run("f2", FleetRunHistoryTests.T0.AddHours(3))), "", false, false));
        Assert.Equal(1, await c.CollectAsync("buildhost3", "buildhost3", new Transport("buildhost3"), 32, CancellationToken.None));
        var col = Assert.Single(c.Collection());
        Assert.Equal("its clock is ahead: 2 runs that end in the future are not counted", col.Error);
        Assert.NotNull(col.CollectedAt);
    }

    /// <summary>A stream that gives a few bytes at a time, so a run, a name and a character each fall across two reads.</summary>
    private sealed class Dribble(byte[] bytes, int step) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(step, buffer.Length)], ct);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    public async Task AListingThatArrivesInPieces_ReadsAsTheWholeOne(int step)
    {
        var listing = "{\"schema\":1,\"host\":{\"runs\":[1,{\"id\":\"not-a-run\"}]},\"runs\":["
            + FleetRunHistoryTests.Run("r1", FleetRunHistoryTests.T0, extraLabels: "\"agent-name\":\"caf\u00e9 \ud83d\ude80\"") + ", null, "
            + FleetRunHistoryTests.Run("live", FleetRunHistoryTests.T0, state: "running", wrapperId: "w1") + ","
            + FleetRunHistoryTests.Run("r2", FleetRunHistoryTests.T0) + "],\"after\":[[]]}";
        var read = await TmanListingReader.ReadAsync(new Dribble(Encoding.UTF8.GetBytes(listing), step), CancellationToken.None);
        Assert.Equal(["r1", "r2"], read!.Finished.Select(r => r.Id));
        Assert.Equal("caf\u00e9 \ud83d\ude80", read.Finished[0].Labels["agent-name"]);
        Assert.Equal("w1", Assert.Single(read.WrappersNamedByLiveRuns));
        Assert.NotNull(await TmanListingReader.ReadAsync(new Dribble(Encoding.UTF8.GetBytes(listing + "\n  \n"), step), CancellationToken.None));
        Assert.Null(await TmanListingReader.ReadAsync(new Dribble(Encoding.UTF8.GetBytes(listing + "\ntman: panic"), step), CancellationToken.None));
        // Cut off anywhere before its end, it is not a listing: half a machine's runs are never counted as all of them.
        var cut = Encoding.UTF8.GetBytes(listing[..listing.IndexOf(",\"after\"", StringComparison.Ordinal)]);
        Assert.Null(await TmanListingReader.ReadAsync(new Dribble(cut, step), CancellationToken.None));
    }

    public void Dispose()
    {
        _dirTemp.Dispose();
    }
}
