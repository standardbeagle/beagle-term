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
    [Fact]
    public async Task A_real_addon_runs_named_and_once_and_ends_when_removed()
    {
        // By name on Windows, so the lookup there is the real one too.
        var (command, args) = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "600", "127.0.0.1" })
            : ("/bin/sh", new[] { "-c", "echo watching; exec sleep 600" });
        await using var server = Daemon.CreateIsolatedForTests();
        var addons = server.AddonsForTests!;
        var added = await addons.AddAsync(new AddonEntry("Feed", command, args, Service: false), replace: false)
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

    [Fact]
    public async Task A_real_service_runs_in_its_folder_and_one_run_by_others_is_only_marked()
    {
        var (command, args) = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "600", "127.0.0.1" })
            : ("/bin/sh", new[] { "-c", "echo watching; exec sleep 600" });
        using var dir = TestTempDir.Create("service");
        await using var server = Daemon.CreateIsolatedForTests();
        var services = server.ServicesForTests!;
        var added = await services.AddAsync(new AddonEntry("Lane", command, args, Service: false, Cwd: dir.Path), replace: false)
            .WaitAsync(TestTimeouts.Hang);
        Assert.Equal(AddonStates.Running, added.State);
        var live = Assert.Single(server.ProcessHandlerForTests.LiveProcesses(), p => p.Id == added.ProcessId);
        Assert.Equal("service Lane", live.GivenName);
        Assert.Equal(dir.Path, live.LaunchCwd);
        Assert.Equal(["service:lane"], server.ProcessHandlerForTests.TagsOf(live.Id));
        // The add-ons' supervisor knows nothing of it.
        await server.AddonsForTests!.ReconcileAsync().WaitAsync(TestTimeouts.Hang);
        Assert.Contains(server.ProcessHandlerForTests.LiveProcesses(), p => p.Id == added.ProcessId);

        await services.AddAsync(new AddonEntry("theirs", command, args, Outside: true), replace: false).WaitAsync(TestTimeouts.Hang);
        Assert.True(server.ProcessHandlerForTests.TagOutsideService(live.Id, SupervisedKind.OutsideTag("theirs")));
        Assert.False(server.ProcessHandlerForTests.TagOutsideService("gone", SupervisedKind.OutsideTag("theirs")));
        Assert.Equal(added.ProcessId, (await services.ListAsync()).Addons.Single(v => v.Name == "theirs").ProcessId);

        // A terminal that it is not in any more is an ordinary one again.
        var other = await server.AddonsForTests!.AddAsync(new AddonEntry("Feed", command, args, Service: false), replace: false).WaitAsync(TestTimeouts.Hang);
        var next = server.ProcessHandlerForTests.LiveProcesses().Single(p => p.Id == other.ProcessId);
        Assert.False(next.IsService);
        Assert.True(server.ProcessHandlerForTests.TagOutsideService(next.Id, SupervisedKind.OutsideTag("theirs")));
        Assert.True(next.IsService);
        Assert.Equal(["service:lane"], server.ProcessHandlerForTests.TagsOf(live.Id));
        Assert.True(live.IsService); // still this server's own
        await services.RemoveAsync("theirs").WaitAsync(TestTimeouts.Hang);
        Assert.False(next.IsService);
        Assert.Equal(["addon:feed"], server.ProcessHandlerForTests.TagsOf(next.Id));

        var nowhere = await services.AddAsync(new AddonEntry("lost", command, args, Service: false, Cwd: Path.Combine(dir.Path, "none")), replace: false)
            .WaitAsync(TestTimeouts.Hang);
        Assert.Equal(AddonStates.Backoff, nowhere.State);
        Assert.Contains("folder", nowhere.LastError);
    }
}
