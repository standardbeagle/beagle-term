using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.GitParsing;

/// <summary>
/// Real git, real paths that git would quote, and the commands whose argument shape git is strict
/// about. In a gated namespace on purpose: the <c>.PowerShell.Git.</c> suites are excluded from
/// the fast gate, and these are pure enough to run there.
/// </summary>
public sealed class GitPathFidelityTests : IDisposable
{
    // A non-ASCII byte, a double quote and a space: every one makes plain porcelain/numstat
    // output C-quote the name (core.quotePath defaults to true).
    // (Windows forbids the quote in a file name; there the non-ASCII byte alone forces quoting.)
    private static readonly string Awkward = OperatingSystem.IsWindows() ? "é q.txt" : "é \"q\".txt";

    private readonly TestTempDir _repoTemp = TestTempDir.Create("git-fidelity");
    private string _repo => _repoTemp.Path;

    public GitPathFidelityTests()
    {
        Git("init", "-q", ".");
    }

    public void Dispose()
    {
        // Loose objects under .git/objects are read-only; Windows refuses those on delete.
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _repoTemp.Dispose();
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("git"))
        {
            WorkingDirectory = _repo, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false" })
            psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "git hung");
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr.Result}");
        return stdout.Result;
    }

    private void Commit(string file, string content, string message)
    {
        File.WriteAllText(Path.Combine(_repo, file), content);
        Git("add", "--", file);
        Git("commit", "-q", "-m", message);
    }

    [Fact]
    public async Task Status_ReportsAQuotableName_Verbatim()
    {
        Commit("base.txt", "x", "base");
        File.WriteAllText(Path.Combine(_repo, Awkward), "new");
        Commit("tracked.txt", "1", "tracked");
        File.WriteAllText(Path.Combine(_repo, "tracked.txt"), "2");

        var status = await new GitStatusService().GetStatus(_repo);

        Assert.Equal([Awkward], status.Untracked.Select(f => f.Path));
        Assert.Equal(["tracked.txt"], status.Unstaged.Select(f => f.Path));
    }

    /// <summary>A staged rename: the new and old paths, never <c>R100 new</c> or a tab-joined pair.</summary>
    [Fact]
    public async Task Status_ReportsARename_WithBothPaths()
    {
        Commit("old.txt", string.Join('\n', Enumerable.Range(0, 50)), "base");
        Git("mv", "old.txt", Awkward);

        var status = await new GitStatusService().GetStatus(_repo);

        var renamed = Assert.Single(status.Staged);
        Assert.Equal(GitFileState.Renamed, renamed.State);
        Assert.Equal(Awkward, renamed.Path);
        Assert.Equal("old.txt", renamed.OldPath);
    }

    [Fact]
    public async Task CommitDetail_ReportsQuotableAndRenamedPaths_Verbatim()
    {
        Commit("old.txt", string.Join('\n', Enumerable.Range(0, 50)), "base");
        Git("mv", "old.txt", Awkward);
        File.WriteAllText(Path.Combine(_repo, "plain.txt"), "a\nb\n");
        Git("add", "--", "plain.txt");
        Git("commit", "-q", "-m", "rename");
        var head = Git("rev-parse", "HEAD").Trim();

        var (commit, stats) = await new GitDagService().GetCommitDetail(_repo, head);

        Assert.NotNull(commit);
        var renamed = Assert.Single(stats, s => s.OldPath is not null);
        Assert.Equal(Awkward, renamed.Path);
        Assert.Equal("old.txt", renamed.OldPath);
        var plain = Assert.Single(stats, s => s.Path == "plain.txt");
        Assert.Equal(2, plain.Insertions);
    }

    /// <summary>
    /// Marking a named revision. The service sent <c>git bisect good -- &lt;rev&gt;</c>; bisect's
    /// terms take revisions only, and git refused the mark.
    /// </summary>
    [Fact]
    public async Task Bisect_MarksANamedRevision()
    {
        for (var i = 0; i < 4; i++) Commit("f.txt", i.ToString(System.Globalization.CultureInfo.InvariantCulture), $"c{i}");
        var service = new GitBisectService();
        var start = await service.StartBisect(_repo, "HEAD", "HEAD~3");
        Assert.Equal(0, start.ExitCode);

        var good = await service.BisectGood(_repo, "HEAD~2");
        var bad = await service.BisectBad(_repo, "HEAD~1");

        Assert.True(good.ExitCode == 0, good.Stderr);
        Assert.True(bad.ExitCode == 0, bad.Stderr);
        await service.BisectReset(_repo);
    }

    [Fact]
    public async Task Bisect_RefusesAnOptionShapedRevision()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => new GitBisectService().BisectSkip(_repo, "--force"));
    }
}
