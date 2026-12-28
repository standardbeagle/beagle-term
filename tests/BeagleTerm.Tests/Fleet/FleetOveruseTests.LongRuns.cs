using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>The one note about a run far over its predicted time while others wait (<see cref="FleetLongRuns"/>).</summary>
public sealed partial class FleetOveruseTests
{
    // 12 cores, 2 free: a waiter of 4 is kept out by the run's booked 6. The run uses less than it booked throughout.
    private static Rig LongRig(double predictedSeconds = 300, int runs = 5, double waiterCores = 4)
    {
        var rig = new Rig { FreeCores = 2 };
        rig.Runs.Add(new Run { Booked = 6, CoresNow = 1, Since = (T0, predictedSeconds, runs), Labels = { ["btproc"] = Agent, ["agent"] = "all-gate" } });
        rig.Activity[Agent] = ActivityClassifier.Idle;
        rig.Waiters.Add(Waiter("w1", waiterCores, 1024) with { QueuedAt = T0.ToUnixTimeMilliseconds(), Labels = new() { ["agent"] = "s2-pm" } });
        return rig;
    }

    [Fact]
    public async Task ARunAtThreeTimesItsPrediction_IsNamedToItsAgentOnce_WhileOthersWait()
    {
        var rig = LongRig();
        await rig.PollForAsync(TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(1));
        Assert.Empty(rig.Sent);
        await rig.PollForAsync(TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(1));
        var (pid, text, typed) = Assert.Single(rig.Sent);
        Assert.Equal((Agent, true), (pid, typed));
        Assert.Contains("'all-gate' (r1) on basebox has run 15 min; 5 earlier runs of it predicted 5 min. 1 run waits for the room it holds, the longest, 's2-pm', for 15 min.", text);
        Assert.Contains("long-run-told", rig.Events);
        Assert.Empty(rig.Asked);
        Assert.Empty(rig.Check.Episodes);
    }

    [Theory]
    [InlineData(60, 5, 4, 9, false)]     // three times one minute is nothing to hold against it before ten minutes
    [InlineData(60, 5, 4, 10, true)]
    [InlineData(300, 2, 4, 60, false)]   // two earlier runs are no history
    [InlineData(300, 5, 2, 60, false)]   // the waiter fits: it does not wait for this run
    [InlineData(300, 5, 9, 60, false)]   // it would not fit with this run's room either
    public async Task ItIsNamedOnlyWithAHistory_AndWhenItsRoomIsWhatIsMissing(double predicted, int runs, double waiter, int minutes, bool told)
    {
        var rig = LongRig(predicted, runs, waiter);
        await rig.PollForAsync(TimeSpan.FromMinutes(minutes), TimeSpan.FromMinutes(1));
        Assert.Equal(told ? 1 : 0, rig.Sent.Count);
    }

    [Fact]
    public async Task WhereAdmissionIsByMeasure_ItIsNamedForWhatItUses_NotForWhatItBooked()
    {
        var on = new FleetQueueMeasuredWire("on", null, 2, 16384, 1024);
        foreach (var (uses, measured, told) in new[] { (1.0, on, 0), (3.0, on, 1), (3.0, on with { Closed = "memory in use and still growing" }, 0) })
        {
            var rig = LongRig();   // 2 cores are free by measure and 4 are waited for
            rig.Runs[0].CoresNow = uses;
            rig.Measured = measured;
            await rig.PollForAsync(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(1));
            Assert.Equal(told, rig.Sent.Count);
        }
    }

    [Fact]
    public async Task WhereTheRunCameFrom_GoesBeforeATerminalOfTheSameName()
    {
        var rig = LongRig();
        rig.Runs[0].Labels.Remove("btproc");
        rig.AddAgent(Agent, "all-gate");
        rig.Trace = new OveruseTrace(false, "p9", "devbox", "claude", "provenance:env");
        await rig.PollForAsync(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(1));
        Assert.Empty(rig.Sent);
        Assert.Equal("devbox/p9", Assert.Single(rig.SentRemote).Address);
    }

    [Fact]
    public async Task ANoteThatMayHaveArrived_IsNotSentAgain()
    {
        var rig = LongRig();
        rig.Runs[0].Labels.Clear();
        rig.Trace = new OveruseTrace(false, "p9", "devbox", "claude", "provenance:env");
        rig.RemoteReachable = null;
        await rig.PollForAsync(TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(1));
        Assert.Single(rig.SentRemote);
        Assert.Single(rig.Traced);
    }

    [Fact]
    public async Task ARunListedByAMachineThatStoppedAnswering_IsNotNamed_AndAnAbsurdPredictionStopsNothing()
    {
        var rig = LongRig();
        rig.Runs.Add(new Run { Id = "r2", Booked = 1, CoresNow = 1, Since = (T0, double.MaxValue, 9) });
        rig.Reachable = false;
        await rig.PollForAsync(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
        Assert.Empty(rig.Sent);
        rig.Reachable = true;
        await rig.PollForAsync(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));
        Assert.Contains("(r1)", Assert.Single(rig.Sent).Text);
    }

    [Fact]
    public async Task ServicesHoldsAndNestedRuns_AreNotHeldToATime()
    {
        foreach (var change in new Action<Run>[] { r => r.Service = true, r => r.Hold = true, r => r.Parent = "outer" })
        {
            var rig = LongRig();
            change(rig.Runs[0]);
            await rig.PollForAsync(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
            Assert.DoesNotContain(rig.Sent, s => s.Text.Contains("earlier runs", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ABusyAgent_FindsItInItsMailbox_AndOneOnAnotherHostThroughTheWindow()
    {
        var rig = LongRig();
        rig.Activity[Agent] = "working";
        await rig.PollForAsync(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(1));
        Assert.False(Assert.Single(rig.Sent).Typed);

        var far = LongRig();
        far.Runs[0].Labels.Clear();
        far.Trace = new OveruseTrace(false, "p9", "devbox", "claude", "provenance:env");
        await far.PollForAsync(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(1));
        Assert.Equal("devbox/p9", Assert.Single(far.SentRemote).Address);
        Assert.Empty(far.Sent);
    }

    [Fact]
    public async Task ANoteThatReachesNobody_IsTriedFiveTimesAndThenOnlyRecorded()
    {
        var rig = LongRig();
        rig.Runs[0].Labels.Clear();
        rig.Trace = new OveruseTrace(false, "p9", "devbox", "claude", "provenance:env");
        rig.RemoteReachable = false;
        await rig.PollForAsync(TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(1));
        Assert.Equal(FleetLongRuns.Tries, rig.SentRemote.Count);
        Assert.Single(rig.Events, e => e == "long-run-untold");
        Assert.Empty(rig.Asked);
    }
}
