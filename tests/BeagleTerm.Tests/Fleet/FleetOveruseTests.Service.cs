using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A service booking (<c>tman run --service</c>) skips the queue at a near-zero floor, so it is held to what a service is:
/// something that runs and waits. One that keeps using more than a service may (<see cref="OveruseRule.ServiceCoresLimit"/>,
/// <see cref="OveruseRule.ServiceMemLimitMb"/>) for <see cref="OveruseRule.ServiceOverFor"/> takes the over-use path; one that
/// exits on its own within minutes having done a build's work is flagged. Both go on the list the state review reads.
/// </summary>
public sealed partial class FleetOveruseTests
{
    private static Run Service(double cores, long? mem = null, bool withAgent = true)
    {
        var run = new Run { Id = "svc", Service = true, Booked = 0.05, BookedMem = 64, CoresNow = cores, MemNow = mem ?? 40, Kind = "other" };
        if (withAgent) run.Labels["btproc"] = Agent;
        return run;
    }

    private static Rig WithIdleAgent()
    {
        var rig = new Rig();
        rig.AddAgent(Agent, "lead");
        rig.Activity[Agent] = ActivityClassifier.Idle;
        return rig;
    }

    [Theory]
    [InlineData(0.8, 40L)]     // cores
    [InlineData(0.0, 800L)]    // memory
    public async Task AServiceOverWhatAServiceMayUse_ForTwoMinutes_IsTold_OnTheOverUsePath(double cores, long mem)
    {
        var rig = WithIdleAgent();
        rig.Runs.Add(Service(cores, mem));
        // Over, but not yet for the service window: recorded, nobody messaged.
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        Assert.Single(rig.Check.Episodes);
        Assert.Empty(rig.Sent);
        await rig.PollForAsync(OveruseRule.ServiceOverFor);
        var ep = Assert.Single(rig.Check.Episodes);
        Assert.Equal(OveruseRule.ServiceOver, ep.Need);
        var sent = Assert.Single(rig.Sent);
        Assert.Equal(Agent, sent.Pid);
        Assert.Contains("--service", sent.Text);
        Assert.Contains("bctl fleet overuse reply " + ep.Incident, sent.Text);
        // It goes on the state review's list.
        var flag = Assert.Single(rig.Check.Annotate(rig.Snap()).ServiceFlags!);
        Assert.Equal((OveruseRule.ServiceOverLimit, Box, "svc"), (flag.Kind, flag.Machine, flag.RunId));
        // Unanswered, it continues: the user is asked (a notice in the window).
        await rig.PollForAsync(FleetOveruse.EscalateAfter + Poll);
        Assert.Single(rig.Asked);
    }

    /// <summary>A process BeagleTerm lost the owner of is a fault for the state review, with its reason; nobody is told or asked.</summary>
    [Fact]
    public async Task AnUnprovenProcess_IsOnTheStateReviewsList()
    {
        var rig = WithIdleAgent();
        await rig.PollForAsync(Poll);
        rig.Check.FlagUnproven(4242, "node", "its terminal is not one this server knows");
        var flag = Assert.Single(rig.Check.Annotate(rig.Snap()).ServiceFlags!);
        Assert.Equal((OveruseRule.UnprovenProcess, "pid 4242", "node"), (flag.Kind, flag.RunId, flag.Name));
        Assert.Contains("not one this server knows", flag.Reason);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Asked);
    }

    /// <summary>The same for what is left on the disk, and a look that finds it again adds no second line.</summary>
    [Fact]
    public async Task AnUnprovenLeftoverOnTheDisk_IsOnTheStateReviewsList()
    {
        var rig = WithIdleAgent();
        await rig.PollForAsync(Poll);
        rig.Check.FlagUnprovenLeftover("/work/odd", "a folder in it can't be read");
        rig.Check.FlagUnprovenLeftover("/work/odd", "a folder in it can't be read");
        var flag = Assert.Single(rig.Check.Annotate(rig.Snap()).ServiceFlags!);
        Assert.Equal((OveruseRule.UnprovenLeftover, "/work/odd", "odd"), (flag.Kind, flag.RunId, flag.Name));
        Assert.Contains("can't be read", flag.Reason);
        Assert.Empty(rig.Asked);
    }

    [Fact]
    public async Task AServiceInsideWhatAServiceMayUse_IsNoOffence_AndAnOrdinaryRunAtTheSameUseIsNoneEither()
    {
        var rig = WithIdleAgent();
        rig.Runs.Add(Service(0.3, 400));
        rig.Runs.Add(new Run { Id = "plain", Booked = 0.05, BookedMem = 64, CoresNow = 0.8, MemNow = 400 });
        await rig.PollForAsync(TimeSpan.FromMinutes(6));
        Assert.Empty(rig.Check.Episodes);
        Assert.Empty(rig.Sent);
        Assert.Null(rig.Check.Annotate(rig.Snap()).ServiceFlags);
    }

    [Fact]
    public async Task AServiceThatExitsOnItsOwnWithinMinutes_HavingDoneABuildsWork_IsFlagged_AndItsAgentTold()
    {
        var rig = WithIdleAgent();
        rig.Runs.Add(Service(0.4));   // under the service limit the whole time: only its short life gives it away
        await rig.PollForAsync(TimeSpan.FromMinutes(4));
        Assert.Empty(rig.Sent);
        rig.Runs.Clear();
        await rig.PollAsync();
        var sent = Assert.Single(rig.Sent);
        Assert.Equal(Agent, sent.Pid);
        Assert.Contains("--service", sent.Text);
        Assert.Contains("svc", sent.Text);
        var flag = Assert.Single(rig.Check.Annotate(rig.Snap()).ServiceFlags!);
        Assert.Equal((OveruseRule.ServiceBuildShaped, "svc"), (flag.Kind, flag.RunId));
        Assert.Contains("service-flagged", rig.Events);
        // Once.
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        Assert.Single(rig.Sent);
    }

    /// <summary>A finished run as tman records it.</summary>
    private static TmanRunRecord Ended(string id, int? exitCode, string? endReason = null, string? killReason = null, string? outcome = null,
        string? cancelledBy = null) =>
        new(id, new Dictionary<string, string>(), null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(4),
            null, 240, 100, 0.05, exitCode, endReason, Hold: false, Service: true, Nested: false, KillReason: killReason,
            RecordedOutcome: FleetRunOutcome.Recorded(outcome, null, cancelledBy));

    private static readonly Dictionary<string, TmanRunRecord?> StoppedServices = new()
    {
        ["tman kill by its agent"] = Ended("svc", 143, "killed", "killed via tman kill", "cancelled", "owner"),
        ["an older tman's kill"] = Ended("svc", null, "killed", "killed via tman kill"),
        ["Ctrl+C"] = Ended("svc", 130, "exit"),
        ["SIGTERM from the agent"] = Ended("svc", 143),
        ["SIGKILL"] = Ended("svc", -9),
        ["a tman limit"] = Ended("svc", 137, "mem"),
        ["no record"] = null,
    };

    [Theory]
    [InlineData("tman kill by its agent")]
    [InlineData("an older tman's kill")]
    [InlineData("Ctrl+C")]
    [InlineData("SIGTERM from the agent")]
    [InlineData("SIGKILL")]
    [InlineData("a tman limit")]
    [InlineData("no record")]
    public async Task AServiceItsOwnerStoppedWithinMinutes_IsNotTakenForABuild(string how)
    {
        var end = StoppedServices[how];
        var rig = WithIdleAgent();
        rig.EndOf = _ => end;
        rig.Runs.Add(Service(0.4));   // a dev server that served two minutes of E2E: as busy as the build-shaped one
        await rig.PollForAsync(TimeSpan.FromMinutes(4));
        rig.Runs.Clear();
        await rig.PollAsync();
        Assert.Equal([Box + "/svc"], rig.EndsRead);
        Assert.True(rig.Sent.Count == 0, how);
        Assert.Null(rig.Check.Annotate(rig.Snap()).ServiceFlags);
        Assert.DoesNotContain("service-flagged", rig.Events);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]     // a failing build or test: its verdict, and still work that ends
    [InlineData(139)]   // a crash is not somebody stopping it
    public void EndedOnItsOwn_IsAnExitNobodyCaused(int code) =>
        Assert.True(OveruseRule.EndedOnItsOwn(Ended("svc", code, "exit")));

    [Theory]
    [InlineData(0.01, 4)]    // a server started and stopped: next to no cpu
    [InlineData(0.4, 15)]    // a busy server that ran a quarter of an hour: not minutes
    public async Task AServiceThatIdledOrLived_IsNotFlaggedWhenItEnds(double cores, int minutes)
    {
        var rig = WithIdleAgent();
        rig.Runs.Add(Service(cores));
        await rig.PollForAsync(TimeSpan.FromMinutes(minutes));
        rig.Runs.Clear();
        await rig.PollAsync();
        Assert.Empty(rig.Sent);
        Assert.Null(rig.Check.Annotate(rig.Snap()).ServiceFlags);
    }

    [Fact]
    public async Task AServiceThatAMachineOutOfReachHides_IsNotTakenForOneThatExited()
    {
        var rig = WithIdleAgent();
        rig.Runs.Add(Service(0.4));
        await rig.PollForAsync(TimeSpan.FromMinutes(3));
        rig.Reachable = false;
        await rig.PollForAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(rig.Sent);
        Assert.Null(rig.Check.Annotate(rig.Snap()).ServiceFlags);
    }

    [Theory]
    [InlineData(5.0, 600.0, true)]     // a build: 600 cpu-s in 5 min
    [InlineData(4.0, 60.0, true)]      // 0.25 cores on average
    [InlineData(4.0, 4.0, false)]      // a dev server's start-up
    [InlineData(12.0, 600.0, false)]   // longer than minutes
    [InlineData(5.0, 0.0, false)]
    public void BuildShaped_IsAShortLifeWithABuildsCpu(double minutes, double cpuSeconds, bool shaped) =>
        Assert.Equal(shaped, OveruseRule.BuildShapedService(TimeSpan.FromMinutes(minutes), cpuSeconds));
}
