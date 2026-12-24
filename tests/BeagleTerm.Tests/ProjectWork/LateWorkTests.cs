using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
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

    private static WorkLate? Late(GitHubWork github, long? now = null, TimeZoneInfo? zone = null, IReadOnlyList<PlacedTerminal>? terminals = null, Func<string, long?>? waited = null,
        long? branchSince = null, IReadOnlyList<BacklogItem>? items = null, BranchStarts.Start? start = null)
    {
        var at = now ?? Now;
        return Assert.Single(LateWork.With(FinishTimes.With(WorkPieces.Build(github, new TrackedTasks("ok"), terminals ?? [], items ?? []), github, at), github,
            b => b == "topic" ? start ?? new BranchStarts.Start(branchSince, Known: true) : null, zone ?? TimeZoneInfo.Utc, waited ?? (_ => null), at)).Late;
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
    public void TheDayOfItsOpenGoal_ComesBeforeAMilestones()
    {
        var github = GitHub(Now - Hour, [1, 2, 3], Issue("2026-12-20T08:00:00Z"));
        WorkLate? With(WorkGoal goal) => Assert.Single(LateWork.With([.. FinishTimes.With(WorkPieces.Build(github, new TrackedTasks("ok"), [], []), github, Now).Select(p => p with { Goal = goal })],
            github, _ => null, Minus6, _ => null, Now)).Late;
        var goal = new WorkGoal("g", "Ship it", GoalStates.Open, "2026-12-23");
        Assert.Equal(new WorkLate("in-time", "date", Ms("2026-12-24T06:00:00Z"), Goal: "Ship it"), With(goal));
        Assert.Equal("M4", With(goal with { State = GoalStates.Done })?.Milestone);
        Assert.Equal("M4", With(goal with { DueOn = null })?.Milestone);
        // An issue that was not read has no say over the user's own day.
        github = github with { PullRequests = [github.PullRequests[0] with { ClosesTotal = 21 }] };
        Assert.Equal((false, true), (With(goal)!.OfThoseRead, With(goal with { DueOn = null })!.OfThoseRead));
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
        Assert.Equal(new WorkLate("no-basis", Missing: "too-few-merged"), Late(GitHub(Now - 4000 * Hour, [1, 2])));
        // One whose clock was off measures nothing, so these are two as well.
        Assert.Equal(new WorkLate("no-basis", Missing: "too-few-merged"), Late(GitHub(Now - 4000 * Hour, [1, 2, -3])));
    }

    [Fact]
    public void WithoutAKnownStart_ThereIsNoBasis()
    {
        Assert.Equal(new WorkLate("no-basis", Missing: "start-unknown"), Late(GitHub(null, [1, 2, 3])));
        var ahead = GitHub(Now + Hour, [1, 2, 3]);
        Assert.Equal(new WorkLate("no-basis", Missing: "start-unknown"), Late(ahead with { PullRequests = [ahead.PullRequests[0] with { CreatedAt = Now + Hour }] }));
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

    private static GitHubWork WithoutPullRequest(params double[] took) => GitHub(Now, took) with { PullRequests = [] };

    [Fact]
    public void ABranchWithoutAPullRequest_IsMeasuredFromItsFirstCommit()
    {
        var github = WithoutPullRequest(1, 2, 3);
        Assert.Equal(new WorkLate("late", "usual", Now - Hour, 3, WaitedMs: 2 * Hour), Late(github, terminals: [Agent("%1")], branchSince: Now - 4 * Hour, waited: _ => 2 * Hour));
        Assert.Equal(new WorkLate("in-time", "usual", Now + Hour, 3), Late(github, terminals: [Agent("%1")], branchSince: Now - 2 * Hour));
        Assert.Equal("in-time", Late(github, terminals: [Agent("%1")], branchSince: Now - 3 * Hour)!.State);
    }

    [Fact]
    public void WhatIsMissing_IsNamed()
    {
        var unknown = new WorkLate("no-basis", Missing: "start-unknown");
        Assert.Equal(unknown, Late(WithoutPullRequest(1, 2, 3), terminals: [Agent("%1")]));
        Assert.Equal(unknown, Late(WithoutPullRequest(1, 2, 3), terminals: [Agent("%1")], branchSince: Now + Hour));
        // On the default branch it has no commits of its own to tell apart.
        Assert.Equal(unknown, Late(WithoutPullRequest(1, 2, 3), terminals: [Agent("%1", "main")], branchSince: Now));
        Assert.Equal(new WorkLate("no-basis", Missing: "too-few-merged"), Late(WithoutPullRequest(1, 2), terminals: [Agent("%1")], branchSince: Now - 4000 * Hour));
    }

    [Fact]
    public void WorkInLine_HasNotBegun_AndOneBeingStartedHas()
    {
        BacklogItem Item(string state) => new() { Id = "bl_1", Project = "p", ProjectName = "p", Agent = "claude", Prompt = "p", Title = "t", State = state };
        Assert.Null(Late(WithoutPullRequest(1, 2, 3), items: [Item(BacklogStates.Queued)]));
        Assert.Equal("start-unknown", Late(WithoutPullRequest(1, 2, 3), items: [Item(BacklogStates.Starting)])!.Missing);
    }

    [Fact]
    public void MergedWork_IsKnown_AlsoWhereTheOpenOnesWereCutShort()
    {
        var github = WithoutPullRequest(1, 2, 3) with { PullRequestsTotal = 70 };
        github = github with { Merged = [.. github.Merged, new GitHubMergedPullRequest(99, "m", "topic", 0, 0, Now, false)] };
        Assert.Null(Late(github, terminals: [Agent("%1")]));
    }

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
    public void AMergedNameUsedAgain_IsMeasuredFromItsFirstLaterCommit()
    {
        var github = WithoutPullRequest(1, 2, 3);
        github = github with { Merged = [.. github.Merged, new GitHubMergedPullRequest(99, "m", "topic", Now - 900 * Hour, Now - 900 * Hour, Now - 800 * Hour, false)] };
        Assert.Equal("late", Late(github, terminals: [Agent("%1")], branchSince: Now - 500 * Hour)!.State);
        Assert.Equal("in-time", Late(github, terminals: [Agent("%1")], branchSince: Now)!.State);
        // Whether there is newer work is not known, so neither "merged" nor a guess.
        Assert.Equal("start-unknown", Late(github, terminals: [Agent("%1")], start: default(BranchStarts.Start))!.Missing);
        Assert.Equal("start-not-read", Late(github, terminals: [Agent("%1")], start: new BranchStarts.Start(null, false) { Unread = true })!.Missing);
    }

    [Fact]
    public void WhereNotEveryIssueWasRead_TheVerdictSaysSo()
    {
        var github = GitHub(Now - Hour, [1, 2, 3], Issue("2026-12-30T00:00:00Z"));
        Assert.False(Late(github)!.OfThoseRead);
        var many = github with { PullRequests = [github.PullRequests[0] with { ClosesTotal = 21 }] };
        Assert.Equal(("in-time", "date", true), (Late(many)!.State, Late(many)!.By, Late(many)!.OfThoseRead));
    }

    [Fact]
    public void WaitingOfATerminalThatStandsElsewhere_IsNotThePieces()
    {
        var item = new BacklogItem { Id = "bl_1", Project = "p", ProjectName = "p", Agent = "claude", Prompt = "p", Title = "t", State = BacklogStates.Running, ProcessId = "%1" };
        Assert.Null(Late(WithoutPullRequest(1, 2, 3), terminals: [Agent("%1") with { Elsewhere = true }], items: [item], waited: _ => Hour)!.WaitedMs);
        Assert.Equal(Hour, Late(WithoutPullRequest(1, 2, 3), terminals: [Agent("%1")], items: [item], waited: _ => Hour)!.WaitedMs);
    }

    [Fact]
    public async Task OnlyWaitingThatWasSeenOnTheBranch_IsCounted()
    {
        long total = 5 * Hour;
        var at = Agent("%1").Repo;
        ProjectRef? project = new("p", "p", "git");
        var host = new HostWork(new GitHubReposTests.Gh(), null, new WorktrackTasksTests.Worktrack { Installed = false })
        {
            Everywhere = _ => Task.FromResult<IReadOnlyList<(LiveTerminal, ProjectRef?, RepoIdentity)>>([(Agent("%1").Terminal, project, at)]),
            Waited = _ => total,
        };
        async Task<long?> Look() => (await host.NowAsync([], CancellationToken.None).WaitAsync(Helpers.TestTimeouts.Hang)).Waited.TryGetValue("%1", out var ms) ? ms : null;

        // What it waited before anybody looked may have been anywhere.
        Assert.Null(await Look());
        total += Hour;
        Assert.Equal(Hour, await Look());
        // A turn that ends outside every repository, and a wait there: seen by no answer, told by the turn.
        host.Stood(Agent("%1").Terminal, null, null);
        total += 3 * Hour;
        Assert.Null(await Look());
        total += 2 * Hour;
        Assert.Equal(2 * Hour, await Look());
        // A detached worktree is no branch.
        at = at with { Detached = true };
        total += Hour;
        Assert.Null(await Look());
        at = at with { Detached = false };
        Assert.Null(await Look());
        // The count began again, with another daemon.
        total = 0;
        Assert.Equal(0L, await Look());
    }
}
