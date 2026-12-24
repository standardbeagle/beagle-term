using System.Diagnostics;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// The preview against real repositories: it says what a rebase would do, and the repository, its index and the
/// user's files are the same bytes afterwards.
/// </summary>
public sealed class GitHistoryPreviewServiceTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("history-preview");
    private string Repo => Path.Combine(_temp.Path, "repo");

    public void Dispose()
    {
        // git writes loose objects read-only; Windows refuses those on delete.
        foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        _temp.Dispose();
    }

    [SkippableTheory]
    [InlineData("2.38")]
    [InlineData("2.45")]
    [InlineData("2.49")]
    public async Task CleanBranch_ShowsTheResultARealRebaseGives(string replayAs)
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Edit shared", ("shared.txt", Lines(20, (18, "feature"))));
        OnMain("Upstream", ("shared.txt", Lines(20, (2, "main"))));

        var preview = await Preview(replayAs: replayAs);

        Assert.Null(preview.Refusal);
        Assert.Equal(["Add a", "Edit shared"], preview.Rows.Select(r => r.Subject));
        Assert.All(preview.Rows, r => Assert.Equal(HistoryRowOutcome.Replayed, r.Outcome));
        Assert.Equal(1, preview.NewOnBase);
        // Only main's change is new on disk after the rebase.
        Assert.Equal([new HistoryPreviewFile("M", "shared.txt")], preview.Files);

        var before = Git("rev-parse", "HEAD");
        Git("rebase", "main");
        Assert.Equal(["shared.txt"], Git("diff", "--name-only", before, "HEAD").Split('\n'));
    }

    [SkippableTheory]
    [InlineData("2.38")]
    [InlineData("2.45")]
    [InlineData("2.49")]
    public async Task Conflict_IsNamedOnce_AndWhatFollowsIsOpen(string replayAs)
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Edit shared", ("shared.txt", Lines(20, (2, "feature"))));
        Commit("Add b", ("b.txt", "b\n"));
        OnMain("Upstream", ("shared.txt", Lines(20, (2, "main"))));

        var preview = await Preview(replayAs: replayAs);

        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Conflict, HistoryRowOutcome.Unknown],
            preview.Rows.Select(r => r.Outcome));
        Assert.Equal(["shared.txt"], preview.Rows[1].ConflictFiles);
        Assert.Null(preview.Files);
    }

    [SkippableFact]
    public async Task ChangeAlreadyOnTheBase_IsLeftOut_AndAnEmptyCommitIsKept()
    {
        StartFeature();
        Commit("Same change", ("a.txt", "a\n"));
        Git("commit", "-q", "--allow-empty", "-m", "Empty on purpose");
        Commit("Add b", ("b.txt", "b\n"));
        OnMain("Picked already", ("a.txt", "a\n"));

        var preview = await Preview();

        Assert.Equal([HistoryRowOutcome.AlreadyThere, HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed],
            preview.Rows.Select(r => r.Outcome));
    }

    [SkippableFact]
    public async Task APickedCommitTheBaseEditedAgain_IsNotAConflict_AsInARealRebase()
    {
        StartFeature();
        Commit("Same change", ("shared.txt", Lines(20, (2, "picked"))));
        Commit("Add b", ("b.txt", "b\n"));
        OnMain("Picked already", ("shared.txt", Lines(20, (2, "picked"))));
        OnMain("Edited again", ("shared.txt", Lines(20, (2, "picked, then edited"))));

        var preview = await Preview();

        Assert.Equal([HistoryRowOutcome.AlreadyThere, HistoryRowOutcome.Replayed], preview.Rows.Select(r => r.Outcome));
        Git("rebase", "main");
        Assert.Equal("Add b", Git("log", "--format=%s", "main..HEAD"));
    }

    [SkippableFact]
    public async Task ChangesNothing_NotEvenTheIndexOrTheObjectStore()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        OnMain("Upstream", ("b.txt", "b\n"));
        Write("a.txt", "edited\n");
        Write("staged.txt", "staged\n");
        Git("add", "staged.txt");
        Write("new.txt", "untracked\n");
        // A stale stat entry is what makes a plain `git status` rewrite the index.
        File.SetLastWriteTimeUtc(Path.Combine(Repo, "shared.txt"), DateTime.UtcNow.AddDays(-3));
        var before = Snapshot();

        var preview = await Preview();

        Assert.Null(preview.Refusal);
        Assert.Equal((2, 1), (preview.ChangedFiles, preview.UntrackedFiles));
        Assert.Equal(before, Snapshot());
    }

    [SkippableFact]
    public async Task NothingNewOnTheBase_KeepsEveryCommit()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));

        var preview = await Preview();

        Assert.Equal(HistoryRowOutcome.Same, Assert.Single(preview.Rows).Outcome);
        Assert.Equal([], preview.Files);
    }

    [SkippableFact]
    public async Task Rows_SayWhichBranchesPointAtThem_AndWhichAreOnARemote()
    {
        StartFeature();
        Commit("Shared already", ("a.txt", "a\n"));
        Git("branch", "part-one");
        Git("update-ref", "refs/remotes/origin/feature", "HEAD");
        Commit("Mine", ("b.txt", "b\n"));

        var preview = await Preview();

        Assert.Equal([true, false], preview.Rows.Select(r => r.OnRemote));
        Assert.Equal(["part-one"], preview.Rows[0].Branches);
        Assert.Empty(preview.Rows[1].Branches);
    }

    [SkippableFact]
    public async Task ARangeWithAMerge_IsRefusedWithItsCount()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        OnMain("Upstream", ("b.txt", "b\n"));
        Git("merge", "-q", "--no-edit", "main");
        OnMain("More", ("c.txt", "c\n"));

        var preview = await Preview();

        Assert.Equal(HistoryPreviewRefusal.MergeCommits, preview.Refusal);
        Assert.Equal(1, preview.MergeCount);
    }

    [SkippableFact]
    public async Task DuringARebase_IsRefused()
    {
        StartFeature();
        Commit("Edit shared", ("shared.txt", Lines(20, (2, "feature"))));
        OnMain("Upstream", ("shared.txt", Lines(20, (2, "main"))));
        Assert.NotEqual(0, Run("rebase", "main").Code);

        Assert.Equal(HistoryPreviewRefusal.InProgress, (await Preview()).Refusal);
    }

    [SkippableTheory]
    [InlineData("no-such-branch")]
    [InlineData("--output=owned.txt")]
    public async Task ABaseThatIsNotACommit_IsRefused_AndNeverReadAsAnOption(string onto)
    {
        StartFeature();

        Assert.Equal(HistoryPreviewRefusal.UnknownBase, (await Preview(onto)).Refusal);
        Assert.False(File.Exists(Path.Combine(Repo, "owned.txt")));
    }

    [SkippableFact]
    public async Task UnrelatedHistory_IsRefused()
    {
        StartFeature();
        Git("checkout", "-q", "--orphan", "island");
        Git("commit", "-q", "-m", "Island");

        Assert.Equal(HistoryPreviewRefusal.NothingInCommon, (await Preview()).Refusal);
    }

    [SkippableFact]
    public async Task WithoutABase_UsesMain()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));

        Assert.Equal("main", (await Preview(onto: null)).Onto);
    }

    /// <summary>Needs neither a repository nor a git that is old: it must hold on every machine.</summary>
    [Fact]
    public async Task AGitThatCannotMergeOffToTheSide_IsRefused()
    {
        var preview = await new GitHistoryPreviewService { AnswerAs = new Version(2, 37) }.PreviewAsync(_temp.Path, "main");

        Assert.Equal(HistoryPreviewRefusal.GitTooOld, preview.Refusal);
    }

    [Theory]
    [InlineData("git version 2.38.1", 2, 38)]
    [InlineData("git version 2.51.0.windows.1", 2, 51)]
    [InlineData("git version 2.39.5 (Apple Git-154)", 2, 39)]
    public void Version_IsReadFromWhatEachPlatformPrints(string text, int major, int minor) =>
        Assert.Equal(new Version(major, minor), GitHistoryPreviewService.ParseVersion(text));

    private Task<HistoryPreview> Preview(string? onto = "main", string? replayAs = null)
    {
        // A way of replaying the installed git cannot do is that git's own to run, not this machine's.
        var git = replayAs is null ? null : Version.Parse(replayAs);
        return new GitHistoryPreviewService { AnswerAs = git > InstalledGit.Version ? InstalledGit.Version : git }.PreviewAsync(Repo, onto);
    }

    [SkippableFact]
    public async Task AFileNameWithSpacesAndLetters_IsNamedAsItIs()
    {
        StartFeature();
        Commit("Ours", ("größe von a.txt", "feature\n"));
        OnMain("Theirs", ("größe von a.txt", "main\n"));

        Assert.Equal(["größe von a.txt"], (await Preview()).Rows[0].ConflictFiles);
    }

    private void StartFeature()
    {
        InstalledGit.SkipUnlessItPreviews();
        Directory.CreateDirectory(Repo);
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
        Commit("Base", ("shared.txt", Lines(20)));
        Git("checkout", "-q", "-b", "feature");
    }

    private void OnMain(string subject, params (string Path, string Text)[] files)
    {
        Git("checkout", "-q", "main");
        Commit(subject, files);
        Git("checkout", "-q", "feature");
    }

    private void Commit(string subject, params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files)
        {
            Write(path, text);
            Git("add", "--", path);
        }
        Git("commit", "-q", "-m", subject);
    }

    private void Write(string path, string text) => File.WriteAllText(Path.Combine(Repo, path), text);

    private static string Lines(int count, params (int Line, string Text)[] edits) =>
        string.Concat(Enumerable.Range(1, count).Select(i =>
            (edits.FirstOrDefault(e => e.Line == i).Text ?? $"line {i}") + "\n"));

    /// <summary>Every file of the repository and the working folder, by content.</summary>
    private string Snapshot() => string.Join('\n', Directory
        .EnumerateFiles(Repo, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(f => $"{Path.GetRelativePath(Repo, f)} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}"));

    private string Git(params string[] args)
    {
        var (code, output) = Run(args);
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
        return output.Trim();
    }

    private (int Code, string Output) Run(params string[] args)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_temp.Path, "no-config");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_EDITOR"] = "true";
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(TestTimeouts.Hang);
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
