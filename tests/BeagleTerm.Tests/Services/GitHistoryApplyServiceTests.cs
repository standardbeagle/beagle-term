using System.Security.Cryptography;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// Apply against real repositories: the branch gets the history on screen, the old one keeps a name, and everything
/// else is the same bytes. When anything is not as the user saw it, nothing moves.
/// </summary>
public sealed class GitHistoryApplyServiceTests
{
    private static readonly string[] Subjects = ["a", "b", "c"];

    [SkippableFact]
    public async Task Fold_MovesTheBranch_AndTouchesNothingElse()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        // Every kind of work git could lose: staged, edited, untracked.
        repo.Write("staged.txt", "staged\n");
        repo.Git("add", "staged.txt");
        repo.Write("a.txt", "edited\n");
        repo.Write("new.txt", "untracked\n");
        var before = Files(repo);

        var applied = await Apply(repo, "a+c b");

        Assert.Null(applied.Refusal);
        Assert.Equal(("feature", old, 3, 2), (applied.Branch, applied.Before, applied.CommitsBefore, applied.CommitsAfter));
        Assert.Equal(applied.After, repo.Git("rev-parse", "HEAD"));
        Assert.Equal("refs/heads/feature", repo.Git("symbolic-ref", "HEAD"));
        Assert.Equal(["b", "a"], Log(repo));
        Assert.Equal(before, Files(repo));
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Empty(Refs(repo, GitHistoryApplyService.ApplyingRefs));
        repo.Git("fsck", "--strict");
    }

    [SkippableFact]
    public async Task EachCommitKeepsItsAuthorAndDate_AndTheNewMessageIsUsed()
    {
        using var repo = Feature();
        repo.Git("commit", "-q", "--amend", "--author", "Zoë <zoe@example.com>", "--date", "2001-02-03T04:05:06+0700", "-m", "c\n\nbody");
        var plan = Plan(repo, "b a c");
        plan = plan with { Messages = [new(plan.Steps[0][0], "b, said better\n\nWith a reason: 🦴")] };

        var applied = await Apply(repo, plan);

        Assert.Null(applied.Refusal);
        Assert.Equal("Zoë <zoe@example.com> 2001-02-03T04:05:06+07:00|c\n\nbody", repo.Git("log", "-1", "--format=%an <%ae> %aI|%B"));
        Assert.Equal("b, said better\n\nWith a reason: 🦴", repo.Git("log", "-1", "--format=%B", "feature~2"));
    }

    [SkippableFact]
    public async Task CommitsBelowTheFirstEdit_AreTheSameCommits()
    {
        using var repo = Feature();
        var kept = repo.Git("rev-parse", "feature~2");

        Assert.Null((await Apply(repo, "a c b")).Refusal);

        Assert.Equal(kept, repo.Git("rev-parse", "feature~2"));
    }

    [SkippableFact]
    public async Task TheRestorePoint_KeepsTheOldCommitsThroughGc()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        var applied = await Apply(repo, "a+b+c");

        repo.Git("reflog", "expire", "--expire=now", "--all");
        repo.Git("gc", "-q", "--prune=now");

        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Equal(["c", "b", "a"], repo.Git("log", "--format=%s", "main.." + applied.RestorePoint).Split('\n'));
        repo.Git("fsck", "--strict");
    }

    [SkippableTheory]
    [InlineData("stored")]
    [InlineData("held")]
    [InlineData("saved")]
    public async Task ACommitFromAnotherTerminal_IsNeverLost(string step)
    {
        using var repo = Feature();
        var theirs = "";

        var applied = await Apply(repo, "a+b c", after: at => { if (at == step) theirs = repo.Commit("Theirs", ("t.txt", "t\n")); });

        Assert.Equal(HistoryApplyRefusal.BranchMoved, applied.Refusal);
        Assert.Equal(theirs, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task ARestorePointThatIsGone_StopsTheMove()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");

        var applied = await Apply(repo, "a+b c", after: at =>
        {
            if (at == "saved") repo.Git("update-ref", "-d", Refs(repo, GitHistoryApplyService.RestoreRefs).Single());
        });

        Assert.NotNull(applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task GcBeforeOurRefHoldsTheNewCommits_MovesNothing()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");

        var applied = await Apply(repo, "a+b c", after: at => { if (at == "stored") repo.Git("gc", "-q", "--prune=now"); });

        Assert.Equal(HistoryPreviewRefusal.Failed, applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task ARebaseStartedMeanwhile_StopsTheMove()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");

        var applied = await Apply(repo, "a+b c", after: at =>
        {
            if (at == "saved") Directory.CreateDirectory(Path.Combine(repo.Path, ".git", "rebase-merge"));
        });

        Assert.Equal(HistoryPreviewRefusal.InProgress, applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableTheory]
    [InlineData("head", HistoryApplyRefusal.BranchMoved)]
    [InlineData("onto", HistoryApplyRefusal.BaseMoved)]
    [InlineData("version", HistoryApplyRefusal.DraftChanged)]
    public async Task AnythingOtherThanWhatTheUserSaw_IsRefused(string what, string refusal)
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        var other = new string('1', old.Length);

        var applied = await Apply(repo, "a+b c", seen: s => what switch
        {
            "head" => s with { Head = other },
            "onto" => s with { OntoHash = other },
            _ => s with { Version = s.Version + 1 },
        });

        Assert.Equal(refusal, applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task WithoutAChange_ThereIsNothingToApply()
    {
        using var repo = Feature();
        Assert.Equal(HistoryApplyRefusal.NothingToApply, (await Apply(repo, "a b c")).Refusal);
    }

    [SkippableFact]
    public async Task FilesThatChange_AreChangedByGit_AndTheUsersOwnWorkStays()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        repo.Write("staged.txt", "staged\n");
        repo.Git("add", "staged.txt");
        repo.Write("a.txt", "edited\n");
        repo.Write("new.txt", "untracked\n");
        var mine = repo.Git("status", "--porcelain");

        var applied = await Apply(repo, Plan(repo, "a b", "c"));

        Assert.Equal((null, null), (applied.Refusal, applied.LeftOut));
        Assert.False(File.Exists(Path.Combine(repo.Path, "c.txt")));
        Assert.Equal(("refs/heads/feature", applied.After), (repo.Git("symbolic-ref", "HEAD"), repo.Git("rev-parse", "HEAD")));
        Assert.Equal(mine, repo.Git("status", "--porcelain"));
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Empty(Refs(repo, GitHistoryApplyService.ApplyingRefs));

        var back = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Equal((null, old), (back.Refusal, repo.Git("rev-parse", "feature")));
        Assert.True(File.Exists(Path.Combine(repo.Path, "c.txt")));
        Assert.Equal(mine, repo.Git("status", "--porcelain"));
    }

    [SkippableTheory]
    [InlineData("edited")]
    [InlineData("staged")]
    [InlineData("untracked")]
    [InlineData("ignored")]
    public async Task WorkThatIsInTheWay_StopsGitBeforeAnythingChanges(string how)
    {
        using var repo = Feature();
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", ("n.txt", "theirs\n"), ("shared.txt", "theirs\n"));
        repo.Git("checkout", "-q", "feature");
        var file = how is "edited" or "staged" ? "shared.txt" : "n.txt";
        repo.Write(file, "mine\n");
        if (how == "staged") repo.Git("add", file);
        if (how == "ignored") File.WriteAllText(Path.Combine(repo.Path, ".git", "info", "exclude"), "n.txt\n");
        var (old, before) = (repo.Git("rev-parse", "feature"), Files(repo));

        var applied = await Apply(repo, "a b c");

        Assert.Equal(HistoryApplyRefusal.GitRefused, applied.Refusal);
        Assert.Contains(file, applied.Message);
        Assert.Equal((old, before), (repo.Git("rev-parse", "feature"), Files(repo)));
        Assert.Empty(Refs(repo, "refs/beagle/"));
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task APostCheckoutHookThatFails_DoesNotMakeAnApplyLookRefused()
    {
        using var repo = Feature();
        repo.Hook("post-checkout", "exit 1");
        var applied = await Apply(repo, Plan(repo, "a b", "c"));
        Assert.Equal((null, applied.After), (applied.Refusal, repo.Git("rev-parse", "feature")));
    }

    [SkippableFact]
    public async Task AFolderTheNewVersionDoesNotHave_CanBeTheOneAskedFrom()
    {
        using var repo = Feature();
        Directory.CreateDirectory(Path.Combine(repo.Path, "sub"));
        repo.Commit("d", ("sub/d.txt", "d\n"));

        var applied = await Apply(repo, Plan(repo, "a b c", "d"), from: "sub");

        Assert.Equal((null, applied.After), (applied.Refusal, repo.Git("rev-parse", "feature")));
        Assert.False(File.Exists(Path.Combine(repo.Path, "sub", "d.txt")));
    }

    [SkippableFact]
    public async Task AFileThatGitWroteAndNowIgnores_IsNotCalledUnchanged()
    {
        using var repo = Feature();
        WhileFilesChange(repo, repo.KillsTheApply());
        File.WriteAllText(Path.Combine(repo.Path, ".git", "info", "exclude"), "n.txt\n");

        Assert.Equal(HistoryApplyRefusal.StoppedHalfway, (await Apply(repo, "a b c")).Refusal);
        Assert.Contains("n.txt", (await Service().UnfinishedAsync(repo.Path))!.Files);

        // Kept by the user: that is the end of it, also for later edits.
        repo.Git("config", "--remove-section", "filter.meanwhile");
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("add", "-f", "n.txt");
        repo.Git("commit", "-q", "-m", "keep it");
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
        repo.Write("n.txt", "edited later\n");
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task WhenOnlyTheIndexChanged_ItIsNotCalledUnchanged()
    {
        using var repo = Feature();
        var (one, two) = (repo.Git("rev-parse", "main"), repo.Git("rev-parse", "feature"));
        Directory.CreateDirectory(Path.Combine(repo.Path, "sub"));
        foreach (var (subject, at) in new[] { ("d", one), ("e", two) })
        {
            repo.Git("update-index", "--add", "--cacheinfo", $"160000,{at},sub");
            repo.Git("commit", "-q", "-m", subject);
        }
        repo.Hook("reference-transaction", "[ \"$1\" = prepared ] || exit 0; while read o n r; do [ \"$r\" = refs/heads/feature ] && exit 1; done; exit 0");

        var applied = await Apply(repo, Plan(repo, "a b c d", "e"));

        Assert.Equal(HistoryApplyRefusal.StoppedHalfway, applied.Refusal);
        Assert.Equal(["sub"], (await Service().UnfinishedAsync(repo.Path))!.Files);
        repo.Git("restore", "--staged", "sub");
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task AFolderThatBecomesALink_IsNoFileLeftBehind()
    {
        Skip.If(OperatingSystem.IsWindows(), "a link there needs a privilege");
        using var repo = Feature();
        var (d, e) = (Path.Combine(repo.Path, "d"), Path.Combine(repo.Path, "e"));
        Directory.CreateDirectory(e);
        repo.Commit("d", ("e/f.txt", "f\n"));
        File.CreateSymbolicLink(d, "e");
        repo.Git("add", "d");
        repo.Git("commit", "-q", "-m", "e");
        // The branch as it is now has a folder; the restore point to go back to has the link.
        const string linked = "refs/beagle/restore/20260101T000000000Z-0a0a0a0a/heads/feature";
        repo.Git("update-ref", linked, "HEAD");
        repo.Git("rm", "-q", "d");
        Directory.CreateDirectory(d);
        repo.Commit("f", ("d/f.txt", "f\n"));

        var back = await Service().GoBackAsync(repo.Path, linked, repo.Git("rev-parse", "HEAD"));

        Assert.Null(back.Refusal);
        Assert.Equal("e", new FileInfo(d).LinkTarget);
        Assert.Empty(back.NotWritten);
    }

    [SkippableFact]
    public async Task ADeletionThatIsNotCommitted_IsNotUndone()
    {
        using var repo = Feature();
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", ("shared.txt", "theirs\n"));
        repo.Git("checkout", "-q", "feature");
        File.Delete(Path.Combine(repo.Path, "shared.txt"));
        var old = repo.Git("rev-parse", "feature");

        var applied = await Apply(repo, "a b c");

        Assert.Equal((HistoryApplyRefusal.BringsBack, "shared.txt"), (applied.Refusal, applied.Message));
        Assert.False(File.Exists(Path.Combine(repo.Path, "shared.txt")));
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task ASubmoduleThatWouldGo_StopsApply()
    {
        using var repo = Feature();
        repo.Git("update-index", "--add", "--cacheinfo", "160000," + repo.Git("rev-parse", "main") + ",sub");
        Directory.CreateDirectory(Path.Combine(repo.Path, "sub"));
        repo.Git("commit", "-q", "-m", "d");
        repo.Write(Path.Combine("sub", "mine.txt"), "mine\n");

        var applied = await Apply(repo, Plan(repo, "a b c", "d"));

        Assert.Equal((HistoryApplyRefusal.SubmoduleGoes, "sub"), (applied.Refusal, applied.Message));
        Assert.True(File.Exists(Path.Combine(repo.Path, "sub", "mine.txt")));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task AFileThatGitCouldNotWrite_IsNamed()
    {
        Skip.If(OperatingSystem.IsWindows() || Environment.UserName == "root", "needs a folder this user may not write in");
        using var repo = Feature();
        var folder = Path.Combine(repo.Path, "d");
        Directory.CreateDirectory(folder);
        repo.Commit("d", ("d/f.txt", "one\n"));
        repo.Commit("e", ("d/f.txt", "two\n"), ("d/g.txt", "new\n"));
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var applied = await Apply(repo, Plan(repo, "a b c d", "e"));

            Assert.Null(applied.Refusal);
            Assert.Equal(["d/f.txt", "d/g.txt"], applied.NotWritten);
            Assert.Contains("d/f.txt", applied.Message);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [SkippableFact]
    public async Task ACommitMadeWhileGitChangesFiles_IsNamed()
    {
        using var repo = Feature();
        var theirs = repo.Git("commit-tree", "-p", "feature", "-m", "theirs", "feature^{tree}");
        WhileFilesChange(repo, "git update-ref refs/heads/feature " + theirs);

        var applied = await Apply(repo, "a b c");

        Assert.Equal((null, theirs), (applied.Refusal, applied.LeftOut));
        Assert.Equal(applied.After, repo.Git("rev-parse", "feature"));
    }

    [SkippableFact]
    public async Task GitKilledHalfway_IsExplained_AndTheCommandsShownPutItRight()
    {
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        WhileFilesChange(repo, repo.KillsTheApply(), ("shared.txt", "theirs\n"));
        repo.Write("a.txt", "mine\n");
        repo.Write("new.txt", "mine too\n");

        var applied = await Apply(repo, "a b c");

        Assert.Equal((HistoryApplyRefusal.StoppedHalfway, old), (applied.Refusal, repo.Git("rev-parse", "feature")));
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        var told = await Service().UnfinishedAsync(repo.Path);
        Assert.Equal(("feature", applied.RestorePoint), (told!.Branch, told.RestorePoint));
        Assert.Contains("n.txt", told.Files);
        Assert.DoesNotContain("a.txt", told.Files);

        // Another try days later still finds it, and tidies nothing of it away.
        var later = new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(3));
        await new GitHistoryApplyService(new GitHistoryPreviewService(), later).RemoveLeftBehind(repo.Path, CancellationToken.None);
        Assert.Equal(applied.RestorePoint, (await Service().UnfinishedAsync(repo.Path))?.RestorePoint);

        // What the view tells the user to do.
        repo.Git("config", "--remove-section", "filter.meanwhile");
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("stash", "push", "-q", "--include-untracked", "-m", told.StashName);
        Assert.Equal("", repo.Git("status", "--porcelain"));
        var aside = await Service().UnfinishedAsync(repo.Path);
        Assert.Equal((0, repo.Git("rev-parse", "stash")), (aside!.FileCount, aside.Stash));
        repo.Write("shared.txt", "edited since\n");
        Assert.Equal(0, (await Service().UnfinishedAsync(repo.Path))!.FileCount);
        repo.Git("restore", "shared.txt");
        Assert.Null((await Apply(repo, "a b c")).Refusal);

        // Still shown after that, when it is needed, and with another stash on top.
        repo.Write("shared.txt", "other\n");
        repo.Git("stash", "push", "-q", "-m", "other");
        aside = await Service().UnfinishedAsync(repo.Path);
        repo.Git("restore", "--overlay", "--source=" + aside!.Stash, "--", "a.txt");
        repo.Git("restore", "--overlay", $"--source={aside.Stash}^3", "--", ".");
        Assert.Equal(("mine\n", "mine too\n"),
            (File.ReadAllText(Path.Combine(repo.Path, "a.txt")), File.ReadAllText(Path.Combine(repo.Path, "new.txt"))));
        repo.Git("stash", "drop", "-q", "stash@{1}");
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task AConflictWithoutAnAnswer_IsRefused()
    {
        using var repo = new ScratchRepo("history-apply");
        repo.Commit("a", ("a.txt", "1\n"));
        repo.Commit("b", ("a.txt", "2\n"));

        Assert.Equal(HistoryApplyRefusal.OpenQuestion, (await Apply(repo, "b a")).Refusal);
    }

    /// <summary>git itself stops here with a conflict, though the files afterwards are the ones the branch has.</summary>
    [SkippableFact]
    public async Task FoldingTwoCommitsOnOneLineTheOtherWayRound_NeedsNoAnswer_AndChangesNoFile()
    {
        using var repo = new ScratchRepo("history-apply");
        repo.Commit("a", ("a.txt", "1\n"));
        repo.Commit("b", ("a.txt", "2\n"));
        var files = Files(repo);
        var tree = repo.Git("rev-parse", "feature^{tree}");

        var applied = await Apply(repo, "b+a");

        Assert.Null(applied.Refusal);
        Assert.Equal(["b"], Log(repo));
        Assert.Equal(tree, repo.Git("rev-parse", "feature^{tree}"));
        Assert.Equal(files, Files(repo));
    }

    [SkippableFact]
    public async Task ABranchOpenInAnotherWorktree_IsRefused()
    {
        using var repo = Feature();
        repo.Git("worktree", "add", "-q", "--force", repo.Beside("second"), "feature");

        Assert.Equal(HistoryApplyRefusal.OtherWorktree, (await Apply(repo, "a+b c")).Refusal);
    }

    [SkippableFact]
    public async Task ADetachedHead_IsRefused()
    {
        using var repo = Feature();
        repo.Git("checkout", "-q", "--detach");

        Assert.Equal(HistoryApplyRefusal.NoBranch, (await Apply(repo, "a+b c")).Refusal);
    }

    [SkippableTheory]
    [InlineData("pre-rebase")]
    [InlineData("commit-msg")]
    public async Task AHookThatSaysNo_StopsBeforeAnythingIsWritten(string hook)
    {
        using var repo = Feature();
        repo.Hook(hook, "exit 1");
        var old = repo.Git("rev-parse", "feature");
        var plan = Plan(repo, "a b c");

        var applied = await Apply(repo, plan with { Messages = [new(plan.Steps[1][0], "better")] });

        Assert.Equal(HistoryApplyRefusal.HookRefused, applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task Hooks_ChangeTheNewMessage_AndHearWhatWasRewritten()
    {
        Skip.If(InstalledGit.Version < new Version(2, 40), "git hook run --to-stdin came with 2.40");
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        repo.Hook("commit-msg", "echo 'Checked: yes' >> \"$1\"");
        repo.Hook("post-rewrite", "echo \"$1\" > .git/heard; cat >> .git/heard");
        var plan = Plan(repo, "a b c");

        var applied = await Apply(repo, plan with { Messages = [new(plan.Steps[2][0], "better")] });

        Assert.Equal("better\nChecked: yes", repo.Git("log", "-1", "--format=%B"));
        Assert.Equal($"rebase\n{old} {applied.After}\n", File.ReadAllText(Path.Combine(repo.Path, ".git", "heard")));
    }

    /// <summary>The middle one of three commits, with two changes, in two pieces. The names are those of <see cref="Plan"/>.</summary>
    private static (ScratchRepo Repo, string Old, Func<string, HistoryPlan> Plan) TwoThings()
    {
        var repo = new ScratchRepo("history-apply");
        repo.Commit("a", ("a.txt", "1\n2\n3\n"));
        var both = repo.Commit("b", ("a.txt", "one\n2\nthree\n"));
        repo.Commit("c", ("c.txt", "c\n"));
        var hashes = Plan(repo, "a b c").Steps.Select(s => s[0]).ToArray();
        return (repo, both, steps => new HistoryPlan(
            [.. steps.Split(' ').Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(n => hashes[n[0] - 'a'] + n[1..])])], [],
            Splits: [new HistorySplit(both, [[new HistoryChoice("a.txt", [1])]])]));
    }

    [SkippableFact]
    public async Task ASplitCommit_BecomesTwo_WithTheirOwnMessages_AndGoingBackPutsItTogether()
    {
        var (repo, both, plan) = TwoThings();
        using var _ = repo;
        repo.Git("branch", "below", both);
        repo.Write("a.txt", "not committed\n");
        repo.Write("staged.txt", "staged\n");
        repo.Git("add", "staged.txt");
        var (old, before) = (repo.Git("rev-parse", "feature"), Files(repo));

        var applied = await Apply(repo, plan("a b/1 b/2 c") with { Messages = [new(both + "/1", "third line"), new(both + "/2", "first line")] });

        Assert.Null(applied.Refusal);
        Assert.Equal((3, 4), (applied.CommitsBefore, applied.CommitsAfter));
        Assert.Equal("c\nfirst line\nthird line\na", repo.Git("log", "--format=%s", "main..feature"));
        Assert.Equal("1\n2\nthree", repo.Git("show", "feature~2:a.txt"));
        Assert.Equal("one\n2\nthree", repo.Git("show", "feature~1:a.txt"));
        Assert.Equal(repo.Git("rev-parse", old + "^{tree}"), repo.Git("rev-parse", "feature^{tree}"));
        Assert.Equal(both, repo.Git("rev-parse", "below"));
        Assert.Equal(before, Files(repo));

        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal((old, before), (repo.Git("rev-parse", "feature"), Files(repo)));
    }

    [SkippableFact]
    public async Task APartOfACommit_MovesIntoAnotherOne()
    {
        var (repo, _, plan) = TwoThings();
        using var _ = repo;

        Assert.Null((await Apply(repo, plan("a b/2 c+b/1"))).Refusal);

        Assert.Equal("c\nb\na", repo.Git("log", "--format=%s", "main..feature"));
        Assert.Equal("one\n2\n3", repo.Git("show", "feature~1:a.txt"));
        Assert.Equal("a.txt\nc.txt", repo.Git("diff-tree", "-r", "--name-only", "feature~1", "feature"));
    }

    /// <summary>What git itself tells the hook when a rebase stops at a commit and the user makes two of it.</summary>
    [SkippableFact]
    public async Task TheHook_HearsOfASplitCommit_WhatGitWouldTellIt()
    {
        Skip.If(InstalledGit.Version < new Version(2, 40), "git hook run --to-stdin came with 2.40");
        var (repo, both, plan) = TwoThings();
        using var _ = repo;
        repo.Hook("post-rewrite", "echo \"$1\" > .git/heard; cat >> .git/heard");
        var last = repo.Git("rev-parse", "feature");
        string Heard() => File.ReadAllText(Path.Combine(repo.Path, ".git", "heard"));

        repo.Git("checkout", "-q", "-b", "by-hand");
        repo.Git("-c", "sequence.editor=sed -i.bak 2s/^pick/edit/", "rebase", "-q", "-i", "main");
        repo.Git("reset", "-q", "HEAD^");
        repo.Commit("third", ("a.txt", "1\n2\nthree\n"));
        repo.Commit("first", ("a.txt", "one\n2\nthree\n"));
        repo.Git("rebase", "--continue");
        Assert.Equal($"rebase\n{both} {repo.Git("rev-parse", "by-hand~1")}\n{last} {repo.Git("rev-parse", "by-hand")}\n", Heard());

        repo.Git("checkout", "-q", "feature");
        Assert.Null((await Apply(repo, plan("a b/1 b/2 c"))).Refusal);
        Assert.Equal($"rebase\n{both} {repo.Git("rev-parse", "feature~1")}\n{last} {repo.Git("rev-parse", "feature")}\n", Heard());
    }

    [SkippableFact]
    public async Task AChangedFile_GoesIntoAPieceOfASplitCommit()
    {
        var (repo, both, plan) = TwoThings();
        using var _ = repo;
        repo.Write("c.txt", "fixed\n");
        repo.Write("new.txt", "new\n");
        var old = repo.Git("rev-parse", "feature");

        var applied = await Apply(repo, plan("a b/1 b/2 c") with { Uncommitted = [new("new.txt", both + "/1")] });

        Assert.Null(applied.Refusal);
        Assert.Equal("a.txt\nnew.txt", repo.Git("diff-tree", "-r", "--name-only", "feature~3", "feature~2"));
        Assert.Equal("M c.txt", repo.Git("status", "--porcelain"));
        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal((old, "M c.txt\n?? new.txt"), (repo.Git("rev-parse", "feature"), repo.Git("status", "--porcelain")));
    }

    [SkippableFact]
    public async Task AHookThatWritesWindowsLineEnds_LeavesNoneInTheCommit()
    {
        using var repo = Feature();
        repo.Hook("commit-msg", """awk '{ printf "%s\r\n", $0 }' "$1" > "$1.new" && mv "$1.new" "$1" """);
        var plan = Plan(repo, "a b c");

        Assert.Null((await Apply(repo, plan with { Messages = [new(plan.Steps[2][0], "better\n\nwhy")] })).Refusal);

        Assert.DoesNotContain('\r', repo.Git("cat-file", "commit", "feature"));
        Assert.EndsWith("better\n\nwhy", repo.Git("cat-file", "commit", "feature"));
    }

    /// <summary>git killed right after it moved the branch, with and without a commit of another terminal on top.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitKilledAfterTheMove_IsStillApplied_AndTheOldCommitsKeepTheirName(bool theirs)
    {
        Skip.If(OperatingSystem.IsWindows(), "the hook kills git by its process id");
        using var repo = Feature();
        var old = repo.Git("rev-parse", "feature");
        var commit = theirs ? "git update-ref refs/heads/feature $(git commit-tree 'feature^{tree}' -p feature -m Theirs)" : ":";
        repo.Hook("reference-transaction", $$"""
            [ "$1" = committed ] && [ ! -e .git/killed ] && grep -q ' refs/heads/feature$' || exit 0
            touch .git/killed
            {{commit}}
            kill -9 $PPID
            """);

        var applied = await Apply(repo, "a+b c");

        Assert.True(File.Exists(Path.Combine(repo.Path, ".git", "killed")));
        Assert.Null(applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Equal(applied.After, repo.Git("rev-parse", theirs ? "feature~1" : "feature"));
    }

    [SkippableFact]
    public async Task TextInAnotherEncoding_ComesOutTheSame()
    {
        using var repo = Feature();
        repo.Git("config", "i18n.commitEncoding", "ISO-8859-1");
        File.WriteAllBytes(repo.Beside("message"), [.. "na"u8, 0xEF, .. "ve"u8]);
        repo.Git("commit", "-q", "--amend", "-F", repo.Beside("message"));
        var plan = Plan(repo, "a b");
        var last = repo.Git("rev-parse", "HEAD");

        var applied = await Apply(repo, new HistoryPlan([plan.Steps[1], plan.Steps[0], [last]], []));

        Assert.Null(applied.Refusal);
        Assert.Equal("naïve", repo.Git("log", "-1", "--encoding=UTF-8", "--format=%s"));
    }

    [SkippableFact]
    public async Task ATimeZoneGitWouldChange_IsRefused()
    {
        using var repo = Feature();
        var raw = repo.Git("cat-file", "commit", "HEAD");
        File.WriteAllText(repo.Beside("odd"), System.Text.RegularExpressions.Regex.Replace(raw, "(?m)^(author .*) [+-]\\d+$", "$1 +051800") + "\n");
        var odd = repo.Git("hash-object", "-t", "commit", "-w", "--literally", repo.Beside("odd"));
        repo.Git("reset", "-q", "--soft", odd);

        var applied = await Apply(repo, "b a c");

        Assert.Equal(HistoryApplyRefusal.CannotKeep, applied.Refusal);
        Assert.Equal(odd, repo.Git("rev-parse", "feature"));
    }

    [SkippableFact]
    public async Task ATagWithTheNameOfTheBranch_AndNotesOnTheCommits_AreNoProblem()
    {
        using var repo = Feature();
        repo.Git("tag", "feature", "main");
        repo.Git("config", "notes.rewriteRef", "refs/notes/commits");
        repo.Git("notes", "add", "-m", "A note", "HEAD");

        var applied = await Apply(repo, "b a c");

        Assert.Equal((null, "feature"), (applied.Refusal, applied.Branch));
        Assert.Equal("A note", repo.Git("notes", "show", "refs/heads/feature"));
    }

    [SkippableFact]
    public async Task ASignatureThatFails_StopsBeforeAnythingIsWritten()
    {
        using var repo = Feature();
        repo.Git("config", "commit.gpgsign", "true");
        repo.Git("config", "gpg.program", "no-such-program");

        Assert.Equal(HistoryApplyRefusal.SigningFailed, (await Apply(repo, "a+b c")).Refusal);
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task GoingBack_PutsTheOldCommitsBack_AndCanBeUndoneItself()
    {
        using var repo = Feature();
        var applied = await Apply(repo, "a+c b");
        repo.Write("a.txt", "edited since\n");
        var before = Files(repo);
        var service = Service();

        var back = await service.GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Null(back.Refusal);
        Assert.Equal(applied.Before, repo.Git("rev-parse", "HEAD"));
        Assert.Equal(before, Files(repo));
        var again = await service.GoBackAsync(repo.Path, back.RestorePoint!, back.After!);
        Assert.Equal((null, applied.After), (again.Refusal, repo.Git("rev-parse", "HEAD")));
        Assert.Empty(Refs(repo, GitHistoryApplyService.ApplyingRefs));
    }

    [SkippableFact]
    public async Task GoingBack_IsRefusedWhenItWouldLoseOrChangeSomething()
    {
        using var repo = Feature();
        var applied = await Apply(repo, "a+c b");
        var service = Service();
        async Task<string?> Back(string point, string head) => (await service.GoBackAsync(repo.Path, point, head)).Refusal;

        // Neither another branch's restore point nor any other ref is taken for one of this branch.
        repo.Git("update-ref", "refs/beagle/restore/x/heads/other", applied.Before!);
        Assert.Equal(HistoryApplyRefusal.NoRestorePoint, await Back("refs/beagle/restore/x/heads/other", applied.After!));
        Assert.Equal(HistoryApplyRefusal.NoRestorePoint, await Back("refs/heads/main", applied.After!));
        Assert.Equal(HistoryApplyRefusal.NoRestorePoint, await Back("refs/beagle/restore/gone/heads/feature", applied.After!));

        var newer = repo.Commit("Newer", ("n.txt", "n\n"));
        Assert.Equal(HistoryApplyRefusal.BranchMoved, await Back(applied.RestorePoint!, applied.After!));
        Assert.Null(await Back(applied.RestorePoint!, newer));
        Assert.Equal(applied.Before, repo.Git("rev-parse", "feature"));
        Assert.False(File.Exists(Path.Combine(repo.Path, "n.txt")));
        Assert.Contains(newer, repo.Git("for-each-ref", "--format=%(objectname)", GitHistoryApplyService.RestoreRefs));
    }

    [SkippableFact]
    public async Task RestorePoints_AreListedNewestFirst_WithWhatOnlyTheyKeep()
    {
        using var repo = Feature();
        var points = new GitRestorePointService(new GitHistoryPreviewService());
        Assert.Equal((null, 0), ((await points.ListAsync(repo.Path)).Refusal, (await points.ListAsync(repo.Path)).Total));
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var first = await Apply(repo, "a c b");
        var back = await Service().GoBackAsync(repo.Path, first.RestorePoint!, first.After!);

        var list = await points.ListAsync(repo.Path);

        Assert.Equal(("feature", back.After, 2), (list.Branch, list.Head, list.Total));
        // The first one's commits are the branch's again. Of the second one's, "a" was kept as it was.
        Assert.Equal([(back.RestorePoint, back.Before, 2, 2), (first.RestorePoint, first.Before, 0, 0)],
            list.Points.Select(p => ((string?)p.Name, (string?)p.Hash, p.OnlyHere ?? -1, p.Leaving ?? -1)));
        Assert.All(list.Points, p => Assert.Equal(("feature", true), (p.Branch, p.SameFiles)));
        Assert.All(list.Points, p => Assert.InRange(p.Made!.Value, start, DateTimeOffset.UtcNow.AddMinutes(1)));

        repo.Commit("Newer", ("n.txt", "n\n"));
        repo.Git("update-ref", "refs/beagle/restore/by-hand/heads/team/x", "main");
        list = await points.ListAsync(repo.Path);
        Assert.All(list.Points, p => Assert.False(p.SameFiles));
        Assert.Equal(("team/x", null), list.Points.Where(p => p.Name.Contains("by-hand", StringComparison.Ordinal)).Select(p => (p.Branch, p.Made)).Single());
    }

    [SkippableFact]
    public async Task DeletingARestorePoint_TakesOnlyTheOneTheUserSaw()
    {
        using var repo = Feature();
        var applied = await Apply(repo, "a+c b");
        var points = new GitRestorePointService(new GitHistoryPreviewService());
        var main = repo.Git("rev-parse", "main");
        var feature = repo.Git("rev-parse", "feature");

        Task<bool> Delete(string name, string hash, int? told = null) => points.DeleteAsync(repo.Path, name, hash, told);

        Assert.False(await Delete(applied.RestorePoint!, feature));
        // For git, zeros mean any commit.
        Assert.False(await Delete(applied.RestorePoint!, new string('0', 40)));
        foreach (var other in new[] { "refs/heads/main", "refs/beagle/restore/../../heads/main", "refs/beagle/restore/x/heads/../../../../heads/main", "--stdin" })
            Assert.False(await Delete(other, main));
        Assert.Equal((applied.Before, main), (repo.Git("rev-parse", applied.RestorePoint!), repo.Git("rev-parse", "main")));

        Assert.True(await Delete(applied.RestorePoint!, applied.Before!));

        Assert.Empty(Refs(repo, "refs/beagle/"));
        Assert.Equal((main, feature), (repo.Git("rev-parse", "main"), repo.Git("rev-parse", "feature")));
        Assert.False(await Delete(applied.RestorePoint!, applied.Before!));
    }

    [SkippableFact]
    public async Task DeletingARestorePoint_IsRefusedWhenMoreHangsOnItThanTheUserWasTold()
    {
        using var repo = Feature();
        repo.Git("branch", "copy");
        // A remote's copy is no safety: the next push can take it away.
        repo.Git("update-ref", "refs/remotes/origin/feature", "feature");
        var applied = await Apply(repo, "a+c b");
        var points = new GitRestorePointService(new GitHistoryPreviewService());
        async Task<int?> Told() => (await points.ListAsync(repo.Path)).Points.Single().OnlyHere;
        var told = await Told();
        repo.Git("branch", "-D", "copy");

        Assert.Equal(0, told);
        Assert.False(await points.DeleteAsync(repo.Path, applied.RestorePoint!, applied.Before!, told));
        Assert.Equal(applied.Before, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Equal(3, told = await Told());
        Assert.True(await points.DeleteAsync(repo.Path, applied.RestorePoint!, applied.Before!, told));
    }

    [SkippableFact]
    public async Task ARestorePointWhoseCommitIsGone_DoesNotHideTheOthers()
    {
        using var repo = Feature();
        var applied = await Apply(repo, "a+c b");
        var lost = repo.Git("commit-tree", "-m", "Lost", "HEAD^{tree}");
        const string broken = "refs/beagle/restore/x/heads/feature";
        repo.Git("update-ref", broken, lost);
        var file = Path.Combine(repo.Path, ".git", "objects", lost[..2], lost[2..]);
        File.SetAttributes(file, FileAttributes.Normal);
        File.Delete(file);

        var list = await new GitRestorePointService(new GitHistoryPreviewService()).ListAsync(repo.Path);

        Assert.Null(list.Refusal);
        Assert.Equal([(broken, true, null, false), (applied.RestorePoint!, false, 3, true)],
            list.Points.Select(p => (p.Name, p.Broken, p.OnlyHere, p.SameFiles)));
        Assert.Equal("c", list.Points[1].Subject);
    }

    [SkippableFact]
    public async Task RestorePointsThatCannotBeRead_AreNotAnEmptyList()
    {
        using var folder = TestTempDir.Create("no-repository");
        InstalledGit.SkipUnlessItPreviews();
        Assert.Equal(HistoryPreviewRefusal.Failed, (await new GitRestorePointService(new GitHistoryPreviewService()).ListAsync(folder.Path)).Refusal);
    }

    private static GitHistoryApplyService Service() => new(new GitHistoryPreviewService());

    [SkippableFact]
    public async Task RefsOfAnApplyThatDied_AreRemovedADayLater_AndRestorePointsStay()
    {
        using var repo = Feature();
        var tip = repo.Git("rev-parse", "feature");
        var rewritten = repo.Git("commit-tree", "-p", "main", "-m", "all in one", "feature^{tree}");
        string Id(TimeSpan ago) => (DateTime.UtcNow - ago).ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture) + "-0a0a0a0a";
        var (died, running, done) = (Id(TimeSpan.FromDays(2)), Id(TimeSpan.FromMinutes(1)), Id(TimeSpan.FromDays(3)));
        string[] stay = [$"refs/beagle/applying/{running}", $"refs/beagle/restore/{running}/heads/feature", $"refs/beagle/restore/{done}/heads/feature"];
        foreach (var name in (string[])[.. stay, $"refs/beagle/applying/{died}", $"refs/beagle/restore/{died}/heads/feature"])
            repo.Git("update-ref", name, name.Contains("/applying/") ? rewritten : tip);

        var applied = await Apply(repo, "a+b c");

        Assert.Equal(stay.Append(applied.RestorePoint!).Order(StringComparer.Ordinal), Refs(repo, "refs/beagle/").Order(StringComparer.Ordinal));
    }

    [SkippableFact]
    public async Task TidyingUp_LeavesABranchThatIsOpenInAnotherWorktree()
    {
        using var repo = Feature();
        repo.Git("worktree", "add", "-q", repo.Beside("other"), "main");
        const string id = "20200101T000000000Z-0a0a0a0a";
        string[] both = [$"refs/beagle/applying/{id}", $"refs/beagle/restore/{id}/heads/main"];
        foreach (var name in both) repo.Git("update-ref", name, "main");

        await Service().RemoveLeftBehind(repo.Path, CancellationToken.None);

        Assert.Equal(both, Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task TidyingUp_KeepsTheRestorePointOfAMoveThatDidHappen()
    {
        using var repo = Feature();
        var id = "20200101T000000000Z-0a0a0a0a";
        repo.Git("update-ref", $"refs/beagle/applying/{id}", "feature");
        repo.Git("update-ref", $"refs/beagle/restore/{id}/heads/feature", "feature~1");

        await Service().RemoveLeftBehind(repo.Path, CancellationToken.None);

        Assert.Equal([$"refs/beagle/restore/{id}/heads/feature"], Refs(repo, "refs/beagle/"));
    }

    /// <summary>a.txt changed and n.txt new for the commit a, c.txt deleted for the commit c; staged.txt is staged and stays so.</summary>
    private static (ScratchRepo Repo, HistoryPlan Plan) WithChangedFiles(string? staged = null, bool newBase = false)
    {
        var repo = Feature();
        if (newBase)
        {
            repo.Git("checkout", "-q", "main");
            repo.Commit("Upstream", ("up.txt", "up\n"));
            repo.Git("checkout", "-q", "feature");
        }
        repo.Write("a.txt", "a, fixed\n");
        repo.Write("n.txt", "new\n");
        File.Delete(Path.Combine(repo.Path, "c.txt"));
        repo.Write("staged.txt", "staged\n");
        repo.Git("add", "staged.txt");
        if (staged is not null) repo.Git("add", staged);
        var plan = Plan(repo, "a b c");
        return (repo, plan with { Uncommitted = [new("a.txt", plan.Steps[0][0]), new("n.txt", plan.Steps[0][0]), new("c.txt", plan.Steps[2][0])] });
    }

    /// <summary>What a user has: the text of each file, and what git says of it.</summary>
    private static string Work(ScratchRepo repo) => string.Join('\n', Directory.EnumerateFiles(repo.Path).Order(StringComparer.Ordinal)
        .Select(f => $"{Path.GetFileName(f)}={File.ReadAllText(f)}").Append(repo.Git("status", "--porcelain=v2", "--untracked-files=all")));

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("a.txt")]
    public async Task ChangedFiles_GoIntoTheirCommits_AndComeBackUncommitted(string? staged)
    {
        var (repo, plan) = WithChangedFiles(staged);
        using var _ = repo;
        var (before, old) = (Work(repo), repo.Git("rev-parse", "HEAD"));
        var written = File.GetLastWriteTimeUtc(Path.Combine(repo.Path, "a.txt"));

        var applied = await Apply(repo, plan);

        Assert.Null(applied.Refusal);
        Assert.Null(applied.StillOnTop);
        Assert.Equal((old, 3, 2), (applied.Before, applied.CommitsBefore, applied.CommitsAfter));
        // Without its only file, "c" has nothing left.
        Assert.Equal(["b", "a"], Log(repo));
        Assert.Equal("a, fixed", repo.Git("show", "feature~1:a.txt"));
        Assert.Equal("new", repo.Git("show", "feature~1:n.txt"));
        Assert.Equal("staged.txt", repo.Git("diff", "--name-only", "HEAD"));
        Assert.Equal("", repo.Git("ls-files", "--others"));
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(repo.Path, "a.txt")));

        var back = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Null(back.Refusal);
        Assert.Equal((old, null), (back.After, back.StillOnTop));
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        if (staged is null) Assert.Equal(before, Work(repo));
        Assert.Equal("a, fixed\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
        repo.Git("fsck", "--strict");
    }

    [SkippableFact]
    public async Task AChangedFile_ThatMainChangedToo_GetsBoth_AndComesBackAsItWas()
    {
        using var repo = new ScratchRepo("history-apply");
        repo.Commit("a", ("a.txt", "one\n\n\n\ntwo\n"));
        var body = "main\n" + File.ReadAllText(Path.Combine(repo.Path, "a.txt"));
        repo.Git("branch", "-f", "main", "feature");
        repo.Commit("b", ("b.txt", "b\n"));
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("a.txt", body));
        repo.Git("checkout", "-q", "feature");
        repo.Write("a.txt", "one\n\n\n\ntwo, mine\n");
        var before = Work(repo);
        var plan = Plan(repo, "b");

        var applied = await Apply(repo, plan with { Uncommitted = [new("a.txt", plan.Steps[0][0])] });

        Assert.Null(applied.Refusal);
        Assert.Equal("main\none\n\n\n\ntwo, mine\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal(before, Work(repo));
    }

    private static string Lines(params (int Line, string Text)[] edits) => string.Concat(Enumerable.Range(1, 20)
        .Select(i => (edits.FirstOrDefault(e => e.Line == i).Text ?? $"line {i}") + "\n"));

    /// <summary>Two changes in p.txt, and the first of them chosen for the commit p, below the commit "later".</summary>
    private static async Task<(ScratchRepo Repo, HistoryPlan Plan)> WithChosenChange(bool staged, bool crLf = false)
    {
        var repo = new ScratchRepo("history-apply");
        if (crLf) repo.Git("config", "core.autocrlf", "true");
        repo.Commit("p", ("p.txt", Lines()));
        repo.Commit("later", ("later.txt", "later\n"));
        repo.Write("p.txt", Lines((3, "chosen"), (15, "rest")).ReplaceLineEndings(crLf ? "\r\n" : "\n"));
        if (staged) repo.Git("add", "p.txt");
        var changes = await new GitHistoryPreviewService().OpenChangesAsync(repo.Path, "p.txt");
        Assert.Equal([3, 15], Assert.Single(changes.Files).Parts.Select(p => p.Line));
        var plan = Plan(repo, "p later");
        return (repo, plan with { Chosen = [new("p.txt", plan.Steps[0][0], [0], changes.Diff!)] });
    }

    [SkippableTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task AChosenChange_GoesIntoItsCommit_AndTheRestStaysOnDisk(bool staged, bool crLf, bool savedAfterApply)
    {
        var (repo, plan) = await WithChosenChange(staged, crLf);
        using var _ = repo;
        var path = Path.Combine(repo.Path, "p.txt");
        var (before, text, written) = (Work(repo), File.ReadAllText(path), File.GetLastWriteTimeUtc(path));

        var applied = await Apply(repo, plan);

        Assert.Null(applied.Refusal);
        Assert.Equal(["later", "p"], Log(repo));
        Assert.Equal(Lines((3, "chosen")).TrimEnd(), repo.Git("show", "feature~1:p.txt"));
        Assert.Equal((text, written), (File.ReadAllText(path), File.GetLastWriteTimeUtc(path)));
        Assert.Equal(["-line 15", "+rest"], repo.Git("diff", "-U0", "--", "p.txt").Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l[0] is '-' or '+' && !l.StartsWith("---") && !l.StartsWith("+++")));
        if (savedAfterApply) File.WriteAllText(path, text += "newer\n");

        var back = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Null(back.Refusal);
        Assert.Null(back.StillOnTop);
        Assert.Equal(text, File.ReadAllText(path));
        if (!staged && !savedAfterApply) Assert.Equal(before, Work(repo));
        Assert.Equal("M p.txt", repo.Git("status", "--porcelain").Trim());
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChosenChange_InAFileThatMainChangedToo_StopsApply_BecauseTheRestIsInTheWay(bool staged)
    {
        var (repo, plan) = await WithChosenChange(staged);
        using var _ = repo;
        // On another commit of the same branch, so that the file it is chosen from stays the same.
        repo.Git("stash", "-q");
        repo.Git("branch", "-f", "main", "feature~1");
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("p.txt", Lines((20, "main"))));
        repo.Git("checkout", "-q", "feature");
        repo.Git("stash", "pop", "-q", "--index");
        plan = Plan(repo, "later") with { Chosen = [plan.Chosen[0] with { Into = plan.Steps[1][0] }] };
        var (before, old) = (Work(repo), repo.Git("rev-parse", "HEAD"));

        var applied = await Apply(repo, plan);

        Assert.Equal((HistoryApplyRefusal.RestInTheWay, "p.txt"), (applied.Refusal, applied.Message));
        Assert.Equal((before, old), (Work(repo), repo.Git("rev-parse", "feature")));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task AChosenChange_OfAFileWhoseStagedTextIsNotOnDisk_StopsApply()
    {
        var (repo, plan) = await WithChosenChange(staged: true);
        using var _ = repo;
        // git status then says that the disk has what is staged.
        repo.Git("update-index", "--assume-unchanged", "p.txt");
        repo.Write("p.txt", "something else\n");
        var before = Work(repo);

        var applied = await Apply(repo, plan);

        Assert.Equal((HistoryApplyRefusal.StagedInPart, "p.txt"), (applied.Refusal, applied.Message));
        Assert.Equal(before, Work(repo));
        Assert.Equal(Lines((3, "chosen"), (15, "rest")).TrimEnd(), repo.Git("show", ":p.txt"));
    }

    [SkippableFact]
    public async Task AChosenChange_OfAStagedFileThatIsCommittedWithCrLf_GoesIn()
    {
        using var repo = new ScratchRepo("history-apply");
        repo.Commit("p", ("p.txt", Lines().ReplaceLineEndings("\r\n")));
        // git keeps CR LF in a file that is committed with it.
        repo.Git("config", "core.autocrlf", "true");
        var text = Lines((3, "chosen"), (15, "rest")).ReplaceLineEndings("\r\n");
        repo.Write("p.txt", text);
        repo.Git("add", "p.txt");
        var changes = await new GitHistoryPreviewService().OpenChangesAsync(repo.Path, "p.txt");
        var plan = Plan(repo, "p");

        var applied = await Apply(repo, plan with { Chosen = [new("p.txt", plan.Steps[0][0], [0], changes.Diff!)] });

        Assert.Null(applied.Refusal);
        Assert.Equal(Lines((3, "chosen")).ReplaceLineEndings("\r\n").TrimEnd(), repo.Git("show", "feature:p.txt").TrimEnd());
        Assert.Equal(text, File.ReadAllText(Path.Combine(repo.Path, "p.txt")));
        Assert.Equal("M p.txt", repo.Git("status", "--porcelain").Trim());
    }

    [SkippableFact]
    public async Task AllChangesChosen_IsLikeTheWholeFile_AlsoWhenMainChangedItToo()
    {
        var (repo, plan) = await WithChosenChange(staged: false);
        using var _ = repo;
        repo.Git("stash", "-q");
        repo.Git("branch", "-f", "main", "feature~1");
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("p.txt", Lines((20, "main"))));
        repo.Git("checkout", "-q", "feature");
        repo.Git("stash", "pop", "-q");
        plan = Plan(repo, "later") with { Chosen = [plan.Chosen[0] with { Into = plan.Steps[1][0], Parts = [0, 1] }] };
        var before = Work(repo);

        var applied = await Apply(repo, plan);

        Assert.Null(applied.Refusal);
        Assert.Equal(Lines((3, "chosen"), (15, "rest"), (20, "main")), File.ReadAllText(Path.Combine(repo.Path, "p.txt")));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal(before, Work(repo));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenGitRefuses_AFileWithAChosenChangeIsAsBefore(bool staged)
    {
        var (repo, plan) = await WithChosenChange(staged);
        using var _ = repo;
        repo.Git("stash", "-q");
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("mine.txt", "theirs\n"));
        repo.Git("checkout", "-q", "feature");
        repo.Git("stash", "pop", "-q", "--index");
        repo.Write("mine.txt", "in the way\n");
        var before = Work(repo);

        var applied = await Apply(repo, plan);

        Assert.Equal(HistoryApplyRefusal.GitRefused, applied.Refusal);
        Assert.Equal(before, Work(repo));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("a.txt")]
    public async Task WhenGitRefuses_TheChangedFilesAreUncommittedAsBefore(string? staged)
    {
        var (repo, plan) = WithChangedFiles(staged);
        using var _ = repo;
        repo.Git("stash", "-q", "-u");
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("mine.txt", "theirs\n"));
        repo.Git("checkout", "-q", "feature");
        repo.Git("stash", "pop", "-q", "--index");
        repo.Write("mine.txt", "in the way\n");
        var (before, old) = (Work(repo), repo.Git("rev-parse", "HEAD"));

        var applied = await Apply(repo, plan);

        Assert.Equal(HistoryApplyRefusal.GitRefused, applied.Refusal);
        Assert.Null(applied.StillOnTop);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Equal(before, Work(repo));
        Assert.Empty(Refs(repo, "refs/beagle/"));
    }

    [SkippableFact]
    public async Task AChangedFile_SavedAfterTheUserLooked_StopsApply_AndSavedLaterKeepsTheLaterText()
    {
        var (repo, plan) = WithChangedFiles();
        using var _ = repo;
        var before = Work(repo);
        Assert.Equal(HistoryApplyRefusal.FilesChanged, (await Apply(repo, plan, s => s with { Uncommitted = "other" })).Refusal);
        Assert.Equal(before, Work(repo));

        var applied = await Apply(repo, plan, after: at => { if (at == "on-top") repo.Write("a.txt", "later\n"); });

        Assert.Null(applied.Refusal);
        Assert.Equal("later\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("a, fixed", repo.Git("show", "HEAD:a.txt"));
    }

    [SkippableFact]
    public async Task AFileStagedInPart_WhileApplyWorks_StopsIt()
    {
        var (repo, plan) = WithChangedFiles();
        using var _ = repo;
        var before = "";

        var applied = await Apply(repo, plan, after: at =>
        {
            if (at != "stored") return;
            repo.Write("a.txt", "only staged\n");
            repo.Git("add", "a.txt");
            repo.Write("a.txt", "a, fixed\n");
            before = Work(repo);
        });

        Assert.Equal(HistoryApplyRefusal.FilesChanged, applied.Refusal);
        Assert.Equal(before, Work(repo));
    }

    /// <summary>A version of the file that is in no commit and not on disk.</summary>
    private static void OnlyStage(ScratchRepo repo, string path, string onDisk)
    {
        repo.Write(path, "only staged\n");
        repo.Git("add", "--", path);
        repo.Write(path, onDisk);
    }

    [SkippableFact]
    public async Task GoingBack_StopsForAVersionThatIsOnlyStaged_AndKeepsOneThatIsOnDiskToo()
    {
        var (repo, plan) = WithChangedFiles();
        using var _ = repo;
        var applied = await Apply(repo, plan);
        OnlyStage(repo, "a.txt", "later\n");
        var before = Work(repo);

        var refused = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Equal((HistoryApplyRefusal.StagedInPart, "a.txt"), (refused.Refusal, refused.Message));
        Assert.Equal(before, Work(repo));
        repo.Git("add", "a.txt");
        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal("later", repo.Git("show", ":a.txt"));
        Assert.Equal("later\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
    }

    [SkippableFact]
    public async Task GoingBack_StopsForAVersionThatIsOnlyStaged_InAFolderWhereTheFileWas()
    {
        using var repo = Feature();
        File.Delete(Path.Combine(repo.Path, "b.txt"));
        var plan = Plan(repo, "a b c");
        var applied = await Apply(repo, plan with { Uncommitted = [new("b.txt", plan.Steps[2][0])] });
        Assert.Null(applied.Refusal);
        Directory.CreateDirectory(Path.Combine(repo.Path, "b.txt"));
        OnlyStage(repo, "b.txt/x", "later\n");
        var head = repo.Git("rev-parse", "HEAD");

        var refused = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);

        Assert.Equal((HistoryApplyRefusal.StagedInPart, "b.txt/x"), (refused.Refusal, refused.Message));
        Assert.Equal(head, repo.Git("rev-parse", "HEAD"));
        Assert.Equal("only staged", repo.Git("show", ":b.txt/x"));
        // Staged whole, it may go back, and the index keeps it.
        repo.Git("add", "b.txt/x");
        var back = await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!);
        Assert.Null(back.Refusal);
        Assert.True(back.StillStaged);
        Assert.Equal("later", repo.Git("show", ":b.txt/x"));
    }

    [SkippableFact]
    public async Task AnExecutableBitThatIsOnlyStaged_GoesIn()
    {
        using var repo = Feature();
        repo.Git("config", "core.fileMode", "false");
        repo.Write("new.sh", "run\n");
        repo.Git("add", "--chmod=+x", "new.sh");
        repo.Git("update-index", "--chmod=+x", "a.txt");
        var before = repo.Git("status", "--porcelain=v2");
        var plan = Plan(repo, "a b c");

        var applied = await Apply(repo, plan with { Uncommitted = [new("new.sh", plan.Steps[0][0]), new("a.txt", plan.Steps[0][0])] });

        Assert.Null(applied.Refusal);
        Assert.Equal(["100755", "100755"], repo.Git("ls-tree", "HEAD", "new.sh", "a.txt").Split('\n').Select(l => l.Split(' ')[0]));
        Assert.Equal("", repo.Git("status", "--porcelain"));

        Assert.Null((await Service().GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!)).Refusal);
        Assert.Equal(before, repo.Git("status", "--porcelain=v2"));
    }

    [SkippableFact]
    public async Task AVersionStagedDuringApply_IsStillStaged_WhenApplyDoesNotHappen()
    {
        var (repo, plan) = WithChangedFiles(newBase: true);
        using var _ = repo;
        repo.Write("up.txt", "in the way\n");
        var old = repo.Git("rev-parse", "HEAD");

        var applied = await Apply(repo, plan, after: at => { if (at == "on-top") OnlyStage(repo, "a.txt", "later\n"); });

        Assert.Equal(HistoryApplyRefusal.GitRefused, applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Equal("only staged", repo.Git("show", ":a.txt"));
        Assert.Equal("staged.txt\na.txt".Split('\n').Order(), repo.Git("diff", "--cached", "--name-only").Split('\n').Order());
    }

    [SkippableFact]
    public async Task ACommitFromAnotherTerminal_ThatTakesTheStagedFiles_IsNotUndoneInTheIndex()
    {
        var (repo, plan) = WithChangedFiles();
        using var _ = repo;

        var applied = await Apply(repo, plan, after: at => { if (at == "staged") repo.Git("commit", "-q", "-m", "theirs"); });

        Assert.Equal(HistoryApplyRefusal.BranchMoved, applied.Refusal);
        Assert.Equal(["a.txt", "c.txt", "n.txt"], applied.TakenAlong.Order());
        Assert.Equal("theirs", repo.Git("log", "-1", "--format=%s"));
        Assert.Equal("", repo.Git("status", "--porcelain"));
    }

    [SkippableFact]
    public async Task WhenGitCannotPutTheIndexBack_ItIsSaid()
    {
        var (repo, plan) = WithChangedFiles(newBase: true);
        using var _ = repo;
        var old = repo.Git("rev-parse", "HEAD");

        var applied = await Apply(repo, plan, after: at => { if (at == "on-top") File.WriteAllText(Path.Combine(repo.Path, ".git", "index.lock"), ""); });

        Assert.Equal(HistoryApplyRefusal.GitRefused, applied.Refusal);
        Assert.True(applied.StillStaged);
        Assert.Null(applied.StillOnTop);
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Equal("a, fixed\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
    }

    [SkippableFact]
    public async Task AnAnnouncedFile_CanStillGoIn_AfterARefusal()
    {
        var (repo, plan) = WithChangedFiles(newBase: true);
        using var _ = repo;
        repo.Git("add", "-N", "n.txt");
        repo.Write("up.txt", "in the way\n");

        Assert.Equal(HistoryApplyRefusal.GitRefused, (await Apply(repo, plan)).Refusal);

        File.Delete(Path.Combine(repo.Path, "up.txt"));
        Assert.Null((await Apply(repo, plan)).Refusal);
        Assert.Equal("new", repo.Git("show", "HEAD~1:n.txt"));
    }

    [SkippableTheory]
    [InlineData("one\nOUT\n\n\n\ntwo, mine\n", HistoryApplyRefusal.FilterChanges)]
    [InlineData("one\n\n\n\ntwo, mine\n", null)]
    [InlineData("one\r\n\r\n\r\n\r\ntwo, mine\r\n", null)]
    public async Task WhatAFilterLeavesOut_IsOnlyOnDisk_SoGitDoesNotWriteThatFile(string mine, string? refusal)
    {
        using var repo = new ScratchRepo("history-apply");
        repo.Git("config", "filter.f.clean", "sed /OUT/d");
        repo.Commit("a", ("a.txt", "one\n\n\n\ntwo\n"), (".gitattributes", "a.txt filter=f text\n"));
        repo.Git("branch", "-f", "main", "feature");
        repo.Commit("b", ("b.txt", "b\n"));
        repo.Git("checkout", "-q", "main");
        repo.Commit("Upstream", ("a.txt", "main\none\n\n\n\ntwo\n"));
        repo.Git("checkout", "-q", "feature");
        repo.Write("a.txt", mine);
        var before = Work(repo);
        var plan = Plan(repo, "b");

        var applied = await Apply(repo, plan with { Uncommitted = [new("a.txt", plan.Steps[0][0])] });

        Assert.Equal(refusal, applied.Refusal);
        if (refusal is null) return;
        Assert.Equal("a.txt", applied.Message);
        Assert.Equal(before, Work(repo));
    }

    /// <summary>A kill of the session server is an exception here: nothing after the step runs, so nothing is put right.</summary>
    [SkippableTheory]
    [InlineData("staged", false)]
    [InlineData("on-top", true)]
    [InlineData("held", true)]
    [InlineData("saved", true)]
    [InlineData("changed", false)]
    public async Task KilledDuringApply_NoTextIsLost_AndTheWindowSaysWhatIsOnTop(string step, bool onTop)
    {
        var (repo, plan) = WithChangedFiles(newBase: step == "changed");
        using var _ = repo;
        OnlyStage(repo, "staged.txt", "staged\n");
        var old = repo.Git("rev-parse", "HEAD");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(repo, plan, after: at => { if (at == step) throw new InvalidOperationException(); }));

        Assert.Equal("a, fixed\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(repo.Path, "n.txt")));
        var note = await Service().UnfinishedAsync(repo.Path);
        Assert.Equal(onTop ? repo.Git("rev-parse", "feature") : null, note?.OnTop);
        if (!onTop) return;
        // What the window tells the user to do.
        repo.Git("reset", "-q", "--soft", "HEAD~1");
        Assert.Equal(old, repo.Git("rev-parse", "feature"));
        Assert.Equal("only staged", repo.Git("show", ":staged.txt"));
        Assert.Equal("a, fixed\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Null((await Service().UnfinishedAsync(repo.Path))?.OnTop);
    }

    [SkippableTheory]
    [InlineData("back", true)]
    [InlineData("taken-off", false)]
    public async Task KilledOnTheWayBack_NoTextIsLost(string step, bool onTop)
    {
        var (repo, plan) = WithChangedFiles();
        using var _ = repo;
        var applied = await Apply(repo, plan);
        var service = new GitHistoryApplyService(new GitHistoryPreviewService())
        {
            After = (at, _) => at == step ? throw new InvalidOperationException() : Task.CompletedTask,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!));

        Assert.Equal("a, fixed\n", File.ReadAllText(Path.Combine(repo.Path, "a.txt")));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(repo.Path, "n.txt")));
        Assert.Equal(onTop, (await Service().UnfinishedAsync(repo.Path))?.OnTop is not null);
    }

    private static ScratchRepo Feature()
    {
        var repo = new ScratchRepo("history-apply");
        foreach (var name in Subjects) repo.Commit(name, ($"{name}.txt", name + "\n"));
        return repo;
    }

    /// <summary>Commits by subject: a space starts a new one, <c>+</c> folds into the one before.</summary>
    private static HistoryPlan Plan(ScratchRepo repo, string steps, string dropped = "")
    {
        var hashes = repo.Git("log", "--format=%s %H", "main..HEAD").Split('\n').Where(l => l.Split(' ') is [_, { Length: >= 40 }])
            .ToDictionary(l => l.Split(' ')[0], l => l.Split(' ')[1]);
        return new HistoryPlan(
            [.. steps.Split(' ').Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(n => hashes[n])])],
            [.. dropped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => hashes[n])]);
    }

    private static Task<HistoryApplied> Apply(
        ScratchRepo repo, string steps, Func<HistorySeen, HistorySeen>? seen = null, Action<string>? after = null) =>
        Apply(repo, Plan(repo, steps), seen, after);

    private static async Task<HistoryApplied> Apply(
        ScratchRepo repo, HistoryPlan plan, Func<HistorySeen, HistorySeen>? seen = null, Action<string>? after = null, string from = "")
    {
        using var hang = TestTimeouts.HangToken();
        var preview = new GitHistoryPreviewService();
        var draft = new HistoryDraft(7, 1, [new HistoryVersion("Edit", plan)]);
        var shown = await preview.PreviewAsync(repo.Path, "main", hang.Token, _ => draft);
        var saw = new HistorySeen(shown.Head!, shown.OntoHash!, draft.Version, Uncommitted: shown.Uncommitted);
        var service = new GitHistoryApplyService(preview)
        {
            After = (at, _) => { after?.Invoke(at); return Task.CompletedTask; },
        };
        return await service.ApplyAsync(Path.Combine(repo.Path, from), "main", seen?.Invoke(saw) ?? saw, _ => draft, hang.Token);
    }

    /// <summary>Two new files on main, the first of which git writes before it runs <paramref name="command"/> for the second.</summary>
    private static void WhileFilesChange(ScratchRepo repo, string command, params (string, string)[] also)
    {
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", [("n.txt", "theirs\n"), ("z.slow", "theirs\n"), .. also]);
        repo.Git("checkout", "-q", "feature");
        File.WriteAllText(Path.Combine(repo.Path, ".git", "info", "attributes"), "*.slow filter=meanwhile\n");
        repo.Git("config", "filter.meanwhile.smudge", command + "; cat");
    }

    private static string[] Log(ScratchRepo repo) => repo.Git("log", "--format=%s", "main..feature").Split('\n');

    private static string[] Refs(ScratchRepo repo, string under) =>
        repo.Git("for-each-ref", "--format=%(refname)", under).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The working folder and the index, by content.</summary>
    private static string Files(ScratchRepo repo) => string.Join('\n', Directory.EnumerateFiles(repo.Path)
        .Append(Path.Combine(repo.Path, ".git", "index")).Order(StringComparer.Ordinal)
        .Select(f => $"{Path.GetFileName(f)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))}"));
}
