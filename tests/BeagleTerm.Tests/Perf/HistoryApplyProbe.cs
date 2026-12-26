using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What Apply costs when files change, beside <c>git rebase</c> of the same branch: the whole of it, the part during which
/// git's <c>index.lock</c> is held, and taking it back after a crash. Reported, never asserted.
/// </summary>
[Trait("Category", "Perf")]
public sealed class HistoryApplyProbe(ITestOutputHelper output)
{
    private sealed class Killed : Exception;

    [SkippableTheory]
    [InlineData(5, 100)]
    [InlineData(5, 1000)]
    [InlineData(5, 5000)]
    [InlineData(50, 100)]
    [InlineData(50, 1000)]
    public async Task ApplyThatChangesFiles(int commits, int files)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Apply that changes files is built for Linux first");
        const int rounds = 3;
        var (preview, apply, locked, back, git) = (new List<double>(), new List<double>(), new List<double>(), new List<double>(), new List<double>());
        for (var round = 0; round < rounds; round++)
        {
            using var repo = Repo(commits, files);
            var old = repo.Git("rev-parse", "feature");
            var watch = Stopwatch.StartNew();
            var service = new GitHistoryPreviewService();
            var shown = await service.PreviewAsync(repo.Path, "main");
            preview.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Equal((commits, files), (shown.CommitCount, shown.FileCount));

            await Assert.ThrowsAsync<Killed>(() => Apply(repo, service, shown, s => { if (s == "stepped") throw new Killed(); }));
            watch.Restart();
            Assert.Equal(HistoryRecovery.WentBack, (await new GitHistoryFileMove(service).RecoverAsync(repo.Path)).Outcome);
            back.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Empty(repo.Git("status", "--porcelain"));

            double held = 0;
            watch.Restart();
            var applied = await Apply(repo, service, shown, _ => { }, () => held = watch.Elapsed.TotalMilliseconds);
            apply.Add(watch.Elapsed.TotalMilliseconds);
            // From the restore point's own step on; preparing takes the lock a little earlier.
            locked.Add(watch.Elapsed.TotalMilliseconds - held);
            Assert.Null(applied.Refusal);
            Assert.Empty(repo.Git("status", "--porcelain"));

            repo.Git("reset", "-q", "--hard", old);
            watch.Restart();
            repo.Git("rebase", "-q", "main");
            git.Add(watch.Elapsed.TotalMilliseconds);
        }
        var line = $"{commits} commits, {files} files of {files + 1000}: preview {Middle(preview)}, apply {Middle(apply)} (from its first ref on {Middle(locked)}), "
            + $"back after a crash {Middle(back)}, git rebase {Middle(git)} ms (median of {rounds})";
        output.WriteLine(line);
        ProbeReport.Append("history-apply.txt", [line]);
    }

    private static string Middle(List<double> times) => times.Order().ElementAt(times.Count / 2).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);

    private static Task<HistoryApplied> Apply(ScratchRepo repo, GitHistoryPreviewService preview, HistoryPreview shown, Action<string> at, Action? held = null) =>
        new GitHistoryApplyService(preview, files: new GitHistoryFileMove(preview) { After = s => { at(s); return Task.CompletedTask; } })
        {
            WorksHere = true, ChangesFilesHere = true,
            After = (s, _) => { if (s == "held") held?.Invoke(); return Task.CompletedTask; },
        }.ApplyAsync(repo.Path, "main", new HistorySeen(shown.Head!, shown.OntoHash!, 0));

    /// <summary>1000 files that stay, and <paramref name="files"/> that main changed since the branch began.</summary>
    private static ScratchRepo Repo(int commits, int files)
    {
        var repo = new ScratchRepo("history-apply-probe");
        repo.Git("checkout", "-q", "main");
        for (var i = 0; i < files + 1000; i++)
        {
            Directory.CreateDirectory(Path.Combine(repo.Path, $"d{i % 100}"));
            repo.Write($"d{i % 100}/f{i}.txt", Text(i, "old"));
        }
        repo.Git("add", "-A");
        repo.Git("commit", "-q", "-m", "start");
        repo.Git("checkout", "-q", "-B", "feature");
        for (var i = 0; i < commits; i++) repo.Commit($"commit {i}", ($"mine{i}.txt", $"{i}\n"));
        repo.Git("checkout", "-q", "main");
        for (var i = 0; i < files; i++) repo.Write($"d{i % 100}/f{i}.txt", Text(i, "new"));
        repo.Git("commit", "-q", "-a", "-m", "main moved on");
        repo.Git("checkout", "-q", "feature");
        return repo;
    }

    /// <summary>About 4 KB, as a source file has.</summary>
    private static string Text(int i, string what) => string.Concat(Enumerable.Range(0, 100).Select(n => $"{what} {i} line {n} of a file with some text\n"));
}
