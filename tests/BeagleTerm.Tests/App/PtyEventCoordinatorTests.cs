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
