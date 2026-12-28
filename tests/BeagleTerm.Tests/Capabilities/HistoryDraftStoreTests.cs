using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

public sealed class HistoryDraftStoreTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("history-drafts");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private string File => Path.Combine(_temp.Path, "history-drafts.db");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ADraft_IsPerWorktreeAndBranch_AndIsThereAfterARestart()
    {
        using (var store = new HistoryDraftStore(File, _time)) Assert.True(store.Edit("/r", "f", 0, Named("one")).Accepted);

        using var again = new HistoryDraftStore(File, _time);
        var draft = again.Get("/r", "f");
        Assert.True(again.IsPersistent);
        Assert.Equal(["one"], draft.State.Versions);
        Assert.Equal(["one"], draft.Plan!.Steps[0]);
        Assert.Equal(HistoryDraft.None, again.Get("/r", "g"));
        Assert.Equal(HistoryDraft.None, again.Get("/r", null));
        Assert.Equal(HistoryDraft.None, again.Get("/other", "f"));
    }

    [Fact]
    public void Messages_AreThereAfterARestart_AndADraftFromBeforeThemStillOpens()
    {
        var message = new HistoryMessage("one", "Größe\n\nWhy.");
        using (var store = new HistoryDraftStore(File, _time))
        {
            store.Edit("/r", "f", 0, new HistoryVersion("x", new HistoryPlan([["one"]], [], [message])));
            store.Edit("/r", "old", 0, Named("one"));
        }
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={File};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE drafts SET versions = replace(versions, ',\"Messages\":[]', '') WHERE branch = 'old' AND versions LIKE '%\"Messages\":[]%'";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        using var again = new HistoryDraftStore(File, _time);
        Assert.Equal([message], again.Get("/r", "f").Plan!.Messages);
        Assert.Empty(again.Get("/r", "old").Plan!.Messages);
        Assert.Equal(["one"], again.Get("/r", "old").Plan!.Steps[0]);
    }

    [Fact]
    public void AnAnswersText_IsKeptOnce_AndGoesWithTheLastVersionThatHasIt()
    {
        static HistoryVersion With(params string[] texts) => new("x", new HistoryPlan([["one"]], [], null,
            [.. texts.Select((t, i) => new HistoryAnswer($"f{i}", null, "1", "2", HistoryAnswer.Written, t))]));
        const string odd = "\uFEFFé\r\nno end";
        long version;
        using (var store = new HistoryDraftStore(File, _time))
        {
            version = store.Edit("/r", "f", 0, With(odd)).Draft.Version;
            version = store.Edit("/r", "f", version, With(odd, "two")).Draft.Version;
        }
        using (var again = new HistoryDraftStore(File, _time))
        {
            Assert.Equal([odd, "two"], again.Get("/r", "f").Plan!.Answers.Select(a => a.Text));
            Assert.Equal(2, Texts());
            again.Forget("/r", "f", version);
            Assert.Equal(0, Texts());
        }

        long Texts()
        {
            using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={File};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM draft_texts";
            return (long)command.ExecuteScalar()!;
        }
    }

    [Fact]
    public void ARememberedAnswer_IsForOneQuestionInOneRepository_AndOutlivesTheDaemon()
    {
        var answer = new HistoryAnswer("f", null, "1", "2", HistoryAnswer.Written, "both", Remember: true);
        using (var store = new HistoryDraftStore(File, _time))
        {
            store.Remember("/r/.git", [answer, answer with { Path = "g", Remember = null }]);
        }
        using var again = new HistoryDraftStore(File, _time);
        HistoryAnswer? Kept(HistoryAnswer question, string repository = "/r/.git") =>
            again.Remembered(repository, question with { Take = HistoryAnswer.Ask, Text = null, Remember = null });

        Assert.Equal((HistoryAnswer.Written, "both", _time.GetUtcNow()), (Kept(answer)!.Take, Kept(answer)!.Text, Kept(answer)!.RememberedAt));
        Assert.Null(Kept(answer, "/other/.git"));
        Assert.All(new[] { answer with { Path = "g" }, answer with { Base = "0" }, answer with { BelowHash = "2" }, answer with { CommitHash = null } },
            other => Assert.Null(Kept(other)));

        again.Remember("/r/.git", [answer with { Take = HistoryAnswer.Commit, Text = null }]);
        Assert.Equal((HistoryAnswer.Commit, null), (Kept(answer)!.Take, Kept(answer)!.Text));
        again.Remember("/r/.git", [answer with { Remember = false }]);
        Assert.Null(Kept(answer));
    }

    [Fact]
    public void WithTooMuchRemembered_TheOldestAnswersGo()
    {
        using var store = new HistoryDraftStore(null, _time);
        HistoryAnswer Answer(string path, string? text = null) =>
            new(path, null, "1", "2", text is null ? HistoryAnswer.Commit : HistoryAnswer.Written, text, Remember: true);
        bool Has(string path) => store.Remembered("/r", Answer(path)) is not null;

        foreach (var path in new[] { "a", "b", "c" })
            store.Remember("/r", [Answer(path, new string('x', HistoryDraftStore.MaxRememberedText / 2))]);
        Assert.Equal((false, true, true), (Has("a"), Has("b"), Has("c")));

        store.Remember("/r", Enumerable.Range(0, HistoryDraftStore.MaxRemembered - 1).Select(i => Answer($"n{i}")));
        Assert.Equal((false, true, true), (Has("b"), Has("c"), Has("n0")));
    }

    [Fact]
    public void WithTooMuchText_TheOldestVersionsGo_AndTheLatestStays()
    {
        using var store = new HistoryDraftStore(null, _time);
        long version = 0;
        foreach (var c in "abc")
            version = store.Edit("/r", "f", version, new HistoryVersion($"{c}", new HistoryPlan([["one"]], [], null,
                [new HistoryAnswer("f", null, "1", "2", HistoryAnswer.Written, new string(c, HistoryDraftStore.MaxTexts / 2))]))).Draft.Version;

        Assert.Equal(["b", "c"], store.Get("/r", "f").State.Versions);
        Assert.Equal('c', store.Get("/r", "f").Plan!.Answers[0].Text![0]);
    }

    [Fact]
    public void AnEditOnAnOlderState_IsRefused_AndTheDraftStays()
    {
        using var store = new HistoryDraftStore(File, _time);
        var first = store.Edit("/r", "f", 0, Named("mine")).Draft;

        // A window that never saw it, and one that did but was overtaken by an edit in the same millisecond.
        var late = store.Edit("/r", "f", 0, Named("theirs"));
        var second = store.Edit("/r", "f", first.Version, Named("mine too"));
        var stale = store.GoTo("/r", "f", first.Version, 0);

        Assert.False(late.Accepted);
        Assert.Equal(["mine"], late.Draft.State.Versions);
        Assert.True(second.Accepted);
        Assert.False(stale.Accepted);
        Assert.Equal(second.Draft.Version, stale.Draft.Version);
        Assert.Equal(2, store.Get("/r", "f").At);
    }

    [Fact]
    public void GoingBack_KeepsWhatWasUndone_UntilTheNextEdit()
    {
        using var store = new HistoryDraftStore(null, _time);
        var d = store.Edit("/r", "f", 0, Named("one")).Draft;
        d = store.Edit("/r", "f", d.Version, Named("two")).Draft;

        d = store.GoTo("/r", "f", d.Version, 0).Draft;
        Assert.Null(d.Plan);
        Assert.Equal(["one", "two"], d.State.Versions);
        Assert.False(store.GoTo("/r", "f", d.Version, 3).Accepted);
        Assert.False(store.GoTo("/r", "f", d.Version, -1).Accepted);

        d = store.GoTo("/r", "f", d.Version, 1).Draft;
        d = store.Edit("/r", "f", d.Version, Named("three")).Draft;
        Assert.Equal(["one", "three"], d.State.Versions);
        Assert.Equal(2, d.At);
    }

    [Fact]
    public void PastTheLimits_TheOldestGoes()
    {
        using var store = new HistoryDraftStore(File, _time, maxDrafts: 2);
        var d = HistoryDraft.None;
        for (var i = 0; i <= HistoryDraftStore.MaxVersions; i++) d = store.Edit("/r", "f", d.Version, Named($"v{i}")).Draft;
        Assert.Equal(HistoryDraftStore.MaxVersions, d.At);
        Assert.Equal("v1", d.State.Versions[0]);

        foreach (var branch in new[] { "g", "h" })
        {
            _time.Advance(TimeSpan.FromHours(1));
            store.Edit("/r", branch, 0, Named(branch));
        }
        Assert.Equal(0, store.Get("/r", "f").Version);
        Assert.Equal(1, store.Get("/r", "g").At);

        // Made again, it does not repeat a version an open window may still hold.
        Assert.True(store.Edit("/r", "f", 0, Named("again")).Draft.Version > d.Version);
    }

    [Fact]
    public void AForgottenDraft_IsGone_ButNotOneEditedSince_AndItsVersionGoesOn()
    {
        using var store = new HistoryDraftStore(File, _time);
        var first = store.Edit("/r", "f", 0, Named("one")).Draft;
        var second = store.Edit("/r", "f", first.Version, Named("two")).Draft;

        store.Forget("/r", "f", first.Version);
        Assert.Equal(second.State.Versions, store.Get("/r", "f").State.Versions);
        store.Forget("/r", "f", second.Version);
        var forgotten = store.Get("/r", "f");
        Assert.Null(forgotten.Plan);
        Assert.Empty(forgotten.Versions);
        Assert.True(forgotten.Version > second.Version);
        Assert.False(store.Edit("/r", "f", 0, Named("from before the draft")).Accepted);
    }

    [Fact]
    public void AProposal_IsBesideTheDraft_AndSurvivesARestart_UntilItIsSettled()
    {
        using (var store = new HistoryDraftStore(File, _time))
        {
            store.Edit("/r", "f", 0, Named("mine"));
            store.Propose("/r", Proposed("p1", "f", "early"));
            store.Propose("/r", Proposed("p2", "f", "late"));
            store.Propose("/r", Proposed("p3", "g", "other"));
        }

        using var again = new HistoryDraftStore(File, _time);
        Assert.Equal("p2", again.Proposal("/r", "f")!.Summary.Id); // the newer one took its place
        Assert.Null(again.ProposalById("/r", "p1"));
        Assert.Null(again.ProposalById("/elsewhere", "p2"));
        Assert.Equal("late", again.ProposalById("/r", "p2")!.Plan.Steps[0][0]);
        Assert.Equal([new HistoryReason("late", "Why")], again.Proposal("/r", "f")!.Reasons);
        Assert.Equal(["mine"], again.Get("/r", "f").State.Versions);

        Assert.False(again.Settle("/r", "p1", take: true).Accepted);
        var taken = again.Settle("/r", "p2", take: true);
        Assert.True(taken.Accepted);
        Assert.Equal(["mine", "Proposal: Tidy"], taken.Draft.State.Versions);
        Assert.Equal("late", again.Get("/r", "f").Plan!.Steps[0][0]);
        Assert.Equal("mine", again.GoTo("/r", "f", taken.Draft.Version, 1).Draft.Plan!.Steps[0][0]);
        Assert.Null(again.Proposal("/r", "f"));

        Assert.True(again.Settle("/r", "p3", take: false).Accepted);
        Assert.Null(again.Proposal("/r", "g"));
        Assert.Equal(HistoryDraft.None, again.Get("/r", "g"));
    }

    [Fact]
    public void TheOldestProposals_AreForgotten_WhenThereAreTooMany()
    {
        using var store = new HistoryDraftStore(File, _time);
        for (var i = 0; i <= HistoryDraftStore.MaxProposals; i++)
        {
            store.Propose("/r", Proposed($"p{i}", $"b{i}", "one"));
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Null(store.Proposal("/r", "b0"));
        Assert.NotNull(store.Proposal("/r", "b1"));
        Assert.NotNull(store.Proposal("/r", $"b{HistoryDraftStore.MaxProposals}"));
    }

    private static HistoryProposal Proposed(string id, string branch, string commit) =>
        new(new(id, "Claude", "Tidy", "main", 2, 1, false, 0, 0), branch, "head", "onto", new HistoryPlan([[commit]], []), [new(commit, "Why")]);

    [Fact]
    public void AFileThatIsNoDatabase_IsLeftAlone()
    {
        System.IO.File.WriteAllText(File, "not a database, but somebody's file");

        using var store = new HistoryDraftStore(File, _time);

        Assert.False(store.IsPersistent);
        Assert.True(store.Edit("/r", "f", 0, Named("one")).Accepted);
        Assert.Equal(1, store.Get("/r", "f").At);
        Assert.Equal("not a database, but somebody's file", System.IO.File.ReadAllText(File));
    }

    private static HistoryVersion Named(string name) => new(name, new HistoryPlan([[name]], []));
}
