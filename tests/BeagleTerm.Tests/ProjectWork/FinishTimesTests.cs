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
        Merged = took.Select((h, i) => new GitHubMergedPullRequest(i + 1, "m", "b", Now - (long)(h * Hour), Now - (long)(h * Hour), Now, false)).ToList(),
        PullRequests = [new(99, "open", "u", "ann", false, Now, 2, "topic", "abc", false, "yes", null, [], GitHubChecks.None, null, [],
            FirstCommitAt: openFor is { } h ? Now - (long)(h * Hour) : null)],
    };

    private static readonly Dictionary<string, long> NoMerges = [];

    private static WorkFinish Finish(GitHubWork github) => FinishTimes.With([
        new WorkPiece("pr:99", "open", "pull-request", null, null) { PullRequests = [new WorkPullRequest(99, "itself")] }], github, NoMerges, Now)[0].Finish!;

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
    public void TheUsualTime_IsOneThatWasMeasured_AndAMergeBeforeItsStartIsNone() =>
        Assert.Equal(new UsualTime(5, 3 * Hour, 4 * Hour), FinishTimes.Usual(GitHub(null, 5, 1, 4, 2, 3, -1)));

    [Fact]
    public void ARebase_MakesWorkNoYounger()
    {
        // Rebased just now, opened 5 hours ago: both the open one and those that merged count from when they were opened.
        var github = GitHub(1, 1, 1, 1, 1);
        github = github with
        {
            Merged = github.Merged.Select((m, i) => m with { CreatedAt = Now - (6 + i) * Hour }).ToList(),
            PullRequests = [github.PullRequests[0] with { CreatedAt = Now - 5 * Hour }],
        };
        Assert.Equal(new WorkFinish("estimated", Now - 5 * Hour, 4, Now + 2 * Hour, Now + 4 * Hour), Finish(github));
        Assert.Equal(new UsualTime(4, 7 * Hour, 9 * Hour), FinishTimes.Usual(github));
    }

    [Fact]
    public void OfPullRequestsFromOneBranch_EachBeganNoEarlierThanTheMergeBeforeIt()
    {
        // Squash merges: each still begins with the first commit of them all.
        GitHubMergedPullRequest From(string branch, int createdAgo, int mergedAgo, bool fork = false) =>
            new(1, "m", branch, Now - 100 * Hour, Now - createdAgo * Hour, Now - mergedAgo * Hour, fork);
        var github = GitHub(100) with { Merged = [From("a", 90, 60), From("a", 55, 50), From("a", 8, 1)] };
        Assert.Equal(new UsualTime(3, 40 * Hour, 49 * Hour), FinishTimes.Usual(github));
        // Others, and a fork's of the same name, are measured from their first commit.
        Assert.Equal(new UsualTime(3, 50 * Hour, 99 * Hour), FinishTimes.Usual(github with { Merged = [From("a", 90, 60, fork: true), From("a", 55, 50), From("b", 8, 1)] }));
        github = github with { PullRequests = [github.PullRequests[0] with { Branch = "a", CreatedAt = Now }] };
        Assert.Equal(Now - Hour, Finish(github).StartedAt);
    }

    [Fact]
    public void AStartInTheFuture_IsNoBasis() =>
        Assert.Equal("no-basis", Finish(GitHub(1, 5, 6, 7) is var g ? g with { PullRequests = [g.PullRequests[0] with { FirstCommitAt = Now + Hour, CreatedAt = Now + Hour }] } : g).State);

    [Fact]
    public void WorkWithoutAPullRequest_SaysNothing() =>
        Assert.Null(FinishTimes.With([new WorkPiece("terminal:%1", "n", "terminal", null, null)], GitHub(1, 5, 6, 7), NoMerges, Now)[0].Finish);
}
