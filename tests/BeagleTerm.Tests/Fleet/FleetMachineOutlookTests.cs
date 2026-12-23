using System.Globalization;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Fleet;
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
             {"id":"suite","state":"running","name":"suite","cores":8,"memMb":8192,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:50:00Z","admittedAt":"2026-12-19T11:51:00Z","predictedEndAt":"2026-12-19T12:09:00Z"},
             {"id":"inner","state":"running","name":"inner","parentId":"suite","cores":2,"memMb":1024,"labels":{"kind":"test"},"admittedAt":"2026-12-19T11:52:00Z"},
             {"id":"web","state":"running","name":"web","service":true,"cores":1,"memMb":512,"admittedAt":"2026-12-19T09:00:00Z"}],
           "waiting":[
             {"id":"big","state":"queued","name":"image","position":1,"cores":12,"memMb":24576,"labels":{"kind":"build"},"queuedAt":"2026-12-19T11:55:00Z","holdsReservation":true,
              "expectedStartAt":"2026-12-19T12:20:00Z","predictedStartAt":"2026-12-19T12:11:00Z","waitingOn":"memory","priority":3},
             {"id":"next","state":"queued","name":"lint","position":2,"cores":1,"memMb":512,"labels":{"kind":"test"},"queuedAt":"2026-12-19T11:56:00Z","expectedStartAt":null,"predictedStartAt":"2026-12-19T12:12:00Z"}]}]}
        """;

    private static FleetMachineSpec Spec(string name, string reach = "ssh") => new(name, reach, null, null, "dev", null, null, name, "linux", "native", null);

    private static FleetSnapshotWire Snapshot(params (FleetMachineSpec, MachinePoll)[] machines) => FleetAggregator.Build(
        new FleetFacts("i", Now, "hub", machines.ToList(), [], [], [], [], new Dictionary<string, string>(), null), 1);

    private static MachinePoll Poll(string state)
    {
        var report = TmanJson.ParseQueue(Report)!;
        return new MachinePoll(state, state == "ok" ? null : "did not answer", Now, report, [], TmanCaps.From(report, false, false), AnsweredAt: Now.AddHours(-1));
    }

    private static readonly Dictionary<string, IReadOnlyList<FleetWindow>> NoWindows = [];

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
        // Its tman says it has no start to give: no other figure takes its place.
        Assert.Equal(((long?)null, (bool?)null), (machine.Runs[2].ExpectedStartAt, machine.Runs[2].HoldsPlace));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("unreachable")]
    public void AMachineThatDoesNotAnswer_KeepsItsLastKnownRuns_WithoutTimesOrRoom(string state)
    {
        var machine = Assert.Single(FleetMachineOutlook.From(Snapshot((Spec("big"), Poll(state))), NoWindows, Now)!.Machines);
        Assert.Equal((OutlookMachineStates.Away, "did not answer", At(-60)), (machine.State, machine.Text, machine.AsOf));
        Assert.Null(machine.FreeCores);
        Assert.Equal(3, machine.RunsTotal);
        Assert.All(machine.Runs, r => Assert.Equal(((long?)null, (long?)null), (r.ExpectedStartAt, r.ExpectedEndAt)));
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
        var shown = Assert.Single(FleetMachineOutlook.From(Snapshot((spec, Poll("ok"))), new Dictionary<string, IReadOnlyList<FleetWindow>> { ["big"] = spec.Maintenance }, Now)!.Machines);
        var next = Assert.Single(shown.Maintenance);
        var from = DateTimeOffset.Parse("2026-12-20T08:30:00Z", CultureInfo.InvariantCulture);
        Assert.Equal((from.ToUnixTimeMilliseconds(), from.AddMinutes(20).ToUnixTimeMilliseconds(), "updates"), (next.From, next.Until, next.What));
    }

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
