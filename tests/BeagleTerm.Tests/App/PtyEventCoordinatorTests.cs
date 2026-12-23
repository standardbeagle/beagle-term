using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Pty;
using Xunit;

namespace BeagleTerm.Tests.App;

public class PtyEventCoordinatorTests
{
    [Fact]
    public void Constructor_RegistersSessionExitedHandler()
    {
        using var ptyManager = new PtySessionManager();
        var sentMessages = new List<(string type, object payload)>();

        using var coordinator = new PtyEventCoordinator(
            ptyManager,
            (type, payload) => sentMessages.Add((type, payload)),
            _ => { });

        // Simulate a session exit where pty:created was already sent
        coordinator.MarkPtyCreatedSent("session-1");
        ptyManager.RaiseSessionExited("session-1", 0);

        Assert.Contains(sentMessages, m => m.type == "pty:exited");
    }

    [Fact]
    public void SessionExited_DeferredWhenPtyCreatedNotSent()
    {
        using var ptyManager = new PtySessionManager();
        var sentMessages = new List<(string type, object payload)>();

        using var coordinator = new PtyEventCoordinator(
            ptyManager,
            (type, payload) => sentMessages.Add((type, payload)),
            _ => { });

        ptyManager.RaiseSessionExited("session-2", 42);

        // Should NOT send pty:exited immediately
        Assert.DoesNotContain(sentMessages, m => m.type == "pty:exited");
        // Should record deferred exit
        Assert.True(coordinator.DeferredPtyExits.ContainsKey("session-2"));
    }

    // An attach whose session exits mid-attach: the exit is held, and announcing created releases
    // it straight after — not on the 10 s timeout, and never before created.
    [Fact]
    public void AnnounceCreated_ReleasesAHeldExit_RightAfterCreated()
    {
        using var ptyManager = new PtySessionManager();
        var sent = new List<string>();
        using var coordinator = new PtyEventCoordinator(ptyManager, (type, _) => sent.Add(type), _ => { });

        ptyManager.RaiseSessionExited("attached", 7);
        coordinator.AnnounceCreated("attached", () => sent.Add("pty:created"));

        Assert.Equal(["pty:created", "pty:exited"], sent);
        Assert.False(coordinator.DeferredPtyExits.ContainsKey("attached"));
        Assert.False(coordinator.PtyCreatedSent.ContainsKey("attached"));
    }

    // An attach to a session that has already ended: its exit comes before the handler has registered the context.
    [Fact]
    public void AnnounceCreated_OfASessionThatEndedBeforeItWasRegistered_LeavesNoContextBehind()
    {
        using var ptyManager = new PtySessionManager();
        var registered = new HashSet<string>();
        using var coordinator = new PtyEventCoordinator(ptyManager, (_, _) => { }, id => registered.Remove(id));

        ptyManager.RaiseSessionExited("attached", 7);
        registered.Add("attached");
        coordinator.AnnounceCreated("attached", () => { });

        Assert.Empty(registered);
    }

    // The same, on a host so slow that the held exit was told on its timeout first.
    [Fact]
    public void AnnounceCreated_AfterTheExitWasToldOnItsTimeout_SaysNothingMoreAndLeavesNoContext()
    {
        using var ptyManager = new PtySessionManager();
        var registered = new HashSet<string>();
        var sent = new List<string>();
        using var coordinator = new PtyEventCoordinator(ptyManager, (type, _) => sent.Add(type), id => registered.Remove(id));

        ptyManager.RaiseSessionExited("attached", 7);
        coordinator.FlushDeferredPtyExit("attached");
        registered.Add("attached");
        coordinator.FlushDeferredPtyExit("attached"); // the sweep comes by as well, and changes nothing
        Assert.False(coordinator.AnnounceCreated("attached", () => sent.Add("a late created")));

        Assert.Equal(["pty:created", "pty:exited"], sent); // the timeout's own two
        Assert.Empty(registered);
        Assert.False(coordinator.PtyCreatedSent.ContainsKey("attached"));
    }

    // The timeout comes while created is on its way out: the exit waits for created and is told once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnnounceCreated_WhileTheTimeoutComes_TellsCreatedFirstAndTheExitOnce(bool endedBefore)
    {
        using var ptyManager = new PtySessionManager();
        var sent = new List<string>();
        using var coordinator = new PtyEventCoordinator(ptyManager, (type, _) => sent.Add(type), _ => { });

        if (endedBefore) ptyManager.RaiseSessionExited("attached", 7);
        Assert.True(coordinator.AnnounceCreated("attached", () =>
        {
            if (!endedBefore) ptyManager.RaiseSessionExited("attached", 7);
            coordinator.FlushDeferredPtyExit("attached");
            sent.Add("pty:created");
        }));
        coordinator.FlushDeferredPtyExit("attached");

        Assert.Equal(["pty:created", "pty:exited"], sent);
        Assert.False(coordinator.PtyCreatedSent.ContainsKey("attached"));
    }

    [Fact]
    public void AnnounceCreated_WithNothingHeld_SendsCreatedAndMarksIt()
    {
        using var ptyManager = new PtySessionManager();
        var sent = new List<string>();
        using var coordinator = new PtyEventCoordinator(ptyManager, (type, _) => sent.Add(type), _ => { });

        coordinator.AnnounceCreated("live", () => sent.Add("pty:created"));

        Assert.Equal(["pty:created"], sent);
        Assert.True(coordinator.PtyCreatedSent.ContainsKey("live"));
    }

    [Fact]
    public void MarkPtyCreatedSent_TracksSentState()
    {
        using var ptyManager = new PtySessionManager();
        using var coordinator = new PtyEventCoordinator(
            ptyManager,
            (_, _) => { },
            _ => { });

        coordinator.MarkPtyCreatedSent("session-3");

        Assert.True(coordinator.PtyCreatedSent.ContainsKey("session-3"));
    }
}

internal static class PtySessionManagerTestExtensions
{
    public static void RaiseSessionExited(this PtySessionManager manager, string sessionId, int exitCode)
    {
        var field = typeof(PtySessionManager).GetField("SessionExited",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public);
        var handler = field?.GetValue(manager) as EventHandler<PtyExitEventArgs>;
        handler?.Invoke(manager, new PtyExitEventArgs(sessionId, exitCode));
    }
}
