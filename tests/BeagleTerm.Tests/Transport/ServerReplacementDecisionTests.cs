using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Transport;

/// <summary>
/// When a connect may restart a session server that is already serving.
///
/// The distinction the whole prompt rests on: a daemon that is DOWN can be replaced freely, a
/// daemon that is SERVING cannot — everything it holds (live PTY sessions, running agent chats)
/// exists only in that process's memory, and restarting it ends all of it.
/// </summary>
public class ServerReplacementDecisionTests
{
    private const string Local = "aaaa1111";
    private const string Remote = "bbbb2222";
    private const string Embedded = "/embedded";

    [Fact]
    public void FlagsAReplacementOnlyWhenTheDaemonIsActuallyServing()
    {
        var serving = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: true);
        var down = ServerDeployment.Evaluate(Embedded, Local, Remote, socketRunning: false);

        Assert.True(serving.NeedsDeploy);
        Assert.True(down.NeedsDeploy);

        // Same stale payload, opposite answers — because the cost is not the deploy, it is what
        // the restart destroys.
        Assert.True(serving.ReplacesRunningServer);
        Assert.False(down.ReplacesRunningServer);
    }

    [Fact]
    public void DoesNotFlagAReplacementWhenTheBuildAlreadyMatches()
    {
        // The common case: reconnecting to a daemon running exactly what we would deploy. Asking
        // here would be a prompt on every reconnect, which is how a prompt gets trained away.
        var decision = ServerDeployment.Evaluate(Embedded, Local, Local, socketRunning: true);

        Assert.False(decision.NeedsDeploy);
        Assert.False(decision.ReplacesRunningServer);
        Assert.True(decision.IsNoOp);
    }

    [Fact]
    public void DoesNotFlagAReplacementWhenTheLocalHashIsUnknown()
    {
        // "Cannot tell" is not "is stale" — the existing rule for NeedsDeploy, and the prompt
        // inherits it. A build that failed to produce a hash must not interrogate the user on
        // every single connect.
        var decision = ServerDeployment.Evaluate(Embedded, localHash: null, Remote, socketRunning: true);

        Assert.False(decision.NeedsDeploy);
        Assert.False(decision.ReplacesRunningServer);
    }

    [Fact]
    public void DoesNotFlagAReplacementWithNothingToDeploy()
    {
        var decision = ServerDeployment.Evaluate(embeddedDir: null, Local, Remote, socketRunning: true);

        Assert.False(decision.NeedsDeploy);
        Assert.False(decision.ReplacesRunningServer);
    }

    [Fact]
    public async Task DefaultConfirmerAllows_SoHeadlessCallersAreUnchanged()
    {
        // Tests and the E2E harness have nobody to ask; the default must behave as the code did
        // before the question existed. The GUI substitutes one that actually asks.
        var allowed = await AllowServerReplacement.Instance.ConfirmReplaceAsync(
            "wsl:Ubuntu", new ServerReplacementContext(Local, Remote), CancellationToken.None);

        Assert.True(allowed);
    }
}
