using BeagleTerm.SessionServer.Branches;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>The two spellings of <c>git worktree list --porcelain</c>: with <c>-z</c>, and of a git before 2.36, which does not know it.</summary>
public sealed class RepositoryGitWorktreeListTests
{
    [Theory]
    [InlineData('\0')]
    [InlineData('\n')]
    public void BothSpellings_NameTheSameWorktrees(char end)
    {
        var main = Path.GetFullPath("/work/app");
        var thread = Path.GetFullPath("/work/.worktrees/app-thread-1");
        var tip = new string('a', 40);
        string[] lines =
        [
            "worktree " + main, "HEAD " + tip, "branch refs/heads/main", "",
            "worktree " + thread, "HEAD " + tip, "branch refs/heads/thread/1", "prunable gitdir file points to non-existent location", "",
            "worktree " + main + "-loose", "HEAD " + tip, "detached", "",
        ];
        Assert.Equal([new(main, tip, "main"), new(thread, tip, "thread/1"), new(main + "-loose", tip, null)],
            RepositoryGit.ParseWorktrees(string.Concat(lines.Select(l => l + end)), end));
    }
}
