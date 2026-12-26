using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The user's choices whose file could not be written (<see cref="UnsavedChoices"/>), over the real stores and files. A file in the place
/// of their folder makes every write fail, on every system and for root too. Model: choices-saved-later.kdl.
/// </summary>
public sealed class UnsavedChoicesTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(2);
    private static readonly string Hash = new('a', 64);

    private readonly TestTempDir _temp = TestTempDir.Create("choices");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly UnsavedChoices _unsaved;
    private readonly List<string[]> _told = [];

    public UnsavedChoicesTests() => _unsaved = new UnsavedChoices(_time) { Tell = files => _told.Add([.. files.Select(f => f.What)]) };

    public void Dispose()
    {
        _unsaved.Dispose();
        _temp.Dispose();
    }

    private string Folder => _temp.File("data");
    private string TrustPath => Path.Combine(Folder, "project-trust.json");
    private void Block() => File.WriteAllText(Folder, "");
    private void Unblock() => File.Delete(Folder);
    private ProjectTrustStore Trust() => new(TrustPath, _time, _unsaved);

    [Fact]
    public void AChoiceThatCouldNotBeSaved_Applies_IsSaid_AndIsSavedAsItIsThen()
    {
        Block();
        var store = Trust();
        Assert.False(store.Record("/a", Hash, ProjectTrustStore.Trusted));
        Assert.Equal(ProjectTrustStore.Trusted, store.DecisionFor("/a", Hash));
        Assert.Empty(_told); // a scanner holds a file for a moment

        _time.Advance(Soon);
        Assert.Equal(["which projects you trust"], Assert.Single(_told));

        Assert.False(store.Record("/b", Hash, ProjectTrustStore.Declined)); // meanwhile
        Unblock();
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(_told[^1]);
        var next = new ProjectTrustStore(TrustPath);
        Assert.Equal(ProjectTrustStore.Trusted, next.DecisionFor("/a", Hash));
        Assert.Equal(ProjectTrustStore.Declined, next.DecisionFor("/b", Hash));
    }

    [Fact]
    public void AFileHeldForAMoment_IsWrittenAgain_AndNothingIsSaid()
    {
        Block();
        Trust().Record("/a", Hash, ProjectTrustStore.Trusted);
        Unblock();
        _time.Advance(Soon);
        Assert.Equal(1, new ProjectTrustStore(TrustPath).Count);
        Assert.Empty(_told);
    }

    [Fact]
    public void TheNextChoiceThatIsSaved_TakesTheNoticeBack()
    {
        Block();
        var store = Trust();
        store.Record("/a", Hash, ProjectTrustStore.Trusted);
        _time.Advance(Soon);
        Unblock();
        Assert.True(store.Record("/b", Hash, ProjectTrustStore.Trusted));
        Assert.Empty(_told[^1]);
        Assert.Equal(2, new ProjectTrustStore(TrustPath).Count);
    }

    /// <summary>Every store of such choices is written again: one that saved by itself would be lost without a word.</summary>
    [Fact]
    public void EveryKindOfChoice_IsSavedLater()
    {
        Block();
        string At(string name) => Path.Combine(Folder, name);
        Trust().Record("/a", Hash, ProjectTrustStore.Trusted);
        new AcpPermissionMemory(At("acp.json"), _time, unsaved: _unsaved).Remember("k", AcpPermissionLevel.AllowAll);
        Assert.True(new ThreadJudgeModes(At("modes.json"), unsaved: _unsaved).Set("p", ThreadJudgeModes.Off));
        Assert.True(new TaskWorktreeRegistry(At("tasks.json"), _unsaved).Bind("t1", "/w"));
        Assert.False(new FleetResourceFile(At("fleet.json"), _unsaved).Save([new FleetResource("mac", "e2e", 1)]));
        _time.Advance(Soon);
        Assert.Equal(5, _told[^1].Length);

        Unblock();
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(_told[^1]);
        Assert.Equal(1, new ProjectTrustStore(TrustPath).Count);
        Assert.Equal(AcpPermissionLevel.AllowAll, new AcpPermissionMemory(At("acp.json")).LevelFor("k"));
        Assert.Equal(ThreadJudgeModes.Off, new ThreadJudgeModes(At("modes.json")).Get("p", null));
        Assert.True(new TaskWorktreeRegistry(At("tasks.json")).TryGetRoot("t1", out _));
        Assert.Equal("mac", Assert.Single(new FleetResourceFile(At("fleet.json")).Load()).Name);
    }

    [Fact]
    public void AStop_TriesOnceMore_AndSaysWhatIsLeft()
    {
        Block();
        var store = Trust();
        store.Record("/a", Hash, ProjectTrustStore.Trusted);
        _unsaved.SaveBeforeStop(TestTimeouts.Hang);
        Assert.Single(_told[^1]);
        Unblock();
        _unsaved.SaveBeforeStop(TestTimeouts.Hang);
        Assert.Empty(_told[^1]);
        Assert.Equal(1, new ProjectTrustStore(TrustPath).Count);
    }

    /// <summary>The next daemon writes the files from then on: a late try would put the old choices over its newer ones.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NothingIsWrittenOnceHandedOver_OrOnceAnotherServerHasTheFiles(bool displaced)
    {
        Block();
        var store = Trust();
        store.Record("/a", Hash, ProjectTrustStore.Trusted);
        if (displaced) _unsaved.FilesAreAnothers = () => true;
        else Assert.Null(_unsaved.HoldWrites(TestTimeouts.Hang));
        Unblock();
        new ProjectTrustStore(TrustPath).Record("/next", Hash, ProjectTrustStore.Declined);

        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(store.Record("/b", Hash, ProjectTrustStore.Trusted));
        _unsaved.SaveBeforeStop(TestTimeouts.Hang);
        Assert.Equal(ProjectTrustStore.Declined, new ProjectTrustStore(TrustPath).DecisionFor("/next", Hash));
        Assert.Empty(_told);
    }

    [Fact]
    public void AfterAFailedUpgrade_WhatIsBehindIsWritten()
    {
        Block();
        Trust().Record("/a", Hash, ProjectTrustStore.Trusted);
        Assert.Null(_unsaved.HoldWrites(TestTimeouts.Hang));
        Unblock();
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(File.Exists(TrustPath));
        _unsaved.ResumeWrites();
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, new ProjectTrustStore(TrustPath).Count);
    }

    [Fact]
    public void AnUpgradeWaitsForAChoice_ButNotForGood()
    {
        var store = Trust();
        Assert.Null(_unsaved.NotSaved(TimeSpan.Zero));
        Block();
        store.Record("/a", Hash, ProjectTrustStore.Trusted);
        Assert.StartsWith(UnsavedChoices.NotSavedWords, _unsaved.NotSaved(TestTimeouts.Hang));
        _time.Advance(UnsavedChoices.HoldsUpgradeFor);
        Assert.Null(_unsaved.NotSaved(TimeSpan.Zero));
        Assert.Single(_told[^1]); // it is still said

        Unblock();
        _time.Advance(TimeSpan.FromMinutes(1));
        Unsave(store); // a new one is waited for again
        Assert.NotNull(_unsaved.NotSaved(TimeSpan.Zero));

        void Unsave(ProjectTrustStore s)
        {
            Directory.Delete(Folder, recursive: true);
            Block();
            s.Record("/b", Hash, ProjectTrustStore.Trusted);
        }
    }

    private static Post? Shown(PostStore store) =>
        store.List(Post.HostProjectKey).SingleOrDefault(p => p.InQueue && p.Key == HostNotices.ChoicesKey);

    [Fact]
    public void TheNotice_IsSaidOnce_AndTheNextServerSaysThatTheChoiceMayBeLost()
    {
        using var posts = TestTempDir.Create("posts");
        PostStore Open() => new(posts.File("posts.db"), _time);
        var store = Open();
        var notices = new HostNotices(store, _time, "box");
        _unsaved.Tell = notices.ChoicesNotSaved;
        notices.ChoicesMayBeLost(); // nothing was left
        Assert.Null(Shown(store));

        Block();
        var trust = Trust();
        trust.Record("/a", Hash, ProjectTrustStore.Trusted);
        _time.Advance(Soon);
        Assert.Contains("- which projects you trust", Shown(store)!.Body);
        store.Dismiss([Shown(store)!.Id], null);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(Shown(store)); // dismissed, it is not said at each try

        var after = Open();
        new HostNotices(after, _time, "box").ChoicesMayBeLost();
        var lost = Shown(after)!;
        Assert.Equal("A choice you made may be lost", lost.Title);
        Assert.Contains("- which projects you trust", lost.Body);

        // One start later it is still there to be read, and is not made again once it was.
        var third = Open();
        new HostNotices(third, _time, "box").ChoicesMayBeLost();
        third.Dismiss([Shown(third)!.Id], null);
        var fourth = Open();
        new HostNotices(fourth, _time, "box").ChoicesMayBeLost();
        Assert.Null(Shown(fourth));
    }

    [Fact]
    public void TheNotice_IsTakenBack_WhenTheChoiceIsSaved()
    {
        var store = new PostStore(null, _time);
        _unsaved.Tell = new HostNotices(store, _time, "box").ChoicesNotSaved;
        Block();
        Trust().Record("/a", Hash, ProjectTrustStore.Trusted);
        _time.Advance(Soon);
        Assert.NotNull(Shown(store));
        Unblock();
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(Shown(store));
    }
}
