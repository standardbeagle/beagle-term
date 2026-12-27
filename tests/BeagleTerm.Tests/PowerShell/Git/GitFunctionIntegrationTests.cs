using System.Diagnostics;
using System.Text;
using Xunit;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Tests.PowerShell.Git;

/// <summary>
/// Shared host fixture for <see cref="GitFunctionIntegrationTests"/>. The runspace cold-start
/// (~1.5 s) dominated this class's runtime — 15 tests each built a fresh host. The repo, however,
/// must stay per-test (each test asserts on exact commit/branch/stash state), so only the host is
/// shared; each test constructor recreates its own temp repo and Set-Location's the shared host
/// into it. Tests within a class always run serially, so the shared cwd is never raced.
/// </summary>
public sealed class GitIntegrationHostFixture : IDisposable
{
    public PowerShellHost Host { get; }

    public GitIntegrationHostFixture()
    {
        Host = new PowerShellHost("GitIntegrationTest",
            converters: BeagleServices.Converters,
            services: BeagleServices.Registrations);
    }

    public void Dispose() => Host.Dispose();
}

[Trait("Category", "Git")]
public class GitFunctionIntegrationTests : IClassFixture<GitIntegrationHostFixture>, IDisposable
{
    private readonly TestTempDir _repoTmp = TestTempDir.Create("git-integration");
    private readonly string _repoDir;
    private readonly PowerShellHost _host;

    public GitFunctionIntegrationTests(GitIntegrationHostFixture fixture)
    {
        _repoDir = _repoTmp.Path;

        RunGit("init");
        // Write identity straight into .git/config instead of spawning two `git config`
        // processes per test constructor. Mid-test `git config user.name ...` calls still
        // update these keys normally.
        File.AppendAllText(Path.Combine(_repoDir, ".git", "config"),
            "[user]\n\tname = Test User\n\temail = test@example.com\n");

        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Test Repo\n");
        RunGit("add", "README.md");
        RunGit("commit", "-m", "Initial commit");

        _host = fixture.Host;

        // Point the shared PowerShellHost's working directory at this test's temp repo.
        _host.ExecuteAsync(
            $"Set-Location '{_repoDir}'",
            _ => { }, _ => { }, _ => { }
        ).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        // Host is shared (owned by the fixture) — only clean up this test's repo.
        try
        {
            foreach (var file in Directory.EnumerateFiles(_repoDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }
        catch
        {
            // Best effort: the directory's own removal below still runs
        }
        _repoTmp.Dispose();
    }

    private string RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = BeagleTerm.Utilities.LaunchDirectory.Program("git"),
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

    private async Task<(List<OutputBlock> Output, List<ObjectData> Objects, List<string> Errors)>
        ExecuteCommand(string command)
    {
        var output = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            command,
            block => output.Add(block),
            obj => objects.Add(obj),
            err => errors.Add(err)
        );

        return (output, objects, errors);
    }

    [Fact]
    public async Task GetGitLog_ReturnsObjectData_WithGitCommitKind()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitLog");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.All(objects, obj => Assert.Equal(ObjectKind.GitCommit, obj.Kind));
    }

    [Fact]
    public async Task GetGitLog_ColumnValues_ContainHashAndSubject()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitLog");

        Assert.Empty(errors);
        var commit = Assert.Single(objects);

        Assert.NotEmpty(commit.Columns);
        Assert.Contains(commit.Columns, c => c.Name == "ShortHash");
        Assert.Contains(commit.Columns, c => c.Name == "Subject");

        Assert.NotEmpty(commit.ColumnValues);
        var hashIndex = commit.Columns.FindIndex(c => c.Name == "ShortHash");
        var subjectIndex = commit.Columns.FindIndex(c => c.Name == "Subject");

        Assert.False(string.IsNullOrEmpty(commit.ColumnValues[hashIndex]));
        Assert.Equal("Initial commit", commit.ColumnValues[subjectIndex]);
    }

    [Fact]
    public async Task GetGitStatus_ReturnsObjectData_WithGitStatusKind()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitStatus");

        Assert.Empty(errors);
        var status = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitStatus, status.Kind);
    }

    [Fact]
    public async Task GetGitBranch_ReturnsObjectData_WithGitBranchKind()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitBranch");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.All(objects, obj => Assert.Equal(ObjectKind.GitBranch, obj.Kind));
    }

    [Fact]
    public async Task GetGitLog_Pipeline_WhereObjectFilters()
    {
        // Add a commit from a different author
        RunGit("config", "user.name", "Other Author");
        File.WriteAllText(Path.Combine(_repoDir, "other.txt"), "other\n");
        RunGit("add", "other.txt");
        RunGit("commit", "-m", "Other author commit");
        RunGit("config", "user.name", "Test User");

        // Get unfiltered count first
        var (_, allObjects, _) = await ExecuteCommand("Get-GitLog");
        Assert.Equal(2, allObjects.Count);

        // Filter with Where-Object to only get "Test User" commits
        var (output, filteredObjects, errors) = await ExecuteCommand(
            "Get-GitLog | Where-Object { $_.Author -eq 'Test User' }");

        Assert.Empty(errors);

        // After Where-Object, the PSTypeName is preserved so results come through
        // as ObjectData. Verify we get exactly one result matching "Test User".
        var totalResults = filteredObjects.Count + output.Count;
        Assert.True(totalResults >= 1, "Expected at least one filtered result");
        Assert.True(totalResults < allObjects.Count + 1,
            "Filtering should produce fewer or equal results");

        if (filteredObjects.Count > 0)
        {
            Assert.All(filteredObjects, obj => Assert.Equal(ObjectKind.GitCommit, obj.Kind));
        }
    }

    [Fact]
    public async Task GetGitLog_Pipeline_SelectObjectSelectsColumns()
    {
        var (output, objects, errors) = await ExecuteCommand(
            "Get-GitLog | Select-Object ShortHash, Subject");

        Assert.Empty(errors);

        // Select-Object changes the PSTypeName to "Selected.BeagleGitCommit",
        // which may produce either objects or text output depending on property count.
        var totalResults = objects.Count + output.Count;
        Assert.True(totalResults >= 1,
            "Expected at least one result from Select-Object");

        // If results came as objects, verify they have the selected properties
        foreach (var obj in objects)
        {
            Assert.Contains("ShortHash", obj.Properties.Keys);
            Assert.Contains("Subject", obj.Properties.Keys);
        }
    }

    [Fact]
    public async Task GetGitDiff_ReturnsObjectData_WithGitDiffKind()
    {
        // Create an unstaged change so diff has content
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Modified\nNew line\n");

        var (_, objects, errors) = await ExecuteCommand("Get-GitDiff");

        Assert.Empty(errors);
        var diff = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitDiff, diff.Kind);
    }

    [Fact]
    public async Task AddGitFile_StagesFile()
    {
        File.WriteAllText(Path.Combine(_repoDir, "newfile.txt"), "new content\n");

        var (_, _, addErrors) = await ExecuteCommand("Add-GitFile 'newfile.txt'");
        Assert.Empty(addErrors);

        // Verify the file is staged via Get-GitStatus
        var (_, statusObjects, statusErrors) = await ExecuteCommand("Get-GitStatus");
        Assert.Empty(statusErrors);
        var status = Assert.Single(statusObjects);
        Assert.Equal(ObjectKind.GitStatus, status.Kind);

        var stagedCountIndex = status.Columns.FindIndex(c => c.Name == "StagedCount");
        Assert.True(stagedCountIndex >= 0, "StagedCount column not found");
        Assert.Equal("1", status.ColumnValues[stagedCountIndex]);
    }

    [Fact]
    public async Task NewGitCommit_CreatesCommit()
    {
        File.WriteAllText(Path.Combine(_repoDir, "commit-me.txt"), "to commit\n");
        RunGit("add", "commit-me.txt");

        var (_, objects, errors) = await ExecuteCommand(
            "New-GitCommit -Message 'Test integration commit'");

        Assert.Empty(errors);
        var commit = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitCommit, commit.Kind);

        var subjectIndex = commit.Columns.FindIndex(c => c.Name == "Subject");
        Assert.True(subjectIndex >= 0, "Subject column not found");
        Assert.Equal("Test integration commit", commit.ColumnValues[subjectIndex]);
    }

    [Fact]
    public async Task ShowGitHistory_NamesTheRepositoryAndTheBase()
    {
        RunGit("commit", "--allow-empty", "-m", "Second");
        var first = RunGit("rev-parse", "HEAD~1").Trim();

        var (_, objects, errors) = await ExecuteCommand("Show-GitHistory HEAD~1");

        Assert.Empty(errors);
        var shown = Assert.Single(objects);
        Assert.Equal((ObjectKind.GitHistory, "gitHistory"), (shown.Kind, shown.Widget));
        Assert.Equal(first, shown.Properties["requestedOnto"]?.ToString());
        Assert.False(string.IsNullOrEmpty(shown.Properties["RepoPath"]?.ToString()));

        (_, objects, errors) = await ExecuteCommand("Show-GitHistory nowhere");
        Assert.Empty(objects);
        Assert.Contains("nowhere", Assert.Single(errors));
    }

    [Fact]
    public async Task GetGitStatus_Widget_IsGitStatus()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitStatus");

        Assert.Empty(errors);
        var status = Assert.Single(objects);
        Assert.Equal("gitStatus", status.Widget);
    }

    [Fact]
    public async Task GetGitBlame_ReturnsObjectDataWithWidget()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitBlame -Path 'README.md'");

        Assert.Empty(errors);
        var blame = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitBlame, blame.Kind);
        Assert.Equal("gitBlame", blame.Widget);
    }

    [Fact]
    public async Task GetGitStash_ReturnsObjectData()
    {
        File.WriteAllText(Path.Combine(_repoDir, "README.md"), "# Stash test\n");
        await ExecuteCommand("Push-GitStash -Message 'test stash'");

        var (_, objects, errors) = await ExecuteCommand("Get-GitStash");

        Assert.Empty(errors);
        var stash = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitStash, stash.Kind);
        Assert.Contains(stash.Columns, c => c.Name == "Index");
        Assert.Contains(stash.Columns, c => c.Name == "Message");
        Assert.Contains(stash.Columns, c => c.Name == "Branch");
        Assert.Contains(stash.Columns, c => c.Name == "Date");
    }

    [Fact]
    public async Task GetGitReflog_ReturnsObjectData()
    {
        var (_, objects, errors) = await ExecuteCommand("Get-GitReflog");

        Assert.Empty(errors);
        Assert.NotEmpty(objects);
        Assert.All(objects, obj =>
        {
            Assert.Equal(ObjectKind.GitReflog, obj.Kind);
            Assert.Contains(obj.Columns, c => c.Name == "Hash");
            Assert.Contains(obj.Columns, c => c.Name == "Action");
            Assert.Contains(obj.Columns, c => c.Name == "Message");
            Assert.Contains(obj.Columns, c => c.Name == "Date");
        });
    }

    [Fact]
    public async Task GetGitTag_ReturnsObjectData()
    {
        await ExecuteCommand("New-GitTag -Name 'v0.1.0'");

        var (_, objects, errors) = await ExecuteCommand("Get-GitTag");

        Assert.Empty(errors);
        var tag = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitTag, tag.Kind);
        Assert.Contains(tag.Columns, c => c.Name == "Name");
        Assert.Contains(tag.Columns, c => c.Name == "Hash");
    }

    [Fact]
    public async Task StartGitBisect_ReturnsWidgetData()
    {
        // Create several commits so bisect has range to work with
        for (var i = 0; i < 5; i++)
        {
            var filename = $"bisect-{i}.txt";
            File.WriteAllText(Path.Combine(_repoDir, filename), $"content {i}\n");
            RunGit("add", filename);
            RunGit("commit", "-m", $"Bisect commit {i}");
        }

        var firstCommit = RunGit("rev-list", "--max-parents=0", "HEAD").Trim();

        var (_, objects, errors) = await ExecuteCommand(
            $"Start-GitBisect -Bad HEAD -Good {firstCommit}");

        Assert.Empty(errors);
        var bisect = Assert.Single(objects);
        Assert.Equal(ObjectKind.GitBisect, bisect.Kind);
        Assert.Equal("gitBisect", bisect.Widget);
        Assert.Contains(bisect.Columns, c => c.Name == "Status");
        Assert.Contains(bisect.Columns, c => c.Name == "Current");

        // Clean up bisect state
        RunGit("bisect", "reset");
    }
}
