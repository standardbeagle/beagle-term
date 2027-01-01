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
    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");

    public BranchLookCostTests()
    {
        var main = new BacklogMain(_time);
        _ledger = new BranchLedger(main, new BranchDrops(Path.Combine(_temp.Path, "drops"), _time), _time) { FoldersOf = _ => [Checkout] };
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
        Assert.Equal(few.Order(StringComparer.Ordinal), many.Order(StringComparer.Ordinal));
    }
}
