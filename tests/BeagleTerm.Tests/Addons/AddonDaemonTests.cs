using BeagleTerm.SessionServer.Addons;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Addons;

/// <summary>
/// An add-on as the daemon itself runs it (<see cref="DaemonAddonHost"/>): a real program in a terminal of the daemon's, named
/// and tagged, taken back rather than doubled by the next supervisor, and ended when it is removed. The lifecycle's cases are
/// <see cref="AddonSupervisorTests"/>', on a fake host.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AddonDaemonTests
{
    [SkippableFact]
    public async Task A_real_addon_runs_named_and_once_and_ends_when_removed()
    {
        Skip.If(OperatingSystem.IsWindows(), "runs /bin/sh");
        await using var server = Daemon.CreateIsolatedForTests();
        var addons = server.AddonsForTests!;
        var added = await addons.AddAsync(new AddonEntry("Feed", "/bin/sh", ["-c", "echo watching; exec sleep 600"], Service: false), replace: false)
            .WaitAsync(TestTimeouts.Hang);
        Assert.Equal(AddonStates.Running, added.State);

        var live = Assert.Single(server.ProcessHandlerForTests.LiveProcesses(), p => p.Id == added.ProcessId);
        Assert.Equal("add-on Feed", live.GivenName);
        Assert.Equal(["addon:feed"], server.ProcessHandlerForTests.TagsOf(live.Id));

        await addons.ReconcileAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(added.ProcessId, Assert.Single((await addons.ListAsync()).Addons).ProcessId);

        await addons.RemoveAsync("feed").WaitAsync(TestTimeouts.Hang);
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (server.ProcessHandlerForTests.LiveProcesses().Any(p => p.Id == added.ProcessId))
        {
            Assert.True(DateTime.UtcNow < deadline, "the removed add-on still runs");
            await Task.Delay(50);
        }
    }
}
