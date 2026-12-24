using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="LateWork"/>: late by its own date, else by what was measured, else not said.</summary>
public sealed class LateWorkTests
{
    private const long Hour = 3_600_000;
    private static readonly long Now = Ms("2026-12-23T12:00:00Z");
    private static readonly TimeZoneInfo Minus6 = TimeZoneInfo.CreateCustomTimeZone("minus6", TimeSpan.FromHours(-6), null, null);

    private static long Ms(string at) => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    /// <summary>A repository whose merged pull requests took these hours, with one open that closes these issues.</summary>
    private static GitHubWork GitHub(long? startedAt, double[] took, params GitHubIssueRef[] closes) => new(GitHubWorkStates.Ok, DefaultBranch: "main")
    {
        Merged = took.Select((h, i) => new GitHubMergedPullRequest(i + 1, "m", "old", Now - (long)(h * Hour), Now - (long)(h * Hour), Now, false)).ToList(),
        PullRequests = [new(99, "open", "u", "ann", false, Now, 2, "topic", "abc", false, "yes", null, [], GitHubChecks.None, null, closes, FirstCommitAt: startedAt)],
    };

    private static GitHubIssueRef Issue(string due, int number = 4) => new(number, "Issue", $"i/{number}", $"M{number}", Ms(due));

    private static WorkLate? Late(GitHubWork github, long? now = null, TimeZoneInfo? zone = null, IReadOnlyList<PlacedTerminal>? terminals = null, Func<string, long?>? waited = null)
    {
        var at = now ?? Now;
        return Assert.Single(LateWork.With(FinishTimes.With(WorkPieces.Build(github, new TrackedTasks("ok"), terminals ?? [], []), github, at), github,
            zone ?? TimeZoneInfo.Utc, waited ?? (_ => null), at)).Late;
    }

    private static PlacedTerminal Agent(string id, string branch = "topic", string? agent = "claude") =>
        new(new LiveTerminal(id, id, agent, "working", default, null, "/w"), new RepoIdentity(RepoIdentityStates.Repo, "/w", "/w", branch));

    [Fact]
    public void WithoutADate_ItIsLateAfterWhatEightInTenTook()
    {
        double[] took = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        var limit = Now - 9 * Hour + 8 * Hour;
        Assert.Equal(new WorkLate("late", "usual", limit, 10), Late(GitHub(Now - 9 * Hour, took)));
        Assert.Equal(new WorkLate("in-time", "usual", Now + Hour, 10), Late(GitHub(Now - 7 * Hour, took)));
    }

    [Fact]
    public void ExactlyAtTheLimit_ItIsNotLateYet()
    {
        var github = GitHub(Now - 8 * Hour, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        Assert.Equal(new WorkLate("in-time", "usual", Now, 10), Late(github));
        Assert.Equal("late", Late(github, Now + 1)!.State);
    }

    [Fact]
    public void ThreeMergedAreEnough_TwoAreNoBasis()
    {
        Assert.Equal(new WorkLate("late", "usual", Now - Hour, 3), Late(GitHub(Now - 4 * Hour, [1, 2, 3])));
        Assert.Equal(new WorkLate("no-basis"), Late(GitHub(Now - 4000 * Hour, [1, 2])));
        // One whose clock was off measures nothing, so these are two as well.
        Assert.Equal(new WorkLate("no-basis"), Late(GitHub(Now - 4000 * Hour, [1, 2, -3])));
    }

    [Fact]
    public void WithoutAKnownStart_ThereIsNoBasis()
    {
        Assert.Equal(new WorkLate("no-basis"), Late(GitHub(null, [1, 2, 3])));
        var ahead = GitHub(Now + Hour, [1, 2, 3]);
        Assert.Equal(new WorkLate("no-basis"), Late(ahead with { PullRequests = [ahead.PullRequests[0] with { CreatedAt = Now + Hour }] }));
    }

    [Fact]
    public void ItsOwnDate_ComesBeforeWhatIsUsual_AndNeedsNoOthers()
    {
        // Open far longer than usual, and in time by its date.
        Assert.Equal(new WorkLate("in-time", "date", Ms("2026-12-31T00:00:00Z"), Milestone: "M4"), Late(GitHub(Now - 4000 * Hour, [1, 2, 3], Issue("2026-12-30T00:00:00Z"))));
        // Just begun, and late by its date; of several the first counts.
        Assert.Equal(new WorkLate("late", "date", Ms("2026-12-21T00:00:00Z"), Milestone: "M5"),
            Late(GitHub(Now - Hour, [], Issue("2026-12-30T00:00:00Z"), Issue("2026-12-20T08:00:00Z", 5))));
    }

    [Fact]
    public void ADate_IsOverWhenItsDayIsOverForTheReader()
    {
        var github = GitHub(Now, [], Issue("2026-12-23T00:00:00Z"));
        Assert.Equal("in-time", Late(github)!.State);
        Assert.Equal("late", Late(github, Ms("2026-12-24T00:00:00Z"))!.State);
        Assert.Equal("in-time", Late(github, Ms("2026-12-24T05:59:59Z"), Minus6)!.State);
        Assert.Equal(new WorkLate("late", "date", Ms("2026-12-24T06:00:00Z"), Milestone: "M4"), Late(github, Ms("2026-12-24T06:00:00Z"), Minus6));
    }

    [Fact]
    public void WorkThatIsMerged_IsNotLate_WhateverItsDateWas()
    {
        // Its agent still stands on the branch; what it closed went with it.
        var github = GitHub(Now, [1, 2, 3], Issue("2026-12-01T00:00:00Z")) with { PullRequests = [] };
        github = github with { Merged = [.. github.Merged, new GitHubMergedPullRequest(99, "open", "topic", Now - 900 * Hour, Now - 900 * Hour, Now, false)] };
        Assert.Null(Late(github, terminals: [Agent("%1")]));
    }

    [Fact]
    public void WorkWithoutAPullRequest_IsNotMeasured() => Assert.Null(Late(GitHub(Now, [1, 2, 3]) with { PullRequests = [] }, terminals: [Agent("%1", "other")]));

    [Fact]
    public void WaitingForTheUser_IsSaidBesideTheVerdict_AndTakesNothingOff()
    {
        long? Waited(string id) => id switch { "%1" => 2 * Hour, "%2" => 3 * Hour, "%4" => 90 * Hour, _ => null };
        var github = GitHub(Now - 4 * Hour, [1, 2, 3]);
        // Late, though it would not be without the wait: the merged ones waited too. Two at the same time are not added up.
        Assert.Equal(new WorkLate("late", "usual", Now - Hour, 3, WaitedMs: 3 * Hour), Late(github, terminals: [Agent("%1"), Agent("%2")], waited: Waited));
        Assert.Equal(2 * Hour, Late(github, terminals: [Agent("%1"), Agent("%3")], waited: Waited)!.WaitedMs);
        // Never longer than it has been open; and not known is not zero.
        Assert.Equal(4 * Hour, Late(github, terminals: [Agent("%4")], waited: Waited)!.WaitedMs);
        Assert.Null(Late(github, terminals: [Agent("%3")], waited: Waited)!.WaitedMs);
        Assert.Null(Late(github, terminals: [Agent("%1", agent: null)], waited: Waited)!.WaitedMs);
    }

    [Fact]
    public async Task ATerminalThatWentFromBranchToBranch_DoesNotSayHowLongThisOneWaited()
    {
        var host = new HostWork(new GitHubReposTests.Gh(), null, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([(Agent("%1").Terminal, null, Agent("%1").Repo), (Agent("%2").Terminal, null, Agent("%2").Repo)]),
            Waited = _ => Hour,
        };
        host.Sightings.Record(Agent("%1").Terminal, "p", "topic");
        host.Sightings.Record(Agent("%2").Terminal, "p", "main");
        host.Sightings.Record(Agent("%2").Terminal, "p", "topic");
        var moment = await host.NowAsync([], CancellationToken.None).WaitAsync(Helpers.TestTimeouts.Hang);
        Assert.Equal(["%1"], moment.Waited.Keys);
    }
}
