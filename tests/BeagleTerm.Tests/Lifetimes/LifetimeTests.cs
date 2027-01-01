using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Lifetimes;

/// <summary>
/// Whose a worktree, a branch or a terminal is, is on record before it is made; nothing is made that can't be recorded; and no clean-up
/// ends what something else still needs (docs/features/lifetimes.md).
/// </summary>
public sealed class LifetimeTests : IDisposable
{
    private static readonly LifetimeOwner Item = LifetimeOwner.Item("bl_1");
    private readonly ScratchRepo _repo = new("lifetimes", "first");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly LifetimeStore _store;
    private readonly Dictionary<string, bool> _terminals = [];
    private readonly LifetimeKeeper _keeper;

    public LifetimeTests()
    {
        _store = new LifetimeStore(Records, _time);
        _keeper = new LifetimeKeeper(_store, _time) { Temporary = _repo.Beside("temporary"), TerminalRuns = r => _terminals.TryGetValue(r.Thing.Name, out var runs) ? runs : null };
    }

    public void Dispose() => _repo.Dispose();

    private string Records => _repo.Beside("records");
    private Thing Branch(string name) => Thing.Branch(Path.Combine(_repo.Path, ".git"), name);

    /// <summary>A disk that takes no record: where the folder of the records would be, there is a file.</summary>
    private void BreakTheDisk() => File.WriteAllText(Records, "");

    private WorktreeCreation Creation(string branch, string? folder = null) => new(_repo.Path, branch, Item, LifetimeEnd.Merged) { Path = folder };

    private Task<bool> Make(WorktreeCreation creation, Action? beforeGit = null, bool cutShort = false) => creation.MakeAsync(_store, async (cwd, args, ct) =>
    {
        beforeGit?.Invoke();
        if (cutShort) throw new OperationCanceledException();
        return (await RepositoryGit.RunAsync(cwd, args, ct)).ExitCode == 0;
    }, made => made, CancellationToken.None);

    [Fact]
    public async Task AWorktreeAndItsBranch_AreOnRecord_BeforeGitRuns()
    {
        var tree = _repo.Beside("one");
        LifetimeRecord? seen = null, branch = null;
        Assert.True(await Make(Creation("bl/one", tree), beforeGit: () => (seen, branch) = (_store.Get(Thing.Worktree(tree)), _store.Get(Branch("bl/one")))));

        Assert.Equal((Item, LifetimeEnd.Merged), (seen!.Owner, seen.End));
        Assert.Equal([Branch("bl/one")], seen.With);
        Assert.Equal(Item, branch!.Owner);
        Assert.True(Directory.Exists(tree));
    }

    [Fact]
    public async Task WhatCannotBeRecorded_IsNotMade()
    {
        BreakTheDisk();
        var tree = _repo.Beside("one");
        await Assert.ThrowsAsync<LifetimeNotRecordedException>(() => Make(Creation("bl/one", tree)));
        await Assert.ThrowsAsync<BacklogWorktreeNotRecordedException>(() =>
            new GitBacklogWorktrees { Lifetimes = _keeper }.CreateAsync(_repo.Path, "bl_0123456789", CancellationToken.None));
        Assert.False(Directory.Exists(tree));
        Assert.Equal("", _repo.Git("branch", "--list", "bl/*"));
    }

    [Fact]
    public async Task ACreationCutShort_LeavesARecordWithoutAThing_WhichTheSweepRemoves()
    {
        var tree = _repo.Beside("one");
        await Assert.ThrowsAsync<OperationCanceledException>(() => Make(Creation("bl/one", tree), cutShort: true));
        Assert.Equal(2, _store.List().Count);

        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Equal(2, _store.List().Count); // it may be on its way still
        _time.Advance(LifetimeKeeper.Making + TimeSpan.FromSeconds(1));
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task WhatIsThereAlready_KeepsItsOwner_WhenSomebodyElseAsksForIt()
    {
        var tree = _repo.Beside("one");
        Assert.True(await Make(Creation("bl/one", tree)));
        Assert.False(await Make(Creation("bl/one", tree) with { Owner = LifetimeOwner.User }));
        Assert.Equal(Item, _store.Get(Thing.Worktree(tree))!.Owner);
        Assert.Equal(Item, _store.Get(Branch("bl/one"))!.Owner);

        // One git refuses for another reason leaves nothing on record.
        Assert.False(await Make(Creation("bl/two", _repo.Beside("two")) with { From = "no-such-commit" }));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public async Task TheSweep_KeepsWhatIsThere_AndForgetsABranchThatIsGone()
    {
        Assert.True(await Make(Creation("bl/one", _repo.Beside("one"))));
        Assert.True(await Make(Creation("bl/two")));
        _repo.Git("branch", "-D", "bl/two");
        _time.Advance(LifetimeKeeper.Making * 2);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Equal([ThingKind.Worktree, ThingKind.Branch], _store.List().Select(r => r.Thing.Kind).Order());
        Assert.Null(_store.Get(Branch("bl/two")));
    }

    /// <summary>A disk that is not mounted looks like a folder that is gone, its parent too.</summary>
    [Fact]
    public async Task TheSweep_ForgetsNothing_ThatItCannotTellAbout()
    {
        _store.Write(Thing.Worktree(Path.Combine(_repo.Beside("unmounted"), "wt", "one")), Item, LifetimeEnd.Merged);
        _store.Write(Thing.Terminal("t1"), Item, LifetimeEnd.WithOwner);
        _time.Advance(LifetimeKeeper.Making * 2);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Equal(2, _store.List().Count);

        _terminals["t1"] = false;
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Equal(ThingKind.Worktree, Assert.Single(_store.List()).Thing.Kind);
    }

    [Fact]
    public async Task ATerminalIsOnRecord_BeforeItStarts_AndNeedsTheWorktreeItStartsIn()
    {
        var tree = _repo.Beside("one");
        Assert.True(await Make(Creation("bl/one", tree)));
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null, Lifetimes = _store };
        LifetimeRecord? atStart = null;
        sm.SpawnPtyAsync = (_, _) =>
        {
            atStart = _store.List().Single(r => r.Thing.Kind == ThingKind.Terminal);
            return Task.FromResult<IPtyConnection>(new QuietPty());
        };
        var managed = await sm.SpawnProcessAsync("/stubbed/shell", [], 80, 24, null, cwdOverride: tree, owner: Item);

        Assert.Equal((Thing.Terminal(managed.Id), Item, LifetimeEnd.WithOwner), (atStart!.Thing, atStart.Owner, atStart.End));
        Assert.Equal([Thing.Worktree(tree)], atStart.Needs);
    }

    [Fact]
    public async Task ATerminalThatDoesNotStart_LeavesNoRecord_AndOneThatCannotBeRecordedDoesNotStart()
    {
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { JobControlBash = () => null, Lifetimes = _store };
        sm.SpawnPtyAsync = (_, _) => throw new IOException("no more ptys");
        await Assert.ThrowsAnyAsync<Exception>(() => sm.SpawnProcessAsync("/stubbed/shell", [], 80, 24, null));
        Assert.Empty(_store.List());

        Directory.Delete(Records, recursive: true);
        BreakTheDisk();
        var started = false;
        sm.SpawnPtyAsync = (_, _) => { started = true; return Task.FromResult<IPtyConnection>(new QuietPty()); };
        await Assert.ThrowsAsync<LifetimeNotRecordedException>(() => sm.SpawnProcessAsync("/stubbed/shell", [], 80, 24, null));
        Assert.False(started);
    }

    [Fact]
    public async Task TheBacklogsCleanUp_KeepsAWorktreeATerminalStillNeeds_AndRemovesItAfterwards()
    {
        var worktrees = new GitBacklogWorktrees { Lifetimes = _keeper };
        var made = (await worktrees.CreateAsync(_repo.Path, "bl_0123456789", CancellationToken.None))!;
        Assert.Equal(LifetimeOwner.Item("bl_0123456789"), _store.Get(Thing.Worktree(made.Path))!.Owner);
        NeededByATerminal(made.Path);

        var kept = await worktrees.CleanupAsync(made, CancellationToken.None);
        Assert.True(GitBacklogWorktrees.IsKeptForNow(kept));
        Assert.Contains("the terminal t1", kept);
        Assert.True(Directory.Exists(made.Path));

        _terminals["t1"] = false;
        Assert.Equal("removed", await worktrees.CleanupAsync(made, CancellationToken.None));
        Assert.Null(_store.Get(Thing.Worktree(made.Path)));
    }

    [Fact]
    public async Task RemovingAWorktree_IsRefused_WhileATerminalNeedsIt()
    {
        var ops = new GitWorktreeOps(new GitService()) { Lifetimes = _keeper };
        var tree = _repo.Beside("one");
        Assert.True(Success(await ops.AddAsync(_repo.Path, tree, "topic", null, LifetimeOwner.Terminal("t0"), CancellationToken.None)));
        var record = _store.Get(Thing.Worktree(tree))!;
        Assert.Equal((LifetimeOwner.Terminal("t0"), EndKind.Outlives), (record.Owner, record.End.Kind));
        NeededByATerminal(tree);

        Assert.False(Success(await ops.RemoveAsync(_repo.Path, _repo.Path, tree, null, null, CancellationToken.None)));
        Assert.True(Directory.Exists(tree));
        _terminals["t1"] = false;
        Assert.True(Success(await ops.RemoveAsync(_repo.Path, _repo.Path, tree, null, null, CancellationToken.None)));
        Assert.Null(_store.Get(Thing.Worktree(tree)));
    }

    [Fact]
    public async Task WhatAnAgentAsksFor_EndsWhenItIsMerged_AndWhatAPersonAsksForStays()
    {
        var ops = new GitWorktreeOps(new GitService()) { Lifetimes = _keeper, RunsAgent = id => id == "agent" };
        foreach (var (branch, owner, end) in new[] { ("a", LifetimeOwner.Terminal("agent"), EndKind.Merged), ("b", LifetimeOwner.Terminal("shell"), EndKind.Outlives), ("c", LifetimeOwner.User, EndKind.Outlives) })
        {
            Assert.True(Success(await ops.AddAsync(_repo.Path, _repo.Beside(branch), branch, null, owner, CancellationToken.None)));
            Assert.Equal((owner, end), (_store.Get(Thing.Worktree(_repo.Beside(branch)))!.Owner, _store.Get(Branch(branch))!.End.Kind));
        }
    }

    [Fact]
    public async Task ABranchOutsideARepository_IsRefusedAsBefore()
    {
        var ops = new GitWorktreeOps(new GitService()) { Lifetimes = _keeper };
        var plain = Directory.CreateDirectory(_repo.Beside("plain")).FullName;
        Assert.False(Success(await ops.BranchCreateAsync(plain, "feature", null, LifetimeOwner.User, CancellationToken.None)));
        Assert.Empty(_store.List());
    }

    [Fact]
    public void WhatHasNoRecord_IsHandledAsBefore()
    {
        Assert.Null(_keeper.WhyKept(Thing.Worktree(_repo.Path)));
        Assert.Null(_keeper.WhyKeptNow()("t1", [1, 2]));
    }

    [Fact]
    public void WhenTheRecordsCannotBeRead_NothingIsEnded()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        _store.Write(Thing.Terminal("t1"), Item, LifetimeEnd.WithOwner);
        File.SetUnixFileMode(Records, UnixFileMode.None);
        try { Assert.NotNull(_keeper.WhyKept(Thing.Worktree(_repo.Path))); }
        finally { File.SetUnixFileMode(Records, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>As the daemon is wired: the backlog is given the records, and a terminal counts as ended only when nobody may still run it.</summary>
    [Fact]
    public async Task TheDaemon_RecordsWhatTheBacklogMakes_AndTellsAnEndedTerminalFromOneInOtherHands()
    {
        await using var daemon = BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var (keeper, backlog) = (daemon.LifetimesForTests, daemon.BacklogForTests);
        var made = await backlog.Worktrees!.CreateAsync(_repo.Path, "bl_0123456789", CancellationToken.None);
        Assert.Equal(LifetimeOwner.Item("bl_0123456789"), keeper.Store.Get(Thing.Worktree(made!.Path))!.Owner);
        Assert.Same(keeper, ((GitBacklogWorktrees)backlog.PlanFolders!).Lifetimes);

        void OnRecord(string id, ProcessIdentity by, TimeSpan ago) =>
            keeper.Store.Write(new LifetimeRecord(Thing.Terminal(id), LifetimeOwner.User, LifetimeEnd.WithOwner, DateTimeOffset.UtcNow - ago, by));
        var old = LifetimeKeeper.Making * 2;
        OnRecord("starting", ProcessIdentity.This, TimeSpan.Zero);
        OnRecord("lost", ProcessIdentity.This, old);
        OnRecord("unsure", ProcessIdentity.This, old);
        keeper.Store.NoteUnsure(Thing.Terminal("unsure"));
        OnRecord("displaced", new ProcessIdentity(Environment.ProcessId, null), old);
        OnRecord("before", new ProcessIdentity(int.MaxValue, 1), old);
        Assert.Equal(["before", "lost"], new[] { "before", "displaced", "lost", "starting", "unsure" }
            .Where(id => daemon.FateOfTerminal(id) == BeagleTerm.SessionServer.Leftovers.TerminalFate.Ended));
    }

    [Fact]
    public async Task ARecordThatSaysNothing_GoesAfterAMonth()
    {
        var away = Path.Combine(_repo.Beside("disk"), "one");
        _store.Write(Thing.Worktree(away), Item, LifetimeEnd.Merged);
        var odd = Path.Combine(Records, "odd.json");
        File.WriteAllText(odd, """{"Thing":{"Kind":"Spaceship","Name":"x"}}""");
        _time.Advance(LifetimeKeeper.Making * 2);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.NotNull(_store.Get(Thing.Worktree(away)));
        Assert.True(File.Exists(odd));

        _time.Advance(LifetimeKeeper.GivenUp);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task ARecordOfANewerVersion_StopsEveryCleanUp_AndADamagedOneNone()
    {
        Directory.CreateDirectory(Records);
        var odd = Path.Combine(Records, "odd.json");
        File.WriteAllText(odd, "{\"Thing\":");
        Assert.Null(_keeper.WhyKept(Thing.Worktree(_repo.Path)));
        File.WriteAllText(odd, """{"Thing":{"Kind":"Spaceship","Name":"x"}}""");
        Assert.Equal(LifetimeKeeper.Unread, _keeper.WhyKept(Thing.Worktree(_repo.Path)));
        Assert.Equal(LifetimeKeeper.Unread, _keeper.WhyKeptNow()("t1", []));

        File.WriteAllText(odd, "");
        _time.Advance(LifetimeKeeper.Making * 2);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.False(File.Exists(odd));
    }

    [SkippableFact]
    public async Task AWorktreeReachedByALink_IsTheSameOne()
    {
        Skip.If(OperatingSystem.IsWindows(), "a link needs rights there");
        Directory.CreateDirectory(_repo.Beside("real"));
        Directory.CreateSymbolicLink(_repo.Beside("link"), _repo.Beside("real"));
        var through = Path.Combine(_repo.Beside("link"), "one");
        Assert.True(await Make(Creation("bl/one", through)));
        NeededByATerminal(through);
        Assert.NotNull(_keeper.WhyKept(Thing.Worktree(Path.Combine(_repo.Beside("real"), "one"))));
        Assert.Equal(_store.WorktreeHolding(Path.Combine(_repo.Beside("real"), "one", "src")), _store.WorktreeHolding(through));
    }

    [Fact]
    public void AHostThatOutlivesItsServer_KeepsWhatItIsIn_AndATimeHolds()
    {
        var host = _store.Write(Thing.Host("ptyhost"), LifetimeOwner.Server, LifetimeEnd.Outlives("terminals go on in it"));
        _store.NameProcess(host, Environment.ProcessId);
        Assert.NotNull(_keeper.WhyKeptNow()(null, [Environment.ProcessId]));
        Assert.Null(_keeper.WhyKeptNow()(null, [Environment.ProcessId + 1]));

        _store.Write(Thing.Terminal("t1"), Item, LifetimeEnd.AtTime(_time.GetUtcNow() + TimeSpan.FromHours(1)));
        Assert.NotNull(_keeper.WhyKept(Thing.Terminal("t1")));
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Null(_keeper.WhyKept(Thing.Terminal("t1")));
    }

    [Fact]
    public async Task ATemporaryFolderOfAServerThatIsGone_IsRemoved_AndNothingElseEver()
    {
        var gone = new ProcessIdentity(int.MaxValue, 1);
        // As TempFolder names them, and one a record names by mistake.
        var left = Directory.CreateDirectory(Path.Combine(_keeper.Temporary, TempFolder.NamePrefix + "history-1")).FullName;
        var other = Directory.CreateDirectory(_repo.Beside("beagle-other")).FullName;
        foreach (var folder in new[] { left, other })
            _store.Write(new LifetimeRecord(Thing.Folder(folder), LifetimeOwner.Server, LifetimeEnd.WithOwner, _time.GetUtcNow(), gone));
        _time.Advance(LifetimeKeeper.Making * 2);
        await _keeper.SweepAsync(CancellationToken.None);
        Assert.False(Directory.Exists(left));
        Assert.True(Directory.Exists(other));
    }

    private void NeededByATerminal(string tree)
    {
        _terminals["t1"] = true;
        _store.Write(Thing.Terminal("t1"), Item, LifetimeEnd.WithOwner, needs: [Thing.Worktree(tree)]);
    }

    private static bool Success(object? reply) => System.Text.Json.JsonSerializer.SerializeToElement(reply).GetProperty("success").GetBoolean();
}
