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
    private string _repo = "repo";
    private string Repo => Path.Combine(_temp.Path, _repo);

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

    [SkippableTheory]
    [InlineData("2.38")]
    [InlineData("2.45")]
    [InlineData("2.49")]
    public async Task AChangedFile_GoesIntoAnOlderCommit_AndNothingInTheRepositoryChanges(string replayAs)
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Add b", ("b.txt", "b\n"));
        Write("a.txt", "a, fixed\n");
        Write("new.txt", "new\n");
        Write("other.txt", "stays\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();
        var before = Snapshot();

        var preview = await Preview(replayAs: replayAs, plan: Into(commits, ("a.txt", commits[0]), ("new.txt", commits[0])));

        Assert.Equal(before, Snapshot());
        Assert.Null(preview.Refusal);
        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed], preview.Rows.Select(r => r.Outcome));
        // What is on disk is what the branch then has.
        Assert.Equal([], preview.Files);
        Assert.NotNull(preview.Uncommitted);
        Assert.Equal([new("M", "a.txt", commits[0]), new("?", "new.txt", commits[0]), new HistoryOpenFile("?", "other.txt")], preview.OpenFiles);
    }

    [SkippableFact]
    public async Task AChangedFile_ThatIsSavedAgain_IsAnotherResult()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Write("a.txt", "one\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();
        var plan = Into(commits, ("a.txt", commits[0]));

        var first = (await Preview(plan: plan)).Uncommitted;
        var again = (await Preview(plan: plan)).Uncommitted;
        Write("a.txt", "two\n");

        Assert.Equal(first, again);
        Assert.NotEqual(first, (await Preview(plan: plan)).Uncommitted);
    }

    [SkippableFact]
    public async Task ChosenChanges_CountOnlyForTheTextTheyWereChosenFrom()
    {
        StartFeature();
        Commit("Add a", ("a.txt", Lines(20)), ("b.txt", "b\n"));
        Commit("Add c", ("c.txt", "c\n"));
        var mine = Lines(20, (3, "chosen"), (15, "rest"));
        Write("a.txt", mine);
        Write("b.txt", "b2\n");
        // The preview's own index must leave nothing in the repository.
        Git("config", "core.splitIndex", "true");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();
        var changes = await new GitHistoryPreviewService().OpenChangesAsync(Repo, "a.txt");
        var plan = Into(commits) with { Uncommitted = [new("b.txt", commits[0])], Chosen = [new("a.txt", commits[0], [0], changes.Diff!)] };
        // A session server from before there were chosen changes reads only this, and must not take the whole file.
        Assert.DoesNotContain("a.txt", System.Text.Json.JsonSerializer.Serialize(plan.Uncommitted));
        var before = Snapshot();

        var preview = await Preview(plan: plan);

        Assert.Equal(before, Snapshot());
        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed], preview.Rows.Select(r => r.Outcome));
        // Both files are in the text the user has, so Apply changes none.
        Assert.Equal(0, preview.FileCount);
        var file = preview.OpenFiles.Single(f => f.Path == "a.txt");
        Assert.Equal((commits[0], null, changes.Diff), (file.Into, file.Problem, file.Diff));
        Assert.Equal([0], file.Parts);

        // The same lines are still there, but the places could mean others.
        Write("a.txt", "new\n" + mine);
        var saved = await Preview(plan: plan);
        Assert.Equal((commits[0], HistoryOpenProblem.SavedAgain), saved.OpenFiles.Where(f => f.Path == "a.txt").Select(f => (f.Into, f.Problem)).Single());
        Assert.NotEqual(preview.Uncommitted, saved.Uncommitted);
        Assert.Equal((await Preview(plan: Into(commits, ("b.txt", commits[0])))).Uncommitted, saved.Uncommitted);

        Write("a.txt", mine);
        Assert.Equal(preview.Uncommitted, (await Preview(plan: plan)).Uncommitted);
        // A place that is not there, and a file that now goes.
        var wrong = plan with { Uncommitted = [], Chosen = [new("a.txt", commits[0], [2], changes.Diff!)] };
        Assert.Equal(HistoryOpenProblem.SavedAgain, (await Preview(plan: wrong)).OpenFiles.Single(f => f.Path == "a.txt").Problem);
        File.Delete(Path.Combine(Repo, "a.txt"));
        Assert.Equal(HistoryOpenProblem.SavedAgain, (await Preview(plan: plan)).OpenFiles.Single(f => f.Path == "a.txt").Problem);
    }

    [SkippableFact]
    public async Task OnlyAFileThatWasChanged_HasChangesToChooseFrom()
    {
        StartFeature();
        Commit("Add", ("a.txt", "a\n"), ("gone.txt", "x\n"), ("half.txt", "1\n"));
        Write("a.txt", "a2\n");
        Write("new.txt", "new\n");
        Write("half.txt", "2\n");
        Git("add", "half.txt");
        Write("half.txt", "3\n");
        File.Delete(Path.Combine(Repo, "gone.txt"));
        var before = Snapshot();
        async Task<string?> Refusal(string path) => (await new GitHistoryPreviewService().OpenChangesAsync(Repo, path)).Refusal;

        Assert.Null(await Refusal("a.txt"));
        foreach (var path in new[] { "new.txt", "gone.txt", "half.txt", "other.txt", "../a.txt" })
            Assert.Equal(HistoryPreviewRefusal.CannotSplit, await Refusal(path));
        Assert.Equal(before, Snapshot());
    }

    [SkippableFact]
    public async Task AChangedFile_ThatDoesNotFitTheOlderCommit_IsAConflictThere_AndTheAnswerSettlesIt()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "one\n"));
        Commit("Edit a", ("a.txt", "two\n"));
        Write("a.txt", "three\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();
        var plan = Into(commits, ("a.txt", commits[0]));

        var preview = await Preview(plan: plan);

        Assert.Equal([HistoryRowOutcome.Conflict, HistoryRowOutcome.Unknown], preview.Rows.Select(r => r.Outcome));
        Assert.Equal(["a.txt"], preview.Rows[0].ConflictFiles);
        var question = Assert.Single(preview.Rows[0].Questions);
        var answered = await Preview(plan: plan with { Answers = [Answer(question, "commit")] });
        Assert.NotEqual(HistoryRowOutcome.Conflict, answered.Rows[0].Outcome);
        Assert.Single(answered.Rows[0].Answered);
    }

    [SkippableFact]
    public async Task ChangedFiles_InTwoCommits_AndWithNewCommitsOnTheBase()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Add b", ("b.txt", "b\n"));
        OnMain("Upstream", ("shared.txt", Lines(20, (2, "main"))));
        Write("a.txt", "a2\n");
        Write("shared.txt", Lines(20, (18, "mine")));
        File.Delete(Path.Combine(Repo, "b.txt"));
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();

        var preview = await Preview(plan: Into(commits, ("a.txt", commits[1]), ("shared.txt", commits[0]), ("b.txt", commits[1])));

        // Only main's change is not on disk yet, also in the file the user changed too.
        Assert.Equal([new HistoryPreviewFile("M", "shared.txt")], preview.Files);
        Assert.Equal(["D b.txt", "M a.txt", "M shared.txt"],
            preview.OpenFiles.Select(f => $"{f.Status} {f.Path}").Order(StringComparer.Ordinal));
    }

    [SkippableFact]
    public async Task AFileStagedInPart_IsNotTaken_AndADroppedCommitTakesNone()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Add b", ("b.txt", "b\n"));
        Write("a.txt", "staged\n");
        Git("add", "a.txt");
        Write("a.txt", "later\n");
        Write("new.txt", "new\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();

        var part = await Preview(plan: Into(commits, ("a.txt", commits[0])));
        var dropped = await Preview(plan: new HistoryPlan([[commits[0]]], [commits[1]], Uncommitted: [new("new.txt", commits[1])]));

        Assert.Null(part.Uncommitted);
        Assert.Equal(new HistoryOpenFile("M", "a.txt", null, HistoryOpenProblem.StagedInPart), part.OpenFiles.Single(f => f.Path == "a.txt"));
        Assert.Null(dropped.Uncommitted);
        Assert.Equal([new HistoryPreviewFile("D", "b.txt")], dropped.Files);
    }

    [SkippableFact]
    public async Task WhatGitCannotPutIn_IsNamed_AndTheRestIsStillWorkedOut()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Add folder", ("folder.txt", "f\n"), ("n.txt", "n\n"));
        Git("config", "filter.bad.clean", "false");
        Git("config", "filter.bad.required", "true");
        Write(".git/info/attributes", "bad.txt filter=bad\n");
        Write("a.txt", "fixed\n");
        Write("bad.txt", "x\n");
        Git("init", "-q", "nested");
        File.Delete(Path.Combine(Repo, "folder.txt"));
        Directory.CreateDirectory(Path.Combine(Repo, "folder.txt"));
        Write("folder.txt/in.txt", "in\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();

        var preview = await Preview(plan: Into(commits, ("a.txt", commits[0]), ("bad.txt", commits[0]), ("nested/", commits[0]),
            ("folder.txt", commits[0]), ("folder.txt/in.txt", commits[0])));

        Assert.Null(preview.Refusal);
        Git("add", "a.txt");
        Assert.Equal(Git("write-tree").Trim(), preview.Uncommitted);
        string? Why(string path) => preview.OpenFiles.Single(f => f.Path == path).Problem;
        Assert.Equal(
            (null, HistoryOpenProblem.Unreadable, HistoryOpenProblem.Submodule, HistoryOpenProblem.FileAndFolder, HistoryOpenProblem.FileAndFolder),
            (Why("a.txt"), Why("bad.txt"), Why("nested/"), Why("folder.txt"), Why("folder.txt/in.txt")));
        Assert.Null(preview.OpenFiles.Single(f => f.Path == "bad.txt").Into);
    }

    [SkippableFact]
    public async Task AFileThatGitForgot_GoesInAsDeleted_AlsoWhenItIsStillOnDisk()
    {
        StartFeature();
        Commit("Add a", ("a.txt", "a\n"));
        Commit("Add key", ("key.env", "old\n"));
        Write(".git/info/exclude", "key.env\n");
        Git("rm", "-q", "--cached", "key.env");
        Write("key.env", "not for a commit\n");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();

        var preview = await Preview(plan: Into(commits, ("key.env", commits[1])));

        Assert.Equal(Git("write-tree").Trim(), preview.Uncommitted);
        Assert.Equal("not for a commit\n", File.ReadAllText(Path.Combine(Repo, "key.env")));
    }

    [SkippableFact]
    public async Task FromAFolderBelow_ItIsTheFileThatWasChosen_NotOneOfThatNameThere()
    {
        StartFeature();
        Directory.CreateDirectory(Path.Combine(Repo, "below"));
        Commit("Add both", ("a.txt", "a\n"), ("below/a.txt", "a\n"));
        Commit("Add gone", ("gone.txt", "g\n"));
        Write("a.txt", "top\n");
        Write("below/a.txt", "below\n");
        Git("rm", "-q", "gone.txt");
        var commits = (await Preview()).Steps.Select(s => s[0]).ToArray();
        var draft = new HistoryDraft(1, 1, [new HistoryVersion("Put", Into(commits, ("a.txt", commits[0]), ("gone.txt", commits[1])))]);

        async Task<HistoryPreview> From(string folder) => await new GitHistoryPreviewService().PreviewAsync(folder, "main", draftOf: _ => draft);
        var (top, below) = (await From(Repo), await From(Path.Combine(Repo, "below")));

        Assert.NotNull(top.Uncommitted);
        Assert.Equal(top.Uncommitted, below.Uncommitted);
        Assert.Equal(top.OpenFiles, below.OpenFiles);
    }

    [SkippableFact]
    public async Task AFileOutsideASparseCheckout_CannotGoIn_BecauseGitWouldTakeItOffTheDisk()
    {
        StartFeature();
        foreach (var folder in new[] { "in", "out" }) Directory.CreateDirectory(Path.Combine(Repo, folder));
        Commit("Add both", ("in/a.txt", "a\n"), ("out/a.txt", "a\n"));
        Git("sparse-checkout", "set", "--cone", "in");
        Directory.CreateDirectory(Path.Combine(Repo, "out"));
        Write("in/a.txt", "fixed\n");
        Write("out/new.txt", "new\n");

        var files = (await Preview()).OpenFiles;

        Assert.Equal(HistoryOpenProblem.OutsideSparse, files.Single(f => f.Path == "out/new.txt").Problem);
        // A git before 2.41 cannot tell, and then none goes in.
        if (InstalledGit.Version >= new Version(2, 41)) Assert.Null(files.Single(f => f.Path == "in/a.txt").Problem);
    }

    [SkippableFact]
    public async Task MoreNewFilesThanGitCanList_AreCounted_AndThePreviewIsThere()
    {
        StartFeature();
        Skip.If(OperatingSystem.IsWindows(), "long paths");
        Commit("Add a", ("a.txt", "a\n"));
        Write("a.txt", "fixed\n");
        // A Mac takes 1,024 bytes for a path.
        var deep = Directory.CreateDirectory(Path.Combine([Repo, "new", .. Enumerable.Repeat(new string('d', 200), 3)])).FullName;
        for (var i = 0; i < 12_000; i++) File.WriteAllText(Path.Combine(deep, i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture) + new string('f', 100)), "");

        var preview = await Preview();

        Assert.Null(preview.Refusal);
        Assert.Equal((1, 1), (preview.ChangedFiles, preview.UntrackedFiles));
        Assert.Equal(["a.txt"], preview.OpenFiles.Select(f => f.Path));
    }

    /// <summary>Three commits; the second changes two places of a file and adds one. Returns them, oldest first.</summary>
    private async Task<string[]> TwoThingsInOneCommit()
    {
        StartFeature();
        Commit("First", ("first.txt", "1\n"));
        Commit("Two things", ("shared.txt", Lines(20, (3, "early"), (17, "late"))), ("new.txt", "n\n"));
        Commit("Last", ("last.txt", "l\n"));
        return [.. (await Preview()).Steps.Select(s => s[0])];
    }

    /// <summary>The steps in the notation of the plan tests, where 2 is the commit that is split and 2/1 its first piece.</summary>
    private static HistoryPlan Split(string[] commits, string steps, string dropped, HistoryChoice[] first)
    {
        string Name(string n) => commits[n[0] - '1'] + n[1..];
        return new([.. steps.Split(' ').Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(Name)])],
            [.. dropped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Name)], Splits: [new(commits[1], [first])]);
    }

    [SkippableTheory]
    [InlineData("1 2/1 2/2 3", null)]
    [InlineData("1 2/2 2/1 3", null)]
    [InlineData("2/2 1+2/1 3", null)]
    [InlineData("1 2/2 3+2/1", null)]
    [InlineData("1 2/2 3+2/1", "2.38")]
    [InlineData("1 2/2 3+2/1", "2.45")]
    public async Task ASplitCommit_WhereverItsPiecesGo_EndsWithTheSameFiles_AndChangesNothingInTheRepository(string steps, string? replayAs)
    {
        var commits = await TwoThingsInOneCommit();
        var before = Snapshot();

        var preview = await Preview(replayAs: replayAs, plan: Split(commits, steps, "", [new("shared.txt", [1])]));

        Assert.Null(preview.Refusal);
        Assert.Empty(preview.Files);
        Assert.Equal([commits[0], commits[1] + "/1", commits[1] + "/2", commits[2]], preview.Rows.Select(r => r.Hash));
        Assert.DoesNotContain(preview.Rows, r => r.Outcome is HistoryRowOutcome.Conflict or HistoryRowOutcome.Unknown);
        Assert.Equal(["Two things", "Two things"], preview.Rows.Skip(1).Take(2).Select(r => r.Subject));
        Assert.Equal(before, Snapshot());
    }

    [SkippableFact]
    public async Task APieceThatIsDropped_TakesOnlyItsOwnChangesAlong()
    {
        var commits = await TwoThingsInOneCommit();
        var plan = Split(commits, "1 2/2 3", "2/1", [new("new.txt"), new("shared.txt", [0])]);
        var trees = new List<string>();

        await new GitHistoryPreviewService().PreviewAsync(Repo, "main", _ => new HistoryDraft(1, 1, [new("edit", plan)]), (_, result) =>
        {
            trees.Add(Run(result.Objects, ["show", result.Commits[^1].Tree + ":shared.txt"]).Output);
            trees.Add(Run(result.Objects, ["ls-tree", "--name-only", result.Commits[^1].Tree]).Output);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(Lines(20, (17, "late")), trees[0]);
        Assert.DoesNotContain("new.txt", trees[1]);
        Assert.Contains("last.txt", trees[1]);
    }

    /// <summary>git apply leaves out what is outside the folder it runs in, and says nothing.</summary>
    [SkippableFact]
    public async Task ASplit_IsTheSame_FromAFolderBelow()
    {
        var commits = await TwoThingsInOneCommit();
        var plan = Split(commits, "1 2/2 3", "2/1", [new("new.txt"), new("shared.txt", [0])]);
        Directory.CreateDirectory(Path.Combine(Repo, "below"));

        var below = await new GitHistoryPreviewService().PreviewAsync(Path.Combine(Repo, "below"), "main", draftOf: _ => new HistoryDraft(7, 1, [new("edit", plan)]));

        Assert.Null(below.Refusal);
        Assert.Equal(["new.txt", "shared.txt"], below.Files!.Select(f => f.Path));
        Assert.Equal((await Preview(plan: plan)).Files, below.Files);
    }

    [SkippableFact]
    public async Task ASplit_LeavesNothingInTheRepository_AndRunsNoHook()
    {
        var commits = await TwoThingsInOneCommit();
        Run("config", "core.splitIndex", "true");
        var hooks = Directory.CreateDirectory(Path.Combine(Repo, ".git", "hooks")).FullName;
        var hook = Path.Combine(hooks, "post-index-change");
        File.WriteAllText(hook, "#!/bin/sh\necho ran >> \"$(git rev-parse --absolute-git-dir)/heard\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string[] There() => [.. Directory.GetFileSystemEntries(Path.Combine(Repo, ".git")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];
        var before = There();

        Assert.Null((await Preview(plan: Split(commits, "1 2/1 2/2 3", "", [new("new.txt")]))).Refusal);

        Assert.Equal(before, There());
    }

    [SkippableTheory]
    [InlineData("other.txt", 0)]
    [InlineData("shared.txt", 2)]
    [InlineData("new.txt", 0)]
    // Nothing is left for the rest.
    [InlineData("*", 0)]
    public async Task AChoiceThatDoesNotFitTheCommit_IsRefused_AndTheDraftStays(string path, int part)
    {
        var commits = await TwoThingsInOneCommit();
        HistoryChoice[] piece = path == "*" ? [new("new.txt"), new("shared.txt")] : [new(path, [part])];

        var preview = await Preview(plan: Split(commits, "1 2/1 2/2 3", "", piece));

        Assert.Equal(HistoryPreviewRefusal.CannotSplit, preview.Refusal);
        Assert.Equal(7, preview.Draft!.Version);
    }

    [SkippableFact]
    public async Task ABranchOnASplitCommit_IsOnItsLastPiece_AndKeepsAllOfIt()
    {
        var commits = await TwoThingsInOneCommit();
        Git("branch", "below", commits[1]);

        var preview = await Preview(plan: Split(commits, "1 2/1 2/2 3", "", [new("shared.txt", [1])]));

        Assert.Equal([[], [], ["below"], []], preview.Rows.Select(r => r.Branches));
        var branch = Assert.Single(preview.Stack!);
        Assert.Equal((commits[1], commits[1] + "/2", true), (branch.From, branch.At, branch.Moves));
    }

    private static HistoryPlan Into(string[] commits, params (string Path, string Commit)[] files) =>
        new([.. commits.Select(c => (IReadOnlyList<string>)[c])], [], Uncommitted: [.. files.Select(f => new HistoryUncommitted(f.Path, f.Commit))]);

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

    /// <summary>
    /// The whole of what a draft can do, against the rebase git does with the same list: which commits there are
    /// afterwards, and which files on disk differ.
    /// </summary>
    [SkippableTheory]
    [InlineData("b a c d", "")]
    [InlineData("a+c b d", "")]
    [InlineData("a b", "c d")]
    [InlineData("d b+a", "c")]
    [InlineData("a b c+d", "")]
    public async Task AnEditedDraft_GivesTheFilesARealRebaseGives(string steps, string dropped)
    {
        foreach (var onto in new[] { "feature~4", "main" })
        {
            foreach (var replayAs in new[] { "2.38", "2.45", "2.49" })
            {
                _repo = $"repo-{onto.Length}-{replayAs}";
                StartFeature();
                foreach (var name in new[] { "a", "b", "c", "d" })
                    Commit(name, ($"{name}.txt", name + "\n"), ("shared.txt", SharedAfter(name)));
                OnMain("Upstream", ("shared.txt", Lines(20, (1, "main"))), ("main.txt", "main\n"));
                var plan = Plan(steps, dropped);
                var before = Snapshot();

                var preview = await Preview(onto, replayAs, plan);

                Assert.Equal(before, Snapshot());
                Assert.Null(preview.Refusal);
                Assert.Equal(plan.Steps, preview.Steps);
                Assert.DoesNotContain(preview.Rows, r => r.Outcome == HistoryRowOutcome.Conflict);
                var head = Git("rev-parse", "HEAD");
                RealRebase(onto, plan);
                Assert.Equal(plan.Steps.Count, int.Parse(Git("rev-list", "--count", $"{preview.OntoHash}..HEAD")));
                Assert.Equal(Git("diff", "--no-renames", "--name-only", head, "HEAD"), string.Join('\n', preview.Files!.Select(f => f.Path)));
                // On its own base, what is below the first edit is the same commit, not a copy.
                if (onto != "main")
                    foreach (var row in preview.Rows)
                        Assert.Equal(row.Outcome == HistoryRowOutcome.Same, Run("merge-base", "--is-ancestor", row.Hash, "HEAD").Code == 0);
            }
        }
    }

    [SkippableFact]
    public async Task DroppingWhatALaterCommitNeeds_IsAConflictBeforeAnythingHappens()
    {
        StartFeature();
        Commit("a", ("a.txt", "one\n"));
        Commit("b", ("a.txt", "two\n"));
        Commit("c", ("c.txt", "c\n"));

        var preview = await Preview("feature~3", plan: Plan("b c", "a"));

        Assert.Equal([HistoryRowOutcome.Dropped, HistoryRowOutcome.Conflict, HistoryRowOutcome.Unknown], preview.Rows.Select(r => r.Outcome));
        Assert.Equal(["a.txt"], preview.Rows[1].ConflictFiles);
    }

    /// <summary>a, b and c change the same line and d another file; b's own second change goes along untouched.</summary>
    private void SameLine()
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))));
        Commit("b", ("shared.txt", Lines(20, (3, "b"))), ("b.txt", "b\n"));
        Commit("c", ("shared.txt", Lines(20, (3, "c"))));
        Commit("d", ("d.txt", "d\n"));
    }

    [SkippableTheory]
    [InlineData("2.38")]
    [InlineData("2.45")]
    [InlineData("2.49")]
    public async Task SwappingTwoCommitsOnOneLine_AsksOnce_AndKnowsHowTheBranchEnds(string replayAs)
    {
        SameLine();
        var before = Snapshot();

        var preview = await Preview("feature~4", replayAs, Plan("b a c d", ""));

        Assert.Equal(before, Snapshot());
        Assert.Equal([HistoryRowOutcome.Known, HistoryRowOutcome.Conflict, HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed],
            preview.Rows.Select(r => r.Outcome));
        Assert.Empty(preview.Files!);
    }

    /// <summary>The fixup case: c belongs into a, b sits between them. Only what b looks like in the middle is open.</summary>
    [SkippableFact]
    public async Task FoldingAcrossACommitOnTheSameLine_AsksOnce()
    {
        SameLine();

        var preview = await Preview("feature~4", plan: Plan("a+c b d", ""));

        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Known, HistoryRowOutcome.Conflict, HistoryRowOutcome.Replayed],
            preview.Rows.Select(r => r.Outcome));
        Assert.Empty(preview.Files!);
    }

    [SkippableFact]
    public async Task FoldingTwoNeighboursTheOtherWayRound_AsksNothing()
    {
        SameLine();

        var preview = await Preview("feature~4", plan: Plan("b+a c d", ""));

        Assert.All(preview.Rows, r => Assert.Equal(HistoryRowOutcome.Replayed, r.Outcome));
        Assert.Empty(preview.Files!);
    }

    /// <summary>a changes a line that b changes again, here on a newer main: a goes into b, and b's line has to stay.</summary>
    [SkippableTheory]
    [InlineData("line 3")]
    [InlineData("again")]
    public async Task FoldingIntoANewerCommit_KeepsWhatThatOneMadeOfTheLine(string later)
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "changed"))));
        Commit("b", ("shared.txt", Lines(20, (3, later), (17, "b"))));
        Git("checkout", "-q", "main");
        Commit("Upstream", ("main.txt", "m\n"));
        Git("checkout", "-q", "feature");

        var preview = await Preview(plan: Plan("b+a", ""));

        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed], preview.Rows.Select(r => r.Outcome));
        Assert.Equal(["main.txt"], preview.Files!.Select(f => f.Path));
    }

    /// <summary>a, b and c take one line from 0 to 1 to 2 and back: the files at the end are those of the base.</summary>
    [SkippableFact]
    public async Task ACommitAfterAnOpenQuestion_IsNotCalledEmpty_BecauseTheFilesLookLikeBeforeIt()
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "one"))));
        Commit("b", ("shared.txt", Lines(20, (3, "two"))));
        Commit("c", ("shared.txt", Lines(20)));

        var preview = await Preview("feature~3", plan: Plan("b c a", ""));

        Assert.Equal([HistoryRowOutcome.Known, HistoryRowOutcome.Conflict, HistoryRowOutcome.Unknown], preview.Rows.Select(r => r.Outcome));
        Assert.Empty(preview.Files!);
    }

    /// <summary>
    /// b takes a back, so the other way round git merges both without a question and ends elsewhere. That stays git's
    /// result; the first commit git does ask about gets the files the branch has.
    /// </summary>
    [SkippableTheory]
    [InlineData("b a", "c", HistoryRowOutcome.Dropped, 1)]
    [InlineData("b a c", "", HistoryRowOutcome.Known, 0)]
    public async Task WhereGitHasNoQuestion_ItsResultStays(string steps, string dropped, string last, int files)
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "one"))));
        Commit("b", ("shared.txt", Lines(20)));
        Commit("c", ("shared.txt", Lines(20, (3, "five"))));

        var preview = await Preview("feature~3", plan: Plan(steps, dropped));

        Assert.Equal([HistoryRowOutcome.Replayed, HistoryRowOutcome.Empty, last], preview.Rows.Select(r => r.Outcome));
        Assert.Equal(files, preview.Files!.Count);
    }

    /// <summary>
    /// The same answer given to a real rebase makes the same commits, byte for byte: a byte order mark, Windows line
    /// ends, letters outside ASCII and a missing last line end included.
    /// </summary>
    [SkippableTheory]
    [InlineData("2.38", HistoryAnswer.Below)]
    [InlineData("2.38", HistoryAnswer.Written)]
    [InlineData("2.45", HistoryAnswer.Commit)]
    [InlineData("2.45", HistoryAnswer.Written)]
    [InlineData("2.49", HistoryAnswer.Below)]
    [InlineData("2.49", HistoryAnswer.Commit)]
    [InlineData("2.49", HistoryAnswer.Written)]
    public async Task AnAnswer_GivesTheCommitsARealRebaseGivesWithIt(string replayAs, string take)
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))), ("a.txt", "a\n"));
        Commit("b", ("shared.txt", Lines(20, (3, "a"), (15, "b"))));
        OnMain("Upstream", ("shared.txt", Lines(20, (3, "main"))));
        const string written = "\uFEFFé\r\nno end";
        // Both would leave traces in the repository: half of an index, and what the hook writes.
        Git("config", "core.splitIndex", "true");
        var hook = Path.Combine(Repo, ".git", "hooks", "post-index-change");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\necho ran >> \"$(git rev-parse --git-common-dir)/hook-ran\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var before = Snapshot();

        var asked = await Preview("main", replayAs);
        var question = Assert.Single(asked.Rows[0].Questions);
        var (preview, result) = await Answered("main", replayAs, Plan("a b", "") with { Answers = [Answer(question, take, written)] });

        Assert.Equal(before, Snapshot());
        Assert.True(question.CanAnswer);
        Assert.Equal((Git("rev-parse", "main~1:shared.txt"), Git("rev-parse", "main:shared.txt"), Git("rev-parse", "feature~1:shared.txt")),
            (question.Base, question.BelowHash, question.CommitHash));
        // The view tells its marks by this form (history-answers.ts).
        Assert.Matches("(?m)^<<<<<<< [0-9a-f]{40}(:.*)?$", question.Merged);
        Assert.Matches("(?m)^>>>>>>> [0-9a-f]{40}(:.*)?$", question.Merged);
        // Written over the whole file, so b no longer finds its line. The first commit is what is compared then.
        var whole = take != HistoryAnswer.Written;
        Assert.Equal([HistoryRowOutcome.Replayed, whole ? HistoryRowOutcome.Replayed : HistoryRowOutcome.Conflict], preview.Rows.Select(r => r.Outcome));
        Assert.Equal([Answer(question, take)], preview.Rows[0].Answered);
        Assert.Equal(whole, result is not null);

        Assert.NotEqual(0, Run("rebase", "-q", "main").Code);
        File.WriteAllText(Path.Combine(Repo, "shared.txt"),
            take switch { HistoryAnswer.Below => Lines(20, (3, "main")), HistoryAnswer.Commit => Lines(20, (3, "a")), _ => written },
            new System.Text.UTF8Encoding(false));
        Git("add", "shared.txt");
        Assert.Equal(whole ? 0 : 1, Run("-c", "core.editor=true", "rebase", "--continue").Code);
        if (whole)
            Assert.Equal(Git("log", "--reverse", "--format=%T", "main..feature"), string.Join('\n', result!.Commits.Select(c => c.Tree)));
        else
            Assert.Equal(Git("rev-parse", "HEAD:shared.txt"), Assert.Single(preview.Rows[1].Questions).BelowHash);
    }

    [SkippableTheory]
    [InlineData(HistoryAnswer.Below)]
    [InlineData(HistoryAnswer.Commit)]
    public async Task AFileDeletedOnOneSide_IsKeptOrNot(string take)
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))), ("a.txt", "a\n"));
        OnMain("Upstream", ("main.txt", "main\n"));
        Git("checkout", "-q", "main");
        Git("rm", "-q", "shared.txt");
        Git("commit", "-q", "-m", "Gone");
        Git("checkout", "-q", "feature");

        var question = Assert.Single((await Preview()).Rows[0].Questions);
        var (_, result) = await Answered("main", null, Plan("a", "") with { Answers = [Answer(question, take)] });

        Assert.True(question is { CanAnswer: true, Merged: null, BelowHash: null });
        Run("rebase", "-q", "main");
        Git(take == HistoryAnswer.Below ? "rm" : "add", "shared.txt");
        Git("-c", "core.editor=true", "rebase", "--continue");
        Assert.Equal(Git("rev-parse", "feature^{tree}"), Assert.Single(result!.Commits).Tree);
    }

    [SkippableFact]
    public async Task WhatIsNotText_CanOnlyBeTakenWhole()
    {
        StartFeature();
        Commit("base", ("b.bin", "0\0"));
        Commit("a", ("b.bin", "1\0"));
        Commit("b", ("b.bin", "2\0"));
        var plan = Plan("base b", "a");

        var question = Assert.Single((await Preview("feature~3", plan: plan)).Rows[2].Questions);

        Assert.True(question is { CanAnswer: true, Merged: null });
        var (_, result) = await Answered("feature~3", null, plan with { Answers = [Answer(question, HistoryAnswer.Commit)] });
        Assert.Equal(Git("rev-parse", "feature^{tree}"), result!.Commits[^1].Tree);
    }

    /// <summary>Each of the three paths has one side, so choosing one of them would answer half a question.</summary>
    [SkippableFact]
    public async Task AFileRenamedTwoWays_CannotBeAnsweredHere()
    {
        StartFeature();
        Git("mv", "shared.txt", "mine.txt");
        Git("commit", "-q", "-m", "a");
        OnMain("Upstream", ("main.txt", "main\n"));
        Git("checkout", "-q", "main");
        Git("mv", "shared.txt", "theirs.txt");
        Git("commit", "-q", "-m", "Renamed");
        Git("checkout", "-q", "feature");

        var asked = await Preview();
        var (preview, result) = await Answered("main", null,
            Plan("a", "") with { Answers = [.. asked.Rows[0].Questions.Select(q => Answer(q, HistoryAnswer.Commit))] });

        Assert.All(asked.Rows[0].Questions, q => Assert.False(q.CanAnswer));
        Assert.Equal(HistoryRowOutcome.Conflict, preview.Rows[0].Outcome);
        Assert.Null(result);
    }

    /// <summary>Git keeps the file beside the folder under a name it makes up. Nobody chose that name.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileWhereTheOtherSideHasAFolder_CannotBeAnsweredHere(bool folderOnMain)
    {
        StartFeature();
        void Folder()
        {
            Git("rm", "-q", "shared.txt");
            Directory.CreateDirectory(Path.Combine(Repo, "shared.txt"));
            File.WriteAllText(Path.Combine(Repo, "shared.txt", "x"), "x\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "Folder");
        }
        if (folderOnMain) Commit("a", ("shared.txt", Lines(20, (3, "a")))); else Folder();
        Git("checkout", "-q", "main");
        if (folderOnMain) Folder(); else Commit("Upstream", ("shared.txt", Lines(20, (3, "main"))));
        Git("checkout", "-q", "feature");

        await NothingToAnswer();
    }

    /// <summary>What git offers as a side is then a merge of its own, with marks in it.</summary>
    [SkippableFact]
    public async Task TwoFilesRenamedToOneName_CannotBeAnsweredHere()
    {
        StartFeature();
        Git("checkout", "-q", "main");
        Commit("Two", ("one.txt", Lines(20)), ("two.txt", Lines(20).Replace("line", "row")));
        Git("checkout", "-q", "feature");
        Git("reset", "-q", "--hard", "main");
        Git("mv", "one.txt", "both.txt");
        Commit("a", ("both.txt", Lines(20, (3, "a"))), ("two.txt", Lines(20, (5, "a")).Replace("line", "row")));
        Git("checkout", "-q", "main");
        Git("mv", "two.txt", "both.txt");
        Commit("Upstream", ("both.txt", Lines(20, (5, "main")).Replace("line", "row")), ("one.txt", Lines(20, (3, "main"))));
        Git("checkout", "-q", "feature");

        await NothingToAnswer();
    }

    [SkippableFact]
    public async Task ANameThatIsNotUtf8_CannotBeAnsweredHere()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "only there a name can be any bytes");
        StartFeature();
        // The name cannot be written from .NET, so git's own quoting puts it in.
        void Odd(string text)
        {
            var blob = Path.Combine(Repo, "text.tmp");
            File.WriteAllText(blob, text);
            var hash = Git("hash-object", "-w", "text.tmp");
            File.Delete(blob);
            var list = Path.Combine(Repo, "list.tmp");
            File.WriteAllBytes(list, [.. System.Text.Encoding.ASCII.GetBytes($"100644 {hash}\tcaf"), 0xE9, (byte)'\n']);
            RunShell("git update-index --index-info < list.tmp && rm list.tmp");
            Git("commit", "-q", "-m", text);
        }
        Odd("base\n");
        Git("branch", "-f", "side");
        Odd("a\n");
        Git("checkout", "-q", "-f", "side");
        Odd("main\n");
        Git("branch", "-f", "main");
        Git("checkout", "-q", "-f", "feature");

        try { await NothingToAnswer(); }
        // .NET cannot name the file, and so not delete the folder either.
        finally { RunShell("rm -f ./caf*"); }
    }

    private async Task NothingToAnswer()
    {
        var asked = (await Preview()).Rows[^1];
        Assert.NotEmpty(asked.Questions);
        Assert.Contains(asked.Questions, q => !q.CanAnswer);
        foreach (var take in new[] { HistoryAnswer.Below, HistoryAnswer.Commit })
        {
            var plan = new HistoryPlan([.. (await Preview()).Steps], [], null, [.. asked.Questions.Select(q => Answer(q, take))]);
            var (preview, result) = await Answered("main", null, plan);
            Assert.Equal(HistoryRowOutcome.Conflict, preview.Rows[^1].Outcome);
            Assert.Null(result);
        }
    }

    /// <summary>Read as text, a UTF-16 file would come back as another file, and a byte order mark would be lost.</summary>
    [SkippableFact]
    public async Task AByteOrderMark_IsKept_AndUtf16IsNotTakenForText()
    {
        StartFeature();
        var utf8 = new System.Text.UTF8Encoding(true);
        void Both(string word, string subject)
        {
            File.WriteAllText(Path.Combine(Repo, "mark.txt"), Lines(9, (3, word)), utf8);
            // Three bytes more than in UTF-8, as with a byte order mark there, so counting would not tell.
            File.WriteAllText(Path.Combine(Repo, "wide.txt"), "a" + word, System.Text.Encoding.Unicode);
            Git("add", "-A");
            Git("commit", "-q", "-m", subject);
        }
        Both("é", "a");
        Git("checkout", "-q", "main");
        Both("ü", "Upstream");
        Git("checkout", "-q", "feature");

        var questions = (await Preview()).Rows[0].Questions;

        Assert.StartsWith("\uFEFF", questions.Single(q => q.Path == "mark.txt").Merged, StringComparison.Ordinal);
        Assert.Null(questions.Single(q => q.Path == "wide.txt").Merged);
    }

    /// <summary>An answer belongs to three exact texts. With another base the question is a new one.</summary>
    [SkippableFact]
    public async Task AnAnswerToOtherTexts_IsNotUsed()
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))));
        OnMain("Upstream", ("shared.txt", Lines(20, (3, "main"))));
        var question = Assert.Single((await Preview()).Rows[0].Questions);
        var plan = Plan("a", "") with { Answers = [Answer(question, HistoryAnswer.Commit)] };
        Assert.NotNull((await Answered("main", null, plan)).Result);

        OnMain("More", ("shared.txt", Lines(20, (3, "main"), (18, "more"))));
        var (preview, result) = await Answered("main", null, plan);

        Assert.Equal(HistoryRowOutcome.Conflict, preview.Rows[0].Outcome);
        Assert.Empty(preview.Rows[0].Answered);
        Assert.Null(result);
    }

    [SkippableFact]
    public async Task ANameThatLooksLikeAPattern_IsANameOnly()
    {
        Skip.If(OperatingSystem.IsWindows(), "no file there can have a colon in its name");
        StartFeature();
        Commit("a", ("s.txt", "a\n"), (":(x)y", "a\n"));
        OnMain("Upstream", ("s.txt", "main\n"), (":(x)y", "main\n"));

        var questions = (await Preview()).Rows[0].Questions;

        Assert.Equal([":(x)y", "s.txt"], questions.Select(q => q.Path));
        Assert.All(questions, q => Assert.True(q.CanAnswer));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerThatLeavesNothingOfTheCommit_IsStillNamed(bool edited)
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))));
        Commit("b", ("b.txt", "b\n"));
        OnMain("Upstream", ("shared.txt", Lines(20, (3, "main"))));
        var question = Assert.Single((await Preview("main")).Rows[0].Questions);
        var plan = edited ? Plan("b a", "") : Plan("a b", "");

        var (preview, result) = await Answered("main", null, plan with { Answers = [Answer(question, HistoryAnswer.Below)] });

        Assert.NotNull(result);
        var row = preview.Rows.Single(r => r.Subject == "a");
        Assert.Contains(row.Outcome, new[] { HistoryRowOutcome.Empty, HistoryRowOutcome.AlreadyThere });
        Assert.Equal([Answer(question, HistoryAnswer.Below)], row.Answered);
    }

    [SkippableFact]
    public async Task WithOneFileOfTwoAnswered_TheOtherIsStillAsked()
    {
        StartFeature();
        Commit("a", ("shared.txt", Lines(20, (3, "a"))), ("two.txt", "a\n"));
        OnMain("Upstream", ("shared.txt", Lines(20, (3, "main"))), ("two.txt", "main\n"));
        var questions = (await Preview()).Rows[0].Questions;

        var (preview, result) = await Answered("main", null, Plan("a", "") with { Answers = [Answer(questions[0], HistoryAnswer.Commit)] });

        Assert.Equal(["shared.txt", "two.txt"], questions.Select(q => q.Path));
        Assert.Equal(["shared.txt"], preview.Rows[0].Answered.Select(a => a.Path));
        Assert.Equal(["two.txt"], preview.Rows[0].ConflictFiles);
        Assert.Null(result);
    }

    /// <summary>
    /// "The same, whatever the answer" has to hold for an answer after which git merges on without a question too:
    /// here one that leaves a's line as it was before both.
    /// </summary>
    [SkippableTheory]
    [InlineData(HistoryAnswer.Below)]
    [InlineData(HistoryAnswer.Commit)]
    [InlineData(HistoryAnswer.Written)]
    public async Task AnAnswerInTheMiddle_NeverChangesHowTheBranchEnds(string take)
    {
        SameLine();
        var plan = Plan("b a c d", "");
        var asked = await Preview("feature~4", plan: plan);

        var (preview, result) = await Answered("feature~4", null,
            plan with { Answers = [Answer(Assert.Single(asked.Rows[1].Questions), take, Lines(20, (9, "other")))] });

        Assert.Empty(asked.Files!);
        Assert.Empty(preview.Files!);
        // With all of b taken the files are already those after b, so a has nothing left to change.
        Assert.Equal(take == HistoryAnswer.Commit ? HistoryRowOutcome.Empty : HistoryRowOutcome.Known, preview.Rows[0].Outcome);
        Assert.All(preview.Rows.Skip(1), r => Assert.Equal(HistoryRowOutcome.Replayed, r.Outcome));
        Assert.Equal(Git("rev-parse", "feature^{tree}"), result!.Commits[^1].Tree);
    }

    private static HistoryAnswer Answer(HistoryQuestion q, string take, string? text = null) =>
        new(q.Path, q.Base, q.BelowHash, q.CommitHash, take, take == HistoryAnswer.Written ? text : null);

    /// <summary>The preview, and the commits Apply would make of it: null while something is open.</summary>
    private async Task<(HistoryPreview Preview, HistoryResult? Result)> Answered(string onto, string? replayAs, HistoryPlan plan)
    {
        HistoryResult? result = null;
        var git = replayAs is null ? null : Version.Parse(replayAs);
        var preview = await new GitHistoryPreviewService { AnswerAs = git > InstalledGit.Version ? InstalledGit.Version : git }.PreviewAsync(
            Repo, onto, _ => new HistoryDraft(7, 1, [new HistoryVersion("edit", plan)]),
            (_, made) => { result = made; return Task.CompletedTask; }, CancellationToken.None);
        return (preview, result);
    }

    /// <summary>With a commit gone or another base, the branch never had these files, so nothing is known.</summary>
    [SkippableTheory]
    [InlineData("feature~4", "c b d", "a")]
    [InlineData("main", "b a c d", "")]
    public async Task WithoutTheSameCommitsOnTheSameBase_WhatFollowsStaysOpen(string onto, string steps, string dropped)
    {
        SameLine();
        OnMain("Upstream", ("main.txt", "main\n"));

        var preview = await Preview(onto, plan: Plan(steps, dropped));

        Assert.DoesNotContain(preview.Rows, r => r.Outcome == HistoryRowOutcome.Known);
        Assert.Contains(preview.Rows, r => r.Outcome == HistoryRowOutcome.Conflict);
        Assert.Equal(HistoryRowOutcome.Unknown, preview.Rows[3].Outcome);
        Assert.Null(preview.Files);
    }

    [SkippableFact]
    public async Task FoldingAChangeIntoItsRevert_LeavesNothing_AndSaysSo()
    {
        StartFeature();
        Commit("a", ("a.txt", "a\n"));
        Commit("b", ("shared.txt", Lines(20, (3, "b"))));
        Commit("c", ("shared.txt", Lines(20)));

        var preview = await Preview("feature~3", plan: Plan("a b+c", ""));

        Assert.Equal([HistoryRowOutcome.Same, HistoryRowOutcome.Empty, HistoryRowOutcome.Empty], preview.Rows.Select(r => r.Outcome));
        Assert.Empty(preview.Files!);
    }

    [SkippableFact]
    public async Task ADraftFromBeforeAnAmend_KeepsTheNewCommit_AndCountsTheLostOne()
    {
        StartFeature();
        Commit("a", ("a.txt", "a\n"));
        Commit("b", ("b.txt", "b\n"));
        var plan = Plan("b a", "");
        Git("commit", "-q", "--amend", "-m", "b again");

        var preview = await Preview("feature~2", plan: plan);

        Assert.Equal(1, preview.Draft!.Gone);
        Assert.Equal(["a", "b again"], preview.Steps.Select(s => Git("log", "-1", "--format=%s", s[0])));

        // One that main has by now, and an object git does not have at all.
        Git("checkout", "-q", "main");
        Git("merge", "-q", "--ff-only", "feature~1");
        Git("checkout", "-q", "feature");
        var arrived = await Preview(plan: plan with { Dropped = [new string('1', 40)] });
        Assert.Equal(2, arrived.Draft!.Gone);
        Assert.Equal(1, arrived.CommitCount);
    }

    [SkippableTheory]
    [InlineData("2.38")]
    [InlineData("2.49")]
    public async Task ANewMessage_MakesNewCommitsFromThereUp_AsInARealRebase(string replayAs)
    {
        StartFeature();
        foreach (var name in new[] { "a", "b", "c" }) Commit(name, ($"{name}.txt", name));
        var plan = Plan("a b c", "");
        plan = plan with { Messages = [new(plan.Steps[1][0], "b, said better\n\nWith a reason.")] };

        var preview = await Preview("feature~3", replayAs, plan);

        Assert.Equal([HistoryRowOutcome.Same, HistoryRowOutcome.Replayed, HistoryRowOutcome.Replayed], preview.Rows.Select(r => r.Outcome));
        Assert.Empty(preview.Files!);
        Assert.Equal(plan.Messages, preview.Messages);
        RealRebase("feature~3", plan);
        foreach (var row in preview.Rows)
            Assert.Equal(row.Outcome == HistoryRowOutcome.Same, Run("merge-base", "--is-ancestor", row.Hash, "HEAD").Code == 0);
    }

    [SkippableTheory]
    [InlineData("One line")]
    [InlineData("Title\n\nBody, first line\nsecond line\n\nFixes: 12\n\n\n")]
    [InlineData("Title over  \ntwo lines\n\nBody")]
    [InlineData("\n\n  Late and indented\t\n \nBody")]
    [InlineData("Größe 🦴 geändert\r\n\r\nBody")]
    public async Task Rows_HaveTheWholeMessage_AndTheTitleGitShows(string message)
    {
        StartFeature();
        var file = Path.Combine(_temp.Path, "message");
        File.WriteAllText(file, message);
        Git("commit", "-q", "--allow-empty", "--cleanup=verbatim", "-F", file);

        var row = Assert.Single((await Preview("feature~1")).Rows);

        Assert.Equal(message.TrimEnd(), row.Message);
        Assert.Equal(Git("log", "-1", "--format=%s"), row.Subject.Trim());
    }

    private HistoryPlan Plan(string steps, string dropped)
    {
        string Hash(string subject) => Git("log", "-1", "--format=%H", $"--grep=^{subject}$");
        string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new([.. Words(steps).Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(Hash)])], [.. Words(dropped).Select(Hash)]);
    }

    /// <summary>Each commit edits its own far-apart line of one file, so every order merges cleanly but none is trivial.</summary>
    private static string SharedAfter(string name) =>
        Lines(20, [.. new[] { (5, "a"), (10, "b"), (15, "c"), (20, "d") }.Where(e => string.CompareOrdinal(e.Item2, name) <= 0)]);

    private void RealRebase(string onto, HistoryPlan plan)
    {
        var todo = Path.Combine(_temp.Path, "todo");
        File.WriteAllLines(todo, plan.Steps.SelectMany(s => s.Select((h, i) => (i == 0 ? "pick " : "fixup ") + h)
            .Concat(plan.Messages.Where(m => m.Hash == s[0]).Select(_ => "exec git commit -q --amend -m new"))));
        Git("-c", $"sequence.editor=cp '{todo.Replace('\\', '/')}'", "rebase", "-q", "-i", onto);
    }

    private Task<HistoryPreview> Preview(string? onto = "main", string? replayAs = null, HistoryPlan? plan = null)
    {
        // A way of replaying the installed git cannot do is that git's own to run, not this machine's.
        var git = replayAs is null ? null : Version.Parse(replayAs);
        return new GitHistoryPreviewService { AnswerAs = git > InstalledGit.Version ? InstalledGit.Version : git }.PreviewAsync(Repo, onto,
            draftOf: _ => plan is null ? HistoryDraft.None : new HistoryDraft(7, 1, [new HistoryVersion("edit", plan)]));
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
        // It goes on in the background after a commit, and its lock comes and goes while files are compared.
        Git("config", "maintenance.auto", "false");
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
            Git("--literal-pathspecs", "add", "--", path);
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

    private void RunShell(string command)
    {
        using var shell = System.Diagnostics.Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { WorkingDirectory = Repo })!;
        Assert.True(shell.WaitForExit(TestTimeouts.Hang));
        Assert.Equal(0, shell.ExitCode);
    }

    private (int Code, string Output) Run(params string[] args) => Run(null, args);

    /// <param name="objects">The private objects of a result, or null for only the repository's own.</param>
    private (int Code, string Output) Run(string? objects, string[] args)
    {
        var start = new ProcessStartInfo(LaunchDirectory.Program("git"), args)
        {
            WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            // Git writes UTF-8; without this a Windows console's own code page decodes it.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_temp.Path, "no-config");
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_EDITOR"] = "true";
        if (objects is not null) start.Environment["GIT_OBJECT_DIRECTORY"] = objects;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(TestTimeouts.Hang);
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
