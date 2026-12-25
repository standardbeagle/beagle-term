using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// Merge/rebase state was probed at <c>&lt;root&gt;/.git</c> directly. In a linked worktree or a
/// submodule .git is a FILE, so the state read as "not merging" and the conflict UI never
/// appeared; and the state files were read whole, following symlinks. State now resolves through
/// `git rev-parse --absolute-git-dir`, with reads capped and reparse points refused.
/// </summary>
public sealed class GitWorktreeStateTests : IDisposable
{
    private readonly TestTempDir _rootTemp = TestTempDir.Create("wt");
    private string _root => _rootTemp.Path;

    public void Dispose()
    {
        // Loose objects under .git/objects are written read-only; Windows refuses those on delete.
        if (Directory.Exists(_root))
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        _rootTemp.Dispose();
    }

    [Fact]
    public async Task MergeState_InALinkedWorktree_IsDetected()
    {
        var wt = await CreateConflictingWorktreeMerge();
        // Sanity: the worktree's .git is a FILE, not a directory — the pre-fix probe found nothing.
        Assert.True(File.Exists(Path.Combine(wt, ".git")));

        var service = new GitBranchService();
        var state = await service.GetMergeState(wt);

        Assert.True(state.IsMerging, await DescribeWorktreeAsync(service, wt) + "; merge: " + _worktreeMergeOutput);
        Assert.NotNull(state.MergeHead);
    }

    /// <summary>What the probe saw, so a failure on a host we cannot reproduce on names its cause.</summary>
    private static async Task<string> DescribeWorktreeAsync(GitBranchService service, string wt)
    {
        var gitDir = await service.RunGitAsync(["rev-parse", "--absolute-git-dir"], wt);
        var status = await service.RunGitAsync(["status", "--porcelain=v1", "--branch"], wt);
        var version = await service.RunGitAsync(["--version"], wt);
        var dir = gitDir.Stdout.Trim();
        var listing = Directory.Exists(dir)
            ? string.Join(", ", Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName))
            : "<absolute-git-dir does not exist>";
        return $"merge state not detected in '{wt}'; git {version.Stdout.Trim()}; " +
               $"rev-parse exit {gitDir.ExitCode} -> '{dir}' ({gitDir.Stderr.Trim()}); entries: {listing}; " +
               $"status: {status.Stdout.Trim()}";
    }

    [Fact]
    public async Task BisectState_InALinkedWorktree_IsActiveThereOnly()
    {
        var main = Path.Combine(_root, "main");
        Directory.CreateDirectory(main);
        SeedConflictingBranches(main);
        var wt = Path.Combine(_root, "wt");
        RunGit(main, "worktree add --quiet \"" + wt + "\" feature");
        RunGit(wt, "bisect start");

        var service = new GitBisectService();
        Assert.True((await service.GetBisectState(wt)).IsActive);
        Assert.False((await service.GetBisectState(main)).IsActive);
    }

    [Fact]
    public async Task MergeState_OversizedMergeHead_IsRejected()
    {
        var repo = await CreateConflictingMerge();
        File.WriteAllText(Path.Combine(repo, ".git", "MERGE_HEAD"), new string('a', 128 * 1024));

        var state = await new GitBranchService().GetMergeState(repo);

        Assert.False(state.IsMerging);
    }

    [SkippableFact]
    public async Task MergeState_SymlinkedMergeHead_IsRejected()
    {
        var repo = await CreateConflictingMerge();
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "must never be read");
        var link = Path.Combine(repo, ".git", "MERGE_HEAD");
        File.Delete(link);
        try { File.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        { Skip.If(true, "Symbolic link creation is unavailable"); }

        var state = await new GitBranchService().GetMergeState(repo);

        Assert.False(state.IsMerging);
        Assert.Equal("must never be read", File.ReadAllText(outside));
    }

    [Fact]
    public async Task RebaseState_NamesTheCommitBeingMovedAndTheBranchItMovesOnto()
    {
        var repo = CreateConflictingRebase();

        var state = await new GitBranchService().GetRebaseState(repo);

        Assert.NotNull(state);
        Assert.Equal("feature", state.CurrentSubject);
        Assert.Equal("main", state.OntoSubject);
        Assert.Equal("main", state.OntoName);
        Assert.Equal("refs/heads/feature", state.HeadName);
    }

    [Fact]
    public async Task RebaseState_WithTwoBranchesAtTheNewBase_NamesNeither()
    {
        var repo = CreateConflictingRebase();
        RunGit(repo, "branch also-here main");

        var state = await new GitBranchService().GetRebaseState(repo);

        Assert.NotNull(state);
        Assert.Null(state.OntoName);
        Assert.Equal("main", state.OntoSubject);
    }

    [Fact]
    public async Task RebaseState_AnOntoFileThatIsNotAnObjectId_NeverReachesGitAsAnArgument()
    {
        var repo = CreateConflictingRebase();
        var written = Path.Combine(_root, "written-by-git.txt");
        File.WriteAllText(Path.Combine(repo, ".git", "rebase-merge", "onto"), "--output=" + written);

        var state = await new GitBranchService().GetRebaseState(repo);

        Assert.NotNull(state);
        Assert.Null(state.OntoSubject);
        Assert.Null(state.OntoName);
        Assert.False(File.Exists(written));
    }

    /// <summary>A repo stopped on a conflict while feature is rebased onto main; returns the repo path.</summary>
    private string CreateConflictingRebase()
    {
        var repo = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        SeedConflictingBranches(repo);
        RunGit(repo, "checkout --quiet feature");
        Assert.NotEqual(0, RunGitAllowFail(repo, "-c user.email=t@t -c user.name=t rebase main"));
        return repo;
    }

    /// <summary>A repo whose linked worktree has an in-progress conflicting merge; returns the worktree path.</summary>
    private async Task<string> CreateConflictingWorktreeMerge()
    {
        var main = Path.Combine(_root, "main");
        Directory.CreateDirectory(main);
        SeedConflictingBranches(main);

        var wt = Path.Combine(_root, "wt");
        RunGit(main, "worktree add --quiet \"" + wt + "\" feature");
        var merge = RunGitAllowFail(wt, "-c user.email=t@t -c user.name=t merge --no-edit main");
        Assert.NotEqual(0, merge);
        _worktreeMergeOutput = LastGitOutput;
        return wt;
    }

    /// <summary>A repo with an in-progress conflicting merge on main; returns the repo path.</summary>
    private async Task<string> CreateConflictingMerge()
    {
        var repo = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        SeedConflictingBranches(repo);
        var merge = RunGitAllowFail(repo, "-c user.email=t@t -c user.name=t merge --no-edit feature");
        Assert.NotEqual(0, merge);
        return repo;
    }

    private static void SeedConflictingBranches(string repo)
    {
        RunGit(repo, "init --quiet --initial-branch=main");
        File.WriteAllText(Path.Combine(repo, "f.txt"), "base\n");
        RunGit(repo, "add f.txt");
        RunGit(repo, "-c user.email=t@t -c user.name=t commit --quiet -m base");
        RunGit(repo, "checkout --quiet -b feature");
        File.WriteAllText(Path.Combine(repo, "f.txt"), "feature\n");
        RunGit(repo, "add f.txt");
        RunGit(repo, "-c user.email=t@t -c user.name=t commit --quiet -m feature");
        RunGit(repo, "checkout --quiet main");
        File.WriteAllText(Path.Combine(repo, "f.txt"), "main\n");
        RunGit(repo, "add f.txt");
        RunGit(repo, "-c user.email=t@t -c user.name=t commit --quiet -m main");
    }

    private static void RunGit(string directory, string arguments)
    {
        var code = RunGitAllowFail(directory, arguments);
        Assert.True(code == 0, $"git {arguments} exited {code}");
    }

    private string _worktreeMergeOutput = "";

    [ThreadStatic] private static string? _lastGitOutput;
    private static string LastGitOutput => _lastGitOutput ?? "";

    private static int RunGitAllowFail(string directory, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"), arguments)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        // Read both streams concurrently: an unread redirected pipe can fill and stall git.
        var stdout = process!.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TestTimeouts.Hang))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new TimeoutException("git did not exit within 60s");
        }
        _lastGitOutput = $"exit {process.ExitCode}; stdout: {stdout.Result.Trim()}; stderr: {stderr.Result.Trim()}";
        return process.ExitCode;
    }
}
