using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.SessionServer.Projects;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="ProjectOverviews"/>: the counts, the order and the bounds of <c>project.overview</c>.</summary>
public sealed class ProjectOverviewsTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long NowMs = new DateTimeOffset(Now).ToUnixTimeMilliseconds();
    private const long Hour = 3_600_000;

    private static ProjectEntry Entry(string name, string? origin = "") =>
        new("key:" + name, "git", name, origin == "" ? "github.com/acme/" + name : origin, "/w/" + name, null, [], default, default, false);

    private static GitHubPullRequest Pr(int number, string checks = "passed", bool draft = false, bool queue = false, double hoursAgo = 1, long? started = null) =>
        new(number, $"PR {number}", "u", "ann", draft, NowMs - 2 * Hour, NowMs - (long)(hoursAgo * Hour), $"b{number}", "abc", false, "yes", null, [],
            GitHubChecks.None with { State = checks }, queue ? new GitHubMergeQueuePlace(1, "QUEUED", 5, null) : null, [], FirstCommitAt: started);

    private static GitHubWork Read(params GitHubPullRequest[] prs) =>
        new(GitHubWorkStates.Ok, Url: "https://github.example/acme/web", ReadAt: NowMs, DefaultBranch: "main", PullRequestsTotal: prs.Length, IssuesTotal: 3) { PullRequests = prs };

    private static LiveTerminal Terminal(string id, string state = "working") => new(id, id, "claude", state, Now, null, "/w");

    private static HostWork.Project Project(ProjectEntry entry, GitHubWork? github = null, TrackedTasks? tasks = null, IReadOnlyList<BacklogItem>? items = null,
        params (LiveTerminal Terminal, string Branch)[] terminals) =>
        new(entry, github, tasks, items ?? [], WorkPieces.Build(github ?? new GitHubWork("unread"), tasks ?? new TrackedTasks("unread"),
            [.. terminals.Select(t => new PlacedTerminal(t.Terminal, new RepoIdentity(RepoIdentityStates.Repo, "/w", "/w", t.Branch)))], items ?? []));

    private static HostWork.Moment At(IReadOnlyList<HostWork.Project> projects, params (LiveTerminal Terminal, ProjectEntry Project)[] terminals)
    {
        var (user, agents) = NeedsYou.Decide(
            new([], [], [.. terminals.Select(t => new NeedsYou.Terminal(t.Terminal, new ProjectRef(t.Project.Key, t.Project.Name, "git")))]),
            [.. projects.Where(p => p.GitHub is not null).Select(p => new NeedsYou.Work(p.Entry.Key, p.Entry.Name, p.GitHub!, p.Pieces))]);
        return new(NowMs, projects, user, agents, 0, [.. terminals.Select(t => t.Terminal)], TimeZoneInfo.Utc, new Dictionary<string, long>(), new Dictionary<(string, string), BranchStarts.Start>(), GoalStore.Held.Nothing);
    }

    private static BacklogItem Queued(int i) => new()
        { Id = $"bl_{i}", Project = "p", ProjectName = "p", Agent = "claude", Prompt = "p", Title = $"Item {i}", Rank = i, CreatedAt = Now };

    [Fact]
    public void WhatWasNeverRead_HasNoNumbers_AndIsNotZero()
    {
        var shown = ProjectOverviews.Of(At([Project(Entry("web")), Project(Entry("notes", null), new GitHubWork(GitHubWorkStates.NotGitHub, "No repository"), new TrackedTasks("not-installed", "Not here"))]));

        var (notes, web) = (shown[0], shown[1]);
        Assert.Equal((null, null, null, null), (web.Counts.PullRequests, web.Counts.Drafts, web.Counts.Issues, web.Counts.Tasks));
        Assert.Equal((new OverviewSource(null), new OverviewSource(null), "https://github.com/acme/web"), (web.GitHub, web.Tasks, web.Url));
        Assert.Equal((null, null, null), (notes.Counts.PullRequests, notes.Counts.Tasks, notes.Url));
        Assert.Equal((new OverviewSource("not-github", "No repository"), new OverviewSource("not-installed", "Not here")), (notes.GitHub, notes.Tasks));
        Assert.DoesNotContain("pullRequests\":null", JsonSerializer.Serialize(web.Pieces));
    }

    [Fact]
    public void TheCounts_AreOfAllItHas_AndAgreeWithWhatWaits()
    {
        var web = Entry("web");
        var (busy, asks) = (Terminal("%1"), Terminal("%2", "needs-input"));
        var project = Project(web, Read(Pr(1, "running"), Pr(2, draft: true, hoursAgo: 40), Pr(3), Pr(4, "failed", hoursAgo: 40), Pr(5, queue: true)),
            new TrackedTasks("ok", ReadAt: NowMs, Total: 9), [.. Enumerable.Range(0, 20).Select(Queued)], (busy, "b9"), (asks, "b8"));

        var shown = Assert.Single(ProjectOverviews.Of(At([project], (busy, web), (asks, web))));

        Assert.Equal(new OverviewCounts(NeedsYou: 1, ForAgents: 2, Running: 3, Queued: 20, Unattended: 2, PullRequests: 5, Drafts: 1, Issues: 3, Tasks: 9), shown.Counts);
        Assert.Equal((27, ProjectOverviews.MaxPieces, "https://github.example/acme/web"), (shown.PiecesTotal, shown.Pieces.Count, shown.Url));
        // What waits for the user, what is under way, then the line in its own order.
        Assert.Equal(["waits-for-user", "working", "checks-running", "in-merge-queue", "queued"], shown.Pieces.Select(p => p.Stage!.State).Distinct());
        Assert.Equal(["Item 0", "Item 1"], shown.Pieces.Where(p => p.Stage!.State == "queued").Take(2).Select(p => p.Title));
    }

    [Fact]
    public void TheRest_IsTheLastChangedFirst()
    {
        var shown = ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, hoursAgo: 5), Pr(2, "failed", hoursAgo: 2), Pr(3, draft: true, hoursAgo: 9), Pr(4, "none", hoursAgo: 3)))]));
        Assert.Equal(["branch:b2", "branch:b4", "branch:b1", "branch:b3"], shown[0].Pieces.Select(p => p.Id));
    }

    [Fact]
    public void AListCutShort_DoesNotSayHowManyDraftsThereAre()
    {
        var shown = ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, draft: true)) with { PullRequestsTotal = 70 })]));
        Assert.Equal((70, null), (shown[0].Counts.PullRequests, shown[0].Counts.Drafts));
    }

    [Fact]
    public void ASourceThatIsHeldBack_SaysWhenItIsReadAgain()
    {
        var shown = ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1)) with { State = GitHubWorkStates.RateLimited, ResumesAt = NowMs + Hour })]))[0];
        Assert.Equal(("rate-limited", NowMs, NowMs + Hour), (shown.GitHub.State, shown.GitHub.ReadAt, shown.GitHub.ResumesAt));
        Assert.Contains($"\"resumesAt\":{NowMs + Hour}", JsonSerializer.Serialize(shown.GitHub));
        Assert.DoesNotContain("resumesAt", JsonSerializer.Serialize(shown.Tasks));
    }

    [Fact]
    public void ACountThatIsTheLeastThereIs_IsNamed()
    {
        IReadOnlyList<string>? AtLeast(GitHubWork? github, TrackedTasks? tasks = null) => ProjectOverviews.Of(At([Project(Entry("web"), github, tasks)]))[0].Counts.AtLeast;
        Assert.Null(AtLeast(Read(Pr(1)), new TrackedTasks("ok", ReadAt: NowMs, Total: 9)));
        Assert.Null(AtLeast(null));
        Assert.Equal(["forAgents", "running", "unattended", "piecesTotal"], AtLeast(Read(Pr(1)) with { PullRequestsTotal = 400 }));
        Assert.Equal(["forAgents", "running", "unattended", "piecesTotal", "pullRequests", "issues"], AtLeast(Read(Pr(1)) with { Partial = true }));
        Assert.Equal(["tasks"], AtLeast(Read(Pr(1)), new TrackedTasks("ok", ReadAt: NowMs, Total: 2000, More: true)));

        var cut = At([Project(Entry("web"), Read(Pr(1, "failed")) with { PullRequestsTotal = 400 })]);
        Assert.True(NeedsYou.Response(cut, null).ForAgentsAtLeast);
        Assert.False(NeedsYou.Response(At([Project(Entry("web"), Read(Pr(1, "failed")))]), null).ForAgentsAtLeast);
    }

    [Fact]
    public void APieceThatWaitsForTheUser_IsCountedInItsProject_WhereverItsTerminalStands()
    {
        var (web, api) = (Entry("web"), Entry("api"));
        var asks = Terminal("%1", "needs-input");
        var item = Queued(1) with { State = BacklogStates.Running, ProcessId = "%1" };
        // The backlog of web started it, and it went on to api.
        var project = new HostWork.Project(web, null, null, [item], WorkPieces.Build(new GitHubWork("unread"), new TrackedTasks("unread"),
            [new PlacedTerminal(asks, new RepoIdentity(RepoIdentityStates.Repo, "/a", "/a", "x"), Elsewhere: true)], [item]));
        var moment = At([project, Project(api, terminals: (asks, "x"))], (asks, api));

        Assert.All(ProjectOverviews.Of(moment), p => Assert.Equal((1, "waits-for-user"), (p.Counts.NeedsYou, Assert.Single(p.Pieces).Stage!.State)));
        Assert.Equal((1, 1, 1), (NeedsYou.Response(moment, web).NeedsYouTotal, NeedsYou.Response(moment, api).NeedsYouTotal, NeedsYou.Response(moment, null).NeedsYouTotal));
    }

    [Fact]
    public void Projects_WithSomethingUnderWayOrWaiting_ComeFirst_ThenByName()
    {
        var (a, b, c, d) = (Entry("alpha"), Entry("Beta"), Entry("gamma"), Entry("delta"));
        var (busy, asks) = (Terminal("%1"), Terminal("%2", "needs-input"));
        var shown = ProjectOverviews.Of(At([Project(c, terminals: (busy, "x")), Project(b), Project(a), Project(d, terminals: (asks, "x"))], (busy, c), (asks, d)));
        Assert.Equal(["delta", "gamma", "alpha", "Beta"], shown.Select(p => p.Name));
    }

    [Fact]
    public void Next_IsTheOneThatIsMovingAndLikelyToMergeFirst()
    {
        GitHubWork With(params GitHubPullRequest[] prs) => Read(prs) with
            { Merged = [.. Enumerable.Range(1, 5).Select(i => new GitHubMergedPullRequest(100 + i, "M", "m", 0, 0, i * 10 * Hour, false))] };
        string? Next(params GitHubPullRequest[] prs) => ProjectOverviews.Of(At([Project(Entry("web"), With(prs))]))[0].Next?.PieceId;

        Assert.Equal("branch:b2", Next(Pr(1, "running", started: NowMs - 2 * Hour), Pr(2, started: NowMs - 5 * Hour)));
        Assert.Equal("branch:b1", Next(Pr(1, queue: true, started: NowMs - 2 * Hour), Pr(2, started: NowMs - 5 * Hour)));
        // The merge queue needs no measure to say which is next.
        Assert.Equal("branch:b3", Next(Pr(1, started: NowMs - 5 * Hour), Pr(2, queue: true) with { MergeQueue = new(2, "QUEUED", 5, null) }, Pr(3, queue: true)));
        Assert.Equal((WorkFinishStates.NoBasis, null), ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, queue: true)))]))[0].Next is { } next ? (next.Finish.State, next.Finish.HalfBy) : default);
        // Nothing moves a draft, one that failed or one nobody has touched; and without a start there is nothing to measure.
        Assert.Null(Next(Pr(1, draft: true, started: NowMs - 5 * Hour), Pr(2, "failed", started: NowMs - 5 * Hour), Pr(3, hoursAgo: 30, started: NowMs - 35 * Hour), Pr(4)));
    }

    [Fact]
    public void Late_IsCountedWhereItCouldBeJudged()
    {
        int? Late(int merged) => ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, started: NowMs - 50 * Hour), Pr(2, started: NowMs - Hour)) with
            { Merged = [.. Enumerable.Range(1, merged).Select(i => new GitHubMergedPullRequest(100 + i, "M", "m", 0, 0, i * 10 * Hour, false))] })]))[0].Counts.Late;
        Assert.Equal((null, 1), (Late(2), Late(3)));
        OverviewCounts Cut(int merged) => ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, started: NowMs - 50 * Hour)) with
            { PullRequestsTotal = 400, Merged = [.. Enumerable.Range(1, merged).Select(i => new GitHubMergedPullRequest(100 + i, "M", "m", 0, 0, i * 10 * Hour, false))] })]))[0].Counts;
        // Of more pull requests than were read, there may be more late ones; where none could be judged there is no count.
        Assert.Contains("late", Cut(3).AtLeast!);
        Assert.DoesNotContain("late", Cut(2).AtLeast!);
        // Nor is it exact where one of them could not be judged.
        IReadOnlyList<string>? Judged(long? start, int closes = 0) => ProjectOverviews.Of(At([Project(Entry("web"), Read(Pr(1, started: NowMs - Hour), Pr(2, started: start) with { ClosesTotal = closes }) with
            { Merged = [.. Enumerable.Range(1, 3).Select(i => new GitHubMergedPullRequest(100 + i, "M", "m", 0, 0, i * 10 * Hour, false))] })]))[0].Counts.AtLeast;
        Assert.Equal(["late"], Judged(null));
        Assert.Null(Judged(NowMs - Hour));
        // One of the issues that were not read may have had an earlier day.
        Assert.Equal(["late"], Judged(NowMs - Hour, closes: 21));
    }

    [Fact]
    public void TheAnswerIsBounded_AndSaysWhatItLeftOut()
    {
        var many = Enumerable.Range(0, ProjectOverviews.MaxProjects + 20).Select(i => Project(Entry($"p{i:000}"), Read([.. Enumerable.Range(1, 20).Select(n => Pr(n))]))).ToList();
        var shown = ProjectOverviews.Of(At(many), maxPiecesBytes: 40_000);
        Assert.Equal(ProjectOverviews.MaxProjects, shown.Count);
        Assert.Equal(ProjectOverviews.MaxPieces, shown[0].Pieces.Count);
        Assert.InRange(shown.Sum(p => p.Pieces.Sum(x => JsonSerializer.SerializeToUtf8Bytes(x).Length)), 1, 40_000);
        Assert.Equal((0, 20), (shown[^1].Pieces.Count, shown[^1].PiecesTotal));
    }
}
