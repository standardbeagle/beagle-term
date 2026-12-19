using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A replace flow ends however its daemon goes. The plan it drains for lives only in that daemon's memory, so once a
/// DIFFERENT daemon answers for the host — replaced by the flow, by the installer, by <c>tman stop-daemon</c>, or by a
/// crash and a restart — the flow is over: it continues, and what it held starts on the daemon that is up now. A flow
/// that stayed in Drain after its daemon was replaced from outside is what kept "will be replaced once its terminals are
/// idle" on screen about a host that already had been.
/// </summary>
public sealed class ReplaceFlowEndTests
{
    private const string Host = "beagle@buildhost3:22";

    private static HeldRequest Spawn() => new("process.spawn", "corr-1", "sm-1", "claude", "/home/u");

    [Fact]
    public async Task ADrainWhoseDaemonIsReplacedFromOutside_Continues_AndReleasesWhatItHeld()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", working: 2, needsInput: 0);
        var held = flows.TryHold(Host, "sd-1", Spawn())!;

        // The installer stopped the old daemon and the host reconnected on a new one.
        flows.DaemonSeen(Host, "d-new");

        Assert.Equal(ReplaceFlowPhase.Continue, flows.PhaseOf(Host));
        Assert.Equal(HoldOutcome.Continue, await flows.WaitAsync(held, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void AReplaceWhoseNewDaemonIsSeen_Continues_EvenBeforeTheReplacerSaysSo()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", 0, 0);
        flows.Replace(Host);

        flows.DaemonSeen(Host, "d-new");
        Assert.Equal(ReplaceFlowPhase.Continue, flows.PhaseOf(Host));

        // The replacer's own Continue afterwards is a no-op, not a second change.
        var changes = 0;
        flows.Changed += (_, _) => changes++;
        flows.Continue(Host);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void TheSameDaemonAnsweringAgain_IsNotAnEnd()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", 1, 0);

        // A reconnect after a network blip reaches the same daemon: the drain goes on.
        flows.DaemonSeen(Host, "d-old");

        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf(Host));
    }

    [Fact]
    public void AFlowBegunBeforeAnyDaemonWasSeen_TakesTheFirstAsItsOwn_AndEndsOnTheNext()
    {
        var flows = new ReplaceFlows();
        flows.Drain(Host, "sd-1", 1, 0);

        flows.DaemonSeen(Host, "d-first");
        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf(Host));

        flows.DaemonSeen(Host, "d-second");
        Assert.Equal(ReplaceFlowPhase.Continue, flows.PhaseOf(Host));
    }

    [Fact]
    public void AnEndedFlow_IsNotMovedAgain()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", 1, 0);
        flows.Cancel(Host);

        flows.DaemonSeen(Host, "d-new");

        Assert.Equal(ReplaceFlowPhase.Cancelled, flows.PhaseOf(Host));
    }

    [Fact]
    public void AnUnknownDaemon_ProvesNothing()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", 1, 0);

        flows.DaemonSeen(Host, null);
        flows.DaemonSeen(Host, "");

        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf(Host));
    }

    [Fact]
    public void TheLedger_TellsTheFlowsEveryDaemonItNotes()
    {
        var flows = new ReplaceFlows();
        var ledger = new DaemonInstanceLedger { Flows = flows };
        ledger.Note(Host, "d-old");
        flows.Drain(Host, "sd-1", 1, 0);

        ledger.Note(Host, "d-new");

        Assert.Equal("d-new", ledger.For(Host));
        Assert.Equal(ReplaceFlowPhase.Continue, flows.PhaseOf(Host));
    }

    [Fact]
    public void OtherHosts_AreUntouched()
    {
        var flows = new ReplaceFlows();
        flows.DaemonSeen(Host, "d-old");
        flows.Drain(Host, "sd-1", 1, 0);

        flows.DaemonSeen("local", "d-local-1");
        flows.DaemonSeen("local", "d-local-2");

        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf(Host));
        Assert.Null(flows.PhaseOf("local"));
    }
}
