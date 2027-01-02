using System.Globalization;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The fleet as <c>machines.outlook</c> shows it (<see cref="FleetMachineOutlook"/>), from tman's own report to the answer.</summary>
public sealed class FleetMachineOutlookTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T12:00:00Z", CultureInfo.InvariantCulture);
    private static long At(int minutes) => Now.AddMinutes(minutes).ToUnixTimeMilliseconds();

    private const string Report = """
        {"schema":2,"host":{"cores":16,"memMb":32768},"queues":[
          {"name":"agents","budget":{"cores":0,"memMb":0,"slots":4},"booked":{"cores":0,"memMb":0,"slots":1},"free":{"cores":0,"memMb":0,"slots":3},
           "admitted":[{"id":"agent","state":"admitted","hold":true,"slots":1,"labels":{"kind":"agent"}}]},
          {"name":"default","budget":{"cores":16,"memMb":32768},"booked":{"cores":12,"memMb":20480},"free":{"cores":4,"memMb":12288},
           "measured":{"mode":"on","freeCores":9.5,"freeMemMb":2048},
           "reservation":{"holderId":"big","waitingOn":"memory","lapsesAt":"2026-12-19T12:30:00Z"},
           "admitted":[
             {"id":"suite","state":"running","name":"suite","cores":8,"memMb":8192,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:50:00Z","admittedAt":"2026-12-19T11:51:00Z","predictedEndAt":"2026-12-19T12:09:00Z","predicted":{"wallSeconds":1080,"runs":12}},
             {"id":"inner","state":"running","name":"inner","parentId":"suite","cores":2,"memMb":1024,"labels":{"kind":"test"},"admittedAt":"2026-12-19T11:52:00Z"},
             {"id":"web","state":"running","name":"web","service":true,"cores":1,"memMb":512,"admittedAt":"2026-12-19T09:00:00Z"}],
           "waiting":[
             {"id":"big","state":"queued","name":"image","position":1,"cores":12,"memMb":24576,"labels":{"kind":"build"},"queuedAt":"2026-12-19T11:55:00Z","holdsReservation":true,
              "expectedStartAt":"2026-12-19T12:20:00Z","predictedStartAt":"2026-12-19T12:11:00Z","waitingOn":"memory","priority":3,"predicted":{"wallSeconds":600,"runs":5}},
             {"id":"next","state":"queued","name":"lint","position":2,"cores":1,"memMb":512,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:56:00Z","expectedStartAt":null,"predictedStartAt":"2026-12-19T12:12:00Z"}]}]}
        """;

    private static FleetMachineSpec Spec(string name, string reach = "ssh") => new(name, reach, null, null, "dev", null, null, name, "linux", "native", null);

    private static FleetSnapshotWire Snapshot(params (FleetMachineSpec, MachinePoll)[] machines) => FleetAggregator.Build(
        new FleetFacts("i", Now, "hub", machines.ToList(), [], [], [], [], new Dictionary<string, string>(), null), 1);

    private static MachinePoll Poll(string state, string json = Report)
    {
        var report = TmanJson.ParseQueue(json)!;
        return new MachinePoll(state, state == "ok" ? null : "did not answer", Now, report, [], TmanCaps.From(report, false, false), AnsweredAt: Now.AddHours(-1));
    }

    private static readonly Dictionary<string, FleetMachineSpec> NoWindows = [];

    private static OutlookMachine Outlook(string json) => Assert.Single(FleetMachineOutlook.From(Snapshot((Spec("big"), Poll("ok", json))), NoWindows, Now)!.Machines);

    /// <summary>A machine with one work queue: what the queue says besides, and its runs.</summary>
    private static string Queue(string more, string admitted = "", string waiting = "") => $$"""
        {"schema":2,"host":{"cores":16,"memMb":32768},"queues":[{"name":"default","budget":{"cores":16,"memMb":32768},"booked":{"cores":4,"memMb":4096},
         "free":{"cores":12,"memMb":28672},{{more}}"admitted":[{{admitted}}],"waiting":[{{waiting}}]}]}
        """;

    private static string Running(string id, string more = "") =>
        $$"""{"id":"{{id}}","state":"running","name":"{{id}}","cores":1,"memMb":512,"labels":{"kind":"test"},"admittedAt":"2026-12-19T11:50:00Z"{{more}}}""";

    /// <summary>A run inside another carries that run's labels: a reader can tell the two apart only when it is told which is inside which.</summary>
    [Fact]
    public void TheSnapshot_SaysWhichRunARunIsInside()
    {
        var runs = Snapshot((Spec("big"), Poll("ok"))).Allocations;
        Assert.Contains("\"tmanParentId\":\"suite\"", JsonSerializer.Serialize(runs.Single(a => a.Id == "inner"), JsonRpcProtocol.SerializerOptions));
        Assert.DoesNotContain("tmanParentId", JsonSerializer.Serialize(runs.Single(a => a.Id == "suite"), JsonRpcProtocol.SerializerOptions));
    }

    [Fact]
    public void ARunWithoutAName_HasTheOneItWasStartedUnder_ElseItsProgram()
    {
        const string rest = """ "state":"running","command":"env make","cores":1,"memMb":512,"admittedAt":"2026-12-19T11:50:00Z" """;
        var runs = Outlook(Queue("", string.Join(",",
            $$"""{"id":"a","name":"suite","labels":{"kind":"test","size.family":"nightly"},{{rest}}}""",
            $$"""{"id":"b","labels":{"kind":"test","size.family":"nightly"},{{rest}}}""",
            $$"""{"id":"c","labels":{"kind":"test","size.family":""},{{rest}}}""",
            $$"""{"id":"d","labels":{"kind":"test"},{{rest}}}"""))).Runs;
        Assert.Equal(["a suite", "b nightly", "c env", "d env"], runs.Select(r => $"{r.Id} {r.Label}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMachine_ShowsWhatIsFree_AndItsRunsWithTheOneStartItsTmanStandsBy()
    {
        var machine = Assert.Single(FleetMachineOutlook.From(Snapshot((Spec("big"), Poll("ok"))), NoWindows, Now)!.Machines);
        Assert.Equal((OutlookMachineStates.Ok, 9.5, 2048L), (machine.State, machine.FreeCores, machine.FreeMemMb));
        // Not the agent's place, the service, or the run inside another one's booking.
        Assert.Equal(["suite", "big", "next"], machine.Runs.Select(r => r.Id));
        Assert.Equal(3, machine.RunsTotal);
        Assert.Equal(("running", At(9), (long?)null), (machine.Runs[0].State, machine.Runs[0].ExpectedEndAt, machine.Runs[0].ExpectedStartAt));
        var big = machine.Runs[1];
        Assert.Equal(("waiting", "image", At(20), 1, 3, "memory"), (big.State, big.Label, big.ExpectedStartAt, big.Place, big.Priority, big.WaitingOn));
        Assert.Equal((true, At(30)), (big.HoldsPlace, big.HoldsPlaceUntil));
        Assert.Equal((600L, At(30)), (big.ExpectedSeconds, big.ExpectedEndAt));
        // Its tman says it has no start to give: no other figure takes its place.
        Assert.Equal(((long?)null, (bool?)null), (machine.Runs[2].ExpectedStartAt, machine.Runs[2].HoldsPlace));
    }

    [Fact]
    public void ARunsProject_IsTheOneItNames_NeverTheFolderItRunsIn()
    {
        var machine = Outlook(Queue("", Running("plain", ",\"projectRoot\":\"/srv/shop\"") + ","
            + Running("named").Replace("\"kind\":\"test\"", "\"kind\":\"test\",\"repo\":\"shop\"")));
        Assert.Equal([("named", "shop"), ("plain", null)], machine.Runs.Select(r => (r.Id, r.Project)).OrderBy(r => r.Id));
    }

    [Theory]
    [InlineData("stale", "Does not answer now")]
    [InlineData("unreachable", "Off")]
    [InlineData("asleep", "Off")]
    public void AMachineThatDoesNotAnswer_SaysSoInPlainWords_AndKeepsItsLastKnownRuns_WithoutTimesOrRoom(string state, string text)
    {
        var machine = Assert.Single(FleetMachineOutlook.From(Snapshot((Spec("big"), Poll(state))), NoWindows, Now)!.Machines);
        Assert.Equal((OutlookMachineStates.Away, text, At(-60)), (machine.State, machine.Text, machine.AsOf));
        Assert.Equal((Spec("big").Host, Spec("big").Os), (machine.Host, machine.Os));
        Assert.Null(machine.FreeCores);
        Assert.Equal(3, machine.RunsTotal);
        Assert.All(machine.Runs, r => Assert.Equal(((long?)null, (long?)null), (r.ExpectedStartAt, r.ExpectedEndAt)));
    }

    private sealed class OverSsh : ITmanTransport
    {
        public string Machine => "big";
        public bool ViaSsh => true;
        public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => ("ssh", tmanArgs);
    }

    [Theory]
    [InlineData(-1, "", true, "Off")]
    [InlineData(255, "ssh: connect to host big port 22: No route to host", false, "Off")]
    [InlineData(255, "mira@big: Permission denied (publickey).", false, "It is on, but what it does could not be read")]
    [InlineData(3, "tman: its state is locked", false, "It is on, but what it does could not be read")]
    [InlineData(0, "", false, "It is on, but what it does could not be read")]   // an answer that is no report
    public async Task OnlyAMachineThatIsNotThere_IsOff(int exit, string stderr, bool timedOut, string text)
    {
        var poller = new FleetMachinePoller(new OverSsh(), TimeSpan.FromSeconds(15)) { Run = (_, _, _, _) => Task.FromResult(new TmanResult(exit, "", stderr, timedOut, false)) };
        var poll = await poller.PollOnceAsync(CancellationToken.None);
        Assert.Equal(text, Assert.Single(FleetMachineOutlook.From(Snapshot((Spec("big"), poll)), NoWindows, Now)!.Machines).Text);
    }

    [Fact]
    public void AComputerOnItsOwn_WithNothingThatSchedules_IsLeftToMeasureItself()
    {
        var bare = new MachinePoll("no-tman", "tman is not installed there", Now, null, null, TmanCaps.NoTman);
        Assert.Null(FleetMachineOutlook.From(Snapshot((Spec("laptop", "local"), bare)), NoWindows, Now));
        Assert.Equal(OutlookMachineStates.Unknown, FleetMachineOutlook.From(Snapshot((Spec("laptop", "local"), bare), (Spec("big"), Poll("ok"))), NoWindows, Now)!
            .Machines.Single(m => m.Name == "laptop").State);
    }

    [Fact]
    public void Maintenance_IsReadFromTheInventory_AndGivenForTheNextSevenDays()
    {
        const string text = """
            machine "big" {
                ssh "big"
                role "dev"
                window day="sunday" at="02:30" minutes=20 what="updates" zone="America/Chicago"
                window day="someday" at="02:30" minutes=20
                window at="25:00" minutes=20
                window at="03:00"
            }
            """;
        var (machines, problem) = FleetInventory.Parse(text, "hub", "linux", isMe: _ => false);
        Assert.Null(problem);
        var spec = Assert.Single(machines);
        Assert.Single(spec.Maintenance);
        Assert.Equal("3 maintenance windows in the machine inventory could not be used", spec.MaintenanceProblem);
        var shown = Assert.Single(FleetMachineOutlook.From(Snapshot((spec, Poll("ok"))), new Dictionary<string, FleetMachineSpec> { ["big"] = spec }, Now)!.Machines);
        Assert.Equal(spec.MaintenanceProblem, shown.Text);
        var next = Assert.Single(shown.Maintenance);
        var from = DateTimeOffset.Parse("2026-12-20T08:30:00Z", CultureInfo.InvariantCulture);
        Assert.Equal((from.ToUnixTimeMilliseconds(), from.AddMinutes(20).ToUnixTimeMilliseconds(), "updates"), (next.From, next.Until, next.What));
    }

    [Theory]
    [InlineData("\"exclusiveHeld\":true,", "a run holds the machine alone")]
    [InlineData("\"measured\":{\"mode\":\"on\",\"freeCores\":9,\"freeMemMb\":9000,\"closed\":\"short of memory\"},", "it lets no new run in: short of memory")]
    public void AMachineThatLetsNoRunIn_HasNothingFree_AndSaysWhy(string more, string why)
    {
        var machine = Outlook(Queue(more));
        Assert.Equal((0d, 0L, why), (machine.FreeCores, machine.FreeMemMb, machine.Text));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(",\"predicted\":{\"wallSeconds\":1200,\"runs\":2}", null)]
    [InlineData(",\"predicted\":{\"wallSeconds\":300,\"runs\":9}", null)] // past it already
    [InlineData(",\"predicted\":{\"wallSeconds\":1200,\"runs\":9}", 10)]
    public void AnEnd_IsShownOnlyWhereTheHistoryStillSaysOne(string predicted, int? end)
    {
        var run = Assert.Single(Outlook(Queue("", Running("suite", predicted + ",\"predictedEndAt\":\"2026-12-19T12:10:00Z\""))).Runs);
        Assert.Equal(end is { } minutes ? At(minutes) : (long?)null, run.ExpectedEndAt);
    }

    [Theory]
    [InlineData(",\"expectedStartAt\":\"2026-12-19T12:00:00Z\"", 0)] // room now
    [InlineData(",\"expectedStartAt\":\"2026-12-19T11:59:20Z\"", 0)]
    [InlineData(",\"expectedStartAt\":null", null)] // it says it has none, though the run ahead has an end
    [InlineData("", 10)] // an older tman, which says nothing of it
    public void AStart_IsWhatItsTmanSays_AndTheEndOfTheRunAheadOnlyWhereItSaysNothing(string says, int? start)
    {
        var machine = Outlook(Queue("", Running("suite", ",\"predicted\":{\"wallSeconds\":1200,\"runs\":9}"),
            $$"""{"id":"next","state":"queued","name":"next","position":1,"cores":1,"memMb":512,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:56:00Z"{{says}}}"""));
        Assert.Equal(start is { } minutes ? At(minutes) : (long?)null, machine.Runs.Single(r => r.Id == "next").ExpectedStartAt);
    }

    [Theory]
    [InlineData("", null)] // an older tman's start behind a run whose end it only guesses
    [InlineData(",\"predicted\":{\"wallSeconds\":300,\"runs\":9}", null)]
    [InlineData(",\"predicted\":{\"wallSeconds\":1200,\"runs\":9}", 11)]
    [InlineData(",\"predicted\":{\"wallSeconds\":1200,\"runs\":9},\"hold\":true", null)] // held until somebody releases it
    [InlineData(",\"predicted\":{\"wallSeconds\":1200,\"runs\":9},\"service\":true", null)]
    public void AnOlderTmansStart_IsShownOnlyBehindRunsThatHaveAnEnd(string ahead, int? start)
    {
        var machine = Outlook(Queue("", Running("suite", ahead + ",\"predictedEndAt\":\"2026-12-19T12:10:00Z\""),
            """{"id":"next","state":"queued","name":"next","position":1,"cores":1,"memMb":512,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:56:00Z","predictedStartAt":"2026-12-19T12:11:00Z"}"""));
        Assert.Equal(start is { } minutes ? At(minutes) : (long?)null, machine.Runs.Single(r => r.Id == "next").ExpectedStartAt);
    }

    [Fact]
    public void AStartThatIsDue_IsNoTimeInThePanelsSnapshot()
    {
        // It would be a new one every minute, and stand in front of a real one in its window.
        var next = Snapshot((Spec("big"), Poll("ok", Queue("", "", """{"id":"next","state":"queued","name":"next","position":1,"cores":1,"memMb":512,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:56:00Z","expectedStartAt":"2026-12-19T11:59:20Z"}"""))))
            .Allocations.Single(a => a.Id == "next");
        Assert.Equal(((long?)null, true), (next.EstimatedStartAt, next.StartsNow));
    }

    [Fact]
    public void WhatTakesTheRoomWithoutRunning_IsHeld_AndAfterTheRuns()
    {
        var machine = Outlook(Queue("", $$"""{"id":"kept","state":"admitted","name":"kept","hold":true,"cores":2,"memMb":512,"labels":{"kind":"build"},"admittedAt":"2026-12-19T11:00:00Z","predictedEndAt":"2026-12-19T12:30:00Z"}, {{Running("suite")}}"""));
        Assert.Equal([("suite", OutlookRunStates.Running), ("kept", OutlookRunStates.Held)], machine.Runs.Select(r => (r.Id, r.State)));
        Assert.Null(machine.Runs[1].ExpectedEndAt);
    }

    [Fact]
    public void ALongList_IsCut_AndItsLengthSaid()
    {
        var machine = Outlook(Queue("", string.Join(",", Enumerable.Range(0, FleetMachineOutlook.MaxRuns + 5).Select(i => Running($"r{i}")))));
        Assert.Equal((FleetMachineOutlook.MaxRuns, FleetMachineOutlook.MaxRuns + 5), (machine.Runs.Count, machine.RunsTotal));
    }

    [Fact]
    public void AComputerOnItsOwn_WhoseTmanHasNoQueueForWork_IsLeftToMeasureItself() =>
        Assert.Null(FleetMachineOutlook.From(Snapshot((Spec("laptop", "local"), Poll("ok", """{"schema":2,"host":{"cores":8,"memMb":16384},"queues":[]}"""))), NoWindows, Now));

    [Fact]
    public void AWindow_IsShownWhileItRuns_AndMovesWithTheHourTheClocksSkip()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var nightly = new FleetWindow(null, new TimeOnly(2, 30), 60, null, zone);
        var running = DateTimeOffset.Parse("2026-12-19T09:00:00Z", CultureInfo.InvariantCulture); // 03:00 there
        Assert.Equal(running.AddMinutes(-30), nightly.Next(running, TimeSpan.FromHours(1)).Single().From);
        // 2027-03-14 02:30 does not exist there.
        var skipped = DateTimeOffset.Parse("2027-03-14T07:00:00Z", CultureInfo.InvariantCulture);
        Assert.Equal(DateTimeOffset.Parse("2027-03-14T08:30:00Z", CultureInfo.InvariantCulture), nightly.Next(skipped, TimeSpan.FromHours(3)).Single().From);
    }
}
