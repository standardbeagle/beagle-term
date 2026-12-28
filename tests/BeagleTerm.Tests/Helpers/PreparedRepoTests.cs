using Xunit;

namespace BeagleTerm.Tests.Helpers;

public sealed class PreparedRepoTests
{
    [SkippableFact]
    public void ACopy_IsClean_AlsoToACommandThatDoesNotLookAtTheFilesAgain()
    {
        using var repo = new ScratchRepo("prepared", "a", "b");

        Assert.Equal("", repo.Git("diff-files"));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Equal("refs/heads/feature", repo.Git("symbolic-ref", "HEAD"));
        Assert.Equal(["b", "a", "Base"], repo.Git("log", "--format=%s").Split('\n'));
        Assert.Equal("Base", repo.Git("log", "--format=%s", "main"));
        repo.Git("fsck", "--strict");
    }

    [SkippableFact]
    public void WhatOneTestDoes_IsNotInTheNextCopy()
    {
        using var first = new ScratchRepo("prepared", "a", "b");
        first.Commit("Mine", ("a.txt", "changed\n"), ("new.txt", "new\n"));
        first.Git("config", "user.name", "Somebody");
        first.Git("branch", "-D", "main");

        using var second = new ScratchRepo("prepared", "a", "b");

        Assert.Equal(["b", "a", "Base"], second.Git("log", "--format=%s").Split('\n'));
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(second.Path, "a.txt")));
        Assert.False(File.Exists(Path.Combine(second.Path, "new.txt")));
        Assert.Equal("Test", second.Git("config", "user.name"));
        Assert.Equal("Base", second.Git("log", "--format=%s", "main"));
    }

    [SkippableFact]
    public void OtherCommits_AreAnotherRepository()
    {
        using var repo = new ScratchRepo("prepared", "x");
        Assert.Equal(["x", "Base"], repo.Git("log", "--format=%s").Split('\n'));
    }
}
