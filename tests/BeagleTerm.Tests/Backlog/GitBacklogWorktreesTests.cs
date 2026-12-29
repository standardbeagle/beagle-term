using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The real worktrees, over the host's git, in a temp repository: made in <c>.worktrees</c> beside the checkout on <c>bl/&lt;id&gt;</c>, removed
/// when nothing in them would be lost, kept (saying why) when they hold uncommitted or unpushed work.
/// </summary>
public sealed class GitBacklogWorktreesTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("backlog-git");
    private string _root => _rootTemp.Path;
    private readonly GitBacklogWorktrees _worktrees = new();

    public void Dispose()
    {
        _rootTemp.Dispose();
    }

    private static async Task<string> Git(string dir, params string[] args)
    {
        var all = new List<string> { "-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" };
        all.AddRange(args);
        var r = await ProcessRunner.RunCappedAsync("git", all, CancellationToken.None,
            new ProcessRunner.Options { Timeout = TimeSpan.FromSeconds(60), NullStandardInput = true });
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout.Trim();
    }

    private async Task<string> NewRepo()
    {
        var repo = Path.Combine(_root, "app");
        Directory.CreateDirectory(repo);
        await Git(repo, "init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "README"), "hi\n");
        await Git(repo, "add", "README");
        await Git(repo, "commit", "-q", "-m", "first");
        return repo;
    }

    [Fact]
    public async Task A_worktree_is_made_beside_the_checkout_on_its_own_branch_and_removed_when_it_holds_nothing()
    {
        var repo = await NewRepo();
        var wt = await _worktrees.CreateAsync(repo, "bl_0123456789", CancellationToken.None);

        Assert.NotNull(wt);
        Assert.Equal(Path.Combine(_root, ".worktrees", "app-bl-0123456789"), wt!.Path);
        Assert.Equal("bl/0123456789", wt.Branch);
        Assert.True(File.Exists(Path.Combine(wt.Path, "README")));
        Assert.Equal("bl/0123456789", await Git(wt.Path, "rev-parse", "--abbrev-ref", "HEAD"));

        Assert.Equal("removed", await _worktrees.CleanupAsync(wt, CancellationToken.None));
        Assert.False(Directory.Exists(wt.Path));
        Assert.Equal("", await Git(repo, "branch", "--list", "bl/0123456789"));
    }

    /// <summary>A linked worktree may be removed any day: what is made for one belongs to the repository's main folder, at the commit of the worktree.</summary>
    [Fact]
    public async Task A_checkout_that_is_a_linked_worktree_gets_its_worktrees_from_the_main_repository_at_its_own_commit()
    {
        var repo = await NewRepo();
        var first = (await _worktrees.CreateAsync(repo, "bl_1111111111", CancellationToken.None))!;
        await Git(first.Path, "commit", "-q", "--allow-empty", "-m", "ahead");
        var second = (await _worktrees.CreateAsync(first.Path, "bl_2222222222", CancellationToken.None))!;

        Assert.Equal(Path.Combine(_root, ".worktrees", "app-bl-2222222222"), second.Path);
        Assert.Equal(await Git(repo, "rev-parse", "--show-toplevel"), second.Checkout);
        Assert.Equal(await Git(first.Path, "rev-parse", "HEAD"), second.BaseSha);
        Assert.Equal(second.BaseSha, await Git(second.Path, "rev-parse", "HEAD"));
    }

    /// <summary>As a record of an earlier version has it: <c>Checkout</c> is the linked worktree, and that one is gone.</summary>
    [Fact]
    public async Task A_worktree_is_cleaned_up_when_the_linked_worktree_it_was_made_from_is_gone()
    {
        var repo = await NewRepo();
        var origin = Path.Combine(_root, "elsewhere");
        await Git(repo, "worktree", "add", "-q", "--detach", origin);
        var idle = (await _worktrees.CreateAsync(origin, "bl_3333333333", CancellationToken.None))! with { Checkout = origin };
        var worked = (await _worktrees.CreateAsync(origin, "bl_4444444444", CancellationToken.None))! with { Checkout = origin };
        await Git(worked.Path, "commit", "-q", "--allow-empty", "-m", "fix");
        await Git(repo, "worktree", "remove", origin);

        Assert.Equal("removed", await _worktrees.CleanupAsync(idle, CancellationToken.None));
        Assert.False(Directory.Exists(idle.Path));
        Assert.Equal("", await Git(repo, "branch", "--list", idle.Branch));
        Assert.DoesNotContain("3333333333", await Git(repo, "worktree", "list"));
        // Nothing left of it, and nowhere to ask: no failure.
        Assert.Equal("removed", await _worktrees.CleanupAsync(idle, CancellationToken.None));

        Assert.Equal("kept: 1 commit not on main", await _worktrees.CleanupAsync(worked, CancellationToken.None));
        Assert.True(Directory.Exists(worked.Path));
    }

    /// <summary>A bare repository and a submodule have no main folder to go beside: theirs go beside the checkout asked for.</summary>
    [Theory]
    [InlineData("app.git")]
    [InlineData(".git")]
    public async Task A_worktree_of_a_bare_repository_gets_its_worktrees_beside_it(string bareName)
    {
        var bare = Path.Combine(_root, "hold", bareName);
        await Git(_root, "clone", "-q", "--bare", await NewRepo(), bare);
        var tree = Path.Combine(_root, "trees", "main");
        await Git(bare, "worktree", "add", "-q", "--detach", tree);
        var wt = (await _worktrees.CreateAsync(tree, "bl_5555555555", CancellationToken.None))!;

        Assert.Equal(Path.Combine(_root, "trees", ".worktrees", "main-bl-5555555555"), wt.Path);
        Assert.Equal(await Git(tree, "rev-parse", "--show-toplevel"), wt.Checkout);
        Assert.Equal("removed", await _worktrees.CleanupAsync(wt, CancellationToken.None));
        Assert.False(Directory.Exists(wt.Path));
    }

    [Fact]
    public async Task A_submodule_gets_its_worktrees_beside_itself()
    {
        var library = await NewRepo();
        var super = Path.Combine(_root, "super");
        await Git(_root, "init", "-q", "-b", "main", super);
        await Git(super, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", library, "lib");
        var wt = (await _worktrees.CreateAsync(Path.Combine(super, "lib"), "bl_6666666666", CancellationToken.None))!;

        Assert.Equal(Path.Combine(super, ".worktrees", "lib-bl-6666666666"), wt.Path);
        Assert.Equal("removed", await _worktrees.CleanupAsync(wt, CancellationToken.None));
        Assert.False(Directory.Exists(wt.Path));
    }

    [Fact]
    public async Task A_worktree_whose_work_is_not_on_main_is_kept_and_says_why_pushed_or_not()
    {
        var repo = await NewRepo();
        var dirty = (await _worktrees.CreateAsync(repo, "bl_aaaaaaaaaa", CancellationToken.None))!;
        await File.WriteAllTextAsync(Path.Combine(dirty.Path, "notes.txt"), "work in progress\n");
        Assert.Equal("kept: uncommitted changes", await _worktrees.CleanupAsync(dirty, CancellationToken.None));
        Assert.True(Directory.Exists(dirty.Path));

        var committed = (await _worktrees.CreateAsync(repo, "bl_bbbbbbbbbb", CancellationToken.None))!;
        await File.WriteAllTextAsync(Path.Combine(committed.Path, "fix.txt"), "fixed\n");
        await Git(committed.Path, "add", "fix.txt");
        await Git(committed.Path, "commit", "-q", "-m", "fix");
        Assert.Equal("kept: 1 commit not on main", await _worktrees.CleanupAsync(committed, CancellationToken.None));
        // As after a push: what a remote has is not on main for that.
        await Git(committed.Path, "update-ref", "refs/remotes/origin/" + committed.Branch, "HEAD");
        Assert.Equal("kept: 1 commit not on main", await _worktrees.CleanupAsync(committed, CancellationToken.None));
        Assert.True(Directory.Exists(committed.Path));
    }

    [Fact]
    public async Task A_branch_with_work_stays_when_its_worktree_went_on_to_another_one()
    {
        var repo = await NewRepo();
        var tree = (await _worktrees.CreateAsync(repo, "bl_cccccccccc", CancellationToken.None))!;
        await Git(tree.Path, "commit", "-q", "--allow-empty", "-m", "fix");
        await Git(tree.Path, "switch", "-q", "-c", "other", tree.BaseSha);
        Assert.Equal("kept: 1 commit not on main", await _worktrees.CleanupAsync(tree, CancellationToken.None));
        await Git(repo, "rev-parse", "--verify", "refs/heads/" + tree.Branch);
    }

    [Fact]
    public async Task A_name_an_earlier_worktree_or_branch_still_has_is_not_taken_again()
    {
        var repo = await NewRepo();
        var first = (await _worktrees.CreateAsync(repo, "bl_aaaaaaaaaa", CancellationToken.None))!;
        await File.WriteAllTextAsync(Path.Combine(first.Path, "notes.txt"), "work in progress\n");
        await Git(repo, "branch", "bl/aaaaaaaaaa-2");
        var next = (await _worktrees.CreateAsync(repo, "bl_aaaaaaaaaa", CancellationToken.None))!;
        Assert.Equal((first.Path + "-3", "bl/aaaaaaaaaa-3"), (next.Path, next.Branch));
        Assert.True(File.Exists(Path.Combine(first.Path, "notes.txt")));
        Assert.Equal("removed", await _worktrees.CleanupAsync(next, CancellationToken.None));
    }

    [Fact]
    public async Task Nothing_is_made_before_it_is_on_record_and_what_is_half_made_is_cleaned_up()
    {
        var repo = await NewRepo();
        BacklogWorktree? planned = null;
        await Assert.ThrowsAsync<BacklogWorktreeNotRecordedException>(() =>
            _worktrees.CreateAsync(repo, "bl_eeeeeeeeee", CancellationToken.None, w => { planned = w; return false; }));
        Assert.False(Directory.Exists(planned!.Path));
        Assert.Equal("", await Git(repo, "branch", "--list", "bl/*"));

        // Killed between the branch and the folder: the branch goes, unless something was put on it since.
        await Git(repo, "branch", planned.Branch, planned.BaseSha);
        Assert.Equal("removed", await _worktrees.CleanupAsync(planned, CancellationToken.None));
        Assert.Equal("", await Git(repo, "branch", "--list", "bl/*"));
        await Git(repo, "commit", "-q", "--allow-empty", "-m", "more");
        await Git(repo, "branch", planned.Branch);
        await _worktrees.CleanupAsync(planned, CancellationToken.None);
        Assert.NotEqual("", await Git(repo, "branch", "--list", "bl/*"));
    }

    [Fact]
    public async Task A_folder_that_is_not_a_repository_gets_no_worktree()
    {
        var folder = Path.Combine(_root, "plain");
        Directory.CreateDirectory(folder);
        Assert.Null(await _worktrees.CreateAsync(folder, "bl_cccccccccc", CancellationToken.None));
    }

    /// <summary>"Not a repository" lets an item share the folder with the agent already in it; "git cannot read it" must not.</summary>
    [Fact]
    public async Task A_repository_git_cannot_read_is_a_failure_and_not_a_plain_folder()
    {
        var broken = Path.Combine(_root, "broken");
        Directory.CreateDirectory(Path.Combine(broken, ".git"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _worktrees.CreateAsync(broken, "bl_dddddddddd", CancellationToken.None));
    }
}
