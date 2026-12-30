using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Branches;

/// <summary>How a branch goes, over the host's git: once its work is on main, or dropped with a copy on record.</summary>
public sealed class BranchLedgerTests : IDisposable
{
    private const string Project = "app";
    private readonly TestTempDir _temp = TestTempDir.Create("ledger");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BranchDrops _drops;
    private readonly BranchLedger _ledger;
    private bool _atWork, _open;
    private Action _onAsk = () => { };
    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");
    private string Topic => Path.Combine(_temp.Path, "topic");

    public BranchLedgerTests()
    {
        _drops = new BranchDrops(Path.Combine(_temp.Path, "drops"), _time);
        _ledger = new BranchLedger(new BacklogMain(_time), _drops, _time)
        {
            // The same repository twice, as a project lists its worktrees.
            FoldersOf = _ => [Checkout, Topic],
            WorkersOf = (_, _) =>
            {
                _onAsk();
                return new(_atWork ? ["agent"] : [], _atWork || _open, null);
            },
        };
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Drops_go_along_when_their_project_gets_another_key()
    {
        BranchDrop Drop(string id, string project) => new("drop_" + id, project, "/r/.git", id, "abc", "why", "me", _time.GetUtcNow().UtcDateTime, null);
        _drops.Write(Drop("a", "old"));
        _drops.Write(Drop("b", "other"));
        _drops.MoveProject("old", "new");
        Assert.Equal([("a", "new"), ("b", "other")], _drops.List().OrderBy(d => d.Branch).Select(d => (d.Branch, d.Project)));
    }

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    /// <summary>A checkout with a remote, and a branch with one commit in a worktree of its own; returns that commit.</summary>
    private async Task<string> NewRepos(bool pushed = true)
    {
        await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_temp.Path, "clone", "-q", Remote, Checkout);
        await Git(Checkout, "checkout", "-q", "-B", "main");
        await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
        await Git(Checkout, "push", "-q", "-u", "origin", "main");
        await Git(Checkout, "worktree", "add", "-q", "-b", "topic", Topic);
        await File.WriteAllTextAsync(Path.Combine(Topic, "a.txt"), "work\n");
        await Git(Topic, "add", "a.txt");
        await Git(Topic, "commit", "-q", "-m", "work");
        if (pushed) await Git(Topic, "push", "-q", "origin", "topic");
        return await Git(Topic, "rev-parse", "HEAD");
    }

    private Task<int> Tidy() => _ledger.TidyAsync(Project, f => f.Name == "topic", CancellationToken.None);

    private Task<(BranchLedger.DropOutcome Outcome, BranchDrop? Drop)> Drop(string branch, string at, string? caller = null) =>
        _ledger.DropAsync(Project, branch, at, "not needed any more", "the user", caller, CancellationToken.None);

    private async Task<string> Branches() => (await Git(Checkout, "for-each-ref", "--format=%(refname:short)", "refs/heads")).Replace("\n", " ")
        + " | " + (await Git(Remote, "for-each-ref", "--format=%(refname:short)", "refs/heads")).Replace("\n", " ");

    [Fact]
    public async Task What_is_on_main_goes_with_its_worktree_and_its_copy_on_the_remote_and_nothing_else_does()
    {
        await NewRepos();
        Assert.Equal(0, await Tidy());
        await Git(Checkout, "merge", "-q", "--no-ff", "topic", "-m", "merge");
        await Git(Checkout, "push", "-q", "origin", "main");
        _atWork = true;
        Assert.Equal(0, await Tidy());
        _atWork = false;
        await File.WriteAllTextAsync(Path.Combine(Topic, "note.txt"), "x");
        Assert.Equal(0, await Tidy());
        Assert.Equal("main topic | main topic", await Branches());

        File.Delete(Path.Combine(Topic, "note.txt"));
        Assert.Equal(1, await Tidy());
        Assert.Equal("main | main", await Branches());
        Assert.False(Directory.Exists(Topic));
        Assert.Empty(_drops.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_branch_work_ends_on_is_no_leftover_nor_is_what_it_has(bool named)
    {
        await NewRepos();
        await Git(Checkout, "checkout", "-q", "-b", "develop");
        await Git(Checkout, "merge", "-q", "--no-ff", "topic", "-m", "merge");
        await Git(Checkout, "push", "-q", "origin", "develop");
        await Git(Checkout, "checkout", "-q", "main");
        var ledger = new BranchLedger(new BacklogMain(_time), _drops, _time)
        {
            FoldersOf = _ => [Checkout, Topic],
            WorkersOf = (_, _) => new([], false, null),
            BasesOf = project => named && project == Project ? new(["develop"], _ => null) : BaseBranches.None,
        };
        var (left, _) = await ledger.LeftAsync(Project, Checkout, _ => true, CancellationToken.None);
        Assert.Equal(named ? [] : ["develop", "topic"], left.Select(f => f.Name).Order());
        Assert.Equal(named ? 1 : 0, await ledger.TidyAsync(Project, _ => true, CancellationToken.None));
        Assert.Equal(named ? "develop main | develop main" : "develop main topic | develop main topic", await Branches());
    }

    [Fact]
    public async Task A_base_branch_that_can_not_be_read_leaves_only_its_own_branches_untold()
    {
        await NewRepos();
        await Git(Checkout, "branch", "-q", "other", "topic");
        await Git(Checkout, "remote", "set-url", "origin", Path.Combine(_temp.Path, "out-of-reach"));
        var ledger = new BranchLedger(new BacklogMain(_time), _drops, _time)
        {
            FoldersOf = _ => [Checkout], WorkersOf = (_, _) => new([], false, null), BasesOf = _ => new(["release/2"], b => b == "topic" ? ["release/2"] : []),
        };
        var read = await ledger.LookAsync(Project, CancellationToken.None);
        Assert.NotNull(read.Problem);
        Assert.Null(read.Branches.Single(b => b.Facts.Name == "topic").Facts.Commits);
        Assert.True(read.Branches.Single(b => b.Facts.Name == "other").Facts.Commits > 0);
    }

    [Fact]
    public async Task A_base_branch_is_never_dropped_and_one_that_is_gone_holds_nothing()
    {
        await NewRepos();
        var develop = Path.Combine(_temp.Path, "develop");
        await Git(Checkout, "worktree", "add", "-q", "-b", "develop", develop, "main");
        await Git(develop, "merge", "-q", "--no-ff", "topic", "-m", "merge");
        await Git(develop, "push", "-q", "origin", "develop");
        await File.WriteAllTextAsync(Path.Combine(develop, "note.txt"), "x");
        var ledger = new BranchLedger(new BacklogMain(_time), _drops, _time)
        {
            FoldersOf = _ => [Checkout], WorkersOf = (_, _) => new([], false, null), BasesOf = _ => new(["develop"], _ => null),
        };
        Assert.Equal(BranchLedger.DropOutcome.IsBase, (await ledger.DropAsync(Project, "develop", await Git(develop, "rev-parse", "HEAD"), "x", "the user", null, CancellationToken.None)).Outcome);

        // Gone from the remote by somebody's hand: what was merged into it is not safe for that.
        await Git(Checkout, "worktree", "remove", "--force", develop);
        await Git(Checkout, "branch", "-q", "-D", "develop");
        await Git(Remote, "branch", "-q", "-D", "develop");
        _time.Advance(BacklogMain.FetchEvery);
        Assert.Equal(0, await ledger.TidyAsync(Project, _ => true, CancellationToken.None));
        Assert.Contains("topic", await Branches());
    }

    [Fact]
    public async Task A_dropped_branch_can_be_brought_back_with_the_files_nobody_had_committed()
    {
        var tip = await NewRepos();
        await File.WriteAllTextAsync(Path.Combine(Topic, "note.txt"), "never committed\n");
        var (outcome, drop) = await Drop("topic", tip);
        Assert.Equal(BranchLedger.DropOutcome.Done, outcome);
        Assert.Equal("main | main", await Branches());
        Assert.False(Directory.Exists(Topic));
        Assert.Equal(("topic", "not needed any more", "the user"), (drop!.Branch, drop.Reason, drop.By));
        Assert.Equal(drop, Assert.Single(_drops.List()));

        await Git(Checkout, "fetch", "-q", _drops.BundleFor(drop.Id), "refs/heads/topic:refs/heads/back");
        Assert.Equal("never committed", await Git(Checkout, "show", "back:note.txt"));
        Assert.Equal("work", await Git(Checkout, "show", "back:a.txt"));
        await Git(Checkout, "branch", "-q", "-D", "back");

        _time.Advance(BranchDrops.Kept - TimeSpan.FromDays(1));
        _drops.Sweep();
        Assert.True(File.Exists(_drops.BundleFor(drop.Id)));
        _time.Advance(TimeSpan.FromDays(2));
        _drops.Sweep();
        Assert.False(File.Exists(_drops.BundleFor(drop.Id)));
        Assert.Empty(_drops.List());
    }

    [Fact]
    public async Task Nothing_is_dropped_that_was_not_seen_that_somebody_works_on_or_that_no_copy_can_be_kept_of()
    {
        var tip = await NewRepos();
        await Git(Topic, "commit", "-q", "--allow-empty", "-m", "more");
        Assert.Equal(BranchLedger.DropOutcome.Changed, (await Drop("topic", tip)).Outcome);
        tip = await Git(Topic, "rev-parse", "HEAD");
        _atWork = true;
        Assert.Equal(BranchLedger.DropOutcome.AtWork, (await Drop("topic", tip)).Outcome);
        _atWork = false;
        // The folder for the copies can't be made: a file is in its place.
        await File.WriteAllTextAsync(Path.Combine(_temp.Path, "drops"), "");
        Assert.Equal(BranchLedger.DropOutcome.NotSaved, (await Drop("topic", tip)).Outcome);
        Assert.Equal("main topic | main topic", await Branches());
        Assert.True(File.Exists(Path.Combine(Topic, "a.txt")));

        // The project's own folder and main never go.
        await File.WriteAllTextAsync(Path.Combine(Checkout, "b.txt"), "x");
        await Git(Checkout, "add", "b.txt");
        await Git(Checkout, "commit", "-q", "-m", "on main");
        Assert.Equal(BranchLedger.DropOutcome.OwnFolder, (await Drop("main", await Git(Checkout, "rev-parse", "HEAD"))).Outcome);
    }

    [Fact]
    public async Task A_dropped_branch_whose_remote_was_out_of_reach_is_not_listed_again()
    {
        var tip = await NewRepos();
        var away = Remote + ".away";
        Directory.Move(Remote, away);
        var (outcome, _) = await Drop("topic", tip);
        Assert.Equal(BranchLedger.DropOutcome.Later, outcome);
        Directory.Move(away, Remote);
        Assert.Equal("main | main topic", await Branches());
        var now = await _ledger.LookAsync(Project, CancellationToken.None);
        Assert.Empty(now.NotOnMain);
        Assert.NotEmpty(now.Dropped);
        Assert.Equal(1, await Tidy());
        Assert.Equal("main | main", await Branches());
    }

    [Fact]
    public async Task What_the_remote_has_of_a_dropped_branch_goes_too_when_the_last_files_were_never_pushed()
    {
        var tip = await NewRepos();
        await File.WriteAllTextAsync(Path.Combine(Topic, "note.txt"), "never committed\n");
        var away = Remote + ".away";
        Directory.Move(Remote, away);
        var (outcome, drop) = await Drop("topic", tip);
        Assert.Equal(BranchLedger.DropOutcome.Later, outcome);
        Directory.Move(away, Remote);
        Assert.Equal("main | main topic", await Branches());
        Assert.Empty((await _ledger.LookAsync(Project, CancellationToken.None)).NotOnMain);
        Assert.Equal(1, await Tidy());
        Assert.Equal("main | main", await Branches());
        await Git(Checkout, "fetch", "-q", _drops.BundleFor(drop!.Id), "refs/heads/topic:refs/heads/back");
        Assert.Equal("never committed", await Git(Checkout, "show", "back:note.txt"));
    }

    [Fact]
    public async Task A_folder_that_is_being_removed_is_removed_whole_when_the_server_hands_over()
    {
        var tip = await NewRepos(pushed: false);
        using var stop = new CancellationTokenSource();
        var asked = 0;
        // The second time it is asked who is there is right before the removal.
        _onAsk = () => { if (++asked == 2) stop.Cancel(); };
        var (outcome, _) = await _ledger.DropAsync(Project, "topic", tip, "not needed any more", "the user", null, stop.Token);
        Assert.Equal(BranchLedger.DropOutcome.Done, outcome);
        Assert.True(stop.IsCancellationRequested);
        Assert.False(Directory.Exists(Topic));
        Assert.Equal("main | main", await Branches());
    }

    [Fact]
    public async Task A_dropped_branch_that_is_brought_back_is_a_branch_like_any_other()
    {
        var tip = await NewRepos();
        var (_, drop) = await Drop("topic", tip);
        await Git(Checkout, "fetch", "-q", _drops.BundleFor(drop!.Id), "refs/heads/topic:refs/heads/topic");
        Assert.Equal("topic", Assert.Single((await _ledger.LookAsync(Project, CancellationToken.None)).NotOnMain).Facts.Name);
        Assert.Equal(0, await Tidy());
        Assert.Equal("main topic | main", await Branches());
    }

    [Fact]
    public async Task A_drop_that_waits_makes_its_copy_again_when_that_was_damaged_and_ends_when_the_branch_moved_on()
    {
        var tip = await NewRepos(pushed: false);
        _open = true;
        var (outcome, drop) = await Drop("topic", tip);
        Assert.Equal(BranchLedger.DropOutcome.Later, outcome);
        await File.WriteAllTextAsync(_drops.BundleFor(drop!.Id), "not a bundle");
        _open = false;
        Assert.Equal(1, await Tidy());
        await Git(Checkout, "fetch", "-q", _drops.BundleFor(drop.Id), "refs/heads/topic:refs/heads/topic");

        _open = true;
        Assert.Equal(BranchLedger.DropOutcome.Later, (await Drop("topic", tip)).Outcome);
        await Git(Checkout, "branch", "-q", "-m", "topic", "kept");
        await _ledger.LookAsync(Project, CancellationToken.None);
        await Git(Checkout, "branch", "-q", "-m", "kept", "topic");
        _open = false;
        Assert.Equal(0, await Tidy());
        Assert.Equal("main topic | main", await Branches());
    }

    /// <summary>GitHub removes a merged branch by itself, and only main is fetched here.</summary>
    [Fact]
    public async Task A_branch_the_remote_has_removed_itself_goes_here_too()
    {
        var tip = await NewRepos();
        await Git(Remote, "update-ref", "-d", "refs/heads/topic");
        Assert.Equal(BranchLedger.DropOutcome.Done, (await Drop("topic", tip)).Outcome);
        Assert.Empty((await _ledger.LookAsync(Project, CancellationToken.None)).NotOnMain);
        Assert.Equal("", await Git(Checkout, "for-each-ref", "refs/remotes/origin/topic"));
    }

    [Fact]
    public async Task A_repository_inside_the_folder_would_not_be_in_the_copy_so_nothing_is_dropped()
    {
        var tip = await NewRepos();
        var inner = Path.Combine(Topic, "inner");
        await Git(_temp.Path, "init", "-q", inner);
        await Git(inner, "commit", "-q", "--allow-empty", "-m", "inner");
        Assert.Equal(BranchLedger.DropOutcome.NotSaved, (await Drop("topic", tip)).Outcome);
        Assert.True(Directory.Exists(inner));
        Assert.Equal(tip, await Git(Topic, "rev-parse", "HEAD"));
        Assert.Empty(_drops.List());
    }

    [Fact]
    public async Task An_agent_may_drop_its_own_branch_and_keeps_its_folder_until_it_has_left()
    {
        var tip = await NewRepos();
        _atWork = true;
        Assert.Equal(BranchLedger.DropOutcome.AtWork, (await Drop("topic", tip, "another")).Outcome);
        Assert.Equal(BranchLedger.DropOutcome.Later, (await Drop("topic", tip, "agent")).Outcome);
        Assert.Equal(0, await Tidy());
        Assert.True(Directory.Exists(Topic));

        // What it adds after that was not dropped.
        await File.WriteAllTextAsync(Path.Combine(Topic, "b.txt"), "later");
        (_atWork, _open) = (false, false);
        Assert.Equal(0, await Tidy());
        Assert.Equal("topic", Assert.Single((await _ledger.LookAsync(Project, CancellationToken.None)).NotOnMain).Facts.Name);
        File.Delete(Path.Combine(Topic, "b.txt"));
        Assert.Equal(1, await Tidy());
        Assert.Equal("main | main", await Branches());
    }

    [Fact]
    public async Task Work_nobody_touches_is_a_leftover_after_a_day_and_a_main_that_cannot_be_read_is_told()
    {
        await NewRepos(pushed: false);
        Assert.Equal(BranchStanding.AtWork, Assert.Single((await _ledger.LookAsync(Project, CancellationToken.None)).Branches).Standing);
        _time.Advance(TimeSpan.FromHours(25));
        Directory.Move(Remote, Remote + ".away");
        var now = await _ledger.LookAsync(Project, CancellationToken.None);
        Assert.Equal("topic", Assert.Single(now.Leftovers).Facts.Name);
        Assert.NotNull(now.Problem);
        _atWork = true;
        Assert.Empty((await _ledger.LookAsync(Project, CancellationToken.None)).Leftovers);
    }
}
