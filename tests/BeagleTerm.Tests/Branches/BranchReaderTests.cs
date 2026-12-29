using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Branches;

/// <summary>Which work of a repository is not on main, over the host's git: a remote, a checkout of it, and worktrees.</summary>
public sealed class BranchReaderTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("branches");
    private readonly BranchReader _reader = new(new BacklogMain());
    private string Remote => Path.Combine(_temp.Path, "remote.git");
    private string Checkout => Path.Combine(_temp.Path, "app");
    private string Other => Path.Combine(_temp.Path, "other");

    public void Dispose() => _temp.Dispose();

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await ProcessRunner.RunCappedAsync("git",
            ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private static async Task Save(string dir, string file, string text, string? title = null)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, file), text);
        await Git(dir, "add", "--all");
        await Git(dir, "commit", "-q", "-m", title ?? file);
    }

    private async Task NewRepos()
    {
        await Git(_temp.Path, "init", "-q", "--bare", "-b", "main", Remote);
        await Git(_temp.Path, "clone", "-q", Remote, Checkout);
        await Git(Checkout, "checkout", "-q", "-B", "main");
        await Save(Checkout, "a.txt", "1\n");
        await Git(Checkout, "push", "-q", "-u", "origin", "main");
        await Git(_temp.Path, "clone", "-q", Remote, Other);
    }

    /// <summary>A branch in a worktree of its own, with one commit.</summary>
    private async Task<string> Branch(string name, string file)
    {
        var folder = Path.Combine(_temp.Path, name.Replace('/', '-'));
        await Git(Checkout, "worktree", "add", "-q", "-b", name, folder);
        await Save(folder, file, name + "\n");
        return folder;
    }

    private async Task<IReadOnlyDictionary<string, BranchFacts>> Read()
    {
        var read = await _reader.ReadAsync(Checkout, CancellationToken.None);
        Assert.Null(read.Error);
        return read.Branches.ToDictionary(b => b.Name, StringComparer.Ordinal);
    }

    [Fact]
    public async Task More_merged_branches_than_are_read_hide_none_that_is_not_merged()
    {
        await NewRepos();
        await Branch("open", "open.txt");
        var main = await Git(Checkout, "rev-parse", "main");
        var refs = string.Concat(Enumerable.Range(0, BranchReader.MaxBranches + 20).Select(i => $"create refs/heads/a/{i} {main}\n"));
        var made = await ProcessRunner.RunCappedAsync("git", ["-C", Checkout, "update-ref", "--stdin"], CancellationToken.None,
            new ProcessRunner.Options { Timeout = TestTimeouts.Hang, StandardInput = refs });
        Assert.True(made.ExitCode == 0, made.Stderr);

        var read = await _reader.ReadAsync(Checkout, CancellationToken.None);
        Assert.False(read.Cut);
        Assert.Equal(1, read.Branches.Single(b => b.Name == "open").Commits);
        Assert.Equal(BranchReader.MaxBranches + 20, read.Branches.Count(b => b is { Commits: 0, Uncommitted: 0 }));
    }

    [Fact]
    public async Task Work_that_is_on_main_by_a_merge_a_squash_or_a_rebase_is_told_from_work_that_is_not()
    {
        await NewRepos();
        foreach (var name in new[] { "merged", "squashed", "rebased", "open" }) await Branch(name, name + ".txt");
        await Save(Path.Combine(_temp.Path, "squashed"), "more.txt", "more\n");
        await Git(Checkout, "merge", "-q", "--no-ff", "merged", "-m", "merge");
        await Git(Checkout, "merge", "-q", "--squash", "squashed");
        await Git(Checkout, "commit", "-q", "-m", "Squashed (#1)");
        // Taken over with a change, so main has the file nowhere as the branch left it.
        await Git(Checkout, "cherry-pick", "--no-commit", "rebased");
        await File.AppendAllTextAsync(Path.Combine(Checkout, "rebased.txt"), "resolved\n");
        await Git(Checkout, "commit", "-q", "-a", "-C", "rebased");
        await Git(Checkout, "push", "-q", "origin", "main");

        var now = await Read();
        Assert.Equal((0, 0, 0, 1), (now["merged"].Commits, now["squashed"].Commits, now["rebased"].Commits, now["open"].Commits));
        Assert.False(now.ContainsKey("main"));

        await Save(Path.Combine(_temp.Path, "merged"), "later.txt", "later\n");
        Assert.Equal(1, (await Read())["merged"].Commits);
    }

    [Fact]
    public async Task Every_place_work_can_be_left_in_is_listed()
    {
        await NewRepos();
        // Made by hand, with a file nobody committed.
        var byHand = Path.Combine(_temp.Path, "by hand");
        await Git(Checkout, "worktree", "add", "-q", "-b", "by-hand", byHand);
        await File.WriteAllTextAsync(Path.Combine(byHand, "naïve file.txt"), "x");
        // On no branch.
        var detached = Path.Combine(_temp.Path, "detached");
        await Git(Checkout, "worktree", "add", "-q", "--detach", detached);
        await Save(detached, "d.txt", "d\n");
        // Pushed from here, and the branch deleted here since.
        await Git(await Branch("pushed", "p.txt"), "push", "-q", "origin", "pushed");
        await Git(Checkout, "worktree", "remove", Path.Combine(_temp.Path, "pushed"));
        await Git(Checkout, "branch", "-q", "-D", "pushed");
        // Pushed, and the branch made anew here without it.
        await Git(await Branch("again", "g.txt"), "push", "-q", "origin", "again");
        await Git(Path.Combine(_temp.Path, "again"), "reset", "-q", "--hard", "main");
        // A colleague's, only fetched.
        await Git(Other, "checkout", "-q", "-b", "theirs");
        await Save(Other, "t.txt", "t\n");
        await Git(Other, "push", "-q", "origin", "theirs");
        await Git(Checkout, "fetch", "-q");
        // On main itself, never pushed.
        await Save(Checkout, "m.txt", "m\n");

        var now = await Read();
        Assert.Equal((0, 1, byHand), (now["by-hand"].Commits, now["by-hand"].Uncommitted, now["by-hand"].Worktree));
        Assert.Equal((1, 1), (now["main"].Commits, now["pushed"].Commits));
        Assert.Equal((false, "origin"), (now["pushed"].Local, now["pushed"].Remote));
        Assert.Equal((0, 1), (now["again"].Commits, now["origin/again"].Commits));
        Assert.Equal((1, detached), (now.Values.Single(b => b.Detached).Commits, now.Values.Single(b => b.Detached).Worktree));
        Assert.DoesNotContain(now.Keys, k => k.Contains("theirs", StringComparison.Ordinal));
    }

    /// <summary>A branch in a worktree of its own that shares no commit with main, with one commit for each file.</summary>
    private async Task<string> Orphan(string name, params string[] files)
    {
        var folder = Path.Combine(_temp.Path, name.Replace('/', '-'));
        await Git(Checkout, "worktree", "add", "-q", "--detach", folder);
        await Git(folder, "checkout", "-q", "--orphan", name);
        await Git(folder, "rm", "-q", "-r", "-f", ".");
        foreach (var file in files) await Save(folder, file, file + "\n");
        return folder;
    }

    [Fact]
    public async Task A_branch_that_only_keeps_pictures_is_not_listed_and_one_that_holds_anything_else_is()
    {
        await NewRepos();
        // As the pictures of a pull request are kept: pushed, with no branch or worktree here any more.
        await Git(await Orphan("pictures/pushed", "naïve before.png", "after.PNG"), "push", "-q", "origin", "pictures/pushed");
        await Git(Checkout, "worktree", "remove", Path.Combine(_temp.Path, "pictures-pushed"));
        await Git(Checkout, "branch", "-q", "-D", "pictures/pushed");
        var here = await Orphan("pictures/here", "shot.png", "clip.webm");
        await Orphan("with-code", "shot.png", "tool.cs");
        // The code is gone from its last commit, and still in the one before.
        await Git(await Orphan("had-code", "tool.cs", "shot.png"), "rm", "-q", "tool.cs");
        await Git(Path.Combine(_temp.Path, "had-code"), "commit", "-q", "-m", "without");
        // Of a merge git shows no files unless it is asked to.
        var merge = await Orphan("merge-with-code", "one.png");
        await Git(merge, "checkout", "-q", "-b", "side");
        await Save(merge, "two.png", "2\n");
        await Git(merge, "checkout", "-q", "merge-with-code");
        await Git(merge, "merge", "-q", "--no-ff", "--no-commit", "side");
        await Save(merge, "tool.cs", "code\n", "merge");
        await Branch("icon", "icon.png");

        // Whatever the user's own git shows of a first commit.
        await Git(Checkout, "config", "log.showRoot", "false");
        var now = await Read();
        Assert.Equal(["had-code", "icon", "merge-with-code", "with-code"], now.Keys.Order(StringComparer.Ordinal));
        Assert.All(now.Values, b => Assert.True(b.Commits > 0));

        await File.WriteAllTextAsync(Path.Combine(here, "new.png"), "x");
        Assert.Equal(1, (await Read())["pictures/here"].Uncommitted);
    }

    [Fact]
    public async Task A_repository_without_a_remote_is_judged_by_its_own_main()
    {
        await Git(_temp.Path, "init", "-q", "-b", "main", Checkout);
        await Save(Checkout, "a.txt", "1\n");
        await Branch("topic", "t.txt");
        Assert.Equal(1, (await Read())["topic"].Commits);
        await Git(Checkout, "merge", "-q", "topic");
        Assert.Equal(0, (await Read())["topic"].Commits);
    }

    [Fact]
    public void A_commit_changed_here_after_it_was_taken_over_still_counts()
    {
        Assert.Equal(1, BranchReader.Landed(["t\0" + "100\0" + "100\0fix"], ["t\0" + "100\0" + "200\0fix"]));
        Assert.Equal(0, BranchReader.Landed(["t\0" + "100\0" + "300\0fix"], ["t\0" + "100\0" + "200\0fix"]));
        Assert.Equal(0, BranchReader.Landed(["t\0" + "101\0" + "101\0fix"], ["t\0" + "100\0" + "200\0fix"]));
    }

    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 0, 99, null, 0, false, BranchStanding.Merged)]
    [InlineData(2, 0, 1, null, 0, false, BranchStanding.AtWork)]
    [InlineData(2, 0, 25, null, 0, false, BranchStanding.Leftover)]
    [InlineData(0, 1, 25, null, 0, false, BranchStanding.Leftover)]
    [InlineData(2, 0, 25, null, 0, true, BranchStanding.AtWork)]
    [InlineData(2, 0, 25, "open", 2, false, BranchStanding.Proposed)]
    [InlineData(2, 0, 25, "open", 25, false, BranchStanding.Leftover)] // green, and nobody merges it
    [InlineData(2, 0, 25, "closed", 2, false, BranchStanding.Leftover)]
    [InlineData(null, 0, 25, null, 0, false, BranchStanding.Untold)]
    [InlineData(0, null, 25, null, 0, false, BranchStanding.Untold)]
    [InlineData(null, 3, 25, null, 0, false, BranchStanding.Leftover)]
    public void Where_a_branch_stands(int? commits, int? files, int quietHours, string? request, int requestHours, bool atWork, object standing)
    {
        var facts = new BranchFacts("topic", "abc", true, null, null, commits, files, Now.AddHours(-quietHours), "t");
        var asked = request is null ? null : new BranchRequest(1, request, null, Now.AddHours(-requestHours));
        Assert.Equal((BranchStanding)standing, BranchRule.Weigh(facts, asked, atWork, Now, BranchRule.DefaultQuiet));
    }
}
