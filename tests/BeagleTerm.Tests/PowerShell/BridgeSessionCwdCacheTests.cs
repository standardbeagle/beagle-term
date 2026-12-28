using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The cwd cache is only legitimate because it has a real invalidation signal: the server reports
/// the working directory on every completion, which is the only moment it can change. These pin
/// that contract — the previous field was refreshed by just one of the two completion
/// notifications, so for any session driven by the terminal it silently held a stale directory.
/// </summary>
public sealed class BridgeSessionCwdCacheTests
{
    private static (BridgeSessionContext Context, FakeBridge Bridge) Build()
    {
        var manager = new FakeBridgeManager();
        var context = new BridgeSessionContext(
            manager, new WslTransportConfig { Distro = "Ubuntu" }, "sess-1")
        {
            SessionManagerId = "sess-1",
        };
        return (context, manager.Bridge);
    }

    /// <summary>Forces the lazy bridge acquisition that attaches tracked notification handlers.</summary>
    private static async Task AttachBridgeAsync(BridgeSessionContext context)
    {
        // Any bridge-using call will do; the fake answers everything with {}.
        await context.GetSessionLocationAsync("sess-1");
    }

    [Theory]
    [InlineData("sm.complete")]
    [InlineData("ps.complete")]
    public async Task CompletionNotification_UpdatesTheCachedCwd(string method)
    {
        // BOTH matter. The old field tracked ps.complete only, and the terminal executes through
        // sm.exec — so the one path users actually drive never refreshed it.
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);

        bridge.SimulateNotification(method, new { sessionId = "sess-1", cwd = "/srv/app" });

        Assert.Equal("/srv/app", context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task CwdFromAnotherSession_IsIgnored()
    {
        // One bridge carries every session on a host, so an unscoped update would let one
        // desktop's `cd` silently relocate another's reported directory.
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);
        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/mine" });

        bridge.SimulateNotification("sm.complete", new { sessionId = "someone-else", cwd = "/theirs" });

        Assert.Equal("/mine", context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task WhereATerminalIs_DoesNotMoveTheSession()
    {
        // process.activity carries the terminal's folder and names its process and manager, never a sessionId. Taken for
        // the session's, an agent started next began in that terminal's folder, or not at all once the folder was gone.
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);
        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/mine" });

        bridge.SimulateNotification("process.activity", new { processId = "p1", sessionManagerId = "sess-1", cwd = "/terminal" });
        bridge.SimulateNotification("process.activity", new { processId = "p2", sessionManagerId = "someone-else", cwd = "/far" });

        Assert.Equal("/mine", context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task NotificationWithoutACwd_LeavesTheCacheAlone()
    {
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);
        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/srv/app" });

        bridge.SimulateNotification("sm.output", new { sessionId = "sess-1", output = "hello" });

        Assert.Equal("/srv/app", context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task LatestCompletionWins()
    {
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);

        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/first" });
        bridge.SimulateNotification("ps.complete", new { sessionId = "sess-1", cwd = "/second" });

        Assert.Equal("/second", context.CachedLocation.Cwd);
    }

    [Fact]
    public async Task Dispose_DetachesTheHandler()
    {
        // The bridge outlives the context (it is shared, managed by the bridge manager), so a
        // leaked subscription would keep a disposed context absorbing another session's traffic.
        var (context, bridge) = Build();
        await AttachBridgeAsync(context);
        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/before" });

        context.Dispose();
        bridge.SimulateNotification("sm.complete", new { sessionId = "sess-1", cwd = "/after" });

        Assert.Equal("/before", context.CachedLocation.Cwd);
    }
}
