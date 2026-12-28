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
    public void ADaemonWithNoSocketButALivePidStillCountsAsRunning()
    {
        // The bootstrap probe used to resolve this shape by killing the process on sight, inside
        // the probe, before any decision existed for a confirmation to attach to — so a /tmp
        // cleaner removing the socket of a healthy daemon serving another GUI was enough to end
        // every session it held. The state is reported now, and lands here: unreachable does not
        // make the kill free. Starting a daemon is still needed (nothing can attach to a socket
        // that is gone), and that start begins by killing something that is still holding work.
        var d = ServerDeployment.Evaluate(Dir, "same", "same", socketRunning: false,
            daemonProcessAlive: true);

        Assert.False(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
        Assert.True(d.ReplacesRunningServer);
        Assert.False(d.IsNoOp);
    }

    [Fact]
    public void AStaleSocketAndNoProcessIsFreeToReplace()
    {
        // The contrast that makes the flag mean something: nothing is alive, so nothing is lost.
        var d = ServerDeployment.Evaluate(Dir, "same", "same", socketRunning: false,
            daemonProcessAlive: false);

        Assert.True(d.NeedsDaemonStart);
        Assert.False(d.ReplacesRunningServer);
    }

    [Fact]
    public void ASocketlessLiveDaemonOnAStaleBuildIsAlsoAReplacement()
    {
        var d = ServerDeployment.Evaluate(Dir, "local-abc", "remote-xyz", socketRunning: false,
            daemonProcessAlive: true);

        Assert.True(d.NeedsDeploy);
        Assert.True(d.ReplacesRunningServer);
    }

    [Fact]
    public void TheDefaultForDaemonProcessAliveReproducesTheOldTruthTable()
    {
        // Callers that cannot tell (and every existing test) get exactly the old answers: with the
        // socket up the two questions coincide, so this reduces to `needsDeploy && socketRunning`.
        Assert.True(ServerDeployment.Evaluate(Dir, "a", "b", socketRunning: true).ReplacesRunningServer);
        Assert.False(ServerDeployment.Evaluate(Dir, "a", "a", socketRunning: true).ReplacesRunningServer);
        Assert.False(ServerDeployment.Evaluate(Dir, "a", "b", socketRunning: false).ReplacesRunningServer);
    }

    private static EarlyBuildMark Mark(string build) => new(build, DateTimeOffset.UnixEpoch);

    [Fact]
    public void AServingEarlyBuildIsLeftAsItIs()
    {
        var d = ServerDeployment.Evaluate(Dir, "local-abc", "early", socketRunning: true,
            daemonProcessAlive: true, earlyBuild: Mark("early"));

        Assert.True(d.IsNoOp);
        Assert.False(d.ReplacesRunningServer);
    }

    [Theory]
    [InlineData("early", false)] // it is down: a build that does not start must not keep the host unreachable
    [InlineData("another", true)] // the mark is about a build that is no longer the installed one
    [InlineData(null, true)] // no mark, or one that has ended
    public void AMarkKeepsOnlyTheBuildItNamesAndOnlyWhileItServes(string? mark, bool serving)
    {
        var d = ServerDeployment.Evaluate(Dir, "local-abc", "early", socketRunning: serving, earlyBuild: mark is null ? null : Mark(mark));

        Assert.True(d.NeedsDeploy);
        Assert.True(d.NeedsDaemonStart);
    }

    [Fact]
    public void AMarkOnAHostWithNoRecordedBuildKeepsNothing()
    {
        Assert.True(ServerDeployment.Evaluate(Dir, "local-abc", remoteHash: null, socketRunning: true, earlyBuild: Mark("early")).NeedsDeploy);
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
