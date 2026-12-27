using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>The folder a draft's commits are tested in: each commit's own files, and not a byte written in the user's repository.</summary>
public sealed class GitHistoryTestFolderTests
{
    [SkippableFact]
    public async Task EachCommitOfTheDraft_IsThereWithItsOwnFiles_AndTheRepositoryIsUntouched()
    {
        using var repo = Feature();
        repo.Hook("post-checkout", "touch hook-ran");
        repo.Write("a.txt", "not committed\n");
        repo.Git("status");
        var before = Files(repo.Path);

        var (folder, commits) = await Prepare(repo, [2, 0, 1]);

        Assert.Equal(["c", "a", "b"], commits.Select(c => c.Subject));
        string[][] expected = [["c.txt"], ["a.txt", "c.txt"], ["a.txt", "b.txt", "c.txt"]];
        foreach (var (commit, files) in commits.Zip(expected))
        {
            Assert.True(await folder.CheckOutAsync(commit, default));
            Assert.Equal([".gitignore", .. files, "shared.txt"], Names(folder.Files));
            Assert.Equal(commit.Tree, repo.GitIn(folder.Files, "rev-parse", "HEAD^{tree}"));
            Assert.Equal("", repo.GitIn(folder.Files, "status", "--porcelain"));
        }
        Assert.Equal("a\n", File.ReadAllText(Path.Combine(folder.Files, "a.txt")));
        Assert.Equal(before, Files(repo.Path));
    }

    [SkippableFact]
    public async Task WhatATestLeaves_IsGoneForTheNextCommit_ButIgnoredFilesStay()
    {
        using var repo = Feature();
        var (folder, commits) = await Prepare(repo, [1, 0, 2]);
        Assert.True(await folder.CheckOutAsync(commits[0], default));
        File.WriteAllText(Path.Combine(folder.Files, "shared.txt"), "changed by the test\n");
        Directory.CreateDirectory(Path.Combine(folder.Files, "out"));
        File.WriteAllText(Path.Combine(folder.Files, "out", "cache"), "kept");
        Directory.CreateDirectory(Path.Combine(folder.Files, "left"));
        repo.GitIn(Path.Combine(folder.Files, "left"), "init", "-q");
        File.WriteAllText(Path.Combine(folder.Files, "left", "behind"), "");
        repo.GitIn(folder.Files, "-c", "user.name=T", "-c", "user.email=t@example.com", "commit", "-q", "--allow-empty", "-m", "by the test");
        // Without the objects in a place of their own this removes the commits that come next.
        repo.GitIn(folder.Files, "gc", "-q", "--prune=now");

        Assert.True(await folder.CheckOutAsync(commits[1], default));

        Assert.Equal([".gitignore", "a.txt", "b.txt", "shared.txt"], Names(folder.Files));
        Assert.Equal("shared\n", File.ReadAllText(Path.Combine(folder.Files, "shared.txt")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(folder.Files, "out", "cache")));
        Assert.False(Directory.Exists(Path.Combine(folder.Files, "left")));
    }

    [SkippableFact]
    public async Task LineEnds_AreThoseOfTheRepository()
    {
        using var repo = Feature();
        repo.Git("config", "core.autocrlf", "true");
        var (folder, commits) = await Prepare(repo, [1, 0, 2]);

        Assert.True(await folder.CheckOutAsync(commits[0], default));

        Assert.Equal("b\r\n", File.ReadAllText(Path.Combine(folder.Files, "b.txt")));
    }

    private static ScratchRepo Feature()
    {
        var repo = new ScratchRepo("history-test");
        repo.Git("checkout", "-q", "main");
        repo.Commit("Ignore", (".gitignore", "out/\n"));
        repo.Git("checkout", "-q", "-B", "feature");
        foreach (var name in new[] { "a", "b", "c" }) repo.Commit(name, (name + ".txt", name + "\n"));
        return repo;
    }

    private static async Task<(GitHistoryTestFolder Folder, IReadOnlyList<HistoryTestCommit> Commits)> Prepare(ScratchRepo repo, int[] order)
    {
        var hashes = repo.Git("rev-list", "--reverse", "main..feature").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var plan = HistoryPlan.Unedited(hashes) with { Steps = [.. order.Select(i => (IReadOnlyList<string>)[hashes[i]])] };
        var folder = new GitHistoryTestFolder(repo.Beside("run"));
        IReadOnlyList<HistoryTestCommit>? commits = null;
        var preview = await new GitHistoryPreviewService().PreviewAsync(repo.Path, "main", _ => new HistoryDraft(0, 1, [new HistoryVersion("Plan", plan)]),
            async (_, result) => commits = await folder.PrepareAsync(repo.Path, result, default), default);
        Assert.Null(preview.Refusal);
        Assert.NotNull(commits);
        return (folder, commits);
    }

    private static string[] Names(string folder) => [.. Directory.EnumerateFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    // Not the times of git's objects: git renews that of one it was about to write and already has.
    private static string[] Files(string folder) => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(f => $"{f} {(f.Contains(Path.Combine(".git", "objects"), StringComparison.Ordinal) ? 0 : File.GetLastWriteTimeUtc(f).Ticks)} {Convert.ToHexString(File.ReadAllBytes(f))}")];
}
