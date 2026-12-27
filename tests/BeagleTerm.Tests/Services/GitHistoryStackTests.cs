using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// Branches on commits below the tip move with an Apply, all of them or none: each to the new version of its commit, with
/// a restore point of its own.
/// </summary>
public sealed class GitHistoryStackTests
{
    [SkippableFact]
    public async Task ALowerBranch_GoesToTheNewVersionOfItsCommit()
    {
        using var repo = Stack();
        var old = repo.Git("rev-parse", "lower");

        var shown = await Preview(repo, "b a c");
        var applied = await Apply(repo, "b a c");

        // lower was on b (a, b); b is now the first, so lower no longer has a.
        Assert.Equal(new HistoryStackBranch("lower", old, old, Elsewhere: false, Moves: true, Gains: 0, Loses: 1), Assert.Single(shown.Stack!));
        Assert.Null(applied.Refusal);
        Assert.Equal(("lower", old, repo.Git("rev-parse", "feature~2")), Assert.Single(applied.Stack) is var b ? (b.Name, b.Before, b.After) : default);
        Assert.Equal(repo.Git("rev-parse", "feature~2"), repo.Git("rev-parse", "lower"));
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!.Replace("/heads/feature", "/heads/lower")));
        Assert.Empty(applied.NotMoved);
        Assert.Empty(Ours(repo));
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task OnlyTheBranchesTheUserChose_Move()
    {
        using var repo = Stack();
        repo.Git("branch", "second", "lower");
        var old = repo.Git("rev-parse", "lower");

        var applied = await Apply(repo, "a+b c", stack: s => [.. s.Where(b => b.Name == "second")]);

        Assert.Null(applied.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "lower"));
        Assert.Equal(repo.Git("rev-parse", "feature~1"), repo.Git("rev-parse", "second"));
    }

    [SkippableFact]
    public async Task ABranchWhoseCommitIsDropped_GoesToTheOneBelow_OrToTheBase()
    {
        using var repo = Stack();
        repo.Git("branch", "first", "feature~2");

        var applied = await Apply(repo, "c", dropped: "a b");

        Assert.Null(applied.Refusal);
        Assert.Equal(repo.Git("rev-parse", "main"), repo.Git("rev-parse", "lower"));
        Assert.Equal(repo.Git("rev-parse", "main"), repo.Git("rev-parse", "first"));
    }

    [SkippableFact]
    public async Task ACopyOnTheLastCommit_StaysUnlessChosen_AndUnchangedCommitsAreNotListed()
    {
        using var repo = Stack();
        repo.Git("branch", "backup", "feature");
        repo.Git("branch", "first", "feature~2");

        var shown = await Preview(repo, "a c b");

        Assert.Equal([("lower", true), ("backup", false)], shown.Stack!.Select(b => (b.Name, b.Moves)));
    }

    [SkippableFact]
    public async Task ABranchThatIsOpenInAnotherWorktree_Stays_AndIsRefusedWhenAskedFor()
    {
        using var repo = Stack();
        repo.Git("worktree", "add", "-q", repo.Beside("other"), "lower");
        var (old, tip) = (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature"));

        var shown = await Preview(repo, "a+b c");
        var refused = await Apply(repo, "a+b c", stack: s => s);

        Assert.True(Assert.Single(shown.Stack!) is { Elsewhere: true, Moves: false });
        Assert.Equal((HistoryApplyRefusal.StackChanged, "lower"), (refused.Refusal, refused.Message));
        Assert.Equal((old, tip), (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature")));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle/"));
    }

    [SkippableTheory]
    [InlineData("stored", false)]
    [InlineData("saved", false)]
    [InlineData("saved", true)]
    public async Task ACommitOnALowerBranchMeanwhile_IsKept_AndNothingMoves(string step, bool changesFiles)
    {
        using var repo = Stack();
        if (changesFiles) NewOnMain(repo);
        var tip = repo.Git("rev-parse", "feature");
        var theirs = "";

        var applied = await Apply(repo, "a+b c", after: at => { if (at == step) theirs = CommitOn(repo, "lower"); });

        Assert.Equal((HistoryApplyRefusal.StackChanged, "lower"), (applied.Refusal, applied.Message));
        Assert.Equal((theirs, tip), (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature")));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle/"));
    }

    [SkippableTheory]
    [InlineData("switch", false)]
    [InlineData("switch", true)]
    [InlineData("worktree", false)]
    [InlineData("worktree", true)]
    public async Task ABranchThatIsOpenedMeanwhile_IsNotMovedUnderItsFiles(string how, bool changesFiles)
    {
        using var repo = Stack();
        if (changesFiles) NewOnMain(repo);
        var (old, tip) = (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature"));

        var applied = await Apply(repo, "b a c", after: at =>
        {
            if (at != "saved") return;
            if (how == "switch") repo.Git("checkout", "-q", "lower");
            else repo.Git("worktree", "add", "-q", repo.Beside("other"), "lower");
        });

        Assert.Equal((HistoryApplyRefusal.StackChanged, "lower"), (applied.Refusal, applied.Message));
        Assert.Equal((old, tip), (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature")));
        Assert.Equal("", repo.Git("status", "--porcelain"));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle/"));
    }

    [SkippableFact]
    public async Task ABranchThatIsOpenedWhileGitChangesFiles_Stays_AndTheRestMove()
    {
        using var repo = Stack();
        NewOnMain(repo);
        repo.Git("branch", "second", "lower");
        var old = repo.Git("rev-parse", "lower");

        var applied = await Apply(repo, "a b c", after: at => { if (at == "changed") repo.Git("worktree", "add", "-q", repo.Beside("other"), "lower"); });

        Assert.Equal((null, old), (applied.Refusal, repo.Git("rev-parse", "lower")));
        Assert.Equal(["lower"], applied.NotMoved);
        Assert.Equal(repo.Git("rev-parse", "feature~1"), repo.Git("rev-parse", "second"));
    }

    [SkippableFact]
    public async Task AnotherSessionServerThatLooksMeanwhile_DoesNotHoldTheStackUp()
    {
        using var repo = Stack();
        NewOnMain(repo);

        var applied = await Apply(repo, "a b c", after: at =>
        {
            if (at != "saved") return;
            // What the look of one that takes it for ended would leave.
            foreach (var line in Ours(repo).Split('\n')) repo.Git("update-ref", "-d", line.Split('\t')[1]);
        });

        Assert.Null(applied.Refusal);
        Assert.Empty(applied.NotMoved);
        Assert.Equal(repo.Git("rev-parse", "feature~1"), repo.Git("rev-parse", "lower"));
    }

    [SkippableFact]
    public async Task ALook_LeavesTheRefsOfAnApplyThatCanBeAtWork()
    {
        using var repo = Stack();
        NewOnMain(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, "a b c", after: at => { if (at == "saved") throw new Killed(); }));
        var ours = Ours(repo);

        Assert.Null(await Service().UnfinishedAsync(repo.Path));
        Assert.Equal(ours, Ours(repo));
        Assert.Null(await Service(days: 1).UnfinishedAsync(repo.Path));
        Assert.Empty(Ours(repo));
    }

    [SkippableFact]
    public async Task WhatADeadApplyLeft_IsTidied_AlsoWhileALowerBranchIsOpenElsewhere()
    {
        using var repo = Stack();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, "a+b c", after: at => { if (at == "saved") throw new Killed(); }));
        repo.Git("worktree", "add", "-q", repo.Beside("other"), "lower");

        await Service(days: 2).RemoveLeftBehind(repo.Path, CancellationToken.None);

        Assert.Empty(repo.Git("for-each-ref", "refs/beagle/"));
    }

    [SkippableFact]
    public async Task ANoteAboutFilesPutAside_IsOnlyOnTheUsersOwnBranch()
    {
        Skip.If(OperatingSystem.IsWindows(), "sh there cannot kill the git that started it");
        using var repo = Stack();
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", ("n.txt", "theirs\n"), ("z.slow", "theirs\n"));
        repo.Git("checkout", "-q", "feature");
        File.WriteAllText(Path.Combine(repo.Path, ".git", "info", "attributes"), "*.slow filter=meanwhile\n");
        repo.Git("config", "filter.meanwhile.smudge", "kill -9 $PPID; cat");
        Assert.Equal(HistoryApplyRefusal.StoppedHalfway, (await Apply(repo, "a b c")).Refusal);
        repo.Git("config", "--remove-section", "filter.meanwhile");
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("stash", "push", "-q", "--include-untracked", "-m", (await Service().UnfinishedAsync(repo.Path))!.StashName);

        Assert.NotNull((await Service().UnfinishedAsync(repo.Path))?.Stash);
        await Service(days: 2).RemoveLeftBehind(repo.Path, CancellationToken.None);
        repo.Git("checkout", "-q", "lower");
        Assert.Null(await Service().UnfinishedAsync(repo.Path));

        repo.Git("stash", "drop", "-q");
        await Service(days: 2).RemoveLeftBehind(repo.Path, CancellationToken.None);
        Assert.Empty(Ours(repo));
    }

    [SkippableFact]
    public async Task GoingBack_TakesABranchWhoseCommitWasDropped_UnlessTheUserPutItThere()
    {
        using var repo = Stack();
        var old = repo.Git("rev-parse", "lower");
        var applied = await Apply(repo, "a c", dropped: "b");
        async Task<HistoryRestorePoint> Point() => (await new GitRestorePointService(new GitHistoryPreviewService()).ListAsync(repo.Path, CancellationToken.None))
            .Points.Single(p => p.Branch == "feature");
        var point = await Point();

        repo.Git("branch", "-f", "lower", "main");
        Assert.Empty((await Point()).With);
        repo.Git("update-ref", "-m", GitHistoryApplyService.MoveNote, "refs/heads/lower", "feature~1");
        var back = await Service().GoBackAsync(repo.Path, point.Name, applied.After!, stack: point.With);

        Assert.Equal([new HistoryStackMove("lower", repo.Git("rev-parse", "feature~2"))], point.With);
        Assert.Null(back.Refusal);
        Assert.Equal(old, repo.Git("rev-parse", "lower"));
    }

    [SkippableFact]
    public async Task WhenFilesChange_TheLowerBranchMovesToo()
    {
        using var repo = Stack();
        NewOnMain(repo);

        var applied = await Apply(repo, "a b c");

        Assert.Null(applied.Refusal);
        Assert.Equal(repo.Git("rev-parse", "feature~1"), repo.Git("rev-parse", "lower"));
        Assert.Equal("lower", Assert.Single(applied.Stack).Name);
        Assert.Empty(Ours(repo));
    }

    [SkippableFact]
    public async Task ACommitWhileGitChangesFiles_KeepsThatBranch_AndSaysSo()
    {
        using var repo = Stack();
        NewOnMain(repo);
        var theirs = "";

        var applied = await Apply(repo, "a b c", after: at => { if (at == "changed") theirs = CommitOn(repo, "lower"); });

        Assert.Null(applied.Refusal);
        Assert.Equal("lower", Assert.Single(applied.NotMoved));
        Assert.Empty(applied.Stack);
        Assert.Equal(theirs, repo.Git("rev-parse", "lower"));
        Assert.Empty(Ours(repo));
    }

    [SkippableFact]
    public async Task AServerThatDiesBetweenTheBranches_LeavesANote_ForADay()
    {
        using var repo = Stack();
        NewOnMain(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, "a b c", after: at => { if (at == "changed") throw new Killed(); }));

        var told = await Service().UnfinishedAsync(repo.Path);

        Assert.True(told is { Branch: "feature", BranchMoved: true, FileCount: 0 });
        Assert.Equal(["lower"], told!.Stack);
        Assert.Null(await Service(days: 2).UnfinishedAsync(repo.Path));
        Assert.Empty(Ours(repo));
        Assert.Equal(2, repo.Git("for-each-ref", "--format=%(refname)", GitHistoryApplyService.RestoreRefs).Split('\n').Length);
    }

    [SkippableFact]
    public async Task TheNote_GoesOnceTheBranchIsPutRight()
    {
        using var repo = Stack();
        NewOnMain(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, "a b c", after: at => { if (at == "changed") throw new Killed(); }));

        repo.Git("branch", "-f", "lower", "feature~1");

        Assert.Null(await Service(days: 1).UnfinishedAsync(repo.Path));
        Assert.Empty(Ours(repo));
    }

    [SkippableFact]
    public async Task ABranchThatMovedWithoutTheUsersOwn_IsNamed_ButNotOnThatBranchItself()
    {
        using var repo = Stack();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, "a+b c", after: at => { if (at == "saved") throw new Killed(); }));
        var to = repo.Git("for-each-ref", "--format=%(objectname)", GitHistoryApplyService.StackRefs);
        repo.Git("update-ref", "refs/heads/lower", to);

        var told = await Service().UnfinishedAsync(repo.Path);
        repo.Git("checkout", "-q", "lower");

        Assert.True(told is { BranchMoved: false });
        Assert.Equal(["lower"], told!.Stack);
        Assert.Null(await Service().UnfinishedAsync(repo.Path));
    }

    [SkippableFact]
    public async Task GoingBack_TakesTheLowerBranchBackToo_WithAWayForwardAgain()
    {
        using var repo = Stack();
        var (old, tip) = (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature"));
        var applied = await Apply(repo, "a+b c");
        var after = repo.Git("rev-parse", "lower");

        var point = (await new GitRestorePointService(new GitHistoryPreviewService()).ListAsync(repo.Path, CancellationToken.None))
            .Points.Single(p => p.Branch == "feature");
        var back = await Service().GoBackAsync(repo.Path, point.Name, applied.After!, stack: point.With);

        Assert.Equal([new HistoryStackMove("lower", after)], point.With);
        Assert.Null(back.Refusal);
        Assert.Equal((old, tip), (repo.Git("rev-parse", "lower"), repo.Git("rev-parse", "feature")));
        Assert.Equal(after, repo.Git("rev-parse", back.RestorePoint!.Replace("/heads/feature", "/heads/lower")));
    }

    [SkippableFact]
    public async Task GoingBack_LeavesALowerBranchWithNewerCommits()
    {
        using var repo = Stack();
        var applied = await Apply(repo, "a+b c");
        var theirs = CommitOn(repo, "lower");

        var point = (await new GitRestorePointService(new GitHistoryPreviewService()).ListAsync(repo.Path, CancellationToken.None))
            .Points.Single(p => p.Branch == "feature");
        var refused = await Service().GoBackAsync(repo.Path, point.Name, applied.After!, stack: applied.Stack.Select(b => new HistoryStackMove(b.Name, b.After)).ToList());

        Assert.Empty(point.With);
        Assert.Equal((HistoryApplyRefusal.StackChanged, "lower"), (refused.Refusal, refused.Message));
        Assert.Equal((applied.After, theirs), (repo.Git("rev-parse", "feature"), repo.Git("rev-parse", "lower")));
    }

    [Theory]
    [InlineData("a b c d", 0, "a b c d", "b", "b", 0, 0)]
    [InlineData("a b c d", 0, "a c b d", "b", "b", 1, 0)]
    [InlineData("a b c d", 0, "a b+d c", "b", "b", 1, 0)]
    [InlineData("a b c d", 1, "c d", "b", "a", 0, 0)]
    [InlineData("a b c d", 0, "c d", "b", null, 0, 0)]
    [InlineData("a b c d", 0, "d a b c", "a", "a", 1, 0)]
    [InlineData("a b c d", 0, "c a b d", "c", "c", 0, 2)]
    public void Place_CountsWhatABranchGetsAndLoses(string range, int kept, string made, string on, string? at, int gains, int loses)
    {
        var placed = Assert.Single(HistoryStack.Place(range.Split(' '), kept,
            [.. made.Split(' ').Select(s => (IReadOnlyList<string>)s.Split('+'))], [new HistoryBranchAt("x", on, false), new HistoryBranchAt("y", "elsewhere", false)]));

        Assert.Equal((at, gains, loses), (placed.At, placed.Gains, placed.Loses));
    }

    private sealed class Killed : Exception;

    /// <summary>feature is a, b, c above main; lower is on b.</summary>
    private static ScratchRepo Stack()
    {
        var repo = new ScratchRepo("history-stack");
        foreach (var name in (string[])["a", "b", "c"]) repo.Commit(name, ($"{name}.txt", name + "\n"));
        repo.Git("branch", "lower", "feature~1");
        return repo;
    }

    private static void NewOnMain(ScratchRepo repo)
    {
        repo.Git("checkout", "-q", "main");
        repo.Commit("New on main", ("n.txt", "n\n"));
        repo.Git("checkout", "-q", "feature");
    }

    /// <summary>What another terminal's commit does, without a worktree for it.</summary>
    private static string CommitOn(ScratchRepo repo, string branch)
    {
        var commit = repo.Git("commit-tree", "-p", branch, "-m", "Theirs", branch + "^{tree}");
        repo.Git("update-ref", "refs/heads/" + branch, commit);
        return commit;
    }

    private static string Ours(ScratchRepo repo) => repo.Git("for-each-ref", GitHistoryApplyService.ApplyingRefs, GitHistoryApplyService.StackRefs);

    private static HistoryDraft Draft(ScratchRepo repo, string steps, string dropped)
    {
        var hashes = repo.Git("log", "--format=%s %H", "main..feature").Split('\n').ToDictionary(l => l.Split(' ')[0], l => l.Split(' ')[1]);
        return new HistoryDraft(7, 1, [new HistoryVersion("Edit", new HistoryPlan(
            [.. steps.Split(' ').Select(s => (IReadOnlyList<string>)[.. s.Split('+').Select(n => hashes[n])])],
            [.. dropped.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(n => hashes[n])]))]);
    }

    private static async Task<HistoryPreview> Preview(ScratchRepo repo, string steps, string dropped = "")
    {
        using var hang = TestTimeouts.HangToken();
        var draft = Draft(repo, steps, dropped);
        return await new GitHistoryPreviewService().PreviewAsync(repo.Path, "main", hang.Token, _ => draft);
    }

    /// <summary>Moves the branches that move by default, unless <paramref name="stack"/> chooses from all of them.</summary>
    private static async Task<HistoryApplied> Apply(ScratchRepo repo, string steps, string dropped = "",
        Func<IReadOnlyList<HistoryStackBranch>, IReadOnlyList<HistoryStackBranch>>? stack = null, Action<string>? after = null)
    {
        using var hang = TestTimeouts.HangToken();
        var draft = Draft(repo, steps, dropped);
        var shown = await Preview(repo, steps, dropped);
        var chosen = stack?.Invoke(shown.Stack!) ?? [.. shown.Stack!.Where(b => b.Moves)];
        return await Service(after: after).ApplyAsync(repo.Path, "main", new HistorySeen(shown.Head!, shown.OntoHash!, draft.Version), _ => draft,
            hang.Token, stack: [.. chosen.Select(b => new HistoryStackMove(b.Name, b.From))]);
    }

    private static GitHistoryApplyService Service(int days = 0, Action<string>? after = null) =>
        new(new GitHistoryPreviewService(), new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(days)))
        {
            WorksHere = true,
            After = (at, _) => { after?.Invoke(at); return Task.CompletedTask; },
        };
}
