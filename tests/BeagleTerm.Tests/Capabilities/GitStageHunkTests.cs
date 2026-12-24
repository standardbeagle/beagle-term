using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Capabilities;

/// <summary>
/// <c>StageHunk</c> pipes a patch into <c>git apply --cached</c> through the same runner as every
/// other git call (environment, timeout, output cap). It had its own Process code, which skipped
/// all three.
/// </summary>
public sealed class GitStageHunkTests : IDisposable
{
    private readonly TestTempDir _repoTmp = TestTempDir.Create("hunk");
    private string _repo => _repoTmp.Path;

    public GitStageHunkTests()
    {
        Git("init", "-q");
        Git("config", "user.email", "t@example.com");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "one\ntwo\n");
        Git("add", ".");
        Git("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            _repoTmp.Dispose();
        }
        catch { /* temp */ }
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git")) { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "git did not finish");
        return o;
    }

    [Fact]
    public async Task StageHunk_AppliesThePatchToTheIndex()
    {
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "one\nTWO\n");
        var patch = Git("diff");
        Assert.Empty(Git("diff", "--cached"));

        var result = await new GitStatusService().StageHunk(_repo, patch).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("+TWO", Git("diff", "--cached"));
    }

    [Fact]
    public async Task StageHunk_ThatDoesNotApply_ReportsGitsError()
    {
        var patch = "diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1,2 +1,2 @@\n-nope\n+yes\n two\n";

        var result = await new GitStatusService().StageHunk(_repo, patch).WaitAsync(TestTimeouts.Hang);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("patch", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Git("diff", "--cached"));
    }
}
