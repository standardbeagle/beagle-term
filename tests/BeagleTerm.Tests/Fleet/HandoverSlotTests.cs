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

    // ---- handing the booking on in place (tman hold transfer) -------------------------------------------

    private const string TransferHelp = "usage: tman hold [--slots N] [--pid <pid>] [--running] [--wait] [--json]\n" +
        "       tman hold transfer <hold-id>... --to <pid> [--from <pid>]";

    /// <summary>Allocations whose tman can transfer a hold; every tman command a hold runs is recorded and answered by <paramref name="answer"/>.</summary>
    private static async Task<(FleetAllocations Alloc, List<string[]> Calls)> AllocationsWithTransfer(FakeLauncher launcher,
        Func<IReadOnlyList<string>, int>? answer = null, string help = TransferHelp)
    {
        var alloc = await NewAllocations(launcher);
        var poller = alloc.Poller(alloc.LocalMachine)!;
        var inner = poller.Run;
        poller.Run = (t, args, timeout, ct) => args[0] == "help"
            ? Task.FromResult(new TmanResult(0, help, "", false, false))
            : inner(t, args, timeout, ct);
        poller.ResetCapsForTests();
        await poller.PollOnceAsync(CancellationToken.None);
        var calls = new List<string[]>();
        alloc.Holds.RunTman = (_, args, _, _) =>
        {
            lock (calls) calls.Add(args.ToArray());
            return Task.FromResult(new TmanResult(answer?.Invoke(args) ?? 0, "", "", false, false));
        };
        return (alloc, calls);
    }

    private static string[][] Snapshot(List<string[]> calls) { lock (calls) return calls.ToArray(); }

    /// <summary>A detached (--wait) agent hold the gate admitted, bound to <paramref name="processId"/>.</summary>
    private static async Task<FleetHold> AdmittedDetached(FleetAllocations alloc, FakeLauncher launcher, string processId, string tmanId)
    {
        var gate = alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None);
        await UntilAsync(() => alloc.Holds.List().Count == 1);
        Assert.Contains("--wait", launcher.Last().Args);
        launcher.Last().Say($$"""{"schema":1,"event":"admitted","id":"{{tmanId}}","queue":"agents"}""");
        var outcome = await gate.WaitAsync(Bound);
        alloc.Holds.Bind(outcome.Hold!, processId);
        return outcome.Hold!;
    }

    [Fact]
    public async Task TheDonor_HandsTheBookingToTheSuccessor_AndNeverGivesItBack()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher);
        using var scope = alloc;
        var hold = await AdmittedDetached(alloc, launcher, "p-agent", "t00000000001");

        // the manifest names the booking itself
        var slot = alloc.AgentSlotFor("p-agent")!;
        Assert.Equal("t00000000001", slot.TmanId);
        Assert.Equal(hold.Label, slot.HoldLabel);

        Assert.Equal(1, await alloc.TransferHandedOverAsync(["t00000000001"], 777, CancellationToken.None).WaitAsync(Bound));
        var transfer = Assert.Single(Snapshot(calls));
        Assert.Equal(new[] { "hold", "transfer", "t00000000001", "--from", alloc.Holds.OwnerPid.ToString(), "--to", "777" }, transfer);
        Assert.Empty(alloc.Holds.List());

        // letting go of the terminal afterwards ends nothing in tman: the booking is the successor's
        alloc.ReleaseHandedOver(["p-agent"]);
        alloc.Holds.Dispose();
        await Task.Delay(100);
        Assert.DoesNotContain(Snapshot(calls), c => c[0] is "release" or "kill");
        Assert.False(launcher.Last().Stopped);
    }

    [Fact]
    public async Task ABookingThatDidNotMove_IsGivenBackAsBefore()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher, args => args[0] == "hold" ? 1 : 0);
        using var scope = alloc;
        await AdmittedDetached(alloc, launcher, "p-agent", "t00000000002");

        Assert.Equal(0, await alloc.TransferHandedOverAsync(["t00000000002"], 777, CancellationToken.None).WaitAsync(Bound));
        Assert.Single(alloc.Holds.List());
        alloc.ReleaseHandedOver(["p-agent"]);
        await UntilAsync(() => Snapshot(calls).Any(c => c is ["release", "t00000000002"]));
    }

    [Fact]
    public async Task ATmanWithoutTransfer_IsNeverAskedToTransfer()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher, help: "usage: tman hold [--slots N] [--pid <pid>] [--running] [--wait] [--json]");
        using var scope = alloc;
        await AdmittedDetached(alloc, launcher, "p-agent", "t00000000003");
        Assert.False(alloc.Poller(alloc.LocalMachine)!.Last.Caps.HoldTransfer);

        Assert.Equal(0, await alloc.TransferHandedOverAsync(["t00000000003"], 777, CancellationToken.None).WaitAsync(Bound));
        Assert.DoesNotContain(Snapshot(calls), c => c[0] == "hold");
    }

    [Fact]
    public async Task TheAdopter_ClaimsTheHandedBooking_UnderItsLabel_AndBooksNothing()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher);
        using var scope = alloc;
        var donorGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alloc.WaitForDonorExit = (_, _) => donorGone.Task;
        var handed = Slot with { TmanId = "t00000000004", HoldLabel = "fa-0123456789ab.2" };

        var booking = alloc.BookAdoptedSlotsAsync([("p-agent", handed)], 4242, _ => true);
        await Task.Delay(100);
        Assert.Empty(Snapshot(calls)); // the donor has not let go yet
        donorGone.SetResult();
        await booking.WaitAsync(Bound);

        var claim = Assert.Single(Snapshot(calls));
        Assert.Equal(new[] { "hold", "transfer", "t00000000004", "--to", alloc.Holds.OwnerPid.ToString() }, claim);
        Assert.Empty(launcher.Started);
        var hold = Assert.Single(alloc.Holds.List());
        Assert.Equal("p-agent", hold.BoundProcessId);
        Assert.Equal("held", hold.State);
        Assert.Equal("fa-0123456789ab.2", hold.Label); // tman's reports still name it
        Assert.Equal("t00000000004", hold.TmanId);
        Assert.True(hold.Detached);

        // a later upgrade hands the same booking on again
        Assert.Equal(handed, alloc.AgentSlotFor("p-agent"));
    }

    [Fact]
    public async Task TheAdopter_BooksAgain_WhenTheHandedBookingIsGone()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher, args => args[0] == "hold" ? 1 : 0);
        using var scope = alloc;
        alloc.WaitForDonorExit = (_, _) => Task.CompletedTask;

        await alloc.BookAdoptedSlotsAsync([("p-agent", Slot with { TmanId = "t00000000005", HoldLabel = "fa-0123456789ab" })], 4242, _ => true)
            .WaitAsync(Bound);
        Assert.Single(Snapshot(calls));
        var rebooked = Assert.Single(launcher.Started);
        Assert.Contains("--running", rebooked.Args);
        Assert.Equal("p-agent", Assert.Single(alloc.Holds.List()).BoundProcessId);
    }

    [Fact]
    public async Task AHandedBooking_ForATerminalThatEndedFirst_GoesBack()
    {
        var launcher = new FakeLauncher();
        var (alloc, calls) = await AllocationsWithTransfer(launcher);
        using var scope = alloc;
        var donorGone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alloc.WaitForDonorExit = (_, _) => donorGone.Task;

        var booking = alloc.BookAdoptedSlotsAsync([("p-gone", Slot with { TmanId = "t00000000006", HoldLabel = "fa-0123456789ab" })], 4242,
            _ => false);
        alloc.OnProcessGone("p-gone");
        donorGone.SetResult();
        await booking.WaitAsync(Bound);
        Assert.Empty(launcher.Started);
        Assert.Empty(alloc.Holds.List());
        await UntilAsync(() => Snapshot(calls).Any(c => c is ["release", "t00000000006"]));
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
