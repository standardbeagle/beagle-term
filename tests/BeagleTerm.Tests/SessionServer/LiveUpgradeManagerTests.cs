using BeagleTerm.SessionServer.LiveUpgrade;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The pure halves of a live upgrade's manager and exit rules: which managers an adopter rebuilds, and that a donor
/// that handed its terminals on stops even when its requester cannot be answered.
/// </summary>
public sealed class LiveUpgradeManagerTests
{
    private static HandedProcess Terminal(string id, string sm, string? cwd = null) => new()
    {
        Id = id, SessionManagerId = sm, Pid = 1, MasterFd = 0, Command = "bash", LaunchCwd = cwd,
    };

    [Fact]
    public void ATerminalWhoseManagerWasNotHanded_GetsItRebuiltUnderTheSameId_Unindexed()
    {
        var manifest = new HandoverManifest
        {
            Processes = [Terminal("p-1", "sm-orphan", "/home/u/repo"), Terminal("p-2", "sm-orphan"), Terminal("p-3", "sm-handed")],
            Managers = [new HandedManager("sm-handed", "key:tab", "Local", null, "/home/u")],
        };

        var managers = Daemon.ManagersToRebuild(manifest);

        Assert.Equal(["sm-handed", "sm-orphan"], managers.Select(m => m.Id));
        Assert.Equal("key:tab", managers[0].IndexKey);
        var orphan = managers[1];
        Assert.Null(orphan.IndexKey);
        Assert.Equal("/home/u/repo", orphan.Cwd);
    }

    [Fact]
    public void AnOlderDonorThatHandedNoManagers_StillGetsEveryNamedManagerRebuilt()
    {
        var manifest = new HandoverManifest { Processes = [Terminal("p-1", "sm-a"), Terminal("p-2", "sm-b"), Terminal("p-3", "sm-a")] };

        Assert.Equal(["sm-a", "sm-b"], Daemon.ManagersToRebuild(manifest).Select(m => m.Id));
    }

    [Fact]
    public void NothingHanded_NothingRebuilt()
        => Assert.Empty(Daemon.ManagersToRebuild(new HandoverManifest()));

    [Fact]
    public async Task AnUpgradedDonor_StopsEvenWhenTheRequesterWentBeforeItsReply()
    {
        var stopped = false;
        await Daemon.ReplyThenStopAsync(() => Task.FromException(new OperationCanceledException()), upgraded: true,
            () => stopped = true);
        Assert.True(stopped);
    }

    [Fact]
    public async Task AnUpgradedDonor_StopsAfterItsReply()
    {
        var order = new List<string>();
        await Daemon.ReplyThenStopAsync(() => { order.Add("reply"); return Task.CompletedTask; }, upgraded: true,
            () => order.Add("stop"));
        Assert.Equal(["reply", "stop"], order);
    }

    [Fact]
    public async Task ARefusedUpgrade_NeverStops_AndAFailedReplyIsNotSwallowed()
    {
        var stopped = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Daemon.ReplyThenStopAsync(
            () => Task.FromException(new OperationCanceledException()), upgraded: false, () => stopped = true));
        Assert.False(stopped);
    }
}
