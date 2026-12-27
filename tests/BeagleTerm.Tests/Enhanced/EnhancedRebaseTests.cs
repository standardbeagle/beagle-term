using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Enhanced;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Enhanced;

/// <summary>A typed <c>git rebase</c> opens the preview only where that has something to show and to apply.</summary>
public sealed class EnhancedRebaseTests
{
    private static async Task<bool> Opens(ScratchRepo repo, string line)
    {
        var none = new SessionCommandAliases(new Dictionary<string, string>(), new Dictionary<string, string>());
        var match = EnhancedCommands.Match(line, true, EnhancedRules.Read(null), () => none);
        return await match!.View!.AppliesAsync(repo.Path, CancellationToken.None) == ViewFit.Yes;
    }

    /// <summary><c>feature</c>, two commits ahead of <c>main</c>, which has one more too.</summary>
    private static ScratchRepo Feature()
    {
        var repo = new ScratchRepo("enhanced-rebase");
        repo.Commit("Base", ("a.txt", "1\n"));
        repo.Git("branch", "-M", "main");
        repo.Git("checkout", "-q", "-b", "feature");
        repo.Commit("One", ("b.txt", "1\n"));
        repo.Commit("Two", ("c.txt", "1\n"));
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", ("d.txt", "1\n"));
        repo.Git("checkout", "-q", "feature");
        return repo;
    }

    [SkippableTheory]
    [InlineData("git rebase main", true)]
    [InlineData("git rebase -i HEAD~1", true)]
    [InlineData("git rebase", false)]          // no upstream: git says how to set one
    [InlineData("git rebase nowhere", false)]
    [InlineData("git rebase HEAD", false)]     // nothing to put there
    public async Task Opens_OnlyWithCommitsToShow(string line, bool opens)
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        Assert.Equal(opens, await Opens(repo, line));
    }

    [SkippableFact]
    public async Task WithoutAWord_TheUpstreamIsMeant()
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        repo.Git("branch", "-q", "--set-upstream-to=main");
        Assert.True(await Opens(repo, "git rebase"));
        Assert.Equal("main", await new GitHistoryPreviewService().LastingNameAsync(repo.Path, "@{upstream}"));
    }

    [SkippableFact]
    public async Task MergeCommits_AndARebaseInProgress_AreGitsOwn()
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        repo.Git("merge", "-q", "--no-edit", "main");
        Assert.False(await Opens(repo, "git rebase HEAD~2"));
        repo.Git("reset", "-q", "--hard", "HEAD~1");
        Assert.True(await Opens(repo, "git rebase main"));
        Directory.CreateDirectory(Path.Combine(repo.Path, ".git", "rebase-merge"));
        Assert.False(await Opens(repo, "git rebase main"));
    }

    /// <summary>The upstream was rewritten: git leaves out what it had once, and the preview would bring that back.</summary>
    [SkippableFact]
    public async Task ACommitTheUpstreamDropped_IsLeftOutByGit()
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        repo.Git("checkout", "-q", "-b", "topic", "main");
        repo.Git("branch", "-q", "--set-upstream-to=main");
        repo.Commit("Mine", ("e.txt", "1\n"));
        Assert.True(await Opens(repo, "git rebase"));
        repo.Git("checkout", "-q", "main");
        repo.Git("reset", "-q", "--hard", "HEAD~1");
        repo.Commit("Written again", ("f.txt", "1\n"));
        repo.Git("checkout", "-q", "topic");

        Assert.False(await Opens(repo, "git rebase"));
        Assert.True(await Opens(repo, "git rebase main")); // named, git takes both commits too
        repo.Git("config", "rebase.forkPoint", "false");
        Assert.True(await Opens(repo, "git rebase"));
        repo.Git("config", "--unset", "rebase.forkPoint");
        repo.Git("rebase", "-q");
        Assert.Equal("Mine\nWritten again", repo.Git("log", "-2", "--format=%s"));
    }

    [SkippableFact]
    public async Task WithoutABranch_TheLineIsGitsOwn()
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        repo.Git("checkout", "-q", "--detach");
        Assert.False(await Opens(repo, "git rebase -i HEAD~1"));
    }

    [SkippableFact]
    public async Task FixupsThatGitIsSetToFold_AreGitsOwn()
    {
        Skip.IfNot(GitHistoryApplyService.WorksOnThisHost, "Apply is not switched on here yet");
        using var repo = Feature();
        repo.Git("config", "rebase.autoSquash", "true");
        Assert.True(await Opens(repo, "git rebase -i main"));
        repo.Commit("fixup! One", ("b.txt", "2\n"));
        Assert.False(await Opens(repo, "git rebase -i main"));
        repo.Git("config", "rebase.autoSquash", "false");
        Assert.True(await Opens(repo, "git rebase -i main"));
    }

    [Fact]
    public async Task WhereApplyDoesNotWork_TheLineIsGitsOwn()
    {
        if (GitHistoryApplyService.WorksOnThisHost) return;
        using var repo = Feature();
        Assert.False(await Opens(repo, "git rebase main"));
    }

    [Fact]
    public async Task ABaseIsKeptByName_OrAsTheCommitItIsNow()
    {
        using var repo = Feature();
        repo.Git("tag", "v1", "main");
        var git = new GitHistoryPreviewService();
        Assert.Equal("main", await git.LastingNameAsync(repo.Path, "main"));
        Assert.Equal("v1", await git.LastingNameAsync(repo.Path, "v1"));
        Assert.Equal(repo.Git("rev-parse", "HEAD~1"), await git.LastingNameAsync(repo.Path, "HEAD~1"));
        Assert.Equal(repo.Git("rev-parse", "main"), await git.LastingNameAsync(repo.Path, repo.Git("rev-parse", "--short", "main")));
        Assert.Null(await git.LastingNameAsync(repo.Path, "nowhere"));
        Assert.Null(await git.LastingNameAsync(repo.Path, "--all"));
    }
}
