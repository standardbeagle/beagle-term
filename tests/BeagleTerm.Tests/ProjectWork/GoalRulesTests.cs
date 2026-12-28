using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="GoalRules"/>: which copy holds, and which goal a piece of work is under.</summary>
public sealed class GoalRulesTests
{
    private static Goal G(long revision, long at, string title = "Ship it", bool deleted = false, string? due = null) => new("g", title, GoalStates.Open, revision, at, 1, due, deleted) { Version = "0000000a" };
    private static GoalLink L(string piece, string? goal, long at, long revision = 1, string? now = null, long? nowAt = null) => new("p", piece, goal, revision, at, now, nowAt) { Version = $"{at:x8}" };

    private static GoalStore.Held Held(params GoalLink[] links) => new(GoalStoreStates.Ok, null,
        new[] { "g", "h" }.ToDictionary(id => id, id => new Goal(id, "Goal " + id, GoalStates.Open, 1, 1, 1)), links, []);

    private static IEnumerable<T[]> Orders<T>(T[] of) => of.Length == 1 ? [of]
        : of.SelectMany((x, i) => Orders(of.Where((_, j) => j != i).ToArray()).Select(rest => (T[])[x, .. rest]));

    [Fact]
    public void WhateverOrderCopiesMeetIn_EveryHostEndsWithTheSame()
    {
        Goal[] goals = [G(1, 9), G(3, 5, "Old"), G(3, 7, "One"), G(3, 7, "Two"), G(2, 99, deleted: true)];
        var goal = Assert.Single(Orders(goals).Select(o => o.Aggregate(GoalRules.Newer)).Distinct());
        // The revision first, whatever the clocks said; then the later change.
        Assert.Equal((3L, 7L), (goal.Revision, goal.ChangedAt));

        GoalLink[] links = [L("item:a", "g", 5), L("item:a", "h", 5), L("item:a", null, 4, revision: 2, now: "branch:x", nowAt: 3), L("item:a", "g", 1, now: "branch:y", nowAt: 8), L("item:a", "g", 1, now: "branch:z", nowAt: 8)];
        var link = Assert.Single(Orders(links).Select(o => o.Aggregate(GoalRules.Newer)).Distinct());
        // Where the item went is the last sighting, though another copy has the last choice.
        Assert.Equal((null, 2L, "branch:z"), (link.GoalId, link.Revision, link.Now));
    }

    [Fact]
    public void WhereAFieldStandsInARecord_DecidesNothing()
    {
        // A build that knows a field writes it elsewhere than one that only passes it on.
        static Goal With(string more) => G(1, 1) with { More = JsonSerializer.Deserialize<UnknownFields>(more) };
        var (one, same) = (With("""{"about":"why","by":"x"}"""), With("""{"by":"x","about":"why"}"""));
        var other = With("""{"about":"zz","by":"x"}""");
        Assert.Equal(one, same);
        Assert.NotEqual(one, other);
        Assert.Equal(GoalRules.Newer(one, other), GoalRules.Newer(other, same));
    }

    [Fact]
    public void ADeletedGoalAndARemovedLink_HoldAgainstAnOldCopy()
    {
        Assert.True(GoalRules.Newer(G(1, 50), G(2, 10, deleted: true)).Deleted);
        Assert.Null(GoalRules.Newer(L("branch:x", "g", 50), L("branch:x", null, 10, revision: 2)).GoalId);
    }

    [Theory]
    [InlineData("branch:x", true)]
    [InlineData("pr:12", true)]
    [InlineData("item:a", true)]
    [InlineData("terminal:t", true)]
    [InlineData("pr:0", false)]
    [InlineData("pr:+1", false)]
    [InlineData("branch:", false)]
    [InlineData("branch:x\ny", false)]
    [InlineData("x", false)]
    [InlineData(null, false)]
    public void APieceIsNamedAsProjectWorkNamesIt(string? piece, bool isOne) => Assert.Equal(isOne, GoalRules.IsPiece(piece));

    [Fact]
    public void ACopyThatCannotBeKept_IsNotSound()
    {
        Assert.True(GoalRules.IsSound(G(1, 1, due: "2027-02-28")));
        foreach (var bad in new[] { G(0, 1), G(1, -1), G(1, 1, title: " x"), G(1, 1, title: null!), G(1, 1, due: "2027-02-30"), G(1, 1) with { State = "later" }, G(1, 1) with { Id = null! },
                     G(1, 1, title: new string('x', GoalRules.MaxTitleChars + 1)) })
            Assert.False(GoalRules.IsSound(bad));
        Assert.True(GoalRules.IsSound(L("item:a", null, 1, now: "branch:x", nowAt: 1)));
        foreach (var bad in new[] { L("a", "g", 1), L("item:a", "", 1), L("item:a", "g", 1, now: "branch:x"), L("item:a", "g", 1) with { Project = null! },
                     L("item:a", "g", 1) with { Version = null }, L("item:a", "g", 1) with { Past = "0000000a x" } })
            Assert.False(GoalRules.IsSound(bad));
        foreach (var (more, sound) in new[] { ("""{"about":"why","rank":[1,{"a":2}]}""", true), ($$"""{"about":"{{new string('x', GoalRules.MaxUnknownChars)}}"}""", false),
                     ($$"""{"a":{{new string('[', 9)}}{{new string(']', 9)}}}""", false) })
            Assert.Equal(sound, GoalRules.IsSound(G(1, 1) with { More = JsonSerializer.Deserialize<UnknownFields>(more) }));
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\u2028b")]
    [InlineData("a\u2029b")]
    [InlineData(" ")]
    public void ATitle_IsOneLine(string title) => Assert.Null(GoalRules.Title(title));

    [Theory]
    [InlineData("origin:github.com/acme/web", true)]
    [InlineData("origin:box:2222/web", true)]
    [InlineData("origin:/srv/git/web", false)]
    [InlineData("origin:c:\\git\\web", false)]
    [InlineData("origin:../web", false)]
    [InlineData("origin:localhost:3000/acme/web", false)]
    [InlineData("origin:127.0.0.1/acme/web", false)]
    [InlineData("origin:[::1]:3000/acme/web", false)]
    [InlineData("repo:/work/web", false)]
    [InlineData("folder:/work/notes", false)]
    public void AProjectNamedByAPath_IsNotTheSameOnEveryHost(string project, bool everywhere) => Assert.Equal(everywhere, GoalProjects.IsEverywhere(project));

    [Fact]
    public void ACopyThatOthersWereMadeFrom_IsNotLost()
    {
        var past = GoalRules.PastAfter("0000000b", "0000000a");
        Assert.Equal("0000000b 0000000a", past);
        Assert.False(GoalRules.IsLost("0000000a", "0000000c", past));
        Assert.False(GoalRules.IsLost("0000000c", "0000000c", past));
        Assert.True(GoalRules.IsLost("0000000d", "0000000c", past));
        for (var i = 0; i < 50; i++) past = GoalRules.PastAfter($"{i:x8}", past);
        Assert.Equal(GoalRules.MaxPast, past!.Split(' ').Length);
        Assert.True(GoalRules.IsSound(G(1, 1) with { Past = past }));
    }

    // ---- a piece keeps its goal ----------------------------------------------------------------------------------

    private static BacklogItem Item(string state, string? processId = null, string? branch = null) => new()
    {
        Id = "a", Project = "p", ProjectName = "web", Agent = "claude", Prompt = "do it", Title = "Item", State = state, ProcessId = processId,
        Checkout = "/w/web", Worktree = branch is null ? null : new BacklogWorktree("/w/a", branch, "abc", "/w/web"),
    };

    private static PlacedTerminal At(string? branch) => new(new LiveTerminal("%1", "n", "claude", "working", default, null, "/w/web"),
        new RepoIdentity(RepoIdentityStates.Repo, "/w/web", "/w/web", branch, Detached: branch is null));

    private static IReadOnlyList<WorkPiece> Pieces(GoalStore.Held held, BacklogItem? item = null, PlacedTerminal? terminal = null, bool pr = false) =>
        GoalRules.With(WorkPieces.Build(new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main")
        {
            PullRequests = pr ? [new(7, "PR", "u", "ann", false, 1, 2, "topic", "abc", false, "yes", null, [], GitHubChecks.None, null, [])] : [],
        }, new TrackedTasks("ok"), terminal is null ? [] : [terminal], item is null ? [] : [item]), "p", held);

    [Fact]
    public void ABranch_KeepsItsGoalWithItsPullRequest()
    {
        var held = Held(L("branch:topic", "g", 1));
        Assert.Equal("g", Assert.Single(Pieces(held, terminal: At("topic"))).Goal?.Id);
        Assert.Equal("g", Assert.Single(Pieces(held, terminal: At("topic"), pr: true)).Goal?.Id);
        Assert.Equal("g", Assert.Single(Pieces(held, pr: true)).Goal?.Id);
    }

    [Fact]
    public void ABacklogItem_KeepsItsGoalOnTheBranchItIsProvenToWorkOn()
    {
        var held = Held(L("item:a", "g", 1));
        Assert.Equal("g", Assert.Single(Pieces(held, Item(BacklogStates.Queued))).Goal?.Id);
        var started = Pieces(held, Item(BacklogStates.Running, "%1", "topic"), At("topic"));
        Assert.Equal(("branch:topic", "g"), (Assert.Single(started).Id, started[0].Goal?.Id));
        Assert.Equal([new GoalStore.Move("p", "item:a", "branch:topic")], GoalRules.Moves(started, "p", held));

        // Seen once, it holds when the item has been cleared; another branch gets nothing.
        var seen = Held(L("item:a", "g", 1, now: "branch:topic", nowAt: 2));
        Assert.Equal("g", Assert.Single(Pieces(seen, terminal: At("topic"))).Goal?.Id);
        Assert.Null(Assert.Single(Pieces(seen, terminal: At("other"))).Goal);
        Assert.Empty(GoalRules.Moves(started, "p", seen));
    }

    [Fact]
    public void WhereTheUserPutAnItem_IsNotRecordedWithItsGoal()
    {
        var held = Held(L("item:a", "g", 1));
        var put = WorkPieces.Build(new GitHubWork(GitHubWorkStates.Ok, DefaultBranch: "main"), new TrackedTasks("ok"), [], [Item(BacklogStates.Queued)],
            corrections: [new WorkCorrection("p", "item:a", "branch:topic", true, 1, "v1")]);
        Assert.Equal(("branch:topic", "user"), (Assert.Single(put).Id, put[0].Backlog.Single().By));
        Assert.Empty(GoalRules.Moves(put, "p", held));
    }

    [Fact]
    public void ATerminalTheBacklogStarted_IsRecordedByItsItem_AndAnyOtherByItself()
    {
        Assert.Equal("item:a", GoalRules.RecordedBy("terminal:%1", [Item(BacklogStates.Running, "%1")]));
        Assert.Equal("terminal:%2", GoalRules.RecordedBy("terminal:%2", [Item(BacklogStates.Running, "%1")]));
        Assert.Equal("branch:x", GoalRules.RecordedBy("branch:x", [Item(BacklogStates.Running, "%1")]));
        // Its branch comes later, and the goal with it.
        Assert.Equal("g", Assert.Single(Pieces(Held(L("item:a", "g", 1)), Item(BacklogStates.Running, "%1"), At(null))).Goal?.Id);
    }

    [Fact]
    public void ATerminalsPiece_KeepsItsGoalWhenItsBranchTurnsOutToBeItsOwn()
    {
        // Chosen before GitHub had said which branch is the shared one, while the terminal stood on this branch.
        var held = Held(L("terminal:%1", "g", 1, now: "branch:topic", nowAt: 1));
        Assert.Equal(("terminal:%1", "g"), (Assert.Single(Pieces(held, terminal: At(null))).Id, Pieces(held, terminal: At(null))[0].Goal?.Id));
        Assert.Equal(("branch:topic", "g"), (Assert.Single(Pieces(held, terminal: At("topic"))).Id, Pieces(held, terminal: At("topic"))[0].Goal?.Id));
        // The terminal went on to other work.
        Assert.Null(Assert.Single(Pieces(held, terminal: At("other"))).Goal);
    }

    [Fact]
    public void OfTwoRecordsForOnePiece_TheLastChoiceHolds_AlsoWhenItIsNone()
    {
        var item = Item(BacklogStates.Running, "%1", "topic");
        Assert.Equal("h", Assert.Single(Pieces(Held(L("item:a", "g", 1), L("branch:topic", "h", 2)), item, At("topic"))).Goal?.Id);
        Assert.Null(Assert.Single(Pieces(Held(L("item:a", "g", 1), L("branch:topic", null, 2)), item, At("topic"))).Goal);
        var byGoal = GoalRules.PiecesByGoal(Held(L("item:a", "g", 1, now: "branch:topic", nowAt: 1), L("branch:topic", "h", 2), L("branch:y", null, 3)));
        Assert.Empty(byGoal["g"]);
        Assert.Equal([new GoalPiece("p", "branch:topic", "00000002")], byGoal["h"]);
    }

    [Fact]
    public void ALinkToAGoalThatIsAbsentOrDeleted_ShowsNothing()
    {
        Assert.Null(Assert.Single(Pieces(Held(L("branch:topic", "not-here-yet", 1)), pr: true)).Goal);
        var held = Held(L("branch:topic", "g", 1));
        var deleted = held with { Goals = new Dictionary<string, Goal> { ["g"] = G(2, 2, deleted: true) } };
        Assert.Null(Assert.Single(Pieces(deleted, pr: true)).Goal);
        Assert.NotNull(Assert.Single(Pieces(deleted with { Goals = new Dictionary<string, Goal> { ["g"] = G(3, 3) } }, pr: true)).Goal);
    }

    [Fact]
    public void ASuggestion_IsShownWithItsPieceUntilThePieceIsUnderThatGoal()
    {
        GoalStore.Kept Kept(string id, string? goal, string piece) => new(new GoalSuggestion(id, "p", piece, goal, "T", new GoalSuggester("%1"), 1));
        var held = Held(L("branch:topic", "g", 1)) with { Suggestions = [Kept("1", "g", "branch:topic"), Kept("2", "h", "branch:topic"), Kept("3", null, "branch:topic"), Kept("4", "h", "branch:x")] };
        Assert.Equal(["2", "3"], Assert.Single(Pieces(held, pr: true)).Suggestions.Select(s => s.Id));
        // A new goal that was suggested under the title it has by now.
        held = held with { Suggestions = [new(new GoalSuggestion("5", "p", "branch:topic", null, "goal G", new GoalSuggester("%1"), 1))] };
        Assert.Empty(Assert.Single(Pieces(held, pr: true)).Suggestions);
    }
}
