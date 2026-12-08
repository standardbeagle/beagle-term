using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Helpers;
using Xunit;
using static BeagleTerm.Tests.Fleet.FleetAllocationRpcTests;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// A live upgrade carries a terminal's tman bookings to the adopter, which books each again ONCE: a terminal
/// keeps exactly the agent slot it had, never two, and the donor's bookings end with the donor.
/// </summary>
public sealed class FleetHandoverSlotsTests
{
    private static async Task<FleetHold> AdmittedAgentSlot(FleetAllocations alloc, FakeLauncher launcher, string processId)
    {
        var gate = alloc.AdmitAgentAsync("claude", "lead", "p-parent", null, null, CancellationToken.None);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (alloc.Holds.List().Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        launcher.Last().Say("tman: holding 1 slot in agents");
        var outcome = await gate.WaitAsync(TestTimeouts.Hang);
        alloc.Holds.Bind(outcome.Hold!, processId);
        return outcome.Hold!;
    }

    [Fact]
    public async Task TheDonor_DescribesATerminalsAgentSlot_AndNothingForAnotherTerminal()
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
    }

    [Fact]
    public async Task TheAdopter_BooksAHandedSlotAgain_Once_BoundToTheTerminal()
    {
        var donorLauncher = new FakeLauncher();
        using var donor = await NewAllocations(donorLauncher);
        await AdmittedAgentSlot(donor, donorLauncher, "p-agent");
        var slots = donor.HandoverSlotsOf("p-agent")!;

        var launcher = new FakeLauncher();
        using var adopter = await NewAllocations(launcher);
        await adopter.RebookHandedAsync("p-agent", slots, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        // A second delivery of the same terminal's bookings (a retry, a second hop) takes nothing more.
        await adopter.RebookHandedAsync("p-agent", slots, CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        var hold = Assert.Single(adopter.Holds.List());
        Assert.Equal("p-agent", hold.BoundProcessId);
        var args = Assert.Single(launcher.Started).Args;
        Assert.Equal(new[] { "hold", "--queue", "agents", "--slots", "1" }, args.Take(5));
        Assert.Contains("kind=agent", args);

        // And it ends with the terminal, as the donor's did.
        adopter.OnProcessGone("p-agent");
        Assert.Empty(adopter.Holds.List());
    }

    [Fact]
    public async Task AReservationTheTerminalHeld_IsBookedAgainUnderTheSameHolder()
    {
        var launcher = new FakeLauncher();
        using var adopter = await NewAllocations(launcher);
        var slot = new BeagleTerm.SessionServer.LiveUpgrade.HandedSlot("build", null, 4, 4096, null, null, "lead", null, null,
            Bound: false, HolderName: "lead");

        await adopter.RebookHandedAsync("p-agent", [slot], CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        var hold = Assert.Single(adopter.Holds.List());
        Assert.Null(hold.BoundProcessId);
        Assert.Equal("p-agent", hold.Spec.Holder!.ProcessId);
        Assert.Equal(FleetHolder.LocalHost, hold.Spec.Holder.Host);
    }
}
