using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary>What <see cref="WorkPieces"/> joins into one piece of work, and what it leaves apart.</summary>
public sealed class WorkPiecesTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    private static GitHubPullRequest Pr(int number, string branch, bool fork = false, params int[] closes) => new(number, $"PR {number}", $"u/{number}",
        "ann", false, 1, 2, branch, "abc", fork, "yes", null, [], GitHubChecks.None, null, closes.Select(n => new GitHubIssueRef(n, $"Issue {n}", $"i/{n}")).ToList());

    private static GitHubWork GitHub(string? defaultBranch, params GitHubPullRequest[] prs) =>
        new(GitHubWorkStates.Ok, DefaultBranch: defaultBranch) { PullRequests = prs };

    private static PlacedTerminal At(string id, string? branch, string? agent = "claude", bool linked = false, string root = "/w/web") => new(
        new LiveTerminal(id, "name " + id, agent, "working", Now, null, root),
        new RepoIdentity(RepoIdentityStates.Repo, root, "/w/web", branch, linked, "github.com/acme/web", Detached: branch is null));

    private static BacklogItem Item(string id, string state, string? processId = null, string? branch = null, string? task = null, double rank = 0) => new()
    {
        Id = id, Project = "p", ProjectName = "web", Agent = "claude", Prompt = "do it", Title = "Item " + id, State = state, ProcessId = processId,
        Checkout = "/w/web", Rank = rank, CreatedAt = Now, Worktree = branch is null ? null : new BacklogWorktree("/w/" + id, branch, "abc", "/w/web"),
        Source = task is null ? null : new BacklogSource(WorktrackSource.KindName, task, null, "src"),
    };

    private static IReadOnlyList<WorkPiece> Build(GitHubWork github, IReadOnlyList<PlacedTerminal>? terminals = null,
        IReadOnlyList<BacklogItem>? items = null, params TrackedTask[] tasks) =>
        WorkPieces.Build(github, new TrackedTasks("ok") { Tasks = tasks }, terminals ?? [], items ?? []);

    [Fact]
    public void ABranch_JoinsItsPullRequestsTerminalsItemsIssuesAndTasks_EachWithItsProof()
    {
        var piece = Assert.Single(Build(GitHub("main", Pr(12, "fix/login", closes: 4), Pr(13, "fix/login", closes: 4)),
            [At("%1", "fix/login", linked: true, root: "/w/login"), At("%2", "fix/login", agent: null)],
            [Item("a", BacklogStates.Running, processId: "%1", task: "t1")],
            new TrackedTask("t1", "web", "Passkeys", "doing", null, null, null, 1, 1, null, [])));

        Assert.Equal(("branch:fix/login", "PR 12", "pull-request", "fix/login"), (piece.Id, piece.Title, piece.TitleFrom, piece.Branch));
        Assert.Equal([(12, "branch"), (13, "branch")], piece.PullRequests.Select(p => (p.Number, p.By)));
        Assert.Equal([("%1", "branch"), ("%2", "branch")], piece.Terminals.Select(t => (t.ProcessId, t.By)));
        Assert.Equal([("a", "terminal")], piece.Backlog.Select(b => (b.Id, b.By)));
        Assert.Equal([(4, "pull-request")], piece.Issues.Select(i => (i.Number, i.By)));
        Assert.Equal([new WorkTask("t1", "Passkeys", "doing", "backlog")], piece.Tasks);
        Assert.Equal(["/w/login", "/w/web"], piece.Folders);
    }

    private static WorkCorrection Said(string part, string piece, bool belongs = true, int at = 1) => new("p", part, piece, belongs, at, "v" + at);

    private static IReadOnlyList<WorkPiece> Corrected(GitHubWork github, IReadOnlyList<PlacedTerminal> terminals, IReadOnlyList<BacklogItem> items, params WorkCorrection[] corrections) =>
        WorkPieces.Build(github, new TrackedTasks("ok") { Tasks = [new TrackedTask("t1", "web", "Passkeys", "doing", null, null, null, 1, 1, null, [])] }, terminals, items, corrections: corrections);

    [Fact]
    public void WhatTheUserPutsInAPiece_IsThere_AndSaysThatItIsTheirWord()
    {
        var pieces = Corrected(GitHub("main", Pr(1, "topic"), Pr(2, "other")), [At("%1", "main")], [Item("a", BacklogStates.Queued)],
            Said("terminal:%1", "branch:topic"), Said("item:a", "pr:1", at: 2), Said("pr:2", "branch:topic", at: 3), Said("task:t1", "branch:topic", at: 4));

        var piece = Assert.Single(pieces);
        Assert.Equal("branch:topic", piece.Id);
        Assert.Equal([(1, "branch"), (2, "user")], piece.PullRequests.Select(p => (p.Number, p.By)));
        Assert.Equal([("%1", "user")], piece.Terminals.Select(t => (t.ProcessId, t.By)));
        Assert.Equal([("a", "user")], piece.Backlog.Select(b => (b.Id, b.By)));
        Assert.Equal([new WorkTask("t1", "Passkeys", "doing", "user")], piece.Tasks);
        Assert.Equal(["v1", "v2", "v3", "v4"], piece.Corrections.Select(c => c.Version));
    }

    [Fact]
    public void WhatTheUserTookAway_IsAPieceOfItsOwn_WhateverProvesTheLink()
    {
        var pieces = Corrected(GitHub("main", Pr(1, "topic")), [At("%1", "topic"), At("%2", "topic")], [Item("a", BacklogStates.Running, processId: "%1", task: "t1")],
            Said("item:a", "branch:topic", false), Said("task:t1", "item:a", false, 2));

        Assert.Equal(["terminal:%1", "branch:topic"], pieces.Select(p => p.Id).OrderByDescending(id => id));
        var own = pieces.Single(p => p.Id == "terminal:%1");
        Assert.Equal(("a", "user", "%1"), (own.Backlog.Single().Id, own.Backlog.Single().By, own.Terminals.Single().ProcessId));
        Assert.Empty(own.Tasks);
        Assert.Equal(["v1", "v2"], own.Corrections.Select(c => c.Version));
        var left = pieces.Single(p => p.Id == "branch:topic");
        Assert.Equal("%2", left.Terminals.Single().ProcessId);
        Assert.Equal(["v1"], left.Corrections.Select(c => c.Version));
    }

    [Fact]
    public void TakenOutOfOnePiece_ItStillJoinsTheNextOneThatIsProven()
    {
        var pieces = Corrected(GitHub("main"), [At("%1", "next")], [], Said("terminal:%1", "branch:topic", false));
        Assert.Equal(("branch:next", "branch"), (pieces.Single().Id, pieces.Single().Terminals.Single().By));
    }

    [Fact]
    public void AMergedRequestIsNotNamed_WhereTheOpenOneOfTheBranchWasPutElsewhere()
    {
        var github = GitHub("main", Pr(1, "topic"), Pr(2, "other")) with { Merged = [new GitHubMergedPullRequest(99, "Earlier", "topic", 0, 0, 1, false)] };
        var pieces = Corrected(github, [At("%1", "topic")], [], Said("pr:1", "branch:other"));
        Assert.Null(pieces.Single(p => p.Id == "branch:topic").MergedBefore);
        Assert.Equal([2, 1], pieces.Single(p => p.Id == "branch:other").PullRequests.Select(p => p.Number));
    }

    [Fact]
    public void ShellsAlone_DoNotKeepAPieceWhoseWorkWasPutElsewhere()
    {
        var pieces = Corrected(GitHub("main", Pr(2, "other")), [At("%1", "topic"), At("%2", "topic", agent: null)], [], Said("terminal:%1", "branch:other"));
        Assert.Equal(["branch:other"], pieces.Select(p => p.Id));
    }

    [Fact]
    public void WhatWasSaidOfAnItem_StaysWithItsBranch_AfterItEnded()
    {
        var pieces = Corrected(GitHub("main", Pr(1, "topic"), Pr(2, "other")), [], [Item("a", BacklogStates.Finished, branch: "topic", task: "t1")],
            Said("task:t1", "item:a", false), Said("pr:2", "item:a", at: 2));
        var piece = Assert.Single(pieces);
        Assert.Equal(("branch:topic", 0), (piece.Id, piece.Tasks.Count));
        Assert.Equal([(1, "branch"), (2, "user")], piece.PullRequests.Select(p => (p.Number, p.By)));
        Assert.Equal(["v1", "v2"], piece.Corrections.Select(c => c.Version));
    }

    [Fact]
    public void ACorrectionThatCannotHold_IsShownWithItsPart()
    {
        var pieces = Corrected(GitHub("main", Pr(1, "topic")), [At("%1", "main")], [], Said("pr:1", "terminal:gone"), Said("terminal:%1", "branch:main", at: 2));
        Assert.Equal(["v1"], pieces.Single(p => p.Id == "branch:topic").Corrections.Select(c => c.Version));
        Assert.Equal(["v2"], pieces.Single(p => p.Id == "terminal:%1").Corrections.Select(c => c.Version));
    }

    [Fact]
    public void ACorrectionThatCannotHold_LeavesWhatIsProven()
    {
        var terminals = new[] { At("%1", "main"), At("%2", "main") };
        // In a circle, with work that has ended, and on the branch that everybody shares.
        Assert.Equal(["terminal:%1", "terminal:%2"], Corrected(GitHub("main"), terminals, [], Said("terminal:%1", "terminal:%2"), Said("terminal:%2", "terminal:%1", at: 2)).Select(p => p.Id));
        var pieces = Corrected(GitHub("main"), terminals, [], Said("terminal:%1", "pr:9"), Said("terminal:%2", "branch:main", at: 2));
        Assert.Equal([("terminal:%1", "itself"), ("terminal:%2", "itself")], pieces.Select(p => (p.Id, p.Terminals.Single().By)));
    }

    [Fact]
    public void AnAgentThatLeftABranch_IsStillNamedWithIt_AndMakesNoPieceOfItsOwn()
    {
        WorkSighting Saw(string id, string branch, int minutesAgo) => new(id, "p", branch, "claude", "name " + id, Now.AddHours(-5), Now.AddMinutes(-minutesAgo));
        var pieces = WorkPieces.Build(GitHub("main", Pr(1, "topic"), Pr(2, "main")), new TrackedTasks("ok"), [At("%1", "topic")], [],
            [Saw("%1", "topic", 1), Saw("%1", "topic", 2) with { Agent = "codex" }, Saw("%2", "topic", 5), Saw("%3", "topic", 60), Saw("%4", "main", 1), Saw("%5", "gone", 1)], new Dictionary<string, string?> { ["%1"] = "claude", ["%2"] = "claude", ["%5"] = null });

        Assert.Equal(["branch:topic", "pr:2"], pieces.Select(p => p.Id));
        Assert.Equal([("%1", "codex", "quit", "seen"), ("%2", "claude", "left", "seen"), ("%3", "claude", "ended", "seen")],
            pieces[0].Earlier.Select(e => (e.ProcessId, e.Agent, e.Now, e.By)));
        Assert.Equal(new DateTimeOffset(Now.AddMinutes(-5)).ToUnixTimeMilliseconds(), pieces[0].Earlier[1].LastSeenAt);
        Assert.Empty(pieces[1].Earlier);
    }

    [Fact]
    public void AnAgentThatQuit_IsStillNamed_ThoughItsShellIsThere()
    {
        var piece = Assert.Single(WorkPieces.Build(GitHub("main", Pr(1, "topic")), new TrackedTasks("ok"), [At("%1", "topic", agent: null)], [],
            [new WorkSighting("%1", "p", "topic", "claude", "n", Now, Now)], new Dictionary<string, string?> { ["%1"] = null }));
        Assert.Equal(("%1", "quit"), (Assert.Single(piece.Earlier).ProcessId, piece.Earlier[0].Now));
    }

    [Fact]
    public void ManyEarlierAgents_AreCutShortAndCounted()
    {
        var saw = Enumerable.Range(0, WorkPieces.MaxEarlier + 3).Select(i => new WorkSighting("%" + i, "p", "topic", "claude", "n", Now, Now.AddMinutes(-i))).ToList();
        var piece = Assert.Single(WorkPieces.Build(GitHub("main", Pr(1, "topic")), new TrackedTasks("ok"), [], [], saw));
        Assert.Equal((WorkPieces.MaxEarlier, saw.Count, "%0"), (piece.Earlier.Count, piece.EarlierTotal, piece.Earlier[0].ProcessId));
    }

    [Fact]
    public void TheDefaultBranch_JoinsNothing()
    {
        var pieces = Build(GitHub("main", Pr(1, "main")), [At("%1", "main"), At("%2", "main"), At("%3", null), At("%4", "main", agent: null)]);
        Assert.Equal(["terminal:%1", "terminal:%2", "terminal:%3", "pr:1"], pieces.Select(p => p.Id));
        Assert.All(pieces, p => Assert.Null(p.Branch));
        Assert.Equal(("name %1", "terminal", "itself"), (pieces[0].Title, pieces[0].TitleFrom, pieces[0].Terminals[0].By));
    }

    [Fact]
    public void WithoutADefaultBranch_OnlyAnOpenPullRequestOrTheBacklogsWorktreeMakesABranchItsOwn()
    {
        var pieces = Build(GitHub(null, Pr(1, "topic")),
            [At("%1", "develop"), At("%2", "develop"), At("%3", "topic"), At("%4", "main", linked: true), At("%5", "main", linked: true), At("%6", "bl/a", linked: true, root: "/w/a")],
            [Item("a", BacklogStates.Running, branch: "bl/a")]);
        Assert.Equal(["branch:topic", "terminal:%1", "terminal:%2", "terminal:%4", "terminal:%5", "branch:bl/a"], pieces.Select(p => p.Id));
        Assert.Equal("a", Assert.Single(pieces[5].Backlog).Id);
    }

    [Fact]
    public void TheOrderTerminalsComeIn_ChangesNothing()
    {
        IReadOnlyList<PlacedTerminal> terminals =
            [At("%1", "one"), At("%2", "topic", agent: null), At("%3", "one"), At("%4", "two"), At("%5", "topic")];
        IReadOnlyList<BacklogItem> items = [Item("a", BacklogStates.Running, processId: "%4")];
        foreach (var branch in new[] { null, "main" })
        {
            string Told(IReadOnlyList<PlacedTerminal> t) => string.Join(" ", Build(GitHub(branch, Pr(1, "topic")), t, items)
                .Select(p => p.Id + "=" + string.Join(",", p.Terminals.Select(x => x.ProcessId)) + "/" + p.Backlog.Count));
            Assert.Equal(Told(terminals), Told(terminals.Reverse().ToList()));
        }
    }

    [Fact]
    public void ATerminalThatWentToAnotherProject_StaysWithItsItem_NeverWithABranchOfThatName()
    {
        var pieces = Build(GitHub("main", Pr(1, "fix")),
            [At("%1", "fix", root: "/w/api") with { Elsewhere = true }, At("%2", null, root: "/w/api") with { Elsewhere = true }],
            [Item("a", BacklogStates.Running, processId: "%1"), Item("b", BacklogStates.Running, processId: "%2", branch: "bl/b")]);
        Assert.Equal(["item:a", "branch:bl/b", "branch:fix"], pieces.Select(p => p.Id));
        Assert.Equal([("%1", "terminal"), ("%2", "terminal")], pieces.SelectMany(p => p.Terminals).Select(t => (t.ProcessId, t.By)));
    }

    [Fact]
    public void AFinishedItem_IsNotJoinedByTheTerminalItOnceHad()
    {
        var piece = Assert.Single(Build(GitHub("main"), [At("%1", "topic")], [Item("a", BacklogStates.Finished, processId: "%1", branch: "bl/a")]));
        Assert.Equal(("branch:topic", 0), (piece.Id, piece.Backlog.Count));
    }

    [Fact]
    public void ATaskNamedByWhoeverAddedTheItem_IsNoProof()
    {
        var item = Item("a", BacklogStates.Running, task: "t1");
        item = item with { Source = item.Source! with { SourceId = null } };
        Assert.Empty(Assert.Single(Build(GitHub("main"), items: [item])).Tasks);
    }

    [Fact]
    public void WhatACutListCannotSay_IsNotSaid()
    {
        var cut = GitHub("main", Pr(1, "other")) with { PullRequestsTotal = 60, Merged = [new(9, "Newer", "fix", null, 1, 3, false)] };
        Assert.Null(Build(cut, [At("%1", "fix")])[0].MergedBefore);
        Assert.NotNull(Build(cut with { PullRequestsTotal = 1 }, [At("%1", "fix")])[0].MergedBefore);
        Assert.False(Build(cut)[0].IssuesMore);
        Assert.True(Build(GitHub("main", Pr(1, "other", closes: 4) with { ClosesTotal = 30 }))[0].IssuesMore);
    }

    [Fact]
    public void AForksPullRequest_IsNotTheBranchOfThatNameHere()
    {
        var github = GitHub("main", Pr(1, "fix", fork: true)) with { Merged = [new(9, "Theirs", "fix", null, 1, 2, FromFork: true)] };
        var pieces = Build(github, [At("%1", "fix")]);
        Assert.Equal(["branch:fix", "pr:1"], pieces.Select(p => p.Id));
        Assert.Empty(pieces[0].PullRequests);
        Assert.Null(pieces[0].MergedBefore);
        Assert.Equal("itself", pieces[1].PullRequests[0].By);
    }

    [Fact]
    public void AMergedPullRequest_IsNamedOnlyWhereNoneIsOpen()
    {
        IReadOnlyList<GitHubMergedPullRequest> merged = [new(8, "Older", "fix", null, 1, 2, false), new(9, "Newer", "fix", null, 1, 3, false)];
        Assert.Equal(new WorkMerged(9, "Newer", 3, "branch"), Build(GitHub("main") with { Merged = merged }, [At("%1", "fix")])[0].MergedBefore);
        Assert.Null(Build(GitHub("main", Pr(10, "fix")) with { Merged = merged }, [At("%1", "fix")])[0].MergedBefore);
    }

    [Fact]
    public void ABacklogItem_FollowsItsTerminal_ElseItsWorktree_ElseStandsAlone()
    {
        var pieces = Build(GitHub("main"), [At("%1", "moved-to")],
            [Item("a", BacklogStates.Running, processId: "%1", branch: "bl/a"), Item("b", BacklogStates.Starting, branch: "bl/b"), Item("c", BacklogStates.Running, processId: "%9")]);
        Assert.Equal(["branch:moved-to", "branch:bl/b", "item:c"], pieces.Select(p => p.Id));
        Assert.Equal(["terminal", "branch", "itself"], pieces.Select(p => p.Backlog[0].By));
        Assert.Equal(["/w/web", "/w/a"], pieces[0].Folders);
    }

    [Fact]
    public void ATerminalTheBacklogStarted_IsWorkBeforeItsAgentIsSeen()
    {
        var piece = Assert.Single(Build(GitHub("main"), [At("%1", "main", agent: null)], [Item("a", BacklogStates.Running, processId: "%1")]));
        Assert.Equal(("terminal:%1", "Item a", "backlog"), (piece.Id, piece.Title, piece.TitleFrom));
    }

    [Fact]
    public void WhatEndedAndAPlainShell_JoinWorkButMakeNone()
    {
        var ended = Item("a", BacklogStates.Finished, branch: "bl/a");
        Assert.Empty(Build(GitHub("main"), [At("%1", "topic", agent: null)], [ended, Item("b", BacklogStates.Failed)]));
        var piece = Assert.Single(Build(GitHub("main", Pr(1, "bl/a")), items: [ended]));
        Assert.Equal("a", piece.Backlog[0].Id);
        Assert.Empty(piece.Folders);
    }

    [Fact]
    public void WorkUnderWayIsFirst_ThenPullRequests_ThenTheBacklogInItsOrder()
    {
        var pieces = Build(GitHub("main", Pr(5, "five"), Pr(3, "three")), [At("%1", "main")],
            [Item("late", BacklogStates.Queued, rank: 2), Item("next", BacklogStates.Queued, rank: 1, task: "gone"), Item("runs", BacklogStates.Running)]);
        Assert.Equal(["terminal:%1", "branch:five", "branch:three", "item:runs", "item:next", "item:late"], pieces.Select(p => p.Id));
        // The task is no longer among the open ones: its id is still proven, its title is not known.
        Assert.Equal([new WorkTask("gone", null, null, "backlog")], pieces[4].Tasks);
        Assert.Equal("Item next", pieces[4].Title);
    }
}
