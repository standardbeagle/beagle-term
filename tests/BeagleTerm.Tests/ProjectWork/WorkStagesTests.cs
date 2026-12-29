using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.ProgramQuestion;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="WorkStages"/>: how far a piece is, what it is doing there, and which of several true things is said.</summary>
public sealed class WorkStagesTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ProjectRef Web = new("origin:github.com/acme/web", "web", "git");

    private static long Ms(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    private static GitHubPullRequest Pr(string checks = "none", bool draft = false, string? review = null, string mergeable = "yes", bool queue = false, int number = 1,
        double hoursAgo = 1, bool closes = false) =>
        new(number, "PR", "u", "ann", draft, 1, Ms(Now.AddHours(-hoursAgo)), "topic", "abc", false, mergeable, review, [], GitHubChecks.None with { State = checks },
            queue ? new GitHubMergeQueuePlace(1, "QUEUED", 77, null) : null, closes ? [new GitHubIssueRef(4, "Issue", "i")] : []);

    /// <summary>The stage of the one piece, with the needs-you rule deciding what waits.</summary>
    private static WorkStage Stage(GitHubPullRequest[]? prs = null, string? agent = null, BacklogItem? item = null, string? program = "claude", bool putAway = false,
        string branch = "topic", DateTime? lastSign = null, long? readAt = null, WorkSighting[]? seen = null)
    {
        var github = new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main", ReadAt: readAt ?? Ms(Now)) { PullRequests = prs ?? [] };
        LiveTerminal[] live = agent is null ? [] : [new LiveTerminal("%1", "claude", program, agent, Now, null, "/w/web",
            lastSign is null ? null : new ActivityWhy.Why("idle", "Idle", null, null, lastSign, null))];
        BacklogItem[] items = item is null ? [] : [item];
        var pieces = WorkPieces.Build(github, new TrackedTasks("ok"),
            [.. live.Select(t => new PlacedTerminal(t, new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", branch)))], items, seen);
        var (user, _) = NeedsYou.Decide(new([.. items.Where(i => i.Plan is { Questions.Count: > 0 }).Select(Asked)], [],
            [.. live.Select(t => new NeedsYou.Terminal(t, Web, PutAway: putAway))]), []);
        var piece = Assert.Single(WorkStages.With(pieces, github, items, live, user, Ms(Now)));
        // The state says that the user is asked exactly when the list of what needs them says so.
        Assert.Equal(user.Any(i => piece.Terminals.Any(t => t.ProcessId == i.Owner?.ProcessId) || piece.Backlog.Any(b => b.Id == i.ItemId)), piece.Stage!.State == WorkStageStates.WaitsForUser);
        return piece.Stage;
    }

    /// <summary>What a plan's questions are to the user: their round.</summary>
    private static Post Asked(BacklogItem i) => new("n1", Web.Key, "web", "action", "info", null, "k", i.Plan!.Questions[0], null, null, [], new PostFrom(null, "BeagleTerm", null), i.Plan.WrittenAt, Now, null, null,
        Round: new PostRound(PostRound.QuestionKind, "r", PostRound.BindItem, Questions: [])) { Work = new PostWork(i.Id) };

    private static BacklogItem Item(string state, string? processId = null) => new()
    {
        Id = "bl_1", Project = Web.Key, ProjectName = "web", Agent = "claude", Prompt = "p", Title = "t", State = state, ProcessId = processId, CreatedAt = Now.AddDays(-3),
    };

    // A pull request alone.
    [Theory]
    [InlineData("none", false, null, "yes", false, "pull-request", "open")]
    [InlineData("cancelled", false, null, "yes", false, "pull-request", "open")]
    [InlineData("none", false, "approved", "unknown", false, "pull-request", "open")]
    [InlineData("running", false, null, "yes", false, "checks", "checks-running")]
    [InlineData("failed", false, null, "yes", false, "checks", "checks-failed")]
    [InlineData("failed", false, "changes-requested", "conflicts", false, "checks", "checks-failed")]
    [InlineData("passed", false, "changes-requested", "conflicts", false, "pull-request", "changes-requested")]
    [InlineData("passed", false, null, "conflicts", false, "pull-request", "conflicts")]
    [InlineData("passed", false, "approved", "yes", false, "merge", "passed")]
    [InlineData("passed", false, "approved", "yes", true, "merge", "in-merge-queue")]
    [InlineData("failed", false, null, "yes", true, "merge", "in-merge-queue")]
    [InlineData("failed", true, null, "conflicts", false, "pull-request", "draft")]
    [InlineData("passed", true, null, "yes", false, "pull-request", "draft")]
    [InlineData("running", true, null, "yes", false, "checks", "checks-running")]
    public void APullRequest_SaysWhereItIs(string checks, bool draft, string? review, string mergeable, bool queue, string at, string state)
    {
        var stage = Stage([Pr(checks, draft, review, mergeable, queue)]);
        Assert.Equal((at, state), (stage.At, stage.State));
        Assert.Equal(queue ? 77 : null, stage.Since);
    }

    // The same with an agent on it: the state of the agent, of the pull request (as above), then the stage's.
    [Theory]
    [InlineData("needs-input", "failed", false, false, "waits-for-user")]
    [InlineData("needs-input", "passed", false, true, "waits-for-user")]
    [InlineData("working", "passed", false, true, "in-merge-queue")]
    [InlineData("working", "failed", false, false, "working")]
    [InlineData("working", "running", false, false, "working")]
    [InlineData("working", "none", true, false, "working")]
    [InlineData("idle", "failed", false, false, "checks-failed")]
    [InlineData("idle", "passed", false, false, "passed")]
    [InlineData("idle", "running", false, false, "checks-running")]
    [InlineData("idle", "none", true, false, "draft")]
    [InlineData("idle", "none", false, false, "idle")]
    [InlineData("unknown", "none", false, false, "open")]
    public void AnAgentOnIt_ComesBeforeWhatThePullRequestSays_UnlessItDoesNothing(string agent, string checks, bool draft, bool queue, string state)
    {
        Assert.Equal(state, Stage([Pr(checks, draft, queue: queue)], agent).State);
    }

    [Theory]
    [InlineData("working", "topic", "branch", "working")]
    [InlineData("idle", "topic", "branch", "idle")]
    [InlineData("unknown", "topic", "branch", "resting")]
    [InlineData("working", "main", "task", "working")]
    [InlineData("needs-input", "main", "task", "waits-for-user")]
    public void WithoutAPullRequest_ItIsAtItsBranch_OrOnlyATask(string agent, string branch, string at, string state)
    {
        var stage = Stage(agent: agent, branch: branch);
        Assert.Equal((at, state), (stage.At, stage.State));
        Assert.Empty(stage.Done);
        Assert.False(stage.Unattended);
    }

    [Fact]
    public void AWaitTheUserPutAside_IsNoLongerTheirs() => Assert.Equal("idle", Stage(agent: "needs-input", putAway: true).State);

    [Theory]
    [InlineData(BacklogStates.Entered)]
    [InlineData(BacklogStates.Ready)]
    public void AnItemThatIsPlannedFirst_IsInTheBacklogToo_NotLeftBehind(string state)
    {
        var stage = Stage(item: Item(state));
        Assert.Equal(("queued", Ms(Now.AddDays(-3)), false), (stage.State, stage.Since, stage.Unattended));
    }

    [Fact]
    public void AnItemWhosePlanAsks_WaitsForTheUser()
    {
        var asks = Item(BacklogStates.Entered) with
        {
            Plan = new WorkPlan { Revision = 1, Summary = "s", Touches = ["src"], Questions = ["Which?"], CheckedCommit = new string('a', 40), CheckedAt = Now, WrittenBy = "agent", WrittenAt = Now.AddHours(-2) },
        };
        var stage = Stage(item: asks);
        Assert.Equal(("task", "waits-for-user", Ms(Now.AddHours(-2)), false), (stage.At, stage.State, stage.Since, stage.Unattended));
    }

    [Fact]
    public void ABacklogItem_IsInLine_ThenAtWork()
    {
        var queued = Stage(item: Item(BacklogStates.Queued));
        Assert.Equal(("task", "queued", Ms(Now.AddDays(-3)), false), (queued.At, queued.State, queued.Since, queued.Unattended));
        // Back in line after a start: since when is not kept.
        Assert.Null(Stage(item: Item(BacklogStates.Queued) with { Attempts = 1 }).Since);
        Assert.Equal("working", Stage(item: Item(BacklogStates.Starting)).State);
        // Its terminal says what goes on in it, before the agent in it was recognised too.
        Assert.Equal("idle", Stage(agent: "idle", program: null, item: Item(BacklogStates.Running, "%1")).State);
    }

    [Fact]
    public void TheStepsBehindIt_AreOnlyThoseProven()
    {
        Assert.Equal(["branch"], Stage([Pr()]).Done);
        Assert.Equal(["task", "branch"], Stage([Pr(closes: true)]).Done);
        Assert.Equal(["branch", "pull-request"], Stage([Pr("running")]).Done);
        Assert.Equal(["branch", "pull-request", "checks"], Stage([Pr("passed")]).Done);
        // The queue took it before its checks were all done.
        Assert.Equal(["branch", "pull-request"], Stage([Pr("running", queue: true)]).Done);
    }

    [Theory]
    [InlineData("running", false, false, "open")]
    [InlineData("running", true, false, "draft")]
    [InlineData("passed", false, true, "open")]
    [InlineData("failed", false, false, "checks-failed")]
    public void WhatMovesByItself_IsOnlySaidToRun_WhileItsReadIsYoung(string checks, bool draft, bool queue, string state)
    {
        var stage = Stage([Pr(checks, draft, queue: queue, hoursAgo: 48)], readAt: Ms(Now - WorkStages.MovesOnFor));
        Assert.Equal((state, false), (stage.State, WorkStages.IsUnderWay(stage.State)));
        Assert.Equal(checks == "failed", stage.Unattended); // it may still run
        Assert.Equal(state, Stage([Pr(checks, draft, queue: queue)], readAt: Ms(Now.AddHours(1))).State); // the clock was set back
        Assert.NotEqual("open", Stage([Pr(checks, draft, queue: queue)], readAt: Ms(Now - WorkStages.MovesOnFor) + 1).State);
        Assert.Equal("working", Stage([Pr(checks, draft, queue: queue)], "working", readAt: Ms(Now.AddDays(-3))).State);
    }

    [Theory]
    [InlineData(false, 0, 60, "checks", "checks-running")]
    [InlineData(false, 1, 360, "checks", "checks-running")]
    [InlineData(true, 0, 360, "merge", "in-merge-queue")] // those ahead of it have their checks run
    public void WhatWasFoundTheSameForLongerThanItCanTake_DoesNotRun_AndSaysSinceWhen(bool queue, int inProgress, int limit, string at, string before)
    {
        GitHubPullRequest Still(double minutes, double hoursAgo = 1)
        {
            var pr = Pr("running", queue: queue, hoursAgo: hoursAgo);
            return pr with { StillSince = Ms(Now.AddMinutes(-minutes)), Checks = pr.Checks with { InProgress = inProgress } };
        }
        Assert.Equal(before, Stage([Still(limit - 1)]).State);
        var stage = Stage([Still(limit)]);
        Assert.Equal((at, "stalled", Ms(Now.AddMinutes(-limit)), false), (stage.At, stage.State, stage.Since, WorkStages.IsUnderWay(stage.State)));
        // It stays so however old that read is, but an agent on it is what is said first.
        Assert.Equal("stalled", Stage([Still(limit + 60)], readAt: Ms(Now.AddMinutes(-30))).State);
        Assert.Equal("working", Stage([Still(limit)], "working").State);
        Assert.True(Stage([Still(limit, hoursAgo: 30)]).Unattended);
    }

    [Fact]
    public void OnePastTheFirstPage_IsAsOldAsItsOwnRead() =>
        Assert.Equal("open", Stage([Pr("running") with { ReadAt = Ms(Now - WorkStages.MovesOnFor) }]).State);

    [Fact]
    public void OfSeveralPullRequests_TheOneInTroubleSpeaks() =>
        Assert.Equal("checks-failed", Stage([Pr("passed"), Pr("failed", number: 2), Pr(queue: true, number: 3)]).State);

    [Fact]
    public void AnIdleAgent_IsIdleSinceItsLastSignOfLife()
    {
        Assert.Equal(Ms(Now.AddMinutes(-9)), Stage(agent: "idle", lastSign: Now.AddMinutes(-9)).Since);
        Assert.Null(Stage(agent: "idle").Since);
        Assert.Null(Stage(agent: "working", lastSign: Now).Since);
    }

    [Fact]
    public void Unattended_IsADayWithoutAChange_AndNobodyOnIt()
    {
        Assert.True(Stage([Pr("failed", hoursAgo: 24)]).Unattended);
        Assert.True(Stage([Pr(draft: true, hoursAgo: 30)]).Unattended);
        Assert.False(Stage([Pr("failed", hoursAgo: 23)]).Unattended);
        Assert.False(Stage([Pr("running", hoursAgo: 30)]).Unattended);
        Assert.False(Stage([Pr("passed", queue: true, hoursAgo: 30)]).Unattended);
        Assert.False(Stage([Pr("failed", hoursAgo: 30)], "idle").Unattended);
        Assert.True(Stage([Pr("failed", hoursAgo: 30)], "idle", program: null).Unattended);
        // Read twenty hours ago, ten hours after the change: what happened since is not known.
        Assert.False(Stage([Pr("failed", hoursAgo: 30)], readAt: Ms(Now.AddHours(-20))).Unattended);
        // An agent was on the branch this morning.
        Assert.False(Stage([Pr("failed", hoursAgo: 30)], seen: [new WorkSighting("%9", Web.Key, "topic", "claude", "n", Now.AddHours(-9), Now.AddHours(-3))]).Unattended);
    }
}
