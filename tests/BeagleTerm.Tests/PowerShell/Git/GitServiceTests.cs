using System.Diagnostics;
using System.Text;
using Xunit;
using BeagleTerm.PowerShell.Git;

namespace BeagleTerm.Tests.PowerShell.Git;

[Trait("Category", "Git")]
public class GitServiceTests : IDisposable
{
    private readonly string _repoDir;
    private readonly GitService _sut = new();

    public GitServiceTests()
    {
        _repoDir = Path.Combine(
            Path.GetTempPath(),
            $"beagle-git-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);

        RunGit("init");
        // Write identity straight into .git/config instead of spawning two `git config`
        // processes per test constructor. Mid-test `git config user.name ...` calls still
        // update these keys normally.
        File.AppendAllText(Path.Combine(_repoDir, ".git", "config"),
            "[user]\n\tname = Test User\n\temail = test@example.com\n");

        // Create initial commit so the repo is not empty
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Test Repo\n");
        RunGit("add", "README.md");
        RunGit("commit", "-m", "Initial commit");
    }

    public void Dispose()
    {
        try
        {
            // Remove read-only attributes that git may set on pack files
            foreach (var file in Directory.EnumerateFiles(_repoDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_repoDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private string RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = _repoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            var stderr = proc.StandardError.ReadToEnd();
            throw new InvalidOperationException(
                $"git {string.Join(' ', args)} failed (exit {proc.ExitCode}): {stderr}");
        }

        return stdout;
    }

    // ---- IsGitRepository ----

    [Fact]
    public async Task IsGitRepository_WithGitRepo_ReturnsTrue()
    {
        var result = await _sut.IsGitRepository(_repoDir, CancellationToken.None);

        Assert.True(result);
    }

    [Fact]
    public async Task IsGitRepository_WithNonGitDir_ReturnsFalse()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"beagle-nogit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var result = await _sut.IsGitRepository(tempDir, CancellationToken.None);

            Assert.False(result);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ---- GetRepositoryRoot ----

    [Fact]
    public async Task GetRepositoryRoot_ReturnsCorrectPath()
    {
        var subDir = Path.Combine(_repoDir, "sub", "dir");
        Directory.CreateDirectory(subDir);

        var root = await _sut.GetRepositoryRoot(subDir, CancellationToken.None);

        Assert.NotNull(root);
        // Normalize paths for comparison (resolve symlinks on Linux /tmp -> /private/tmp on macOS)
        Assert.Equal(
            Path.GetFullPath(_repoDir),
            Path.GetFullPath(root));
    }

    // ---- GetStatus ----

    [Fact]
    public async Task GetStatus_CleanRepo_ReturnsCleanStatus()
    {
        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);

        Assert.Empty(status.Staged);
        Assert.Empty(status.Unstaged);
        Assert.Empty(status.Untracked);
        Assert.False(status.HasConflicts);
    }

    [Fact]
    public async Task GetStatus_ModifiedFile_ShowsUnstaged()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Modified\n");

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);

        Assert.Empty(status.Staged);
        var modified = Assert.Single(status.Unstaged);
        Assert.Equal("README.md", modified.Path);
        Assert.Equal(GitFileState.Modified, modified.State);
    }

    [Fact]
    public async Task GetStatus_StagedFile_ShowsStaged()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Staged change\n");
        RunGit("add", "README.md");

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);

        var staged = Assert.Single(status.Staged);
        Assert.Equal("README.md", staged.Path);
        Assert.Equal(GitFileState.Modified, staged.State);
        Assert.Empty(status.Unstaged);
    }

    [Fact]
    public async Task GetStatus_UntrackedFile_ShowsUntracked()
    {
        File.WriteAllText(Path.Combine(_repoDir, "newfile.txt"), "new content\n");

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);

        var untracked = Assert.Single(status.Untracked);
        Assert.Equal("newfile.txt", untracked.Path);
        Assert.Equal(GitFileState.Untracked, untracked.State);
    }

    // ---- GetLog ----

    [Fact]
    public async Task GetLog_ReturnsCommits()
    {
        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);

        Assert.NotEmpty(commits);
        Assert.Equal("Initial commit", commits[0].Subject);
        Assert.Equal("Test User", commits[0].Author);
        Assert.Equal("test@example.com", commits[0].AuthorEmail);
    }

    [Fact]
    public async Task GetLog_WithCount_LimitsResults()
    {
        // Add two more commits
        File.WriteAllText(Path.Combine(_repoDir, "a.txt"), "a\n");
        RunGit("add", "a.txt");
        RunGit("commit", "-m", "Second commit");

        File.WriteAllText(Path.Combine(_repoDir, "b.txt"), "b\n");
        RunGit("add", "b.txt");
        RunGit("commit", "-m", "Third commit");

        var commits = await _sut.GetLog(_repoDir, count: 2, ct: CancellationToken.None);

        Assert.Equal(2, commits.Count);
        Assert.Equal("Third commit", commits[0].Subject);
        Assert.Equal("Second commit", commits[1].Subject);
    }

    [Fact]
    public async Task GetLog_WithAuthor_FiltersResults()
    {
        // Create a commit with a different author
        RunGit("config", "user.name", "Other Author");
        File.WriteAllText(Path.Combine(_repoDir, "other.txt"), "other\n");
        RunGit("add", "other.txt");
        RunGit("commit", "-m", "Other author commit");

        RunGit("config", "user.name", "Test User");

        var commits = await _sut.GetLog(
            _repoDir, author: "Other Author", ct: CancellationToken.None);

        Assert.Single(commits);
        Assert.Equal("Other author commit", commits[0].Subject);
    }

    // ---- GetBranches ----

    [Fact]
    public async Task GetBranches_ReturnsBranches()
    {
        RunGit("branch", "feature-one");

        var branches = await _sut.GetBranches(_repoDir, ct: CancellationToken.None);

        Assert.True(branches.Count >= 2);
        Assert.Contains(branches, b => b.Name == "feature-one");
    }

    [Fact]
    public async Task GetBranches_ShowsCurrentBranch()
    {
        var branches = await _sut.GetBranches(_repoDir, ct: CancellationToken.None);

        var current = branches.Single(b => b.IsCurrent);
        Assert.NotNull(current);
        Assert.NotNull(current.LastCommitHash);
    }

    // ---- CreateBranch ----

    [Fact]
    public async Task CreateBranch_CreatesNewBranch()
    {
        var result = await _sut.CreateBranch(
            _repoDir, "new-branch", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var branches = await _sut.GetBranches(_repoDir, ct: CancellationToken.None);
        Assert.Contains(branches, b => b.Name == "new-branch");
    }

    // ---- DeleteBranch ----

    [Fact]
    public async Task DeleteBranch_DeletesBranch()
    {
        RunGit("branch", "to-delete");

        var result = await _sut.DeleteBranch(
            _repoDir, "to-delete", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var branches = await _sut.GetBranches(_repoDir, ct: CancellationToken.None);
        Assert.DoesNotContain(branches, b => b.Name == "to-delete");
    }

    // ---- SwitchBranch ----

    [Fact]
    public async Task SwitchBranch_SwitchesBranch()
    {
        RunGit("branch", "feature-switch");

        var result = await _sut.SwitchBranch(
            _repoDir, "feature-switch", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var branches = await _sut.GetBranches(_repoDir, ct: CancellationToken.None);
        var current = branches.Single(b => b.IsCurrent);
        Assert.Equal("feature-switch", current.Name);
    }

    // ---- GetDiff ----

    [Fact]
    public async Task GetDiff_StagedChanges_ReturnsDiff()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Staged diff\nNew line\n");
        RunGit("add", "README.md");

        var diff = await _sut.GetDiff(
            _repoDir, staged: true, ct: CancellationToken.None);

        Assert.True(diff.Stats.FilesChanged > 0);
        Assert.True(diff.Stats.Insertions > 0);
        Assert.NotEmpty(diff.Files);
        Assert.Equal("README.md", diff.Files[0].Path);
    }

    [Fact]
    public async Task GetDiff_UnstagedChanges_ReturnsDiff()
    {
        File.WriteAllText(
            Path.Combine(_repoDir, "README.md"), "# Unstaged diff\nAnother line\n");

        var diff = await _sut.GetDiff(
            _repoDir, staged: false, ct: CancellationToken.None);

        Assert.True(diff.Stats.FilesChanged > 0);
        Assert.NotEmpty(diff.Files);
        Assert.Contains(diff.Files, f => f.Path == "README.md");
    }

    // ---- StageFiles / UnstageFiles ----

    [Fact]
    public async Task StageFiles_StagesSpecifiedFiles()
    {
        File.WriteAllText(Path.Combine(_repoDir, "stage-me.txt"), "content\n");

        var result = await _sut.StageFiles(
            _repoDir, new[] { "stage-me.txt" }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);
        Assert.Contains(status.Staged, f => f.Path == "stage-me.txt");
        Assert.DoesNotContain(status.Untracked, f => f.Path == "stage-me.txt");
    }

    [Fact]
    public async Task UnstageFiles_UnstagesSpecifiedFiles()
    {
        File.WriteAllText(Path.Combine(_repoDir, "unstage-me.txt"), "content\n");
        RunGit("add", "unstage-me.txt");

        var result = await _sut.UnstageFiles(
            _repoDir, new[] { "unstage-me.txt" }, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);
        Assert.DoesNotContain(status.Staged, f => f.Path == "unstage-me.txt");
        Assert.Contains(status.Untracked, f => f.Path == "unstage-me.txt");
    }

    // ---- Commit ----

    [Fact]
    public async Task Commit_CreatesCommit()
    {
        File.WriteAllText(Path.Combine(_repoDir, "commit-me.txt"), "to commit\n");
        RunGit("add", "commit-me.txt");

        var result = await _sut.Commit(
            _repoDir, "Test commit message", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var commits = await _sut.GetLog(_repoDir, count: 1, ct: CancellationToken.None);
        Assert.Equal("Test commit message", commits[0].Subject);
    }

    // ---- GetBlame ----

    [Fact]
    public async Task GetBlame_ReturnsBlameLines()
    {
        var filePath = Path.Combine(_repoDir, "blame-target.txt");
        File.WriteAllText(filePath, "line one\nline two\nline three\n");
        RunGit("add", "blame-target.txt");
        RunGit("commit", "-m", "Add blame target");

        var blame = await _sut.GetBlame(_repoDir, "blame-target.txt", ct: CancellationToken.None);

        Assert.Equal(3, blame.Lines.Count);
        Assert.All(blame.Lines, l =>
        {
            Assert.False(string.IsNullOrEmpty(l.Hash));
            Assert.Equal("Test User", l.Author);
        });
        Assert.Equal("line one", blame.Lines[0].Content);
        Assert.Equal(1, blame.Lines[0].LineNumber);
        Assert.Equal("line two", blame.Lines[1].Content);
        Assert.Equal(2, blame.Lines[1].LineNumber);
        Assert.Equal("line three", blame.Lines[2].Content);
        Assert.Equal(3, blame.Lines[2].LineNumber);
    }

    [Fact]
    public async Task GetBlame_WithLineRange_ReturnsSubset()
    {
        var filePath = Path.Combine(_repoDir, "blame-range.txt");
        File.WriteAllText(filePath, "first\nsecond\nthird\nfourth\n");
        RunGit("add", "blame-range.txt");
        RunGit("commit", "-m", "Add blame range file");

        var blame = await _sut.GetBlame(
            _repoDir, "blame-range.txt", startLine: 2, endLine: 3, ct: CancellationToken.None);

        Assert.Equal(2, blame.Lines.Count);
        Assert.Equal("second", blame.Lines[0].Content);
        Assert.Equal(2, blame.Lines[0].LineNumber);
        Assert.Equal("third", blame.Lines[1].Content);
        Assert.Equal(3, blame.Lines[1].LineNumber);
    }

    [Fact]
    public async Task GetBlame_NonexistentFile_ReturnsEmpty()
    {
        var blame = await _sut.GetBlame(
            _repoDir, "does-not-exist.txt", ct: CancellationToken.None);

        Assert.Empty(blame.Lines);
    }

    // ---- Stash ----

    [Fact]
    public async Task ListStash_EmptyRepo_ReturnsEmpty()
    {
        var stashes = await _sut.ListStash(_repoDir, CancellationToken.None);

        Assert.Empty(stashes);
    }

    [Fact]
    public async Task PushStash_StashesChanges()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Modified for stash\n");

        var result = await _sut.PushStash(_repoDir, ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);
        Assert.Empty(status.Unstaged);
        Assert.Empty(status.Staged);
    }

    [Fact]
    public async Task ListStash_AfterPush_ReturnsEntry()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Stash me\n");

        await _sut.PushStash(_repoDir, message: "test stash message", ct: CancellationToken.None);

        var stashes = await _sut.ListStash(_repoDir, CancellationToken.None);

        Assert.Single(stashes);
        Assert.Contains("test stash message", stashes[0].Message);
        Assert.False(string.IsNullOrEmpty(stashes[0].Branch));
    }

    [Fact]
    public async Task PopStash_RestoresChanges()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Pop test\n");
        await _sut.PushStash(_repoDir, ct: CancellationToken.None);

        var result = await _sut.PopStash(_repoDir, ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var status = await _sut.GetStatus(_repoDir, CancellationToken.None);
        Assert.NotEmpty(status.Unstaged);
        Assert.Contains(status.Unstaged, f => f.Path == "README.md");
    }

    [Fact]
    public async Task DropStash_RemovesEntry()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Drop test\n");
        await _sut.PushStash(_repoDir, ct: CancellationToken.None);

        var result = await _sut.DropStash(_repoDir, 0, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var stashes = await _sut.ListStash(_repoDir, CancellationToken.None);
        Assert.Empty(stashes);
    }

    [Fact]
    public async Task ShowStash_ReturnsDiff()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Show stash diff\n");
        await _sut.PushStash(_repoDir, ct: CancellationToken.None);

        var diff = await _sut.ShowStash(_repoDir, 0, CancellationToken.None);

        Assert.True(diff.Stats.FilesChanged > 0);
        Assert.NotEmpty(diff.Files);
    }

    // ---- GetReflog ----

    [Fact]
    public async Task GetReflog_ReturnsEntries()
    {
        var entries = await _sut.GetReflog(_repoDir, ct: CancellationToken.None);

        Assert.NotEmpty(entries);
        Assert.Contains(entries, e => e.Action == "commit" || e.Action == "commit (initial)");
    }

    [Fact]
    public async Task GetReflog_WithCount_LimitsResults()
    {
        File.WriteAllText(Path.Combine(_repoDir, "reflog-a.txt"), "a\n");
        RunGit("add", "reflog-a.txt");
        RunGit("commit", "-m", "Reflog commit A");

        File.WriteAllText(Path.Combine(_repoDir, "reflog-b.txt"), "b\n");
        RunGit("add", "reflog-b.txt");
        RunGit("commit", "-m", "Reflog commit B");

        var entries = await _sut.GetReflog(_repoDir, count: 1, ct: CancellationToken.None);

        Assert.Single(entries);
    }

    // ---- Tags ----

    [Fact]
    public async Task ListTags_EmptyRepo_ReturnsEmpty()
    {
        var tags = await _sut.ListTags(_repoDir, CancellationToken.None);

        Assert.Empty(tags);
    }

    [Fact]
    public async Task CreateTag_Lightweight_CreatesTag()
    {
        var result = await _sut.CreateTag(
            _repoDir, "v0.1.0", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var tags = await _sut.ListTags(_repoDir, CancellationToken.None);
        var tag = Assert.Single(tags);
        Assert.Equal("v0.1.0", tag.Name);
        Assert.False(tag.IsAnnotated);
    }

    [Fact]
    public async Task CreateTag_Annotated_CreatesTagWithMessage()
    {
        var result = await _sut.CreateTag(
            _repoDir, "v1.0.0", message: "Release one", ct: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var tags = await _sut.ListTags(_repoDir, CancellationToken.None);
        var tag = Assert.Single(tags);
        Assert.Equal("v1.0.0", tag.Name);
        Assert.True(tag.IsAnnotated);
        Assert.Equal("Release one", tag.Message);
    }

    [Fact]
    public async Task DeleteTag_RemovesTag()
    {
        await _sut.CreateTag(_repoDir, "to-delete", ct: CancellationToken.None);

        var deleteResult = await _sut.DeleteTag(
            _repoDir, "to-delete", CancellationToken.None);

        Assert.Equal(0, deleteResult.ExitCode);

        var tags = await _sut.ListTags(_repoDir, CancellationToken.None);
        Assert.Empty(tags);
    }

    // ---- Bisect ----

    private void CreateMultipleCommits(int count)
    {
        for (var i = 0; i < count; i++)
        {
            var filename = $"bisect-file-{i}.txt";
            File.WriteAllText(Path.Combine(_repoDir, filename), $"content {i}\n");
            RunGit("add", filename);
            RunGit("commit", "-m", $"Commit {i}");
        }
    }

    [Fact]
    public async Task StartBisect_InitsBisect()
    {
        CreateMultipleCommits(5);

        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        var result = await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);

        var state = await _sut.GetBisectState(_repoDir, CancellationToken.None);
        Assert.True(state.IsActive);

        await _sut.BisectReset(_repoDir, CancellationToken.None);
    }

    [Fact]
    public async Task BisectGood_AdvancesBisect()
    {
        CreateMultipleCommits(5);

        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);

        var goodResult = await _sut.BisectGood(_repoDir, ct: CancellationToken.None);

        Assert.Equal(0, goodResult.ExitCode);
        Assert.False(string.IsNullOrEmpty(goodResult.Stdout + goodResult.Stderr));

        await _sut.BisectReset(_repoDir, CancellationToken.None);
    }

    [Fact]
    public async Task BisectBad_NarrowsSearch()
    {
        CreateMultipleCommits(5);

        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);

        var badResult = await _sut.BisectBad(_repoDir, ct: CancellationToken.None);

        Assert.Equal(0, badResult.ExitCode);
        Assert.False(string.IsNullOrEmpty(badResult.Stdout + badResult.Stderr));

        await _sut.BisectReset(_repoDir, CancellationToken.None);
    }

    [Fact]
    public async Task BisectReset_EndsBisect()
    {
        CreateMultipleCommits(5);

        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);

        var resetResult = await _sut.BisectReset(_repoDir, CancellationToken.None);

        Assert.Equal(0, resetResult.ExitCode);

        var state = await _sut.GetBisectState(_repoDir, CancellationToken.None);
        Assert.False(state.IsActive);
    }

    [Fact]
    public async Task GetBisectState_JustStarted_IsBisectingWithTheStartTerms()
    {
        // BISECT_EXPECTED_REV exists from `bisect start` onwards (git writes it for every commit it
        // checks out to test), and reading it reported "found" before a single step was taken.
        CreateMultipleCommits(5);
        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);
        try
        {
            var state = await _sut.GetBisectState(_repoDir, CancellationToken.None);

            Assert.True(state.IsActive);
            Assert.Equal("bisecting", state.Status);
            Assert.Null(state.FirstBad);
            // The start terms are refs, not log lines: they must still be reported.
            Assert.Equal(newest, state.Bad);
            Assert.Equal(new[] { oldest }, state.Good);
        }
        finally
        {
            await _sut.BisectReset(_repoDir, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetBisectState_WhenConcluded_IsFoundWithTheFirstBadCommit()
    {
        CreateMultipleCommits(5);
        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;
        // commits[] is newest-first; the culprit is the commit that added bisect-file-2.txt.
        var culprit = commits.Single(c => c.Subject == "Commit 2").Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);
        try
        {
            GitBisectState state = await _sut.GetBisectState(_repoDir, CancellationToken.None);
            for (var step = 0; step < 10 && state.Status != "found"; step++)
            {
                Assert.Equal("bisecting", state.Status);
                var isBad = File.Exists(Path.Combine(_repoDir, "bisect-file-2.txt"));
                var r = isBad
                    ? await _sut.BisectBad(_repoDir, ct: CancellationToken.None)
                    : await _sut.BisectGood(_repoDir, ct: CancellationToken.None);
                Assert.Equal(0, r.ExitCode);
                state = await _sut.GetBisectState(_repoDir, CancellationToken.None);
            }

            Assert.Equal("found", state.Status);
            Assert.Equal(culprit, state.FirstBad);
            Assert.Equal(0, state.StepsRemaining);
        }
        finally
        {
            await _sut.BisectReset(_repoDir, CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetBisectState_WhenNotBisecting_ReturnsInactive()
    {
        var state = await _sut.GetBisectState(_repoDir, CancellationToken.None);

        Assert.False(state.IsActive);
    }

    [Fact]
    public async Task GetBisectLog_DuringBisect_ReturnsEntries()
    {
        CreateMultipleCommits(5);

        var commits = await _sut.GetLog(_repoDir, ct: CancellationToken.None);
        var newest = commits[0].Hash;
        var oldest = commits[^1].Hash;

        await _sut.StartBisect(_repoDir, newest, oldest, CancellationToken.None);
        await _sut.BisectGood(_repoDir, ct: CancellationToken.None);

        var log = await _sut.GetBisectLog(_repoDir, CancellationToken.None);

        Assert.NotEmpty(log);
        Assert.Contains(log, e => e.Action == "good" || e.Action == "bad" || e.Action == "start");

        await _sut.BisectReset(_repoDir, CancellationToken.None);
    }
}
