using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Branches;

/// <summary>What a look at the branches of a repository with many worktrees costs, in git processes.</summary>
public sealed class BranchLookCostTests : IDisposable
{
    private const string Project = "app";
    private readonly TestTempDir _temp = TestTempDir.Create("look-cost");
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly BranchLedger _ledger;
    private readonly BacklogService _service;
    private BranchWorkers _workers = BranchWorkers.None;
    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");

    public BranchLookCostTests()
    {
        var main = new BacklogMain(_time);
        _ledger = new BranchLedger(main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time) { FoldersOf = _ => [Checkout], WorkersOf = (_, _) => _workers };
        _service = new BacklogService(new BacklogStore(null), _time)
        {
            NudgeOnChange = false, InstanceId = "d1", ProjectRoot = _ => Checkout, Main = main, Branches = _ledger, FollowedProjects = () => [(Project, "app")],
        };
    }

    public void Dispose()
    {
        _service.Dispose();
        _temp.Dispose();
    }

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private string Tree(int i) => Path.Combine(_temp.Path, "tree" + i);

    private async Task Commit(int tree, string file)
    {
        await File.WriteAllTextAsync(Path.Combine(Tree(tree), file), file);
        await Git(Tree(tree), "add", file);
        await Git(Tree(tree), "commit", "-q", "-m", file);
    }

    /// <summary>A checkout with a remote, and worktrees from <paramref name="from"/> to before <paramref name="to"/>, each on a branch with a commit of its own.</summary>
    private async Task Trees(int from, int to)
    {
        if (!Directory.Exists(Checkout))
        {
            await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
            await Git(_temp.Path, "clone", "-q", Remote, Checkout);
            await Git(Checkout, "checkout", "-q", "-B", "main");
            await Git(Checkout, "commit", "-q", "--allow-empty", "-m", "first");
            await Git(Checkout, "push", "-q", "-u", "origin", "main");
        }
        for (var i = from; i < to; i++)
        {
            await Git(Checkout, "worktree", "add", "-q", "-b", "topic" + i, Tree(i));
            await Commit(i, $"a{i}.txt");
        }
    }

    /// <summary>The git commands started in this test's folders while <paramref name="what"/> runs.</summary>
    private async Task<List<string>> AskedDuring(Func<Task> what)
    {
        var asked = new List<string>();
        void Note(string folder, IReadOnlyList<string> args)
        {
            if (!folder.StartsWith(_temp.Path, StringComparison.Ordinal)) return;
            lock (asked) asked.Add(string.Join(' ', args.Take(2)));
        }
        RepositoryGit.Asked += Note;
        try { await what(); }
        finally { RepositoryGit.Asked -= Note; }
        return asked;
    }

    /// <summary>The look nobody asked for, as the timer has it.</summary>
    private Task<List<string>> Look()
    {
        _time.Advance(BacklogService.BranchesEvery);
        return AskedDuring(() => _service.FollowBranchesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_second_look_at_which_nothing_changed_starts_next_to_no_git()
    {
        await Trees(0, 30);
        await Look();
        var asked = await Look();
        Assert.True(asked.Count <= 3, string.Join("\n", asked));
        Assert.Equal(30, _ledger.Last(Project)!.NotOnMain.Count(b => b.Facts is { Commits: 1, Uncommitted: 0 }));
    }

    [Fact]
    public async Task A_commit_in_one_worktree_costs_the_same_however_many_there_are()
    {
        await Trees(0, 3);
        await Look();
        await Commit(1, "b.txt");
        var few = await Look();
        Assert.Equal(2, _ledger.Last(Project)!.Branches.Single(b => b.Facts.Name == "topic1").Facts.Commits);

        await Trees(3, 15);
        await Look();
        await Commit(1, "c.txt");
        var many = await Look();
        Assert.Equal(3, _ledger.Last(Project)!.Branches.Single(b => b.Facts.Name == "topic1").Facts.Commits);
        // Without the commits they name.
        static IEnumerable<string> Commands(List<string> asked) => asked.Select(a => a.Split('=')[0].Split(' ')).Select(a => a[0] + (a[1].StartsWith('-') ? " " + a[1] : "")).Order(StringComparer.Ordinal);
        Assert.Equal(Commands(few), Commands(many));
    }

    private BranchFacts Seen(string branch) => _ledger.Last(Project)!.Branches.Single(b => b.Facts.Name == branch).Facts;

    [Fact]
    public async Task Who_asks_at_the_same_time_shares_one_answer()
    {
        await Trees(0, 2);
        string[] folders = [Checkout, Tree(0), Tree(1)];
        var asked = await AskedDuring(() => Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            var folder = folders[i % 3];
            Assert.NotNull((await new GitRefs().MainAsync(folder, CancellationToken.None)).Sha);
            Assert.Equal(3, (await new GitRefs().Of(folder).WorktreesAsync(folder, CancellationToken.None))!.Count);
        }))));
        Assert.Equal(["for-each-ref --format=%(refname)%00%(objectname)%00%(committerdate:unix)%00%(authorname)", "symbolic-ref --quiet", "worktree list"], asked.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Who_gives_up_waiting_takes_the_answer_from_nobody_else()
    {
        await Trees(0, 1);
        using var gone = new CancellationTokenSource();
        var refs = new GitRefs();
        RepositoryGit.Asked += Leave;
        // Git may be done before the one who asked has left.
        try { Assert.True(await Record.ExceptionAsync(() => refs.TipAsync(Checkout, "refs/heads/topic0", gone.Token)) is null or OperationCanceledException); }
        finally { RepositoryGit.Asked -= Leave; }
        Assert.True(gone.IsCancellationRequested);
        Assert.Empty(await AskedDuring(async () => Assert.NotNull((await refs.TipAsync(Checkout, "refs/heads/topic0", CancellationToken.None)).Sha)));

        void Leave(string folder, IReadOnlyList<string> args)
        {
            if (folder == Checkout) gone.Cancel();
        }
    }

    [Fact]
    public async Task Every_way_a_reference_moves_is_seen()
    {
        await Trees(0, 1);
        var first = await Git(Checkout, "rev-parse", "main");
        var second = await Git(Checkout, "rev-parse", "topic0");
        async Task<string?> At(string name) => (await new GitRefs().TipAsync(Tree(0), "refs/heads/" + name, CancellationToken.None)).Sha;

        // Within what a file's time can tell apart, and back to where it was.
        for (var i = 0; i < 20; i++)
        {
            var to = i % 2 == 0 ? second : first;
            await Git(Checkout, "update-ref", "refs/heads/moved/often", to);
            Assert.Equal(to, await At("moved/often"));
        }
        await Git(Checkout, "pack-refs", "--all", "--prune");
        Assert.Equal(first, await At("moved/often"));
        await Git(Checkout, "update-ref", "-d", "refs/heads/moved/often");
        Assert.Null(await At("moved/often"));

        async Task<string?> Stands() => (await new GitRefs().Of(Checkout).WorktreesAsync(Checkout, CancellationToken.None))!.Single(t => t.Path == Tree(0)).Branch;
        Assert.Equal("topic0", await Stands());
        await Git(Tree(0), "checkout", "-q", "--detach");
        Assert.Null(await Stands());
    }

    [Fact]
    public async Task A_file_only_a_person_changed_is_seen_by_who_asks_and_by_whatever_removes()
    {
        await Trees(0, 1);
        await Git(Checkout, "merge", "-q", "--no-ff", "topic0", "-m", "merge");
        await Git(Checkout, "push", "-q", "origin", "main");
        await Look();
        Assert.Equal(0, Seen("topic0").Uncommitted);
        await File.WriteAllTextAsync(Path.Combine(Tree(0), "note.txt"), "x");
        await Look();
        Assert.Equal(0, Seen("topic0").Uncommitted);
        Assert.True(_ledger.Last(Project)!.At > Seen("topic0").FilesAt);

        Assert.Equal(0, await _ledger.TidyAsync(Project, (f, _) => f.Name == "topic0" ? BranchClaim.Ended : null, CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(Tree(0), "note.txt")));
        Assert.Equal(1, Assert.Single((await _ledger.LeftAsync(Project, Checkout, n => n == "topic0", CancellationToken.None)).Left).Uncommitted);

        // Dropped with that file in the copy.
        var (outcome, drop) = await _ledger.DropAsync(Project, "topic0", Seen("topic0").Tip, "why", "me", null, CancellationToken.None);
        Assert.Equal(BranchLedger.DropOutcome.Done, outcome);
        await Git(Checkout, "fetch", "-q", _ledger.Drops.BundleFor(drop!.Id), "topic0");
        Assert.Contains("note.txt", await Git(Checkout, "ls-tree", "--name-only", "FETCH_HEAD"));
    }

    [Fact]
    public async Task The_list_somebody_asks_for_is_read_now()
    {
        await Trees(0, 1);
        await Look();
        await File.WriteAllTextAsync(Path.Combine(Tree(0), "note.txt"), "x");
        Assert.Equal(1, (await _service.FollowBranchesAsync(Project, "app", CancellationToken.None))!.Branches.Single(b => b.Facts.Name == "topic0").Facts.Uncommitted);
    }

    [Theory]
    [InlineData("at work")]
    [InlineData("was at work")]
    [InlineData("came and went")]
    [InlineData("staged it")]
    public async Task A_worktree_is_read_again_where_its_files_may_have_changed(string how)
    {
        await Trees(0, 2);
        if (how == "was at work") _workers = new(["agent"], true, "agent");
        await Look();
        await File.WriteAllTextAsync(Path.Combine(Tree(0), "note.txt"), "x");
        if (how == "staged it") await Git(Tree(0), "add", "note.txt");
        _workers = how switch
        {
            "at work" => new(["agent"], true, "agent"),
            "came and went" => BranchWorkers.None with { WorkedUntil = _time.GetUtcNow().UtcDateTime.AddSeconds(1) },
            _ => BranchWorkers.None,
        };
        await Look();
        Assert.Equal(1, Seen("topic0").Uncommitted);
    }
}
