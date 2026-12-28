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

    /// <summary>The window attaches before it has said what it is: until it does, what it took is guarded as a window's all the same.</summary>
    [Fact]
    public async Task AClientThatTookIt_CountsAsTheWindow_UntilItSaysItIsOne_OrAMinuteHasPassed()
    {
        var clock = new FakeTimeProvider();
        await using var window = NewClient();
        await using var agent = NewClient();
        var callers = new CallerDirectory(new System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient> { [window.Id] = window, [agent.Id] = agent });
        window.Callers = agent.Callers = callers;

        var plain = NewPump(clock);
        Assert.True(plain.TryClaim(window, takeover: null, holdForPaint: true, admit: null, out _));
        Assert.False(callers.IsWindow(window.Id)); // it took nothing of the window's

        var pump = NewPump(clock);
        pump.KeepForWindow();
        Assert.True(pump.TryClaim(window, takeover: null, holdForPaint: true, admit: null, out _));
        Assert.False(window.IsWindow);
        Assert.True(OwnershipGuard.IsUserHeld(pump.GuardedBy, agent));
        Assert.True(pump.IsWindowHeld); // a second upgrade now hands it on as the window's
        Assert.False(OwnershipGuard.IsUserHeld(OwnershipGuard.ReturningWindow, window)); // and it may act on what is still kept for it
        Assert.True(OwnershipGuard.IsUserHeld(OwnershipGuard.ReturningWindow, agent));

        clock.Advance(PtyOutputPump.WindowReturnLimit);
        Assert.False(OwnershipGuard.IsUserHeld(pump.GuardedBy, agent));
        Assert.True(window.TryDeclareWindow());
        Assert.True(OwnershipGuard.IsUserHeld(pump.GuardedBy, agent));
    }

    /// <summary>A remote window that takes one kept terminal does not get to act on the others: those are the desktop window's.</summary>
    [Fact]
    public async Task ADeclaredWindow_IsOnlyWhatItSaidItIs()
    {
        var pump = NewPump(new FakeTimeProvider());
        pump.KeepForWindow();
        await using var remote = NewClient();
        Assert.True(remote.TryDeclareWindow(WindowOrigin.Remote));
        Assert.True(pump.TryClaim(remote, takeover: null, holdForPaint: true, admit: null, out _));
        Assert.False(remote.IsReturningWindow);
        Assert.True(pump.IsWindowHeld);
    }

    [Fact]
    public async Task AClientThatTookIt_AndThenShowsATerminalsToken_IsNoWindow()
    {
        var pump = NewPump(new FakeTimeProvider());
        pump.KeepForWindow();
        await using var client = NewClient();
        Assert.True(pump.TryClaim(client, takeover: null, holdForPaint: true, admit: null, out _));
        client.MarkProcessCaller();
        Assert.False(client.IsReturningWindow);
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
