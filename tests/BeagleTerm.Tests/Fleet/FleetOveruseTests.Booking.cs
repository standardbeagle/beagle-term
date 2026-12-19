using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// The extra booking the over-use check places for a run that uses more than it booked: when it is placed at all
/// (never where tman already charges the use), how it follows the excess, and every way it ends. Same rig and
/// fake clock as <see cref="FleetOveruseTests"/>; no sleeps.
/// </summary>
public sealed partial class FleetOveruseTests
{
    private const string HoldRun = "hold1";

    /// <summary>
    /// A worktrack-style step: a hold of 4 cores / 8 GB with a tman run nested in it using <paramref name="nestedCores"/>
    /// (the hold itself measures nothing). The question is up (no agent traced, and severe: a run waits behind it, so the window is asked at once).
    /// </summary>
    private static async Task<Rig> OffendingHoldAsync(bool hostMeasured, double nestedCores = 9, string? ownerActivity = null)
    {
        // With nobody to tell, only a severe run is put to the user: a run waits, so 9 of 12 cores starves the machine.
        var rig = new Rig { HostMeasured = hostMeasured, Waiting = ownerActivity is null ? 1 : 0 };
        var hold = new Run { Id = HoldRun, Hold = true, State = "held", Booked = 4, BookedMem = 8192, CoresNow = 0, Kind = "other", Pid = 4242 };
        if (ownerActivity is not null)
        {
            hold.Labels["btproc"] = Agent;
            rig.AddAgent(Agent, "lead");
            rig.Activity[Agent] = ownerActivity;
        }
        rig.Runs.Add(hold);
        rig.Runs.Add(new Run { Id = "nested1", Booked = 0, BookedMem = 0, CoresNow = nestedCores, Parent = HoldRun, Pid = 4300 });
        await rig.PollForAsync(OveruseRule.SustainFor + Poll);
        Assert.Single(rig.Check.Episodes);
        return rig;
    }

    private static Run Nested(Rig rig) => rig.Runs.Single(r => r.Id == "nested1");

    /// <summary>The question's raise answered; the booking is placed.</summary>
    private static async Task<Rig> RaisedAsync(double nestedCores = 9)
    {
        var rig = await OffendingHoldAsync(hostMeasured: false, nestedCores);
        var q = rig.Asked[0];
        Assert.True(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.RaiseChoice));
        await Task.Yield();
        Assert.Single(rig.Check.Bookings);
        return rig;
    }

    // ---- when one is placed ------------------------------------------------------------------------

    [Theory]
    [InlineData(false, false, false)]   // an ordinary run: ChargeOf charges what its tree uses
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]     // a hold whose nested runs' use tman charges as the host's outside load
    [InlineData(true, false, true)]     // a hold on a host tman cannot measure: only its booking is charged
    public void ATopUp_IsNeededOnlyWhereTmanDoesNotAlreadyChargeTheUse(bool hold, bool loadMeasured, bool needed) =>
        Assert.Equal(needed, OveruseRule.TopUpNeeded(hold, loadMeasured));

    [Fact]
    public async Task WhereTmanChargesTheUse_NoRaiseIsOffered_OrAccepted()
    {
        var rig = await OffendingHoldAsync(hostMeasured: true);
        var q = rig.Asked[0];
        Assert.DoesNotContain(q.Choices, c => c.Id == FleetOveruse.RaiseChoice);
        Assert.False(rig.Check.TryAnswer(q.OwnerProcessId, q.Id, FleetOveruse.RaiseChoice));
        await rig.PollForAsync(TimeSpan.FromMinutes(2));
        Assert.Empty(rig.Raised);
        Assert.Empty(rig.Check.Bookings);
    }

    [Fact]
    public async Task ARaiseOnAnUnmeasuredHold_HoldsWhatItUsesOver_AndLabelsItsOwnId()
    {
        var rig = await RaisedAsync();
        var raised = Assert.Single(rig.Raised);
        Assert.Equal((Box, 4242, 5.0, 0L), (raised.Machine, raised.Pid, raised.Cores, raised.MemMb));
        var b = Assert.Single(rig.Check.Bookings);
        Assert.Equal(("holdid0001", rig.Check.Episodes[0].Incident), (b.HoldId, b.Incident));
        Assert.Equal("raised", rig.Check.Episodes[0].Stage);
        Assert.Contains("raised", rig.Events);
    }

    // ---- the regression: it outlived the burst -----------------------------------------------------

    [Fact]
    public async Task TheBookingEnds_WithinTwoReadingsOfTheBurstEnding_NotWhenTheStepEnds()
    {
        var rig = await RaisedAsync();
        await rig.PollForAsync(TimeSpan.FromMinutes(20));
        Assert.Single(rig.Check.Bookings);           // still over: it stays
        Assert.Empty(rig.Released);

        Nested(rig).CoresNow = 1;                    // the burst ends; the step (the hold's pid) lives on
        await rig.PollAsync();
        Assert.Empty(rig.Released);                  // one reading under is not yet the end
        await rig.PollAsync();
        Assert.Equal(["basebox/holdid0001"], rig.Released);
        Assert.Empty(rig.Check.Bookings);
        Assert.Empty(rig.Holds);
        Assert.Contains("released", rig.Events);
    }

    [Fact]
    public async Task ABurstThatEndsAndComesBack_IsBookedAgainOnlyBySayingSo()
    {
        var rig = await RaisedAsync();
        Nested(rig).CoresNow = 1;
        await rig.PollForAsync(Poll * 3);
        Assert.Empty(rig.Check.Bookings);
        Nested(rig).CoresNow = 9;
        await rig.PollForAsync(TimeSpan.FromMinutes(5));
        Assert.Single(rig.Raised);                   // the new incident asks; it books nothing unasked
        Assert.Empty(rig.Check.Bookings);
    }

    // ---- following the excess ----------------------------------------------------------------------

    [Fact]
    public async Task TheBooking_FollowsTheExcessDown_OnlyOnceReadingsAgree_PlacingTheNewBeforeEndingTheOld()
    {
        var rig = await RaisedAsync(nestedCores: 9);      // 9 - 4 = 5 cores
        Nested(rig).CoresNow = 7;                          // still over 6, excess 3
        await rig.PollForAsync(Poll * (FleetOveruse.ResizeAfter - 1));
        Assert.Single(rig.Raised);                         // two readings are not enough
        await rig.PollAsync();
        Assert.Equal(2, rig.Raised.Count);
        Assert.Equal(3.0, rig.Raised[1].Cores);
        Assert.Equal(["raise:5", "raise:3", "release:holdid0001"], rig.Log);
        var b = Assert.Single(rig.Check.Bookings);
        Assert.Equal(("holdid0002", 3.0), (b.HoldId, b.Cores));
        Assert.Equal(["holdid0002"], rig.Holds.Select(h => h.Id));
    }

    [Fact]
    public async Task TheBooking_FollowsTheExcessUp()
    {
        var rig = await RaisedAsync(nestedCores: 9);
        Nested(rig).CoresNow = 12;                         // excess 8
        await rig.PollForAsync(Poll * FleetOveruse.ResizeAfter);
        Assert.Equal(8.0, rig.Raised[^1].Cores);
        Assert.Equal(["holdid0002"], rig.Holds.Select(h => h.Id));
    }

    [Fact]
    public async Task AFlappingExcess_DoesNotResizeTheBooking()
    {
        var rig = await RaisedAsync(nestedCores: 9);
        for (var i = 0; i < 6; i++)
        {
            Nested(rig).CoresNow = i % 2 == 0 ? 7 : 9;     // the target changes every reading: no streak builds
            await rig.PollAsync();
        }
        Assert.Single(rig.Raised);
        Assert.Empty(rig.Released);
    }

    [Fact]
    public async Task AResizeThatCannotBePlaced_KeepsTheStandingBooking()
    {
        var rig = await RaisedAsync(nestedCores: 9);
        rig.RaiseWorks = false;
        Nested(rig).CoresNow = 7;
        await rig.PollForAsync(Poll * FleetOveruse.ResizeAfter);
        Assert.Equal(["holdid0001"], rig.Holds.Select(h => h.Id));
        Assert.Empty(rig.Released);
    }

    // ---- every way it ends -------------------------------------------------------------------------

    [Fact]
    public async Task TheBooking_EndsWithTheRunItTopsUp()
    {
        var rig = await RaisedAsync();
        rig.Runs.Clear();
        await rig.PollAsync();
        Assert.Equal(["basebox/holdid0001"], rig.Released);
        Assert.Empty(rig.Check.Bookings);
    }

    [Fact]
    public async Task ADaemonThatRestarted_EndsTheBookingTheLastOneLeft_AndOnlyThat()
    {
        var rig = await RaisedAsync();
        // Other holds on the machine: a plain one, one of another daemon (same incident shape), and one this daemon
        // placed under an incident label but which is not a hold of ours by owner.
        rig.Holds.Add(new RigHold("plainhold1", Box, null, null));
        rig.Holds.Add(new RigHold("otherdaemon1", Box, "ov-aaaaaaaaaaaa", "another.instance"));
        rig.Holds.Add(new RigHold("unownedold1", Box, "ov-bbbbbbbbbbbb", null));

        var restarted = rig.NewCheck();
        await restarted.TickAsync(CancellationToken.None);
        Assert.Equal(["basebox/holdid0001"], rig.Released);
        Assert.Equal(["otherdaemon1", "plainhold1", "unownedold1"], rig.Holds.Select(h => h.Id).Order());
        Assert.Empty(restarted.Bookings);
    }

    [Fact]
    public async Task ADaemonThatStops_ReleasesItsBookingsByTheirIds()
    {
        var rig = await RaisedAsync();
        rig.Check.Dispose();
        Assert.Equal(["basebox/holdid0001"], rig.Released);
    }

    [Fact]
    public async Task AMachineOutOfReach_IsGivenUpAfterTheGrace_AndTheHoldEndsOnceItAnswers()
    {
        var rig = await RaisedAsync();
        rig.Reachable = false;
        await rig.PollForAsync(FleetOveruse.UnreachableGrace - Poll);
        Assert.Single(rig.Check.Bookings);                 // for a while it is only waited on
        await rig.PollForAsync(Poll * 2);
        Assert.Empty(rig.Check.Bookings);
        Assert.Empty(rig.ReleaseAttempts);                 // nothing could be reached to release
        Assert.Contains("forgotten", rig.Events);

        rig.Reachable = true;
        await rig.PollAsync();
        Assert.Equal(["basebox/holdid0001"], rig.Released); // the sweep ends it by its label and its own id
    }

    [Fact]
    public async Task AFailedRelease_IsRetriedLater_NotEveryTick()
    {
        var rig = await RaisedAsync();
        rig.ReleaseWorks = false;
        Nested(rig).CoresNow = 1;
        await rig.PollForAsync(Poll * 2);
        Assert.Single(rig.ReleaseAttempts);
        Assert.Single(rig.Check.Bookings);
        await rig.TickOnlyAsync(FleetOveruse.ReleaseRetry / 2);
        Assert.Single(rig.ReleaseAttempts);
        rig.ReleaseWorks = true;
        await rig.TickOnlyAsync(FleetOveruse.ReleaseRetry);
        Assert.Equal(["basebox/holdid0001"], rig.Released);
        Assert.Empty(rig.Check.Bookings);
    }

    // ---- by its own id, never another hold ---------------------------------------------------------

    [Fact]
    public async Task Release_NamesOnlyTheBookingsOwnId_WhateverElseIsHeld()
    {
        var rig = await RaisedAsync();
        rig.Holds.Add(new RigHold("plainhold1", Box, null, null));
        rig.Holds.Add(new RigHold("otherdaemon1", Box, "ov-aaaaaaaaaaaa", "another.instance"));
        Nested(rig).CoresNow = 1;
        await rig.PollForAsync(Poll * 3);
        Assert.Equal(["basebox/holdid0001"], rig.ReleaseAttempts);
    }

    [Fact]
    public async Task AHoldWhoseLabelsAreNotTheBookings_IsForgotten_NeverReleased()
    {
        var rig = await RaisedAsync();
        // The id now names some other hold (tman reused it, or a person relabelled it).
        rig.Holds.Clear();
        rig.Holds.Add(new RigHold("holdid0001", Box, null, null));
        Nested(rig).CoresNow = 1;
        await rig.PollForAsync(Poll * 3);
        Assert.Empty(rig.ReleaseAttempts);
        Assert.Empty(rig.Check.Bookings);
        Assert.Single(rig.Holds);
    }

    [Fact]
    public async Task AHoldThatIsAlreadyGone_IsForgotten_WithoutAReleaseCall()
    {
        var rig = await RaisedAsync();
        rig.Holds.Clear();                                 // released by hand
        await rig.PollForAsync(FleetOveruse.SnapshotLag + Poll);
        Assert.Empty(rig.Check.Bookings);
        Assert.Empty(rig.ReleaseAttempts);
    }

    [Fact]
    public async Task TwoTicksOverOneUnchangedSnapshot_ReleaseTheHoldOnce_AndAFreshSnapshotThatStillListsItReleasesAgain()
    {
        var rig = await RaisedAsync();
        Nested(rig).CoresNow = 1;
        await rig.PollAsync();
        await rig.PollAsync();                              // the second reading under: released here
        Assert.Single(rig.ReleaseAttempts);
        // The fake machine is not polled again, so every tick reads the snapshot that still lists the hold.
        rig.Holds.Add(new RigHold("holdid0001", Box, rig.Raised[0].Incident, Rig.OwnerName));
        await rig.TickOnlyAsync(FleetOveruse.TickEvery);
        await rig.TickOnlyAsync(FleetOveruse.ReleaseRetry * 2);
        Assert.Single(rig.ReleaseAttempts);                 // stale: nothing to act on, however many ticks
        await rig.PollWithoutBurnAsync();                   // a snapshot taken after the release still lists it
        Assert.Equal(2, rig.ReleaseAttempts.Count);
        Assert.Empty(rig.Holds);
        await rig.PollWithoutBurnAsync();                   // and one that does not leaves it alone
        Assert.Equal(2, rig.ReleaseAttempts.Count);
    }
}
