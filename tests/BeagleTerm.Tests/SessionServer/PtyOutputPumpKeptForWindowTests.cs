using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal handed over in a live upgrade is guarded as the user's until the window that held it is back
/// (tests/Statewalk/models/checked/hold-through-upgrade.kdl).
/// </summary>
public class PtyOutputPumpKeptForWindowTests
{
    private static ServerClient NewClient() =>
        new(new StreamReader(new MemoryStream()), new StreamWriter(Stream.Null) { AutoFlush = true });

    private static PtyOutputPump NewPump(TimeProvider clock) =>
        new("t", hasScreen: true, 80, 24, DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks,
            new OutputNotificationFrame("process.output", "processId", "t")) { StallClock = clock };

    [Fact]
    public async Task ItIsTheWindows_UntilAClientAttaches_AndNoAgentAttachesFirst()
    {
        var pump = NewPump(new FakeTimeProvider());
        pump.BindInitial(null);
        Assert.Null(pump.GuardedBy);

        pump.KeepForWindow();
        Assert.Equal(OwnershipGuard.ReturningWindow, pump.GuardedBy);
        Assert.Equal(OwnershipGuard.ReturningWindow, pump.LiveGuardedBy);
        Assert.Null(pump.AttachedClientId); // nobody is said to be attached
        Assert.True(pump.IsWindowHeld); // a second upgrade before the window is back hands the same on

        await using var agent = NewClient();
        agent.MarkProcessCaller();
        Assert.False(pump.TryClaim(agent, takeover: OwnershipGuard.ReturningWindow, holdForPaint: true, admit: null, out _));

        await using var window = NewClient();
        Assert.True(pump.TryClaim(window, takeover: null, holdForPaint: true, admit: null, out _));
        Assert.Equal(window.Id, pump.GuardedBy);

        Assert.True(pump.ReleaseIf(window));
        Assert.Null(pump.GuardedBy); // detached, like any other
        Assert.False(pump.IsWindowHeld);
    }

    [Fact]
    public void AWindowThatDoesNotComeBack_LeavesItToAnyone()
    {
        var clock = new FakeTimeProvider();
        var pump = NewPump(clock);
        pump.KeepForWindow();
        clock.Advance(PtyOutputPump.WindowReturnLimit - TimeSpan.FromSeconds(1));
        Assert.Equal(OwnershipGuard.ReturningWindow, pump.GuardedBy);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(pump.GuardedBy);
        Assert.Null(pump.LiveGuardedBy);
        Assert.False(pump.IsWindowHeld);
    }
}
