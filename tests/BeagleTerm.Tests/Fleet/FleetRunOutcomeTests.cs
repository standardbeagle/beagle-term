using BeagleTerm.Utilities;
using System.Text.Json;
using BeagleTerm.SessionServer.Fleet;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetRunHistoryTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The fleet's one outcome vocabulary (<see cref="FleetRunOutcome"/>): failing tests are a verdict — a success for the
/// fleet — and only the fleet's own faults count against it. Held to <c>tests/fixtures/run-outcome-vectors.json</c>,
/// the vectors tman and dev-setup's fleet-run are held to as well.
/// </summary>
public sealed class FleetRunOutcomeTests
{
    private static JsonElement Vectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "fixtures", "run-outcome-vectors.json"))).RootElement;
    }

    public static TheoryData<string> VectorNames()
    {
        var data = new TheoryData<string>();
        foreach (var v in Vectors().EnumerateArray()) data.Add(v.GetProperty("name").GetString()!);
        return data;
    }

    private static string? S(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void EveryVector_ClassifiesAsTheSharedRuleSays(string name)
    {
        var v = Vectors().EnumerateArray().Single(e => e.GetProperty("name").GetString() == name);
        var i = v.GetProperty("input");
        int? exit = i.TryGetProperty("exitCode", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetInt32() : null;
        var labels = i.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Object
            ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
            : null;
        var o = FleetRunOutcome.Classify(S(i, "endReason"), i.GetProperty("started").GetBoolean(), exit, S(i, "killReason"),
            i.GetProperty("hold").GetBoolean(), i.GetProperty("testwalk").GetBoolean(), labels, S(i, "exitHint"));
        Assert.Equal(S(v, "outcome"), o.Outcome);
        Assert.Equal(S(v, "cause"), o.Cause);
        Assert.Equal(S(v, "cancelledBy"), o.CancelledBy);
    }

    /// <summary>A code the program and the fleet can both end with says nothing by itself: the vectors hold both, with different results.</summary>
    [Theory]
    [InlineData(75)]
    [InlineData(124)]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(134)]
    [InlineData(137)]
    [InlineData(139)]
    public void TheVectors_HoldADisputedCode_FromTheProgram_AndFromTheFleet(int code)
    {
        var of = Vectors().EnumerateArray().Where(v => v.GetProperty("input").GetProperty("exitCode") is { ValueKind: JsonValueKind.Number } x && x.GetInt32() == code).ToList();
        Assert.Contains(of, v => S(v.GetProperty("input"), "endReason") == "exit" && S(v.GetProperty("input"), "exitHint") is null && S(v, "outcome") != RunOutcome.InfraFailed);
        Assert.Contains(of, v => S(v.GetProperty("input"), "endReason") != "exit" && S(v, "outcome") == RunOutcome.InfraFailed);
    }

    [Fact]
    public void TheVectors_CoverEveryOutcome()
    {
        var seen = Vectors().EnumerateArray().Select(v => S(v, "outcome")).ToHashSet();
        Assert.Superset(RunOutcome.Outcomes.ToHashSet(), seen!);
    }

    [Theory]
    [InlineData("/usr/local/bin/testwalk", true)]
    [InlineData("testwalk", true)]
    [InlineData(@"C:\tools\testwalk.exe", true)]
    [InlineData("/usr/bin/sh", false)]
    [InlineData("testwalk-shim", false)]
    [InlineData(null, false)]
    public void OnlyTestwalkItself_HasItsExitsReadAsVerdicts(string? command, bool expected) =>
        Assert.Equal(expected, TmanRunRecords.IsTestwalkProgram(command));

    [Fact]
    public void ATestwalkRunsExit2_IsTheHarnesss_AGenericExit2_IsTheCodes()
    {
        var tw = Run("tw", T0.AddMinutes(-5), exit: 2).Replace("\"command\":\"dotnet\"", "\"command\":\"/home/u/.local/bin/testwalk\"");
        var plain = Run("pl", T0.AddMinutes(-5), exit: 2);
        var recs = Records(tw, plain);
        Assert.Equal(new RunOutcome(RunOutcome.InfraFailed, "harness-unreadable", null), recs.Single(r => r.Id == "tw").Outcome);
        Assert.Equal(new RunOutcome(RunOutcome.FailedVerdict, "exit-2", null), recs.Single(r => r.Id == "pl").Outcome);
    }

    [Fact]
    public void AnOutcomeTmanRecorded_IsBelieved_AndOneOutsideTheVocabularyIsNot()
    {
        // tman 0.23+ decides for its own records; the facts here would say "passed"
        var told = Run("told", T0.AddMinutes(-5), exit: 0)
            .Replace("\"endReason\"", "\"outcome\":\"infra-failed\",\"outcomeCause\":\"lost\",\"endReason\"");
        var nonsense = Run("odd", T0.AddMinutes(-5), exit: 0)
            .Replace("\"endReason\"", "\"outcome\":\"Mostly Fine\",\"endReason\"");
        var cancelled = Run("can", T0.AddMinutes(-5), exit: null, endReason: "cancelled", neverStarted: true)
            .Replace("\"endReason\"", "\"outcome\":\"cancelled\",\"cancelledBy\":\"relocated\",\"outcomeCause\":\"moved\",\"endReason\"");
        var recs = Records(told, nonsense, cancelled);
        Assert.Equal(new RunOutcome(RunOutcome.InfraFailed, "lost", null), recs.Single(r => r.Id == "told").Outcome);
        Assert.Equal(RunOutcome.Passed, recs.Single(r => r.Id == "odd").Outcome.Outcome);
        Assert.Equal(new RunOutcome(RunOutcome.Cancelled, "moved", RunOutcome.ByRelocated), recs.Single(r => r.Id == "can").Outcome);
    }

    [Fact]
    public void WhatTheCallerDeclared_IsReadFromAnOlderTmansRecord()
    {
        // a record with no outcome of its own (an older tman): the label and the exit hint still decide these two ends
        var retried = Run("retry", T0.AddMinutes(-5), kind: "ci", exit: null, endReason: "queue-timeout", neverStarted: true,
            extraLabels: "\"queue-timeout\":\"retry\"");
        var last = Run("last", T0.AddMinutes(-5), kind: "ci", exit: null, endReason: "queue-timeout", neverStarted: true);
        var busy = Run("busy", T0.AddMinutes(-5), exit: 75).Replace("\"endReason\"", "\"exitHint\":\"busy\",\"endReason\"");
        var plain = Run("plain", T0.AddMinutes(-5), exit: 75);
        var recs = Records(retried, last, busy, plain);
        Assert.Equal(new RunOutcome(RunOutcome.Cancelled, "retrying", RunOutcome.ByRelocated), recs.Single(r => r.Id == "retry").Outcome);
        Assert.Equal(new RunOutcome(RunOutcome.InfraFailed, "queue-timeout", null), recs.Single(r => r.Id == "last").Outcome);
        Assert.Equal(new RunOutcome(RunOutcome.Cancelled, "busy", RunOutcome.ByOwner), recs.Single(r => r.Id == "busy").Outcome);
        Assert.Equal(new RunOutcome(RunOutcome.FailedVerdict, "exit-75", null), recs.Single(r => r.Id == "plain").Outcome);
    }

    [Fact]
    public void AnHour_CountsEachOutcome_AndOnlyFleetFaultsAsFailures()
    {
        var h = new FleetRunHistory();
        var at = T0.AddMinutes(-40);
        h.Ingest("build-x", "build-x", 32, Records(
            Run("pass", at),
            Run("red", at.AddMinutes(1), exit: 1),                                   // failing tests: the work's result
            Run("qt", at.AddMinutes(2), exit: null, endReason: "queue-timeout", neverStarted: true),
            Run("silent", at.AddMinutes(3), exit: null, endReason: "stall"),            // a limit tman saw
            Run("gone", at.AddMinutes(4), exit: null, endReason: "killed", neverStarted: true, killReason: "runner died while queued"),
            Run("moved", at.AddMinutes(5), exit: null, endReason: "killed", neverStarted: true, killReason: "killed via tman kill: fleet-run: moved to a runner"),
            Run("mine", at.AddMinutes(6), exit: 130),
            Run("crash", at.AddMinutes(7), exit: 134),                               // the work's result too
            Run("killed", at.AddMinutes(8), exit: 137)), T0);                        // by whom is not known
        var row = Assert.Single(h.Rows());
        Assert.Equal(1, row.Passed);
        Assert.Equal(2, row.Verdicts);
        Assert.Equal(2, row.InfraFailures);
        Assert.Equal(new Dictionary<string, int> { ["queue-timeout"] = 1, ["limit-stall"] = 1 }, row.InfraCauses);
        Assert.Equal(1, row.CancelledBySystem);
        Assert.Equal(1, row.Relocated);
        Assert.Equal(1, row.CancelledByOwner);
        Assert.Equal(1, row.Unknown);
        Assert.Equal(3, row.Failures);                                              // 2 infra + 1 system-cancelled
        Assert.Equal(2, row.Cancelled);                                             // never started: gone, moved
        Assert.Equal(7, row.Runs);
    }

    [Fact]
    public void InfraCauses_AreBounded_PastTheBoundAsOther()
    {
        var h = new FleetRunHistory();
        var runs = Enumerable.Range(0, FleetRunHistory.MaxCauses + 6)
            .Select(i => Run("r" + i, T0.AddMinutes(-30), exit: null, endReason: "start-failed", killReason: "x")
                .Replace("\"endReason\"", $"\"outcome\":\"infra-failed\",\"outcomeCause\":\"cause-{i}\",\"endReason\""))
            .ToArray();
        h.Ingest("build-x", "build-x", 8, Records(runs), T0);
        var row = Assert.Single(h.Rows());
        Assert.Equal(FleetRunHistory.MaxCauses, row.InfraCauses.Count);
        Assert.Equal(runs.Length, row.InfraCauses.Values.Sum());
        Assert.True(row.InfraCauses["other"] > 1);
    }

    [Fact]
    public void Stats_SplitFleetHealthFromVerdicts_AndLeaveOlderHoursUnclassified()
    {
        var h = new FleetRunHistory();
        var at = T0.AddHours(-2);
        h.Ingest("build-x", "build-x", 32, Records(
            Run("pass", at),
            Run("red", at.AddMinutes(1), exit: 1),
            Run("red2", at.AddMinutes(2), exit: 1),
            Run("qt", at.AddMinutes(3), exit: null, endReason: "queue-timeout", neverStarted: true)), T0);
        var rows = h.Rows();
        // an hour from before outcomes were recorded: its 5 failures cannot be split after the fact
        rows.Add(new FleetRunHour { Machine = "build-x", Host = "build-x", Hour = FleetRunHistory.HourOf(at.AddHours(-1)), Runs = 10, Failures = 5 });

        var s = FleetRunStats.Build(rows, 1, T0, TimeZoneInfo.Utc);
        var day = s.Fleet.Days.Single();
        Assert.Equal(1, day.Passed);
        Assert.Equal(2, day.Verdicts);
        Assert.Equal(1, day.InfraFailures);
        Assert.Equal(1, day.FleetFaults);
        Assert.Equal(0.25, day.InfraFailureRate);                                  // 1 of 4 classified runs
        Assert.Equal(10, day.UnclassifiedRuns);
        Assert.Equal(5, day.UnclassifiedFailures);
        Assert.Equal(6, day.Failures);                                              // older readers: the two together
        Assert.Equal(new Dictionary<string, int> { ["queue-timeout"] = 1 }, day.InfraCauses);
    }

    [Fact]
    public void Stats_SayHowManyOtherRunsMayBeHolds_OfHoursCountedBeforeThoseWereLeftOut()
    {
        var h = new FleetRunHistory();
        var at = T0.AddHours(-2);
        h.Ingest("build-x", "build-x", 32, Records(Run("o", at, kind: "other"), Run("b", at, kind: "build")), T0);
        // An hour saved before the field existed, as the file has it.
        var old = System.Text.Json.JsonSerializer.Deserialize<FleetRunHour>(
            $$"""{"Machine":"build-x","Host":"build-x","Hour":{{FleetRunHistory.HourOf(at.AddHours(-1))}},"Runs":9,"Kinds":{"other":7,"build":2},"OutcomeVersion":1}""")!;
        var restarted = new FleetRunHistory();
        restarted.Load([.. h.Rows(), old], T0);
        var day = FleetRunStats.Build(restarted.Rows(), 1, T0, TimeZoneInfo.Utc).Fleet.Days.Single();
        Assert.Equal(7, day.OtherMayBeHolds);                                       // not the new hour's own "other" run
        Assert.Equal(8, day.Kinds["other"]);                                        // marked, never taken away
        Assert.Equal(11, day.Runs);
    }

    [Fact]
    public void Stats_SayHowFarBookingsOverstateUse()
    {
        var h = new FleetRunHistory();
        var run = Run("m", T0.AddMinutes(-30), wall: 100, cpu: 50, cores: 2)
            .Replace("\"endReason\"", "\"admittedMemMb\":8192,\"peakMemMb\":2048,\"endReason\"");
        h.Ingest("build-x", "build-x", 32, Records(run), T0);
        var day = FleetRunStats.Build(h.Rows(), 1, T0, TimeZoneInfo.Utc).Fleet.Days.Single();
        Assert.Equal(4.0, day.BookedOverUsedCores);                                 // 2 cores x 100 s booked, 50 cpu-s used
        Assert.Equal(4.0, day.BookedOverPeakMem);                                   // 8 GB booked, 2 GB peak
    }
}
