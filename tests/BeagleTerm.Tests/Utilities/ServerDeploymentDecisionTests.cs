using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Deployment;

/// <summary>
/// The truth table for remote upgrade. Both transports asked this with the same three lines
/// copied into each, so a fix to one left the other host type running stale servers; it is one
/// function now (<see cref="ServerDeployment.Evaluate"/>) and these pin its behaviour.
/// </summary>
public class ServerDeploymentDecisionTests
{
    private const string Dir = "/embedded/linux-x64-fd";

    [Fact]
    public void DifferentHashDeploysAndRestarts()
    {
        // The upgrade case. Restarting is not optional: a deploy replaces the binary the running
        // daemon was started from, so leaving it up is "new files on disk, old code serving" —
        // the failure that looks exactly like a successful upgrade.
        var d = ServerDeployment.Evaluate(Dir, "local-abc", "remote-xyz", socketRunning: true);

        Assert.True(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
        Assert.False(d.IsNoOp);
    }

    [Fact]
    public void MatchingHashWithLiveSocketDoesNothing()
    {
        // The common case, and the one that must stay cheap: attach to what is already running.
        var d = ServerDeployment.Evaluate(Dir, "same", "same", socketRunning: true);

        Assert.False(d.NeedsDeploy);
        Assert.False(d.NeedsDaemonStart);
        Assert.True(d.IsNoOp);
    }

    [Fact]
    public void MatchingHashWithDeadSocketStartsWithoutRedeploying()
    {
        // Right payload, daemon just isn't up. Re-uploading 139 MB here would turn a restart
        // into a full redeploy on every daemon death.
        var d = ServerDeployment.Evaluate(Dir, "same", "same", socketRunning: false);

        Assert.False(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
    }

    [Fact]
    public void RemoteWithNoRecordedHashIsTreatedAsStale()
    {
        // A host that has never been deployed to, or one whose version file was lost.
        var d = ServerDeployment.Evaluate(Dir, "local-abc", remoteHash: null, socketRunning: false);

        Assert.True(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
    }

    [Fact]
    public void UnknownLocalHashDoesNotDeploy()
    {
        // "Cannot tell" is not "is stale". Deploying on a null local hash would reinstall on
        // every connect for any build that failed to produce one.
        var d = ServerDeployment.Evaluate(Dir, localHash: null, remoteHash: "remote-xyz", socketRunning: true);

        Assert.False(d.NeedsDeploy);
        Assert.False(d.NeedsDaemonStart);
    }

    [Fact]
    public void NothingEmbeddedDoesNotDeployButStillStartsADeadDaemon()
    {
        // No payload to send — but if the remote already has a server installed and its socket
        // is down, starting it is still the right move.
        var d = ServerDeployment.Evaluate(embeddedDir: null, "local-abc", "remote-xyz", socketRunning: false);

        Assert.False(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
    }
}
