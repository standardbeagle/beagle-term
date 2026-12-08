using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A terminal's tman bookings across a live upgrade (FleetAllocations.Handover): the donor describes them in the
/// manifest and gives them back when the terminal is handed over; the adopter books them again, as running work,
/// only once the donor has gone, exactly once, not for a terminal that ended meanwhile, and a second upgrade before
/// that hands them on. One host's successor took eight holds for five agents while the donor's five stayed booked,
/// and the agents queue starved.
/// </summary>
public sealed class HandoverSlotTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private static async Task<FleetHold> AdmittedAgentSlot(FleetAllocations alloc, FakeLauncher launcher, string processId)
    {
        var gate = alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None);
        await UntilAsync(() => alloc.Holds.List().Count == 1);
        launcher.Last().Say("tman: holding 1 slot in agents");
        var outcome = await gate.WaitAsync(Bound);
        alloc.Holds.Bind(outcome.Hold!, processId);
        return outcome.Hold!;
    }

    // An adopter whose tman has `hold --running`, and whose donor exits when the test says so.
    private static async Task<(FleetAllocations Alloc, TaskCompletionSource DonorGone)> Adopter(FakeLauncher launcher)
    {
        var alloc = await NewAllocations(launcher);
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var inner = poller.Run;
        poller.Run = (t, args, timeout, ct) => args[0] == "help"
            ? Task.FromResult(new TmanResult(0, "usage: tman hold [--slots N] [--pid <pid>] [--running]", "", false, false))
            : inner(t, args, timeout, ct);
        poller.ResetCapsForTests();
        await poller.PollOnceAsync(CancellationToken.None);
        var donorGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alloc.WaitForDonorExit = (_, _) => donorGone.Task;
        return (alloc, donorGone);
    }

    private static HandedSlot AgentSlot => new("agent", "agents", null, null, 1, "claude", "lead", "p-parent", null,
        Bound: true, HolderName: null);

    [Fact]
    public async Task TheDonor_DescribesATerminalsAgentSlot_AndGivesItBack()
    {
        var launcher = new FakeLauncher();
        using var donor = await NewAllocations(launcher);
        await AdmittedAgentSlot(donor, launcher, "p-agent");

        var slot = Assert.Single(donor.HandoverSlotsOf("p-agent")!);
        Assert.True(slot.Bound);
        Assert.Equal("agent", slot.Kind);
        Assert.Equal("agents", slot.Queue);
        Assert.Equal("p-parent", slot.Parent);
        Assert.Null(donor.HandoverSlotsOf("p-shell"));

        donor.ReleaseHandedOver(["p-agent"]);
        Assert.True(launcher.Last().Stopped, "the donor's booking ends when the terminal is handed over");
        Assert.Null(donor.HandoverSlotsOf("p-agent"));
    }

    [Fact]
    public async Task TheAdopter_BooksOnceTheDonorHasGone_AsRunningWork_Once()
    {
        var launcher = new FakeLauncher();
        var (adopter, donorGone) = await Adopter(launcher);
        using var _ = adopter;

        var booking = adopter.BookAdoptedAsync([("p-agent", [AgentSlot])], 4242, _ => true);
        await Task.Delay(200);
        Assert.Empty(launcher.Started); // never beside the donor's own booking
        // A second upgrade before the booking hands the slot on as it came.
        Assert.Equal(AgentSlot, Assert.Single(adopter.HandoverSlotsOf("p-agent")!));

        donorGone.SetResult();
        await booking.WaitAsync(Bound);
        var hold = Assert.Single(adopter.Holds.List());
        Assert.Equal("p-agent", hold.BoundProcessId);
        var args = launcher.Last().Args;
        Assert.Equal(new[] { "hold", "--queue", "agents", "--slots", "1" }, args.Take(5));
        Assert.Contains("--running", args);
        Assert.Contains("parent=p-parent", args);
        Assert.Contains("agent=lead", args);
        Assert.True(Assert.Single(adopter.HandoverSlotsOf("p-agent")!).Bound);

        // Handed the same terminal again (a repeated adoption, a retry): never a second booking.
        await adopter.BookAdoptedAsync([("p-agent", [AgentSlot])], 4242, _ => true).WaitAsync(Bound);
        Assert.Single(adopter.Holds.List());

        // And it ends with the terminal, as the donor's did.
        adopter.OnProcessGone("p-agent");
        Assert.Empty(adopter.Holds.List());
    }

    [Fact]
    public async Task AReservationTheTerminalHeld_IsBookedAgainUnderTheSameHolder()
    {
        var launcher = new FakeLauncher();
        var (adopter, donorGone) = await Adopter(launcher);
        using var _ = adopter;
        donorGone.SetResult();
        var slot = new HandedSlot("build", null, 4, 4096, null, null, "lead", null, null, Bound: false, HolderName: "lead");

        await adopter.BookAdoptedAsync([("p-agent", [slot])], 4242, _ => true).WaitAsync(Bound);

        var hold = Assert.Single(adopter.Holds.List());
        Assert.Null(hold.BoundProcessId);
        Assert.Equal("p-agent", hold.Spec.Holder!.ProcessId);
        Assert.Equal(FleetHolder.LocalHost, hold.Spec.Holder.Host);
        Assert.Contains("--running", launcher.Last().Args);
    }

    [Fact]
    public async Task AnAdoptedTerminalThatEndedFirst_IsNotBooked()
    {
        var launcher = new FakeLauncher();
        var (adopter, donorGone) = await Adopter(launcher);
        using var _ = adopter;

        var booking = adopter.BookAdoptedAsync([("p-gone", [AgentSlot]), ("p-dead", [AgentSlot])], 4242, id => id != "p-dead");
        adopter.OnProcessGone("p-gone");
        Assert.Null(adopter.HandoverSlotsOf("p-gone"));
        donorGone.SetResult();
        await booking.WaitAsync(Bound);
        Assert.Empty(launcher.Started);
        Assert.Empty(adopter.Holds.List());
    }

    [Fact]
    public void Running_IsAskedOnlyOfATmanThatHasIt()
    {
        var spec = new ReserveSpec("box", "agents", "agent", Slots: 1, Running: true);
        var queues = new HashSet<string>(["agents"], StringComparer.Ordinal);
        var withRunning = new TmanCaps("ok", queues, queues, HoldJson: false, Watch: false, HoldRunning: true);
        Assert.Contains("--running", FleetHolds.HoldArgs(spec, "fa-1", withRunning, ownerPid: 1));
        Assert.DoesNotContain("--running", FleetHolds.HoldArgs(spec, "fa-1", withRunning with { HoldRunning = false }, ownerPid: 1));
        Assert.DoesNotContain("--running", FleetHolds.HoldArgs(spec with { Running = false }, "fa-1", withRunning, ownerPid: 1));
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException("did not happen in time");
            await Task.Delay(10);
        }
    }
}
