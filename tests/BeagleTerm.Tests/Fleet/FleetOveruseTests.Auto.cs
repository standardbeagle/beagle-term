using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// What the over-use check judges once it reads the process tree (a run tman does not know is nested), and what it
/// does on its own when nobody can be told (<see cref="FleetOveruse.AutoHandlingOf"/>). The cases are the ones the
/// tablet's daemon asked the user about ~530 times in a day (2026-12-16).
/// </summary>
public sealed partial class FleetOveruseTests
{
    // ---- nesting the process tree shows ------------------------------------------------------------

    /// <summary>
    /// five's admit-test.sh on runner-a: a `test` alias that books nothing (pid 100, runner 99) starts
    /// `env -u TMAN_RUN_ID tman run --queue default --alias test-run` (runner 150, pid 200), so tman records no parent
    /// and its tree of `test` holds every core `test-run` uses.
    /// </summary>
    private static Rig FiveTestRig(double cores, double booked = 4)
    {
        var rig = new Rig
        {
            Ancestors = new() { [150] = [150, 100, 99, 7], [99] = [99, 7] },
        };
        rig.Runs.Add(new Run { Id = "test", Queue = null!, Booked = 0, BookedMem = 0, CoresNow = cores, Pid = 100, RunnerPid = 99 });
        rig.Runs.Add(new Run { Id = "test-run", Booked = booked, BookedMem = 8192, CoresNow = cores, Pid = 200, RunnerPid = 150 });
        return rig;
    }

    [Fact]
    public async Task AWrapperThatBooksNothing_IsNotJudgedForTheBookedRunItsTreeHolds()
    {
        var rig = FiveTestRig(cores: 3.5);                  // inside test-run's 4-core booking
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
        Assert.Empty(rig.Asked);
        var read = Assert.Single(rig.AncestryReads);         // once per run, not once per tick
        Assert.Equal(Box, read.Machine);
    }

    [Fact]
    public async Task WhenTheBookedRunIsOver_ItIsTheIncident_NotItsWrapper()
    {
        var rig = FiveTestRig(cores: 9);                    // 9 against 4 booked
        await rig.PollForAsync(TimeSpan.FromMinutes(5));
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(("test-run", 4.0), (ep.RunId, ep.Booked));
    }

    [Fact]
    public async Task ARunTmanDoesNotKnowIsNested_AndBooksNothing_IsChargedToTheRunWhoseTreeHoldsIt()
    {
        var rig = new Rig { Ancestors = new() { [310] = [310, 300, 299] } };
        rig.Runs.Add(new Run { Id = "outer", Booked = 8, BookedMem = 8192, CoresNow = 0.2, Pid = 300, RunnerPid = 299 });
        rig.Runs.Add(new Run { Id = "inner", Queue = null!, Booked = 0, BookedMem = 0, CoresNow = 3, Pid = 311, RunnerPid = 310 });
        await rig.PollForAsync(TimeSpan.FromMinutes(10));
        Assert.Empty(rig.Check.Episodes);
    }

    [Fact]
    public async Task AMachineWhoseProcessesCannotBeRead_IsJudgedOnTmansNestingAlone()
    {
        var rig = FiveTestRig(cores: 3.5);
        rig.Ancestors = null;                                // Windows, or out of reach
        await rig.PollForAsync(TimeSpan.FromMinutes(5));
        Assert.Equal("test", Assert.Single(rig.Check.Episodes).RunId);
        Assert.Empty(rig.Asked);                             // and with nobody to tell, it is watched, not asked about
    }

    [Fact]
    public void Enclosures_AreTheNearestAncestorThatIsAnotherListedRun()
    {
        FleetAllocationWire R(string id, int pid, int runner) => new(id, Box, "default", "test", "running", null, null, [], null, null, null, null,
            1, null, null, null, null, null, null, null, false, false, false, "tman", TmanId: id, Pid: pid, RunnerPid: runner);
        var runs = new[] { R("outer", 100, 99), R("mid", 200, 150), R("leaf", 300, 250), R("alone", 400, 399) };
        var found = OveruseRule.Enclosures(runs, new Dictionary<int, IReadOnlyList<int>>
        {
            [150] = [150, 100, 99],
            [250] = [250, 200, 150, 100],      // under mid, which is under outer: mid is the nearest
            [399] = [399, 1],
            [99] = [99, 1],
        });
        Assert.Equal(new Dictionary<string, string> { ["mid"] = "outer", ["leaf"] = "mid" }, found);
    }

    // ---- load nobody booked --------------------------------------------------------------------------

    [Fact]
    public void LoadNobodyBooked_IsTheSmallestQueuesFigure_NotTheFirstListed()
    {
        // runner-a: rust-test admits nothing, so its "unattributed" is every core the default queue's runs use.
        FleetQueueWire Q(string name, double un) => new(name, new(32, 26298), new(0, 0), new(20, 1000), new(un, 0), false, 0, 0);
        var machine = new FleetMachineWire(Box, "runner", "ssh", "ok", null, 0, Box, "linux", "native", null, null, new(32, 26298), null,
            [Q("rust-test", 10.7), Q("default", 0.4), Q("agents", 10.7)], null);
        Assert.Equal(0.4, OveruseRule.MachineUnattributed(machine)!.Cores);
    }

    // ---- handling it without asking ------------------------------------------------------------------

    /// <summary>A hold on a machine tman cannot measure (so a raise adds something), its nested run over, nobody to tell.</summary>
    private static async Task<Rig> UnmeasuredHoldAsync(int waiting, double nestedCores, long? nestedMem = null, long freeMem = 16384)
    {
        var rig = new Rig { HostMeasured = false, Waiting = waiting, FreeMemMb = freeMem };
        rig.Runs.Add(new Run { Id = HoldRun, Hold = true, State = "held", Booked = 4, BookedMem = 8192, CoresNow = 0, Kind = "other", Pid = 4242 });
        rig.Runs.Add(new Run { Id = "nested1", Booked = 0, BookedMem = 0, CoresNow = nestedCores, MemNow = nestedMem, Parent = HoldRun, Pid = 4300 });
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        Assert.Single(rig.Check.Episodes);
        return rig;
    }

    [Fact]
    public async Task WithRoom_ABookingThatAddsSomething_IsRaisedWithoutAsking()
    {
        var rig = await UnmeasuredHoldAsync(waiting: 0, nestedCores: 9);
        Assert.Empty(rig.Asked);
        var raised = Assert.Single(rig.Raised);
        Assert.Equal((Box, 4242, 5.0), (raised.Machine, raised.Pid, raised.Cores));
        var ep = rig.Check.Episodes[0];
        Assert.Equal(("raised", true), (ep.Stage, ep.Auto));
        Assert.Single(rig.Check.Bookings);                   // and it then lives and ends like any raise
        var marked = rig.Check.Annotate(rig.Snap()).Allocations.Single(a => a.Id == HoldRun).Overuse!;
        Assert.Equal(("raised", true), (marked.Stage, marked.Auto));
    }

    [Fact]
    public async Task WithoutRoom_ItIsWatched_AndRaisedOnceThereIsRoom()
    {
        // Memory over (12 GB against 8), cores inside: not severe, but the raise of 3.75 GB does not fit in 1 GB free.
        var rig = await UnmeasuredHoldAsync(waiting: 0, nestedCores: 2, nestedMem: 12000, freeMem: 1024);
        await rig.PollForAsync(TimeSpan.FromMinutes(2));
        Assert.Empty(rig.Raised);
        Assert.Empty(rig.Asked);
        Assert.Equal("watching", rig.Check.Episodes[0].Stage);
        rig.FreeMemMb = 16384;
        await rig.PollForAsync(Poll * 2);
        var raised = Assert.Single(rig.Raised);
        Assert.Equal(3840L, raised.MemMb);
        Assert.Equal("raised", rig.Check.Episodes[0].Stage);
    }

    [Fact]
    public async Task ARunOthersWaitBehind_IsNotRaisedIntoTheirRoom()
    {
        Assert.False(OveruseRule.HasRoom(
            new FleetMachineWire(Box, "runner", "ssh", "ok", null, 0, Box, "linux", "native", null, null, new(12, 32768), null,
                [new FleetQueueWire("default", new(12, 32768), new(2, 0), new(10, 16384), null, false, 1, 1)], null),
            "default", 1, null));
        var rig = await UnmeasuredHoldAsync(waiting: 0, nestedCores: 2, nestedMem: 12000);
        Assert.Single(rig.Raised);                           // the same run, nobody waiting: raised
    }

    [Fact]
    public async Task AnAutomaticRaise_OnAMachineThatIsThenSlowed_IsPutToTheUser_AndTheBookingStays()
    {
        var rig = await UnmeasuredHoldAsync(waiting: 0, nestedCores: 9);
        Assert.Single(rig.Raised);
        await rig.SlowedAsync();
        await rig.PollAsync();
        var q = Assert.Single(rig.Asked);
        Assert.Equal(("no-agent", "slowed"), (rig.Check.Episodes[0].Escalated, rig.Check.Episodes[0].Need));
        Assert.Single(rig.Check.Bookings);
        Assert.True(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.LeaveChoice));
        await rig.PollForAsync(Poll * 4);
        Assert.Single(rig.Asked);
    }

    // ---- a reply to an incident nobody was told about -----------------------------------------------

    /// <summary>An ordinary run over its booking on a machine tman measures, nothing traced to a terminal: watched.</summary>
    private static async Task<(Rig Rig, FleetOveruse.Episode Ep)> WatchedAsync()
    {
        var rig = new Rig();
        rig.Runs.Add(new Run());
        await rig.PollForAsync(OveruseRule.SustainFor + Poll * 2);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(("watching", false), (ep.Stage, ep.HasAgent));
        Assert.Empty(rig.Asked);
        return (rig, ep);
    }

    /// <summary>statewalk (tests/Statewalk/models/overuse.kdl): reset → detectOrphan → replyNeedsUser.</summary>
    [Fact]
    public async Task AWatchedIncident_AnsweredNeedsUser_AsksTheUserAtOnce()
    {
        var (rig, ep) = await WatchedAsync();
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.NeedsUser, "someone should look", "relayed").Ok);
        await rig.PollAsync();
        var q = Assert.Single(rig.Asked);
        Assert.Equal(FleetOveruse.WindowOwner, q.OwnerProcessId);   // no terminal to carry it: the Fleet panel
        Assert.Equal(("asked", "needs-user"), (ep.Stage, ep.Escalated));
    }

    /// <summary>statewalk (tests/Statewalk/models/overuse.kdl): reset → detectOrphan → replyKilled → fiveMinutes.</summary>
    [Fact]
    public async Task AWatchedIncident_AnsweredKilled_ButStillOver_IsPutToTheUserOnceItHarmsSomething()
    {
        var (rig, ep) = await WatchedAsync();
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.Killed, null, null).Ok);
        await rig.PollForAsync(FleetOveruse.EscalateAfter * 2);
        Assert.Empty(rig.Asked);                                  // still over, and it harms nothing
        await rig.SlowedAsync();
        Assert.Empty(rig.Asked);                                  // news to whoever said so: their 5 minutes start now
        await rig.PollForAsync(FleetOveruse.EscalateAfter);
        Assert.Single(rig.Asked);
        Assert.Equal(("asked", "not-killed"), (ep.Stage, ep.Escalated));
    }

    [Fact]
    public async Task AWatchedIncident_AnsweredFinishing_IsNotPutToTheUser_AndItsSilenceIsNeverNoReply()
    {
        var (rig, ep) = await WatchedAsync();
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.Finishing, null, null).Ok);
        await rig.PollForAsync(FleetOveruse.EscalateAfter * 2);
        Assert.Empty(rig.Asked);
        Assert.Equal("replied", ep.Stage);
    }

    [Fact]
    public async Task AnIncidentRaisedWithoutAsking_AnsweredNeedsUser_AsksTheUser_AndTheBookingStays()
    {
        var rig = await UnmeasuredHoldAsync(waiting: 0, nestedCores: 9);
        Assert.Single(rig.Raised);
        var ep = rig.Check.Episodes[0];
        Assert.True(rig.Check.Reply(ep.Incident, FleetOveruse.NeedsUser, null, null).Ok);
        await rig.PollAsync();
        Assert.Single(rig.Asked);
        Assert.Equal("needs-user", ep.Escalated);
        Assert.Single(rig.Check.Bookings);
    }

    [Fact]
    public async Task AnAgentThatWasTold_IsNeverHandledForIt_ItsSilenceStillReachesTheUser()
    {
        var rig = await OffendingAsync(ActivityClassifierIdle);
        Assert.Null(FleetOveruse.AutoHandlingOf(rig.Check.Episodes[0]));
        await rig.PollForAsync(FleetOveruse.EscalateAfter + TimeSpan.FromMinutes(1));
        Assert.Equal("no-reply", Assert.Single(rig.Check.Episodes).Escalated);
        Assert.Single(rig.Asked);
    }

    private const string ActivityClassifierIdle = BeagleTerm.SessionServer.ActivityClassifier.Idle;
}
