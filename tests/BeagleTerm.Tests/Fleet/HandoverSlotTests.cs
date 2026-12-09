using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// An agent terminal's slot across a live upgrade (FleetAllocations.Handover): the donor describes the slot in the
/// manifest and gives it back when the terminal is handed over; the adopter books it again, as running work, only
/// once the donor has gone, exactly once, and not for a terminal that ended meanwhile. One host's successor took
/// eight holds for five agents while the donor's five stayed booked, and the agents queue starved.
/// </summary>
public sealed class HandoverSlotTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private static readonly HandedAgentSlot Slot = new("claude", "lead", "p-parent");

    private static async Task<FleetAllocations> AllocationsWithRunning(FakeLauncher launcher)
    {
        var alloc = await NewAllocations(launcher);
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var inner = poller.Run;
        poller.Run = (t, args, timeout, ct) => args[0] == "help"
            ? Task.FromResult(new TmanResult(0, "usage: tman hold [--slots N] [--pid <pid>] [--running]", "", false, false))
            : inner(t, args, timeout, ct);
        poller.ResetCapsForTests();
        await poller.PollOnceAsync(CancellationToken.None);
        return alloc;
    }

    [Fact]
    public async Task TheDonor_DescribesAHandedTerminalsSlot_AndGivesItBack()
    {
        var launcher = new FakeLauncher();
        using var alloc = await NewAllocations(launcher);
        var gate = alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None);
        await UntilAsync(() => alloc.Holds.List().Count == 1);
        launcher.Last().Say("tman: holding 1 slot in agents");
        var outcome = await gate.WaitAsync(Bound);
        alloc.Holds.Bind(outcome.Hold!, "p-agent");

        Assert.Equal(Slot, alloc.AgentSlotFor("p-agent"));
        Assert.Null(alloc.AgentSlotFor("p-other"));

        alloc.ReleaseHandedOver(["p-agent"]);
        Assert.True(launcher.Last().Stopped, "the donor's booking ends when the terminal is handed over");
        Assert.Empty(alloc.Holds.List());
    }

    [Fact]
    public async Task TheAdopter_BooksOnceTheDonorHasGone_AsRunningWork_Once()
    {
        var launcher = new FakeLauncher();
        using var alloc = await AllocationsWithRunning(launcher);
        var donorGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alloc.WaitForDonorExit = (_, _) => donorGone.Task;

        var booking = alloc.BookAdoptedSlotsAsync([("p-agent", Slot)], 4242, _ => true);
        await Task.Delay(200);
        Assert.Empty(launcher.Started); // never beside the donor's own booking
        // A second upgrade before the booking hands the slot on.
        Assert.Equal(Slot, alloc.AgentSlotFor("p-agent"));

        donorGone.SetResult();
        await booking.WaitAsync(Bound);
        var hold = Assert.Single(alloc.Holds.List());
        Assert.Equal("p-agent", hold.BoundProcessId);
        var args = launcher.Last().Args;
        Assert.Contains("--running", args);
        Assert.Contains("parent=p-parent", args);
        Assert.Contains("agent=lead", args);
        Assert.Equal(Slot, alloc.AgentSlotFor("p-agent"));

        // Handed the same terminal again (a repeated adoption): never a second booking.
        await alloc.BookAdoptedSlotsAsync([("p-agent", Slot)], 4242, _ => true).WaitAsync(Bound);
        Assert.Single(alloc.Holds.List());
    }

    [Fact]
    public async Task AnAdoptedTerminalThatEndedFirst_IsNotBooked()
    {
        var launcher = new FakeLauncher();
        using var alloc = await AllocationsWithRunning(launcher);
        var donorGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alloc.WaitForDonorExit = (_, _) => donorGone.Task;

        var booking = alloc.BookAdoptedSlotsAsync([("p-gone", Slot), ("p-dead", Slot)], 4242, id => id != "p-dead");
        alloc.OnProcessGone("p-gone");
        Assert.Null(alloc.AgentSlotFor("p-gone"));
        donorGone.SetResult();
        await booking.WaitAsync(Bound);
        Assert.Empty(launcher.Started);
        Assert.Empty(alloc.Holds.List());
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
