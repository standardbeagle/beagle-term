using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.ProjectWork;

/// <summary><see cref="GoalStore"/>: a change is saved or was not made, no goal is dropped to make room, and two hosts end with the same. Written by hand after the rules of goal-copies.kdl; nothing walks that model against the store.</summary>
public sealed class GoalStoreTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("goals");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => _temp.Dispose();

    private string Db(string host = "here") => Path.Combine(_temp.Path, host, "goals.db");
    private GoalStore Store(string host = "here", GoalStore.Limits? limits = null) => new(Db(host), _time, limits);
    private static string Refused(Action change) => Assert.Throws<GoalStore.Refusal>(change).Reason;
    private static readonly GoalSuggester Agent = new("%1", "n", "claude");

    private static GoalSuggestion Suggest(GoalStore store, string piece, string? goal = null, string? title = null, string? under = null, GoalSuggester? from = null) =>
        store.Suggest("p", piece, new HashSet<string> { piece }, goal, title, under, from ?? Agent);

    private void Raw(string sql, string host = "here")
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db(host), Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string Value(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db(), Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    [Fact]
    public void WhatTheUserChanged_IsThereForTheNextDaemon()
    {
        var goal = Assert.Single(Store().Create("Ship it", "2027-01-15").Goals);
        Assert.Equal((1L, "open", "2027-01-15"), (goal.Revision, goal.State, goal.DueOn));
        _time.Advance(TimeSpan.FromHours(1));
        var edited = Assert.Single(Store().Edit(goal.Id, 1, g => g with { State = GoalStates.Done, DueOn = null }).Goals);
        Assert.Equal((2L, goal.ChangedAt + 3_600_000, goal.CreatedAt), (edited.Revision, edited.ChangedAt, edited.CreatedAt));
        Store().Link(goal.Id, "p", "branch:x");

        var held = Store().Read();
        Assert.Equal(edited, Assert.Single(held.Goals.Values));
        Assert.Equal(("branch:x", goal.Id), (Assert.Single(held.Links).Piece, held.Links[0].GoalId));
    }

    [Fact]
    public void AChangeToAnOlderVersion_IsRefusedWithWhatItIsNow()
    {
        var store = Store();
        var goal = store.Create("Ship it", null).Goals[0];
        store.Edit(goal.Id, 1, g => g with { Title = "Ship it well" });
        var refused = Assert.Throws<GoalStore.Refusal>(() => store.Edit(goal.Id, 1, g => g with { Title = "Other" }));
        Assert.Equal((GoalRefusals.Changed, "Ship it well"), (refused.Reason, refused.Goal?.Title));
        Assert.Equal(GoalRefusals.Changed, Refused(() => store.Delete(goal.Id, 1)));
        // The same again is no change.
        Assert.Equal(2, store.Edit(goal.Id, 2, g => g).Goals[0].Revision);
    }

    [Fact]
    public void ADeletedGoal_ShowsNoPieces_AndHasThemAgainWhenItIsRestored()
    {
        var store = Store();
        var goal = store.Create("Ship it", null).Goals[0];
        store.Link(goal.Id, "p", "branch:x");
        var deleted = store.Delete(goal.Id, 1).Goals[0];
        Assert.Equal((2L, true), (deleted.Revision, deleted.Deleted));
        Assert.Equal(GoalRefusals.Deleted, Refused(() => store.Link(goal.Id, "p", "branch:y")));
        Assert.Equal(GoalRefusals.Deleted, Refused(() => store.Edit(goal.Id, 2, g => g with { Title = "x" })));
        Assert.Equal((3L, false), (store.Restore(goal.Id, 2).Goals[0].Revision, store.Read().Goals[goal.Id].Deleted));
        Assert.Single(GoalRules.PiecesByGoal(store.Read())[goal.Id]);
    }

    [Fact]
    public void APiece_IsUnderOneGoal_AndTakingItOffLeavesARecord()
    {
        var store = Store();
        var (a, b) = (store.Create("A", null).Goals[0].Id, store.Create("B", null).Goals[0].Id);
        store.Link(a, "p", "branch:x");
        Assert.Equal((b, 2L), (store.Link(b, "p", "branch:x").Links[0].GoalId, store.Read().Links[0].Revision));
        Assert.Equal(2, store.Link(b, "p", "branch:x").Links[0].Revision);
        var off = Assert.Single(store.Link(null, "p", "branch:x").Links);
        Assert.Equal((null, 3L), (off.GoalId, off.Revision));
        Assert.Equal(off, Assert.Single(store.Read().Links));
    }

    [Fact]
    public void AChoiceForABranch_HoldsOverTheOneForItsItem_WhateverTheClockDid()
    {
        var store = Store();
        var (a, b) = (store.Create("A", null).Goals[0].Id, store.Create("B", null).Goals[0].Id);
        store.Link(a, "p", "item:1");
        store.Moved([new("p", "item:1", "branch:x")]);
        var moved = Assert.Single(store.Read().Links);
        Assert.Equal(("branch:x", 1L), (moved.Now, moved.Revision));
        // The clock has not moved on.
        store.Link(b, "p", "branch:x");
        Assert.Equal(["branch:x"], GoalRules.PiecesByGoal(store.Read())[b].Select(p => p.Piece));
        Assert.Empty(GoalRules.PiecesByGoal(store.Read())[a]);
    }

    // ---- two hosts -----------------------------------------------------------------------------------------------

    private static GoalMergeResponse Carry(GoalStore from, GoalStore to)
    {
        var all = from.Records(null);
        Assert.Null(all.Next);
        return to.Merge(all.Goals, all.Links);
    }

    [Fact]
    public void AHostThatWasAway_BringsNothingOldBack_AndCatchesUp()
    {
        var (here, there) = (Store(), Store("there"));
        var (kept, gone) = (here.Create("Kept", null).Goals[0], here.Create("Gone", null).Goals[0]);
        here.Link(gone.Id, "p", "branch:off");
        Carry(here, there);

        // Away: it is changed here, and a piece is linked there.
        here.Edit(kept.Id, 1, g => g with { Title = "New title" });
        here.Delete(gone.Id, 1);
        here.Link(null, "p", "branch:off");
        there.Link(kept.Id, "p", "branch:there");

        // Back, and its old copies arrive first.
        Carry(there, here);
        Assert.Equal(("New title", true), (here.Read().Goals[kept.Id].Title, here.Read().Goals[gone.Id].Deleted));
        Carry(here, there);
        Assert.Equal(here.Records(null).Goals, there.Records(null).Goals);
        Assert.Equal(here.Records(null).Links, there.Records(null).Links);
        Assert.Equal(["branch:there"], GoalRules.PiecesByGoal(there.Read())[kept.Id].Select(p => p.Piece));
        Assert.Empty(GoalRules.PiecesByGoal(here.Read())[gone.Id]);
        // The old copies were only older: nobody chose anything that is lost.
        foreach (var store in new[] { here, there })
        {
            Assert.Empty(store.History(kept.Id).Versions);
            Assert.Empty(store.History("p", "branch:off").Links);
        }
    }

    [Fact]
    public void AHostThatOnlyReceivedALaterVersion_KeepsItAgainstAnOlderOne()
    {
        var (here, there) = (Store(), Store("there"));
        var goal = here.Create("One", null).Goals[0];
        var second = here.Edit(goal.Id, 1, g => g with { Title = "Two" }).Goals[0];
        _time.Advance(TimeSpan.FromMinutes(1));
        var third = here.Edit(goal.Id, 2, g => g with { Title = "Three" }).Goals[0];
        here.Link(goal.Id, "p", "branch:x");
        var linked = here.Link(null, "p", "branch:x").Links[0];
        var last = here.Link(goal.Id, "p", "branch:x").Links[0];
        there.Merge([third], [last]);

        // Also one that the third was not made from, and that says it is later.
        var stranger = second with { Title = "Two elsewhere", Version = "0badcafe", ChangedAt = third.ChangedAt + 1000 };
        foreach (var old in new[] { second, stranger })
        {
            var answer = there.Merge([old], [linked]);
            Assert.Equal((third, last), (answer.Goals[0], answer.Links[0]));
        }
        Assert.Equal((third, last), (there.Read().Goals[goal.Id], Assert.Single(there.Read().Links)));
    }

    [Fact]
    public void ATimeAtTheEndOfTime_IsRefused_AndThePieceCanStillBeChanged()
    {
        var (here, there, goal) = Apart();
        var link = here.Link(goal.Id, "p", "branch:x").Links[0];
        var refused = there.Merge([goal with { Id = "late", ChangedAt = GoalRules.MaxTime }],
            [link with { ChangedAt = GoalRules.MaxTime }, link with { Piece = "item:1", Now = "branch:y", NowAt = GoalRules.MaxTime }, link]).Refused;
        Assert.Equal([("late", "bad-request"), ("p branch:x", "bad-request"), ("p item:1", "bad-request")], refused.Select(r => (r.Record, r.Reason)));
        Assert.All(refused, r => Assert.Contains("clock", r.Text));
        Assert.Equal(link, Assert.Single(there.Read().Links));
        Assert.Null(there.Link(null, "p", "branch:x").Links[0].GoalId);

        // One that was changed too often to count on is said to be that, and not to have a bad name.
        there.Merge([], [link with { Piece = "branch:z", Revision = GoalRules.MaxRevision }]);
        var full = Assert.Throws<GoalStore.Refusal>(() => there.Link(null, "p", "branch:z"));
        Assert.Contains("counts more changes", full.Message);
    }

    /// <summary>What was made while a host's clock was two months fast. Another host had the same fault and took it; the others refuse it.</summary>
    private (GoalStore Here, GoalStore There, GoalStore AlsoFast, Goal A, Goal B) MadeWhileTheClockWasFast()
    {
        var clock = new FakeTimeProvider(_time.GetUtcNow().AddDays(60));
        var (fast, alsoFast) = (new GoalStore(Db(), clock), new GoalStore(Db("fast"), clock));
        var (a, b) = (fast.Create("A", null).Goals[0], fast.Create("B", null).Goals[0]);
        fast.Link(a.Id, "p", "item:1");
        fast.Moved([new("p", "item:1", "branch:x")]);
        fast.Link(a.Id, "p", "branch:y");
        clock.Advance(TimeSpan.FromMinutes(1));
        Carry(fast, alsoFast);
        var all = fast.Records(null);
        Assert.Equal(4, Store("there").Merge(all.Goals, all.Links).Refused.Count);
        return (Store(), Store("there"), alsoFast, a, b);
    }

    [Fact]
    public void AGoalMadeWhileTheClockWasFast_ReachesTheOthersWithTheNextChange()
    {
        var (here, there, alsoFast, a, _) = MadeWhileTheClockWasFast();
        var edited = here.Edit(a.Id, 1, g => g with { Title = "A now" }).Goals[0];
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds(), edited.ChangedAt);
        foreach (var other in new[] { there, alsoFast })
        {
            Assert.Empty(other.Merge([edited], []).Refused);
            Assert.Equal(edited, other.Read().Goals[a.Id]);
        }
        // And the old copy of the one that had it does not come back.
        Assert.Equal(edited, here.Merge(alsoFast.Records(null).Goals, []).Goals.First(g => g.Id == a.Id));
    }

    [Fact]
    public void AChoiceAfterOneMadeWhileTheClockWasFast_HoldsOnEveryHost()
    {
        var (here, there, alsoFast, a, b) = MadeWhileTheClockWasFast();
        // The first is recorded by its item, so this is another record of the same work; the second is the same record.
        var changes = new[] { here.Link(b.Id, "p", "branch:x"), here.Link(b.Id, "p", "branch:y") };
        Assert.Equal(["branch:x", "item:1", "branch:y"], changes.SelectMany(c => c.Links).Select(l => l.Piece));
        foreach (var other in new[] { there, alsoFast })
            Assert.Empty(other.Merge([], [.. changes.SelectMany(c => c.Links)]).Refused);
        foreach (var store in new[] { here, there, alsoFast })
        {
            Assert.Equal(["branch:x", "branch:y"], GoalRules.PiecesByGoal(store.Read())[b.Id].Select(p => p.Piece).Order(StringComparer.Ordinal));
            Assert.Empty(GoalRules.PiecesByGoal(store.Read())[a.Id]);
        }
    }

    [Fact]
    public void AChoiceMadeWhileTheClockWasFast_DoesNotWinOverALaterOneElsewhere()
    {
        var (here, there) = (Store(), Store("there"));
        var (a, b, c) = (here.Create("A", null).Goals[0].Id, here.Create("B", null).Goals[0].Id, here.Create("C", null).Goals[0].Id);
        Carry(here, there);
        var fast = new GoalStore(Db(), new FakeTimeProvider(_time.GetUtcNow().AddDays(60)));
        fast.Link(a, "p", "item:1");
        fast.Moved([new("p", "item:1", "branch:x")]);
        Assert.Single(Carry(fast, there).Refused);
        foreach (var goal in new[] { b, a, c })
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            there.Link(goal, "p", "branch:x");
        }
        _time.Advance(TimeSpan.FromMinutes(1));
        var links = here.Link(b, "p", "branch:x").Links;
        Assert.Equal([("branch:x", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("item:1", 0L)], links.Select(l => (l.Piece, l.ChangedAt)));

        Assert.Empty(Carry(here, there).Refused);
        Assert.Empty(Carry(there, here).Refused);
        // What was replaced on both hosts is on neither; of the two that are left, the one changed more often holds.
        foreach (var store in new[] { here, there })
            Assert.Equal([c], GoalRules.PiecesByGoal(store.Read()).Select(g => g.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChoiceForAnItemThatLeftItsBranch_IsListed_AndOtherWorkKeepsWhatItShows(bool itemWasFirst)
    {
        var store = Store();
        var goals = new[] { "A", "B", "C", "D", "E" }.ToDictionary(t => t, t => store.Create(t, null).Goals[0].Id);
        store.Link(goals["D"], "p", "item:9");
        store.Moved([new("p", "item:9", "branch:x")]);
        if (itemWasFirst)
        {
            store.Link(goals["A"], "p", "item:1");
            store.Moved([new("p", "item:1", "branch:x")]);
        }
        // Two months fast: another goal for the branch that item went to, and items that were on that branch then.
        var clock = new FakeTimeProvider(_time.GetUtcNow().AddDays(60));
        var fast = new GoalStore(Db(), clock);
        fast.Link(goals["C"], "p", "branch:x");
        fast.Link(goals["D"], "p", "branch:z");
        foreach (var (goal, item) in itemWasFirst ? [("E", "item:2")] : new[] { ("E", "item:2"), ("A", "item:1") })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            fast.Link(goals[goal], "p", item);
            fast.Moved([new("p", item, "branch:x")]);
        }
        // Now the one is in line again, and the other works on another branch.
        WorkPiece Work(string id, params string[] items) => new(id, id, "branch") { Backlog = [.. items.Select(i => new WorkBacklogItem(i, i, "queued", "normal", "host"))] };
        WorkPiece[] work = [Work("branch:x"), Work("branch:z", "2"), Work("item:1", "1")];
        IEnumerable<string?> OfTheWork() => GoalRules.With(work, "p", store.Read()).Select(p => p.Goal?.Title);
        Assert.Equal(["C", "E", "A"], OfTheWork());

        store.Link(goals["B"], "p", "item:1", at: new GoalRules.Places(work));
        Assert.Equal(["C", "E", "B"], OfTheWork());
        Assert.Equal(["branch:x"], GoalRules.PiecesByGoal(store.Read())[goals["B"]].Select(p => p.Piece));
    }

    /// <summary>One goal on two hosts, that go on without each other.</summary>
    private (GoalStore Here, GoalStore There, Goal Goal) Apart()
    {
        var (here, there) = (Store(), Store("there"));
        var goal = here.Create("Ship it", null).Goals[0];
        Carry(here, there);
        return (here, there, goal);
    }

    /// <summary>Both ways, more than once: after that nothing changes any more.</summary>
    private static void Meet(GoalStore here, GoalStore there)
    {
        for (var i = 0; i < 3; i++)
        {
            Carry(here, there);
            Carry(there, here);
        }
        Assert.Equal(here.Records(null).Goals, there.Records(null).Goals);
        Assert.Equal(here.Records(null).Links, there.Records(null).Links);
    }

    [Fact]
    public void AProjectWithAnotherKey_HasItsGoalsThere_AndKeepsThemWhereItStillHasTheOldOne()
    {
        var (here, there, goal) = Apart();
        var other = here.Create("Other", null).Goals[0];
        here.Link(goal.Id, "p", "branch:x");
        here.Link(goal.Id, "p", "branch:y");
        // Chosen under the new key already: that stands, no goal included.
        here.Link(other.Id, "q", "branch:y");
        here.Link(goal.Id, "p", "branch:off");
        here.Link(goal.Id, "q", "branch:off");
        here.Link(null, "q", "branch:off");
        var suggestion = Suggest(here, "branch:z", title: "New goal");
        here.Correct("p", "task:t", "branch:x", true, null);
        Meet(here, there);
        Assert.Contains("p", here.LinkedProjects()!);

        _time.Advance(TimeSpan.FromMinutes(1));
        here.MoveProject("p", "q");
        var moved = here.Records(null).Links;
        here.MoveProject("p", "q");
        Assert.Equal(moved, here.Records(null).Links);
        Assert.Equal(["q"], here.LinkedProjects());

        // On the other host the project has its old key still, and work under it.
        Meet(here, there);
        Assert.Equal(["p", "q"], there.LinkedProjects()!.Order());
        there.Link(goal.Id, "p", "branch:later");
        Meet(here, there);
        Assert.Equal(["p", "q"], here.LinkedProjects()!.Order());
        here.MoveProject("p", "q");
        Meet(here, there);
        there.MoveProject("p", "q");
        Meet(here, there);

        foreach (var store in new[] { here, there })
        {
            Assert.Equal(["q"], store.LinkedProjects());
            Assert.Equal([("branch:later", goal.Id), ("branch:x", goal.Id), ("branch:y", other.Id)],
                store.Read().Links.Where(l => l.GoalId is not null && l.Project == "q").Select(l => (l.Piece, l.GoalId!)).Order());
            Assert.Equal(4, store.Read().Links.Count(l => l.GoalId == goal.Id && l.Project == "p"));
        }
        var held = here.Read();
        Assert.Equal((suggestion.Id, "q"), (Assert.Single(held.Suggestions).Suggestion.Id, held.Suggestions[0].Suggestion.Project));
        Assert.Equal(("q", "task:t"), (Assert.Single(held.Corrections).Project, held.Corrections[0].Part));
    }

    [Fact]
    public void AProjectThatGetsItsOldKeyBack_HasWhatWasChosenMeanwhile()
    {
        var store = Store();
        var (first, second) = (store.Create("First", null).Goals[0], store.Create("Second", null).Goals[0]);
        foreach (var piece in new[] { "branch:x", "branch:y", "branch:z" }) store.Link(first.Id, "p", piece);
        store.MoveProject("p", "q");
        _time.Advance(TimeSpan.FromMinutes(1));
        store.Link(second.Id, "q", "branch:x");
        store.Link(null, "q", "branch:y");

        store.MoveProject("q", "p");
        store.MoveProject("q", "p");

        Assert.Equal(["p"], store.LinkedProjects());
        Assert.Equal([("branch:x", second.Id), ("branch:y", null), ("branch:z", first.Id)],
            store.Read().Links.Where(l => l.Project == "p").Select(l => (l.Piece, l.GoalId)).Order());
        Assert.Contains(store.History("p", "branch:x").Links, l => l.GoalId == first.Id);
    }

    [Fact]
    public void OfTwoChangesOfOneVersion_TheLaterHolds_AndTheOtherIsInOneHistoryOnce()
    {
        var (here, there, goal) = Apart();
        there.Edit(goal.Id, 1, g => g with { Title = "From there" });
        _time.Advance(TimeSpan.FromMinutes(1));
        here.Edit(goal.Id, 1, g => g with { Title = "From here" });
        Meet(here, there);
        Assert.Equal("From here", there.Read().Goals[goal.Id].Title);
        Assert.Equal(["From there"], here.History(goal.Id).Versions.Concat(there.History(goal.Id).Versions).Select(g => g.Title));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void AGoalDeletedOnOneHost_AndChangedOnTheOther_IsWhatHasMoreChanges_AndTheOtherIsKept(int renamed, bool deleted)
    {
        var (here, there, goal) = Apart();
        for (var i = 1; i <= renamed; i++) there.Edit(goal.Id, i, g => g with { Title = $"Name {i}" });
        _time.Advance(TimeSpan.FromMinutes(1));
        here.Delete(goal.Id, 1);
        Meet(here, there);
        Assert.Equal(deleted, here.Read().Goals[goal.Id].Deleted);
        var lost = Assert.Single(here.History(goal.Id).Versions.Concat(there.History(goal.Id).Versions));
        Assert.Equal((!deleted, deleted ? "Name 1" : "Ship it"), (lost.Deleted, lost.Title));
    }

    [Fact]
    public void ARestoredGoal_IsRestoredOnTheOtherHost_AndNothingWasLost()
    {
        var (here, there, goal) = Apart();
        here.Delete(goal.Id, 1);
        Meet(here, there);
        Assert.True(there.Read().Goals[goal.Id].Deleted);
        there.Restore(goal.Id, 2);
        Meet(here, there);
        Assert.Equal((false, 3L), (here.Read().Goals[goal.Id].Deleted, here.Read().Goals[goal.Id].Revision));
        Assert.Empty(here.History(goal.Id).Versions.Concat(there.History(goal.Id).Versions));
    }

    [Fact]
    public void ALinkThatLosesAMerge_IsInTheHistory_AndNoMoreThanAStatedNumberIs()
    {
        var (here, there, goal) = Apart();
        there.Link(goal.Id, "p", "branch:x");
        var other = here.Create("Other", null).Goals[0];
        _time.Advance(TimeSpan.FromMinutes(1));
        here.Link(other.Id, "p", "branch:x");
        Meet(here, there);
        Assert.Equal(other.Id, there.Read().Links[0].GoalId);
        var history = there.History("p", "branch:x");
        Assert.Equal((goal.Id, GoalStore.MaxVersions), (Assert.Single(history.Links).GoalId, history.Kept));
        Assert.Empty(here.History("p", "branch:x").Links);

        var link = here.Read().Links[0];
        for (var i = 0; i < GoalStore.MaxVersions + 3; i++) here.Merge([], [link with { Revision = 10 + i, Version = $"{i:x8}", Past = null }]);
        Assert.Equal(Enumerable.Range(2, GoalStore.MaxVersions).Reverse().Select(i => $"{i:x8}"), here.History("p", "branch:x").Links.Select(l => l.Version));
        Assert.Empty(here.History("p", "branch:y").Links);
    }

    [Fact]
    public void AGoalTakenOffItsBranch_IsBackWhenASuggestionForItsItemIsTaken()
    {
        var (here, there, goal) = Apart();
        var suggested = Suggest(here, "item:1", goal.Id);
        // Put under it elsewhere, so the suggestion here is still open.
        there.Link(goal.Id, "p", "item:1");
        Carry(there, here);
        here.Moved([new("p", "item:1", "branch:x")]);
        here.Link(null, "p", "branch:x");
        Assert.Empty(GoalRules.PiecesByGoal(here.Read())[goal.Id]);
        here.Take(suggested.Id);
        Assert.Equal(["branch:x"], GoalRules.PiecesByGoal(here.Read())[goal.Id].Select(p => p.Piece));
        Assert.Empty(here.Read().Suggestions);
    }

    [Fact]
    public void ASuggestionThatIsTaken_HoldsOverAChoiceFromAHostWhoseClockIsFast()
    {
        var (here, _, goal) = Apart();
        var other = here.Create("Other", null).Goals[0];
        var suggested = Suggest(here, "item:1", goal.Id);
        here.Moved([new("p", "item:1", "branch:x")]);
        var fast = _time.GetUtcNow().AddDays(1).ToUnixTimeMilliseconds();
        here.Merge([], [new GoalLink("p", "branch:x", other.Id, 1, fast) { Version = "0000000a" }]);
        here.Take(suggested.Id);
        Assert.Equal(["branch:x"], GoalRules.PiecesByGoal(here.Read())[goal.Id].Select(p => p.Piece));
        Assert.Empty(GoalRules.PiecesByGoal(here.Read())[other.Id]);
    }

    [Fact]
    public void ALinkThatArrivesBeforeItsGoal_IsKept()
    {
        var (here, there) = (Store(), Store("there"));
        var goal = here.Create("Ship it", null).Goals[0];
        var link = here.Link(goal.Id, "p", "branch:x").Links[0];
        Assert.Equal([link], there.Merge([], [link]).Links);
        Assert.Empty(there.Read().Goals);
        there.Merge([goal], []);
        Assert.Single(GoalRules.PiecesByGoal(there.Read())[goal.Id]);
    }

    [Fact]
    public void WhatALimitKeepsOut_IsNamed_AndTheRestIsSaved()
    {
        var here = Store();
        Goal[] goals = [here.Create("A", null).Goals[0], here.Create("B", null).Goals[0]];
        GoalLink[] links = [here.Link(goals[0].Id, "p", "branch:x").Links[0], here.Link(goals[1].Id, "p", "branch:y").Links[0]];
        var there = Store("there", new GoalStore.Limits(Goals: 1, Links: 1));
        var merged = there.Merge(goals, links);
        // What is here only stays: it did not win over what was refused.
        var full = Store("full", new GoalStore.Limits(Goals: 1));
        full.Merge([goals[0] with { Deleted = true }], []);
        full.Create("Other", null);
        var refused = full.Merge([goals[0] with { Revision = 2, Version = "0000000a" }], []);
        Assert.Equal((0, "full"), (refused.Goals.Count, Assert.Single(refused.Refused).Reason));
        Assert.Equal([goals[0]], merged.Goals);
        Assert.Equal([(goals[1].Id, "full"), ("p branch:y", "full")], merged.Refused.Select(r => (r.Record, r.Reason)));
        Assert.Equal((1, 1), (there.Read().Goals.Count, there.Read().Links.Count));
        // A deleted one takes no goal's place, and is taken over one that is there.
        Assert.Empty(there.Merge([goals[1] with { Deleted = true, Revision = 2 }, goals[0] with { Deleted = true, Revision = 2 }], []).Refused);
    }

    [Fact]
    public void OfTheVersionsThatLost_AStatedNumberIsKept()
    {
        var store = Store();
        var goal = store.Create("1", null).Goals[0];
        for (var i = 2; i <= GoalStore.MaxVersions + 3; i++) store.Merge([goal with { Title = $"{i}", Revision = i, Version = $"{i:x8}" }], []);
        var history = store.History(goal.Id);
        Assert.Equal((GoalStore.MaxVersions, GoalStore.MaxVersions), (history.Kept, history.Versions.Count));
        Assert.Equal(($"{GoalStore.MaxVersions + 2}", "3"), (history.Versions[0].Title, history.Versions[^1].Title));
    }

    [Fact]
    public void TheRecords_ComeInPages_AndNoneIsLeftOut()
    {
        var store = Store(limits: new GoalStore.Limits());
        var goal = store.Create("G", null).Goals[0];
        store.Merge([.. Enumerable.Range(0, 199).Select(i => goal with { Id = $"x{i}" })], []);
        store.Merge([], [.. Enumerable.Range(0, 200).Select(i => new GoalLink("p", $"branch:{i}", goal.Id, 1, 1))]);
        store.Merge([], [new GoalLink("q", "branch:1", null, 1, 1)]);
        var (goals, links, pages) = (new List<Goal>(), new List<GoalLink>(), 0);
        string? after = null;
        do
        {
            var page = store.Records(after);
            Assert.InRange(page.Goals.Count + page.Links.Count, 0, GoalStore.MaxMerge);
            goals.AddRange(page.Goals);
            links.AddRange(page.Links);
            after = page.Next;
        } while (after is not null && ++pages < 10);
        Assert.Equal((200, 201), (goals.DistinctBy(g => g.Id).Count(), links.Distinct().Count()));
        Assert.Equal((200, 201), (goals.Count, links.Count));
        Assert.Equal(GoalRefusals.BadRequest, Refused(() => store.Records("elsewhere")));
    }

    // ---- limits and faults ---------------------------------------------------------------------------------------

    [Fact]
    public void AFullStore_RefusesAndDropsNothing()
    {
        var store = Store(limits: new GoalStore.Limits(Goals: 1, GoalRecords: 2, Links: 1));
        var first = store.Create("1", null).Goals[0];
        Assert.Equal(GoalRefusals.Full, Refused(() => store.Create("2", null)));
        store.Delete(first.Id, 1);
        store.Create("2", null);
        Assert.Equal(GoalRefusals.Full, Refused(() => store.Restore(first.Id, 2)));
        Assert.Equal(["1", "2"], store.Read().Goals.Values.Select(g => g.Title).Order());
        var second = store.Read().Goals.Values.Single(g => !g.Deleted);
        store.Link(second.Id, "p", "branch:x");
        Assert.Equal(GoalRefusals.Full, Refused(() => store.Link(second.Id, "p", "branch:y")));
        Assert.Single(store.Read().Links);
    }

    [Fact]
    public void ANewerFile_IsLeftAsItIs_AndSaidSo()
    {
        Store().Create("Ship it", null);
        var opened = Store();
        opened.Read();
        Raw($"PRAGMA user_version = {GoalStore.SchemaVersion + 1}");
        foreach (var store in new[] { opened, Store() })
        {
            Assert.Equal(GoalStoreStates.Newer, store.Read().State);
            Assert.NotNull(store.Read().Text);
            Assert.Equal(GoalRefusals.Newer, Refused(() => store.Create("Other", null)));
        }
        Raw($"PRAGMA user_version = {GoalStore.SchemaVersion}");
        Assert.Equal(["Ship it"], Store().Read().Goals.Values.Select(g => g.Title));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileThatANewerBuildTakesOverJustBeforeAChange_IsLeftAsItIs(bool first)
    {
        var newer = $"{GoalStore.SchemaVersion + 1}";
        var taken = first;
        var store = new GoalStore(Db(), _time) { BeforeBegin = () => { if (taken) Raw($"PRAGMA user_version = {newer}"); } };
        if (!first)
        {
            store.Create("Ship it", null);
            taken = true;
        }
        Assert.Equal(GoalRefusals.Newer, Refused(() => store.Create("Other", null)));
        Assert.Equal(newer, Value("PRAGMA user_version"));
        Assert.Equal(first ? "0" : "1", Value("SELECT COUNT(*) FROM sqlite_master WHERE name = 'goals'"));
        if (first) return;
        Assert.Equal("1", Value("SELECT COUNT(*) FROM goals"));
        // Nor is it read: what is in it now is not known here.
        Raw($"PRAGMA user_version = {GoalStore.SchemaVersion}");
        Assert.Equal(GoalStoreStates.Newer, store.Read().State);
        Raw($"PRAGMA user_version = {GoalStore.SchemaVersion}");
        Assert.Equal(GoalRefusals.Newer, Refused(() => store.Records(null)));
    }

    [Fact]
    public void AFileThatCannotBeUsed_IsSaid_AndNeverReadAsEmpty()
    {
        var store = Store();
        store.Create("Ship it", null);
        File.Delete(Db());
        Assert.Equal(GoalStoreStates.Unavailable, store.Read().State);
        Assert.Equal(GoalRefusals.NotRead, Refused(() => store.Records(null)));
        Assert.Equal(GoalRefusals.NotSaved, Refused(() => store.Create("Other", null)));

        Directory.CreateDirectory(Db("folder"));
        Assert.Equal(GoalStoreStates.Unavailable, Store("folder").Read().State);
        Assert.Equal(GoalRefusals.NotSaved, Refused(() => Store("folder").Create("Other", null)));
    }

    [Fact]
    public void ASaveThatFailsHalfWay_ChangesNothing()
    {
        var store = Store();
        var suggested = Suggest(store, "branch:x", title: "New goal");
        Raw("CREATE TRIGGER no BEFORE INSERT ON links BEGIN SELECT RAISE(ABORT, 'no'); END");
        Assert.Equal(GoalRefusals.NotSaved, Refused(() => store.Take(suggested.Id)));
        Assert.Empty(store.Read().Goals);
        Assert.Single(store.Read().Suggestions);
    }

    // ---- suggestions ---------------------------------------------------------------------------------------------

    [Fact]
    public void ASuggestionTheUserTakes_MakesTheGoalAndTheLink()
    {
        var store = Store();
        var suggested = Suggest(store, "branch:x", title: "New goal");
        Assert.Equal((null, "New goal", Agent), (suggested.GoalId, suggested.Title, suggested.From));
        Assert.Empty(store.Read().Goals);
        var taken = store.Take(suggested.Id);
        Assert.Equal((taken.Goals[0].Id, "branch:x"), (taken.Links[0].GoalId, taken.Links[0].Piece));
        Assert.Empty(store.Read().Suggestions);
        Assert.Equal(GoalRefusals.NotFound, Refused(() => store.Take(suggested.Id)));

        // Another piece under the same title comes to the same goal.
        var second = Suggest(store, "branch:y", title: "new GOAL");
        Assert.Equal((taken.Goals[0].Id, "New goal"), (second.GoalId, second.Title));
        Assert.Empty(store.Take(second.Id).Goals);
        Assert.Equal(2, GoalRules.PiecesByGoal(store.Read())[taken.Goals[0].Id].Count());
    }

    [Fact]
    public void ASuggestionForAnItem_GoesWhereItsWorkWent()
    {
        var store = Store();
        var suggested = Suggest(store, "item:1", title: "New goal");
        store.Moved([new("p", "item:1", "branch:x")]);
        Assert.Equal(("item:1", "branch:x"), (store.Take(suggested.Id).Links[0].Piece, store.Read().Links[0].Now));
    }

    [Fact]
    public void ASuggestion_IsMadeOnce_AndNotAgainOnceRefused()
    {
        var store = Store();
        var goal = store.Create("Ship it", null).Goals[0];
        var suggested = Suggest(store, "branch:x", goal.Id);
        Assert.Equal(suggested.Id, Suggest(store, "branch:x", title: "SHIP IT").Id);
        store.Refuse(suggested.Id);
        Assert.Empty(store.Read().Suggestions);
        Assert.Equal(GoalRefusals.RefusedBefore, Refused(() => Suggest(store, "branch:x", goal.Id)));
        Assert.Equal(GoalRefusals.AlreadyLinked, Refused(() => Suggest(store, "branch:y", goal.Id, under: goal.Id)));
        Suggest(store, "branch:y", goal.Id);
    }

    [Fact]
    public void ALinkMadeByHand_AnswersTheSuggestionsForThatGoal_AndNoOther()
    {
        var store = Store();
        var (goal, other) = (store.Create("Ship it", null).Goals[0], store.Create("Other", null).Goals[0]);
        Suggest(store, "branch:x", goal.Id);
        var open = Suggest(store, "branch:x", other.Id);
        var elsewhere = Suggest(store, "branch:y", goal.Id);
        var refused = Suggest(store, "branch:z", goal.Id);
        store.Refuse(refused.Id);
        store.Link(goal.Id, "p", "branch:x");
        store.Link(goal.Id, "p", "branch:z");
        Assert.Equal(new[] { open.Id, elsewhere.Id }.Order(), store.Read().Suggestions.Select(s => s.Suggestion.Id).Order());
        // Answered is not refused, and what was refused stays so.
        store.Link(null, "p", "branch:x");
        store.Link(null, "p", "branch:z");
        Suggest(store, "branch:x", goal.Id);
        Assert.Equal(GoalRefusals.RefusedBefore, Refused(() => Suggest(store, "branch:z", goal.Id)));
    }

    [Fact]
    public void TheOldestRefusedSuggestion_MakesRoom_AndAnOpenOneNever()
    {
        var store = Store(limits: new GoalStore.Limits(Suggestions: 2));
        foreach (var piece in new[] { "branch:1", "branch:2" })
        {
            store.Refuse(Suggest(store, piece, title: "No").Id);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        Suggest(store, "branch:3", title: "Three");
        // The later refusal still holds.
        Assert.Equal(GoalRefusals.RefusedBefore, Refused(() => Suggest(store, "branch:2", title: "No")));
        Suggest(store, "branch:4", title: "Four");
        Assert.Equal(GoalRefusals.Full, Refused(() => Suggest(store, "branch:5", title: "Five")));
        Assert.Equal(["Three", "Four"], store.Read().Suggestions.Select(s => s.Suggestion.Title).OrderDescending());
    }

    [Fact]
    public void ASuggestionForWorkThatIsGone_MakesRoomAfterTheRefused_AndNoOther()
    {
        var store = Store(limits: new GoalStore.Limits(Suggestions: 3));
        GoalSuggestion New(string piece) => store.Suggest("p", piece, new HashSet<string> { piece }, null, "New", null, Agent, gone: s => s.Piece == "branch:gone");
        New("branch:gone");
        _time.Advance(TimeSpan.FromMinutes(1));
        store.Refuse(New("branch:refused").Id);
        New("branch:there");
        const string pieces = "SELECT group_concat(piece, ' ') FROM (SELECT piece FROM suggestions ORDER BY piece)";
        New("branch:1");
        Assert.Equal("branch:1 branch:gone branch:there", Value(pieces));
        New("branch:2");
        Assert.Equal("branch:1 branch:2 branch:there", Value(pieces));
        var full = Assert.Throws<GoalStore.Refusal>(() => New("branch:3"));
        Assert.Equal(GoalRefusals.Full, full.Reason);
        Assert.Contains("takes or refuses one", full.Message);
        Assert.Equal("branch:1 branch:2 branch:there", Value(pieces));
    }

    [Fact]
    public void WhatWasRefusedLongestAgo_MakesRoomFirst_WheneverItWasSuggested()
    {
        var store = Store(limits: new GoalStore.Limits(Suggestions: 3));
        var made = new List<GoalSuggestion>();
        foreach (var piece in new[] { "branch:a", "branch:b", "branch:c" })
        {
            made.Add(Suggest(store, piece, title: "No"));
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        foreach (var suggested in Enumerable.Reverse(made))
        {
            store.Refuse(suggested.Id);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        // One without a time counts as the oldest.
        Raw("UPDATE suggestions SET json = json_remove(json, '$.RefusedAt') WHERE piece = 'branch:b'");
        const string refused = "SELECT group_concat(piece, ' ') FROM (SELECT piece FROM suggestions WHERE refused = 1 ORDER BY piece)";
        Suggest(store, "branch:1", title: "One");
        Assert.Equal("branch:a branch:c", Value(refused));
        Suggest(store, "branch:2", title: "Two");
        Assert.Equal("branch:a", Value(refused));
        Assert.Equal(GoalRefusals.RefusedBefore, Refused(() => Suggest(store, "branch:a", title: "No")));
    }

    [Fact]
    public void WhatANewerBuildWroteInASuggestion_IsKept()
    {
        var store = Store();
        var suggested = Suggest(store, "item:1", title: "New goal");
        Raw("UPDATE suggestions SET json = json_set(json, '$.rank', 3, '$.Suggestion.why', 'it pays', '$.Suggestion.from.model', 'm')");
        store.Moved([new("p", "item:1", "branch:x")]);
        Assert.Equal("it pays", Assert.Single(store.Read().Suggestions).Suggestion.More!["why"].GetString());
        store.Refuse(suggested.Id);
        Assert.Equal("1 branch:x 3 it pays m", Value("SELECT refused || ' ' || json_extract(json, '$.Now') || ' ' || json_extract(json, '$.rank') || ' ' || " +
            "json_extract(json, '$.Suggestion.why') || ' ' || json_extract(json, '$.Suggestion.from.model') FROM suggestions"));
    }

    [Fact]
    public void ASuggestion_HasTheTitleOfItsGoalNow()
    {
        var store = Store();
        var goal = store.Create("Ship it", null).Goals[0];
        Suggest(store, "branch:x", goal.Id);
        store.Edit(goal.Id, 1, g => g with { Title = "Ship it well" });
        Assert.Equal("Ship it well", Assert.Single(store.Read().Suggestions).Suggestion.Title);
        Assert.Equal("Ship it well", Suggest(store, "branch:x", goal.Id).Title);
    }

    [Fact]
    public void WorkThatAnotherHostWouldRefuse_IsRefusedHere()
    {
        var store = Store();
        var goal = store.Create("Ship it", null).Goals[0];
        Assert.Equal(GoalRefusals.BadRequest, Refused(() => store.Link(goal.Id, "p", "branch:" + new string('x', 5000))));
        Assert.Empty(store.Read().Links);
    }

    [Fact]
    public void AProjectIsHeld_WhileAPieceOfItIsUnderAGoal_AndNobodySaysNoneWhenTheyCannotBeRead()
    {
        var store = Store();
        Assert.Equal([], store.LinkedProjects());
        var goal = store.Create("Ship it", null).Goals[0];
        store.Link(goal.Id, "p", "branch:1");
        store.Link(goal.Id, "p", "branch:2");
        store.Link(goal.Id, "q", "branch:1");
        store.Link(null, "q", "branch:1");
        Assert.Equal(["p"], store.LinkedProjects());
        store.Delete(goal.Id, 1);
        Assert.Equal([], store.LinkedProjects());

        Raw("PRAGMA user_version = 99");
        Assert.Null(store.LinkedProjects());
    }

    [Fact]
    public void AFullList_RefusesWithAReason_AndADeletedGoalsSuggestionsAreInNobodysWay()
    {
        var store = Store(limits: new GoalStore.Limits(Open: 2, OpenOfTerminal: 1, Suggestions: 3));
        var goal = store.Create("Ship it", null).Goals[0];
        Suggest(store, "branch:1", goal.Id);
        var own = Assert.Throws<GoalStore.Refusal>(() => Suggest(store, "branch:2", goal.Id));
        Assert.Equal(GoalRefusals.Full, own.Reason);
        Assert.Contains("this terminal", own.Message);
        Suggest(store, "branch:2", goal.Id, from: new("%2"));
        Assert.Equal(GoalRefusals.Full, Refused(() => Suggest(store, "branch:3", goal.Id, from: new("%3"))));
        store.Delete(goal.Id, 1);
        Assert.Empty(store.Read().Suggestions);
        Suggest(store, "branch:3", title: "Other");
        Assert.Equal(GoalRefusals.Full, Refused(() => Suggest(store, "branch:4", title: "More", from: new("%4"))));
    }
}
