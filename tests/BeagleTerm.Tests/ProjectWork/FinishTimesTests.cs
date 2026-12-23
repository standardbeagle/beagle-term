using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="FinishTimes"/>: estimates come from what was measured, or there is none.</summary>
public sealed class FinishTimesTests
{
    private const long Hour = 3_600_000;
    private const long Now = 1000 * Hour;

    /// <summary>A repository whose merged pull requests took these hours, with one open since <paramref name="openFor"/> hours.</summary>
    private static GitHubWork GitHub(double? openFor, params double[] took) => new(GitHubWorkStates.Ok)
    {
        Merged = took.Select((h, i) => new GitHubMergedPullRequest(i + 1, "m", "b", Now - (long)(h * Hour), 1, Now, false)).ToList(),
        PullRequests = [new(99, "open", "u", "ann", false, 1, 2, "topic", "abc", false, "yes", null, [], GitHubChecks.None, null, [],
            FirstCommitAt: openFor is { } h ? Now - (long)(h * Hour) : null)],
    };

    private static WorkFinish Finish(GitHubWork github) => FinishTimes.With([
        new WorkPiece("pr:99", "open", "pull-request", null, null) { PullRequests = [new WorkPullRequest(99, "itself")] }], github, Now)[0].Finish!;

    [Fact]
    public void WorkIsComparedWithWhatTookLongerThanItHasAlready()
    {
        // Open for 3 hours: the four that were done sooner say nothing about it.
        var finish = Finish(GitHub(3, 1, 1, 2, 3, 4, 5, 6, 7, 20));
        Assert.Equal(new WorkFinish("estimated", Now - 3 * Hour, 5, Now + 3 * Hour, Now + 4 * Hour), finish);
        Assert.True(finish.HalfBy > Now);
    }

    [Fact]
    public void WorkOpenLongerThanNearlyAll_HasNoEstimate() =>
        Assert.Equal(new WorkFinish("longer-than-usual", Now - 10 * Hour, 2), Finish(GitHub(10, 1, 2, 3, 11, 12)));

    [Fact]
    public void WithTooFewMerged_OrNoKnownStart_ThereIsNoBasis()
    {
        Assert.Equal(new WorkFinish("no-basis", Now - Hour), Finish(GitHub(1, 5, 6)));
        Assert.Equal(new WorkFinish("no-basis"), Finish(GitHub(null, 5, 6, 7)));
        Assert.Null(FinishTimes.Usual(GitHub(1, 5, 6)));
    }

    [Fact]
    public void TheUsualTime_IsOneThatWasMeasured_AndAMergeBeforeItsFirstCommitIsNone() =>
        Assert.Equal(new UsualTime(5, 3 * Hour, 4 * Hour), FinishTimes.Usual(GitHub(null, 5, 1, 4, 2, 3, -1)));

    [Fact]
    public void WorkWithoutAPullRequest_SaysNothing() =>
        Assert.Null(FinishTimes.With([new WorkPiece("terminal:%1", "n", "terminal", null, null)], GitHub(1, 5, 6, 7), Now)[0].Finish);
}
