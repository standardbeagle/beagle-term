using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// `git rebase` replaces an ignored file without a word when the new history has something at that
/// path, and reports success. These run real git on throwaway repositories: the file must still hold
/// the user's text afterwards, and a rebase that threatens nothing must still run.
/// </summary>
public sealed class GitOverwriteGuardTests : IDisposable
{
    private const string Mine = "MINE\n";
    private readonly TestTempDir _temp = TestTempDir.Create("guard");
    private readonly GitBranchService _git = new();

    public void Dispose()
    {
        // Loose objects under .git/objects are written read-only; Windows refuses those on delete.
        if (Directory.Exists(_temp.Path))
            foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        _temp.Dispose();
    }

    [Fact]
    public async Task TheNewBaseHasTheIgnoredFile_RefusesAndNamesIt()
    {
        var repo = Repository(onMain: r => Commit(r, "secret.env", "theirs"));
        Write(repo, "secret.env", Mine);
        await AssertRefused(repo, "secret.env");
    }

    [Fact]
    public async Task ACommitAddsTheFileAndALaterOneRemovesIt_Refuses()
    {
        var repo = Repository(onTopic: r =>
        {
            Commit(r, "secret.env", "once committed");
            Git(r, "rm", "--quiet", "secret.env");
            Git(r, "commit", "--quiet", "-m", "remove it");
        });
        Write(repo, "secret.env", Mine);
        await AssertRefused(repo, "secret.env");
    }

    [Fact]
    public async Task TheNewBaseHasAFolderWhereTheIgnoredFileIs_Refuses()
    {
        var repo = Repository(onMain: r => Commit(r, "secret.env/inner.txt", "theirs"));
        Write(repo, "secret.env", Mine);
        await AssertRefused(repo, "secret.env");
    }

    [Fact]
    public async Task TheNewBaseHasAFileWhereAFolderHoldsAnIgnoredFile_Refuses()
    {
        var repo = Repository(onMain: r => Commit(r, "out", "theirs"));
        Write(repo, "out/keep.log", Mine);
        await AssertRefused(repo, "out/keep.log");
    }

    [Fact]
    public async Task FromASubfolder_ThePathIsStillFound()
    {
        var repo = Repository(onMain: r => Commit(r, "secret.env", "theirs"), onTopic: r => Commit(r, "sub/a.txt", "a"));
        Write(repo, "secret.env", Mine);
        await AssertRefused(repo, "secret.env", Path.Combine(repo, "sub"));
    }

    [Fact]
    public async Task ANameGitWouldReadAsAPattern_IsTakenLiterally()
    {
        // [ab].log is not tracked while a.log is: read as a pattern, the check would find a.log and pass.
        var repo = Repository(onMain: r => Commit(r, "[ab].log", "theirs"), onTopic: r => Commit(r, "a.log", "tracked"));
        Write(repo, "[ab].log", Mine);
        await AssertRefused(repo, "[ab].log");
    }

    [Fact]
    public async Task PullWithRebase_ChecksWhatItFetched()
    {
        var origin = Repository();
        var clone = Path.Combine(_temp.Path, "clone");
        Git(_temp.Path, "clone", "--quiet", "--branch", "main", origin, clone);
        SetIdentity(clone);
        Commit(clone, "local.txt", "local");
        Git(origin, "checkout", "--quiet", "main");
        Commit(origin, "secret.env", "theirs");
        Write(clone, "secret.env", Mine);
        var before = Git(clone, "rev-parse", "HEAD");

        var result = await _git.Pull(clone, rebase: true);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("secret.env", result.PublicError);
        Assert.Equal(Mine, File.ReadAllText(Path.Combine(clone, "secret.env")));
        Assert.Equal(before, Git(clone, "rev-parse", "HEAD"));

        File.Move(Path.Combine(clone, "secret.env"), Path.Combine(clone, "moved.log"));
        Assert.Equal(0, (await _git.Pull(clone, rebase: true)).ExitCode);
        Assert.Equal(Git(origin, "rev-parse", "main"), Git(clone, "rev-parse", "HEAD~1"));
    }

    [Fact]
    public async Task IgnoredFilesOutOfTheWay_AndFilesTheBranchItselfAdded_DoNotStopARebase()
    {
        var repo = Repository(
            onMain: r => Commit(r, "from-main.txt", "m"),
            onTopic: r => { Commit(r, "src/one.txt", "1"); Commit(r, "src/two.txt", "2"); });
        Write(repo, "secret.env", Mine);
        Write(repo, "src/build.log", Mine);

        var result = await _git.Rebase(repo, "main");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(Mine, File.ReadAllText(Path.Combine(repo, "secret.env")));
        Assert.Equal(Mine, File.ReadAllText(Path.Combine(repo, "src/build.log")));
        Assert.True(File.Exists(Path.Combine(repo, "from-main.txt")));
        Assert.Equal(Git(repo, "rev-parse", "main"), Git(repo, "merge-base", "main", "HEAD"));
    }

    [Theory]
    [InlineData("no-such-branch")]
    [InlineData("--exec=touch ran")]
    public async Task ANewBaseThatIsNotACommit_StartsNothing(string onto)
    {
        var repo = Repository();
        var result = await _git.Rebase(repo, onto);
        Assert.NotEqual(0, result.ExitCode);
        Assert.NotNull(result.PublicError);
        Assert.False(File.Exists(Path.Combine(repo, "ran")));
    }

    private async Task AssertRefused(string repo, string file, string? cwd = null)
    {
        var before = Git(repo, "rev-parse", "HEAD");

        var result = await _git.Rebase(cwd ?? repo, "main");

        Assert.Equal(Mine, File.ReadAllText(Path.Combine(repo, file)));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(file, result.PublicError);
        Assert.Equal(before, Git(repo, "rev-parse", "HEAD"));
        Assert.Equal("refs/heads/topic", Git(repo, "symbolic-ref", "HEAD"));
    }

    /// <summary>main and topic part ways after one commit that ignores secret.env and *.log; topic is checked out.</summary>
    private string Repository(Action<string>? onMain = null, Action<string>? onTopic = null)
    {
        var repo = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        Git(repo, "init", "--quiet", "--initial-branch=main");
        SetIdentity(repo);
        Commit(repo, ".gitignore", "secret.env\n*.log\n");
        Git(repo, "checkout", "--quiet", "-b", "topic");
        Commit(repo, "topic.txt", "topic");
        onTopic?.Invoke(repo);
        Git(repo, "checkout", "--quiet", "main");
        onMain?.Invoke(repo);
        Git(repo, "checkout", "--quiet", "topic");
        return repo;
    }

    /// <summary>The rebase under test makes commits too, and a build host may have no identity of its own.</summary>
    private static void SetIdentity(string repo)
    {
        Git(repo, "config", "user.email", "t@example.com");
        Git(repo, "config", "user.name", "t");
    }

    private static void Write(string repo, string path, string text)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static void Commit(string repo, string path, string text)
    {
        Write(repo, path, text);
        Git(repo, "add", "--force", "--", ":(literal)" + path);
        Git(repo, "commit", "--quiet", "-m", "add " + path);
    }

    private static string Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"))
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        // Read both streams concurrently: an unread redirected pipe can fill and stall git.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TestTimeouts.Hang))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new TimeoutException($"git {string.Join(' ', arguments)} did not exit");
        }
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} exited {process.ExitCode}: {stderr.Result}");
        return stdout.Result.Trim();
    }
}
