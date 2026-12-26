using BeagleTerm.PowerShell.Git;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>
/// Apply when files on disk change, against real repositories: it ends wholly before or wholly after, also when it is
/// killed at any step, and no text that is only on disk is ever gone. Off in the product
/// (<see cref="GitHistoryApplyService.ChangesFilesHere"/>); Linux only so far.
/// </summary>
public sealed class GitHistoryFileMoveTests
{
    private const string Mine = "MY TEXT\n";
    private static readonly string[] Steps = ["planned", "stepping", "stepped", "checked", "moved"];
    private static readonly string[] Touched = ["edit.txt", "gone.txt", "new.env"];

    public static TheoryData<string> EachStep => [.. Steps];

    public static TheoryData<string, string> EachStepAndFile
    {
        get
        {
            var all = new TheoryData<string, string>();
            foreach (var step in Steps) foreach (var file in Touched) all.Add(step, file);
            return all;
        }
    }

    [SkippableFact]
    public async Task Off_ItSaysThatFilesWouldChange()
    {
        using var repo = Repo();
        var before = State(repo);
        Assert.Equal(HistoryApplyRefusal.ChangesFiles, (await Apply(repo, on: false)).Refusal);
        Assert.Equal(before, State(repo));
    }

    /// <summary>A Windows folder in WSL, a network disk, a container's own layers, or no answer. Asked for the worktree and for the git folder.</summary>
    [SkippableTheory]
    [InlineData(0x01021997u, "")]
    [InlineData(0x01021997u, ".git")]
    [InlineData(0x6969u, "")]
    [InlineData(0xFE534D42u, "")]
    [InlineData(0x65735546u, "")]
    [InlineData(0x794C7630u, "")]
    [InlineData(null, ".git")]
    public async Task OnADiskItIsNotTestedOn_NothingChanges(uint? kind, string folder)
    {
        using var repo = Repo();
        using var hang = TestTimeouts.HangToken();
        var preview = new GitHistoryPreviewService();
        Assert.Null(await new GitHistoryApplyService(preview).FilesRefusalAsync(repo.Path, hang.Token));
        var there = Path.TrimEndingDirectorySeparator(Path.Combine(repo.Git("rev-parse", "--show-toplevel"), folder));
        var files = new GitHistoryFileMove(preview) { DiskOf = p => p == there ? kind : 0xEF53 };
        var service = new GitHistoryApplyService(preview, files: files);
        var before = State(repo);

        Assert.Equal(HistoryApplyRefusal.UntestedDisk, await service.FilesRefusalAsync(repo.Path, hang.Token));
        var shown = await preview.PreviewAsync(repo.Path, "main", hang.Token);
        Assert.Equal(HistoryApplyRefusal.UntestedDisk,
            (await service.ApplyAsync(repo.Path, "main", new HistorySeen(shown.Head!, shown.OntoHash!, 0), ct: hang.Token)).Refusal);
        // Whoever calls the move itself is refused too, before it writes anything.
        var moved = await files.MoveAsync(repo.Path, "id", "refs/heads/feature", shown.Head!, shown.OntoHash!,
            _ => throw new InvalidOperationException("saved"), _ => throw new InvalidOperationException("moved"));
        Assert.Equal(HistoryApplyRefusal.UntestedDisk, moved.Refusal);
        Assert.Equal(before, State(repo));

        var applied = await Apply(repo);
        var after = State(repo);
        Assert.Equal(HistoryApplyRefusal.UntestedDisk, (await service.GoBackAsync(repo.Path, applied.RestorePoint!, applied.After!, hang.Token)).Refusal);
        Assert.Equal(after, State(repo));
        AssertNothingLeft(repo);
    }

    [SkippableFact]
    public void TheSystemIsAskedForTheKindOfDisk()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "statfs is Linux's here");
        using var folder = TestTempDir.Create("disk-kind");
        Assert.Equal(0x9FA0u, GitHistoryFileMove.Native.DiskOf("/proc"));
        Assert.Null(GitHistoryFileMove.Native.DiskOf(Path.Combine(folder.Path, "gone")));
        Assert.NotEqual(GitHistoryFileMove.Native.MountOf("/proc"), GitHistoryFileMove.Native.MountOf(folder.Path));
        Assert.Equal(GitHistoryFileMove.Native.MountOf(folder.Path), GitHistoryFileMove.Native.MountOf(folder.Path));
    }

    /// <summary>In a linked worktree only the shared git folder can be on another disk.</summary>
    [SkippableFact]
    public async Task TheSharedGitFolder_IsAskedToo()
    {
        using var repo = Repo();
        using var hang = TestTimeouts.HangToken();
        repo.Git("checkout", "-q", "main");
        repo.Git("worktree", "add", "-q", repo.Beside("second"), "feature");
        var common = repo.Git("rev-parse", "--path-format=absolute", "--git-common-dir");
        Task<string?> Asked(uint kind) => new GitHistoryFileMove(new GitHistoryPreviewService()) { DiskOf = p => p == common ? kind : 0xEF53 }
            .FilesRefusalAsync(repo.Beside("second"), hang.Token);

        Assert.Null(await Asked(0xEF53));
        Assert.Equal(HistoryApplyRefusal.UntestedDisk, await Asked(0x6969));
    }

    [SkippableFact]
    public async Task AWorktreeOnAnotherDiskThanItsGitFolder_IsRefusedWithThatReason()
    {
        using var repo = Repo();
        const string memory = "/dev/shm";
        Skip.If(!Directory.Exists(memory) || GitHistoryFileMove.Native.MountOf(memory) == GitHistoryFileMove.Native.MountOf(repo.Path), "one disk only");
        using var hang = TestTimeouts.HangToken();
        repo.Git("checkout", "-q", "main");
        var other = $"{memory}/beagle-test-{Guid.NewGuid():N}";
        try
        {
            repo.Git("worktree", "add", "-q", other, "feature");
            var preview = new GitHistoryPreviewService();
            var service = new GitHistoryApplyService(preview);
            Assert.Equal(HistoryApplyRefusal.TwoDisks, await service.FilesRefusalAsync(other, hang.Token));
            var shown = await preview.PreviewAsync(other, "main", hang.Token);
            Assert.Equal(HistoryApplyRefusal.TwoDisks,
                (await service.ApplyAsync(other, "main", new HistorySeen(shown.Head!, shown.OntoHash!, 0), ct: hang.Token)).Refusal);
            Assert.Equal("old\n", File.ReadAllText(Path.Combine(other, "edit.txt")));
        }
        finally
        {
            if (Directory.Exists(other)) Directory.Delete(other, recursive: true);
        }
    }

    /// <summary>The repository was copied to such a disk after an Apply had died in it.</summary>
    [SkippableFact]
    public async Task Recovery_MovesNothingOnADiskItIsNotTestedOn_AndSaysSo()
    {
        using var repo = Repo();
        using var hang = TestTimeouts.HangToken();
        var old = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var before = State(repo);
        var preview = new GitHistoryPreviewService();
        var service = new GitHistoryApplyService(preview, files: new GitHistoryFileMove(preview) { DiskOf = _ => 0x01021997 });

        var note = await service.RecoverAsync(repo.Path, hang.Token);

        Assert.Equal(("untested-disk", false), (note!.Outcome, note.HasEnded));
        Assert.True(Directory.Exists(Path.Combine(note.Detail!, "old")));
        Assert.Equal(before, State(repo));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(old, State(repo));
    }

    /// <summary>A log, say: the program goes on writing to the file it opened, which is a copy now.</summary>
    [SkippableFact]
    public async Task ACopyThatAProgramWentOnWritingTo_IsNamed()
    {
        using var repo = Repo();
        var points = new GitRestorePointService(new GitHistoryPreviewService());
        using var open = new FileStream(Path.Combine(repo.Path, "edit.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Assert.Null((await Apply(repo)).Refusal);
        Assert.Empty(Assert.Single((await points.ListAsync(repo.Path)).Points).WrittenSince);

        open.Write("written later\n"u8);
        open.Flush();

        Assert.Equal(["edit.txt"], Assert.Single((await points.ListAsync(repo.Path)).Points).WrittenSince);
        Assert.Equal("new\n", Read(repo, "edit.txt"));
    }

    [SkippableFact]
    public async Task TheFilesTheIndexAndTheBranchMoveTogether_AndOtherWorkIsUntouched()
    {
        using var repo = Repo();
        var old = repo.Git("rev-parse", "HEAD");
        repo.Write("shared.txt", "edited\n");
        repo.Write("mine.txt", "untracked\n");
        repo.Write("staged.txt", "staged\n");
        repo.Git("add", "staged.txt");

        var applied = await Apply(repo);

        Assert.Null(applied.Refusal);
        AssertNew(repo);
        Assert.Equal(applied.After, repo.Git("rev-parse", "HEAD"));
        Assert.Equal([" M shared.txt", "A  staged.txt", "?? mine.txt"], Status(repo));
        Assert.Equal(old, repo.Git("rev-parse", applied.RestorePoint!));
        Assert.Empty(repo.Git("for-each-ref", GitHistoryApplyService.ApplyingRefs));
        AssertNothingLeft(repo);
        repo.Git("fsck", "--strict");
    }

    [SkippableTheory, MemberData(nameof(EachStep))]
    public async Task KilledAtAnyStep_TheNextOneMakesItWhole(string step)
    {
        using var repo = Repo();
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == step) throw new Killed(); }));

        Assert.Equal(HistoryApplyRefusal.Unfinished, (await Apply(repo)).Refusal);
        var recovered = await Recover(repo);

        Assert.Equal(step == "moved" ? HistoryRecovery.Finished : HistoryRecovery.WentBack, recovered);
        if (step == "moved") AssertNew(repo);
        else Assert.Equal(before, State(repo));
        Assert.Empty(Status(repo));
        AssertNothingLeft(repo);
        Assert.Equal(HistoryRecovery.Nothing, await Recover(repo));
    }

    [SkippableTheory, MemberData(nameof(EachStepAndFile))]
    public async Task TextSavedAtAnyStep_IsStillThere(string step, string file)
    {
        using var repo = Repo();
        await Apply(repo, at: s => { if (s == step) repo.Write(file, Mine); });
        Assert.Contains(Mine, AllText(repo));
        AssertNothingLeft(repo);
    }

    [SkippableTheory, MemberData(nameof(EachStepAndFile))]
    public async Task TextSavedAfterItWasKilled_IsStillThere(string step, string file)
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == step) throw new Killed(); }));
        repo.Write(file, Mine);
        Assert.NotEqual(HistoryRecovery.Nothing, await Recover(repo));
        Assert.Equal(Mine, Read(repo, file));
        AssertNothingLeft(repo);
    }

    [SkippableTheory]
    [InlineData("edit.txt")]
    [InlineData("gone.txt")]
    [InlineData("new.env")]
    public async Task AFileInTheWay_StopsItByName(string file)
    {
        using var repo = Repo();
        repo.Write(file, Mine);
        await AssertRefused(repo, HistoryApplyRefusal.FileInTheWay, file);
    }

    [SkippableFact]
    public async Task AStagedChangeInTheWay_StopsIt()
    {
        using var repo = Repo();
        repo.Write("edit.txt", Mine);
        repo.Git("add", "edit.txt");
        // On disk it is as the old history has it, so only the index can tell.
        repo.Write("edit.txt", "old\n");
        await AssertRefused(repo, HistoryApplyRefusal.StagedInTheWay, "edit.txt");
    }

    [SkippableFact]
    public async Task AFolderThatIsALinkNow_StopsIt()
    {
        using var repo = Repo(extra: r =>
        {
            Directory.CreateDirectory(Path.Combine(r.Path, "folder"));
            r.Write("folder/in.txt", "new\n");
        });
        var elsewhere = repo.Beside("elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.CreateSymbolicLink(Path.Combine(repo.Path, "folder"), elsewhere);
        await AssertRefused(repo, HistoryApplyRefusal.FileInTheWay, "folder/in.txt");
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [SkippableFact]
    public async Task WhileGitWorks_ItDoesNotStart()
    {
        using var repo = Repo();
        var theirs = Path.Combine(repo.Path, ".git", "index.lock");
        File.WriteAllText(theirs, "git");
        Assert.Equal(HistoryApplyRefusal.GitBusy, (await Apply(repo)).Refusal);
        Assert.Equal(HistoryRecovery.Nothing, await Recover(repo));
        Assert.Equal("git", File.ReadAllText(theirs));
    }

    [SkippableFact]
    public async Task OneAtATime_ForAllWorktrees()
    {
        using var repo = Repo();
        var other = repo.Beside("other");
        repo.Git("worktree", "add", "-q", "-b", "second", other, "feature");
        string? second = null;
        HistoryRecovery? recovered = null;
        var first = await Apply(repo, atAsync: async s =>
        {
            if (s != "stepped") return;
            second = (await Apply(repo, folder: other)).Refusal;
            recovered = await Recover(repo, other);
        });

        Assert.Null(first.Refusal);
        Assert.Equal(HistoryApplyRefusal.ApplyRunning, second);
        Assert.Equal(HistoryRecovery.Running, recovered);
        AssertNew(repo);
        Assert.Null((await Apply(repo, folder: other)).Refusal);
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(other, "edit.txt")));
    }

    [SkippableFact]
    public async Task ADeadOneInAnotherWorktree_IsFinishedFromHere()
    {
        using var repo = Repo();
        var other = repo.Beside("other");
        repo.Git("worktree", "add", "-q", "-b", "second", other, "feature");
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, folder: other, at: s => { if (s == "stepped") throw new Killed(); }));
        Assert.Equal("new\n", File.ReadAllText(Path.Combine(other, "edit.txt")));

        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(other, "edit.txt")));
        Assert.Null((await Apply(repo)).Refusal);
    }

    /// <summary>Switched on by mistake where the safe moves are missing, it refuses before it changes anything.</summary>
    [SkippableFact]
    public async Task WhereItCannotMoveFiles_NothingIsTouched()
    {
        Skip.If(OperatingSystem.IsLinux(), "Linux can");
        InstalledGit.SkipUnlessItPreviews();
        using var repo = new ScratchRepo("history-files");
        repo.Commit("one", ("edit.txt", "new\n"));
        repo.Commit("two", ("edit.txt", "old\n"));
        var (first, last) = (repo.Git("rev-parse", "HEAD~1"), repo.Git("rev-parse", "HEAD"));

        Assert.Equal(HistoryApplyRefusal.CannotDoFiles, (await Apply(repo, plan: new HistoryPlan([[first]], [last]))).Refusal);

        Assert.Equal(last, repo.Git("rev-parse", "feature"));
        Assert.Empty(Status(repo));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle"));
        AssertNothingLeft(repo);
        Directory.CreateDirectory(Path.Combine(repo.Path, ".git", GitHistoryFileMove.WorkFolder));
        Assert.Equal(HistoryRecovery.Busy, await Recover(repo));
    }

    /// <summary>The new tip is part of the old history then, so a branch that contains it need not have been moved by us.</summary>
    [SkippableTheory]
    [InlineData("stepped", HistoryRecovery.Asks)]
    [InlineData("moved", HistoryRecovery.Finished)]
    public async Task OnlyTheLastCommitDropped_SomebodysCommitIsNotTakenForOurs(string step, HistoryRecovery expected)
    {
        using var repo = Scratch();
        repo.Commit("one", ("edit.txt", "new\n"));
        repo.Commit("two", ("edit.txt", "old\n"), ("gone.txt", "old\n"));
        var last = repo.Git("rev-parse", "HEAD");
        var plan = new HistoryPlan([[repo.Git("rev-parse", "HEAD~1")]], [last]);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, plan: plan, at: s => { if (s == step) throw new Killed(); }));
        var theirs = repo.Git("commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "theirs");
        repo.Git("update-ref", "refs/heads/feature", theirs);

        Assert.Equal(expected, await Recover(repo));
        Assert.Equal(theirs, repo.Git("rev-parse", "feature"));
        AssertNothingLeft(repo);
    }

    [SkippableFact]
    public async Task AfterADeadOne_NoBranchMoves_AlsoWhenNoFileWouldChange()
    {
        using var repo = Scratch();
        repo.Commit("one", ("edit.txt", "new\n"));
        repo.Commit("two", ("edit.txt", "old\n"));
        repo.Commit("three", ("three.txt", "three\n"));
        var hashes = repo.Git("rev-list", "--reverse", "main..HEAD").Split('\n');
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, plan: new HistoryPlan([[hashes[0]], [hashes[2]]], [hashes[1]]),
            at: s => { if (s == "stepped") throw new Killed(); }));

        var fold = await Apply(repo, plan: new HistoryPlan([[hashes[0], hashes[1]], [hashes[2]]], []));

        Assert.Equal(HistoryApplyRefusal.Unfinished, fold.Refusal);
        Assert.Equal(hashes[2], repo.Git("rev-parse", "feature"));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal("old\n", Read(repo, "edit.txt"));
    }

    /// <summary>Putting a file down is two steps, and it can be killed between them.</summary>
    [SkippableFact]
    public async Task KilledWhileAFileWasInBothPlaces_ItGoesBack()
    {
        using var repo = Repo();
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        foreach (var name in new[] { "edit.txt", "new.env" })
            // One file with two names, as link and unlink leave it.
            Shell(repo, "/bin/ln", Path.Combine(repo.Path, name), Path.Combine(repo.Path, ".git", GitHistoryFileMove.WorkFolder, "new", name));

        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
    }

    [SkippableFact]
    public async Task AFileForAFolder_ALink_AnExecutable_AndAFilter_ComeOutAsGitWritesThem()
    {
        using var repo = Repo(
            start: r =>
            {
                r.Write("becomes-folder", "file\n");
                Directory.CreateDirectory(Path.Combine(r.Path, "becomes-file", "deep"));
                r.Write("becomes-file/deep/x", "x\n");
                r.Write("run.sh", "run\n");
                r.Write(".gitattributes", "*.crlf text eol=crlf\n");
            },
            extra: r =>
            {
                File.Delete(Path.Combine(r.Path, "becomes-folder"));
                Directory.CreateDirectory(Path.Combine(r.Path, "becomes-folder"));
                r.Write("becomes-folder/y", "y\n");
                Directory.Delete(Path.Combine(r.Path, "becomes-file"), recursive: true);
                r.Write("becomes-file", "file\n");
                r.Git("update-index", "--chmod=+x", "run.sh");
                File.SetUnixFileMode(Path.Combine(r.Path, "run.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.CreateSymbolicLink(Path.Combine(r.Path, "link"), "nowhere");
                r.Write("lines.crlf", "a\nb\n");
            });
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
        Assert.Empty(Status(repo));

        Assert.Null((await Apply(repo)).Refusal);
        Assert.Empty(Status(repo));
        Assert.Equal("a\r\nb\r\n", Read(repo, "lines.crlf"));
        Assert.Equal("nowhere", new FileInfo(Path.Combine(repo.Path, "link")).LinkTarget);
        Assert.Equal("y\n", Read(repo, "becomes-folder/y"));
        Assert.Equal("file\n", Read(repo, "becomes-file"));
        // As git itself would have written all of it.
        var clone = repo.Beside("clone");
        repo.Git("worktree", "add", "-q", "--detach", clone, "feature");
        Assert.Equal(Tree(clone), Tree(repo.Path));
    }

    /// <summary>Killed after every single change on disk, then recovered.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KilledAfterAnyChangeOnDisk_ItIsWholeAgain(bool folders)
    {
        for (var n = 1; ; n++)
        {
            using var repo = folders ? FoldersRepo() : Repo();
            var before = State(repo);
            if (!await KilledAt(n, on => Apply(repo, changed: on)))
            {
                Assert.True(n > 6, $"only {n - 1} changes were seen");
                return;
            }
            var recovered = await Recover(repo);
            if (recovered == HistoryRecovery.WentBack) Assert.Equal(before, State(repo));
            else AssertNew(repo);
            Assert.Empty(Status(repo));
            AssertNothingLeft(repo);
            AssertRefs(repo, recovered);
        }
    }

    [SkippableFact]
    public async Task RecoveryKilledAfterAnyChange_AndRunAgain_IsAsBefore()
    {
        for (var n = 1; ; n++)
        {
            using var repo = FoldersRepo();
            var before = State(repo);
            await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
            if (!await KilledAt(n, on => Recover(repo, changed: on)))
            {
                Assert.True(n > 8, $"only {n - 1} changes were seen");
                return;
            }
            await Recover(repo);
            Assert.Equal(before, State(repo));
            Assert.Empty(Status(repo));
            AssertNothingLeft(repo);
        }
    }

    /// <summary>Saved in the moment after we looked, so it is taken away; then the server dies before it can bring it back.</summary>
    [SkippableTheory]
    [InlineData("edit.txt")]
    [InlineData("new.env")]
    public async Task TextTakenAwayByARecoveryThatDied_ComesBack(string file)
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var wrote = false;
        await Assert.ThrowsAsync<Killed>(() => Recover(repo, changed: what =>
        {
            // new.env is the first to go back.
            if (what == "looked" && !wrote && (file == "new.env" || Read(repo, "new.env") is null))
            {
                repo.Write(file, Mine);
                wrote = true;
            }
            if (what == "taken" && wrote) throw new Killed();
        }));
        Assert.Null(Read(repo, file));
        Assert.Contains(Mine, AllText(repo));

        await Recover(repo);
        Assert.Equal(Mine, Read(repo, file));
        AssertNothingLeft(repo);
    }

    /// <summary>
    /// The way back killed after every single change, twice, with a text saved each time: both texts are still there, and
    /// the later one is where the user left it.
    /// </summary>
    [SkippableTheory]
    [InlineData("edit.txt")]
    [InlineData("gone.txt")]
    [InlineData("new.env")]
    public async Task RecoveryKilledAfterAnyChange_AndRunAgain_LosesNoText(string file)
    {
        for (var n = 1; ; n++)
        {
            using var repo = Repo();
            await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
            if (!await KilledAt(n, on => Recover(repo, changed: on)))
            {
                Assert.True(n > 5, $"only {n - 1} changes were seen");
                return;
            }
            repo.Write(file, "FIRST\n");
            await KilledAt(n, on => Recover(repo, changed: on));
            Assert.Contains("FIRST\n", AllText(repo));
            repo.Write(file, Mine);
            await Recover(repo);

            Assert.Equal(Mine, Read(repo, file));
            Assert.Equal(("old\n", "old\n"), (file == "edit.txt" ? "old\n" : Read(repo, "edit.txt"), file == "gone.txt" ? "old\n" : Read(repo, "gone.txt")));
            AssertNothingLeft(repo);
        }
    }

    /// <summary>An editor saves in the moment between two changes on disk, forward and on the way back.</summary>
    [SkippableTheory]
    [InlineData("edit.txt")]
    [InlineData("gone.txt")]
    [InlineData("new.env")]
    public async Task TextSavedAfterAnyChange_IsStillThere(string file)
    {
        for (var (n, seen) = (1, int.MaxValue); n <= seen; n++)
        {
            using var repo = Repo();
            seen = 0;
            void Save(string _) { if (++seen == n) repo.Write(file, Mine); }
            // Half of the time it is refused at the end and goes back.
            await Apply(repo, changed: Save, at: s => { if (s == "stepped" && n % 2 == 0) File.Delete(Path.Combine(repo.Path, ".git", "index.lock")); });
            if (n <= seen) Assert.Contains(Mine, AllText(repo));
            AssertNothingLeft(repo);
        }
    }

    [SkippableTheory]
    [InlineData("planned")]
    [InlineData("stepped")]
    public async Task AnotherBranchCheckedOutSince_ItsFilesAreLeftAlone(string step)
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == step) throw new Killed(); }));
        // What git's own message tells the user to do.
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("reset", "-q", "--hard");
        repo.Git("checkout", "-q", "-f", "main");
        var before = State(repo);

        Assert.Equal(HistoryRecovery.Asks, await Recover(repo));
        Assert.Equal(before, State(repo));
        Assert.Empty(Status(repo));
        AssertNothingLeft(repo);
    }

    /// <summary>The git of a killed BeagleTerm runs on. It must not move the branch once the files went back.</summary>
    [SkippableFact]
    public async Task AMoveThatIsStillRunning_IsWaitedFor()
    {
        using var repo = Repo();
        var (reached, go) = (repo.Beside("reached"), repo.Beside("go"));
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "checked") throw new Killed(); }));
        var id = repo.Git("for-each-ref", "--format=%(refname:lstrip=3)", GitHistoryApplyService.ApplyingRefs);
        var to = repo.Git("rev-parse", GitHistoryApplyService.ApplyingRefs + id);
        var from = repo.Git("rev-parse", "feature");
        repo.Hook("reference-transaction", $"[ \"$1\" = prepared ] && [ ! -e '{reached}' ] || exit 0\n: > '{reached}'\nwhile [ ! -e '{go}' ]; do sleep 0.05; done");
        // git's own words for the move the dead one had started.
        File.WriteAllText(repo.Beside("move"), $"start\ndelete {GitHistoryApplyService.ApplyingRefs}{id} {to}\nupdate refs/heads/feature {to} {from}\ncommit\n");
        var orphan = Task.Run(() => repo.Run("-c", $"alias.late=!git update-ref -m '{GitHistoryApplyService.MoveMessage(id)}' --stdin < '{repo.Beside("move")}'", "late"));
        using var hang = TestTimeouts.HangToken();
        while (!File.Exists(reached)) await Task.Delay(20, hang.Token);

        Assert.Equal(HistoryRecovery.RefsRefused, await Recover(repo));
        Assert.Equal("new\n", Read(repo, "edit.txt"));
        File.WriteAllText(go, "");
        Assert.Equal(0, (await orphan.WaitAsync(TestTimeouts.Hang)).Code);
        Assert.Equal(HistoryRecovery.Finished, await Recover(repo));
        AssertNew(repo);
        Assert.Empty(Status(repo));
    }

    /// <summary>The same git ends its move between two looks of recovery: the files must not go back then.</summary>
    [SkippableTheory]
    [InlineData("where")]
    [InlineData("shutting-out")]
    public async Task AMoveThatEndsWhileRecoveryLooks_IsSeen(string look)
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "checked") throw new Killed(); }));
        var id = repo.Git("for-each-ref", "--format=%(refname:lstrip=3)", GitHistoryApplyService.ApplyingRefs);
        var (to, from) = (repo.Git("rev-parse", GitHistoryApplyService.ApplyingRefs + id), repo.Git("rev-parse", "feature"));
        File.WriteAllText(repo.Beside("move"), $"start\ndelete {GitHistoryApplyService.ApplyingRefs}{id} {to}\nupdate refs/heads/feature {to} {from}\ncommit\n");
        var ended = false;

        Assert.Equal(HistoryRecovery.Busy, await Recover(repo, changed: s =>
        {
            if (s != look || ended) return;
            ended = true;
            Assert.Equal(0, repo.Run("-c", $"alias.late=!git update-ref -m '{GitHistoryApplyService.MoveMessage(id)}' --stdin < '{repo.Beside("move")}'", "late").Code);
        }));

        Assert.True(ended);
        Assert.Equal("new\n", Read(repo, "edit.txt"));
        Assert.NotEmpty(repo.Git("for-each-ref", GitHistoryApplyService.RestoreRefs));
        Assert.Equal(HistoryRecovery.Finished, await Recover(repo));
        AssertNew(repo);
        Assert.Empty(Status(repo));
    }

    /// <summary>What was saved on top of a new file stays, and the user is not told that everything is as before.</summary>
    [SkippableFact]
    public async Task WhatWasSavedOnTopOfANewFile_IsNamed()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        foreach (var file in new[] { "new.env", "edit.txt", "gone.txt" }) repo.Write(file, Mine);
        var recovered = await RecoverAll(repo);
        Assert.Equal(HistoryRecovery.WentBack, recovered.Outcome);
        // gone.txt had no new version, so all of its text is the user's.
        Assert.Equal(["edit.txt", "new.env"], recovered.Saved);
        Assert.All(["new.env", "edit.txt", "gone.txt"], file => Assert.Equal(Mine, Read(repo, file)));
    }

    /// <summary>Opening a pipe waits for somebody to write into it, with every lock held.</summary>
    [SkippableFact]
    public async Task APipeInPlaceOfAFile_IsNotOpened()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        File.Delete(Path.Combine(repo.Path, "edit.txt"));
        repo.Git("-c", "alias.pipe=!mkfifo edit.txt", "pipe");
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo).WaitAsync(TestTimeouts.Hang));
        Assert.True((await Apply(repo).WaitAsync(TestTimeouts.Hang)).Refusal == HistoryApplyRefusal.FileInTheWay);
    }

    /// <summary>A lock that cannot be taken at all is not one that an Apply holds.</summary>
    [SkippableFact]
    public async Task ALockThatCannotBeOpened_IsNoRunningApply()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var file = Path.Combine(repo.Path, ".git", GitHistoryFileMove.LockFile);
        File.Delete(file);
        Directory.CreateDirectory(file);
        Assert.Equal(HistoryRecovery.Busy, await Recover(repo));
        Directory.Delete(file);
        using (new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(HistoryRecovery.Running, await Recover(repo));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
    }

    /// <summary>The same git, not even started when the files went back.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMoveThatStartsLate_IsShutOut(bool recoveryDied)
    {
        using var repo = Repo();
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "checked") throw new Killed(); }));
        var id = repo.Git("for-each-ref", "--format=%(refname:lstrip=3)", GitHistoryApplyService.ApplyingRefs);
        var (to, from) = (repo.Git("rev-parse", GitHistoryApplyService.ApplyingRefs + id), repo.Git("rev-parse", "feature"));
        if (recoveryDied) await Assert.ThrowsAsync<Killed>(() => Recover(repo, changed: s => { if (s == "shut-out") throw new Killed(); }));
        else await Recover(repo);
        File.WriteAllText(repo.Beside("move"), $"start\ndelete {GitHistoryApplyService.ApplyingRefs}{id} {to}\nupdate refs/heads/feature {to} {from}\ncommit\n");

        Assert.NotEqual(0, repo.Run("-c", $"alias.late=!git update-ref --stdin < '{repo.Beside("move")}'", "late").Code);
        await Recover(repo);
        Assert.Equal(before, State(repo));
    }

    /// <summary>The same when recovery asks, because somebody went to another branch.</summary>
    [SkippableFact]
    public async Task AMoveThatStartsLate_IsShutOutAlsoWhenAsked()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "checked") throw new Killed(); }));
        var id = repo.Git("for-each-ref", "--format=%(refname:lstrip=3)", GitHistoryApplyService.ApplyingRefs);
        var (to, from) = (repo.Git("rev-parse", GitHistoryApplyService.ApplyingRefs + id), repo.Git("rev-parse", "feature"));
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        File.Delete(Path.Combine(repo.Path, "new.env"));
        repo.Git("checkout", "-q", "-f", "main");
        await Assert.ThrowsAsync<Killed>(() => Recover(repo, changed: s => { if (s == "shut-out") throw new Killed(); }));
        File.WriteAllText(repo.Beside("move"), $"start\ndelete {GitHistoryApplyService.ApplyingRefs}{id} {to}\nupdate refs/heads/feature {to} {from}\ncommit\n");
        Assert.NotEqual(0, repo.Run("-c", $"alias.late=!git update-ref --stdin < '{repo.Beside("move")}'", "late").Code);
        Assert.Equal(HistoryRecovery.Asks, await Recover(repo));
        Assert.Equal(from, repo.Git("rev-parse", "feature"));
    }

    /// <summary>git was killed with us and left its lock. Only the user can know that, so it is said.</summary>
    [SkippableFact]
    public async Task ALockGitLeftOnTheBranch_IsNamed()
    {
        using var repo = Repo();
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var left = Path.Combine(repo.Path, ".git", "refs", "heads", "feature.lock");
        File.WriteAllText(left, "");
        var recovered = await RecoverAll(repo);
        Assert.Equal(HistoryRecovery.RefsRefused, recovered.Outcome);
        Assert.Contains("feature.lock", recovered.Detail);
        File.Delete(left);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
    }

    /// <summary>An agent takes git's advice about index.lock while Apply runs, and goes somewhere else.</summary>
    [SkippableTheory]
    [InlineData("planned", "checkout")]
    [InlineData("planned", "reset")]
    [InlineData("stepped", "checkout")]
    [InlineData("stepped", "reset")]
    [InlineData("stepped", "forward")]
    public async Task SomebodyGoesElsewhereMeanwhile_TheirFilesAreLeftAlone(string step, string how)
    {
        using var repo = Repo();
        // main then has all of feature, and still other files.
        if (how == "forward") repo.Git("reset", "-q", "--hard", "HEAD~1");
        string? theirs = null;
        var applied = await Apply(repo, at: s =>
        {
            if (s != step) return;
            File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
            // new.env is ignored, and git would not write over it.
            File.Delete(Path.Combine(repo.Path, "new.env"));
            if (how == "checkout") repo.Git("checkout", "-q", "-f", "main");
            else repo.Git("reset", "-q", "--hard", "main");
            theirs = State(repo);
        });
        Assert.Equal(step == "planned" ? HistoryApplyRefusal.LockTaken : HistoryApplyRefusal.FilesLeft, applied.Refusal);
        Assert.Equal(theirs, State(repo));
        Assert.Empty(Status(repo));
        AssertNothingLeft(repo);
    }

    /// <summary>Another name for the same commit: the files are the same, so they go back.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewBranchFromTheSameCommit_GetsTheOldFilesBack(bool killed)
    {
        using var repo = Repo();
        void Leave(string s)
        {
            if (s != "stepped") return;
            File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
            repo.Git("checkout", "-q", "-b", "elsewhere");
            if (killed) throw new Killed();
        }
        if (killed)
        {
            await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: Leave));
            Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        }
        else Assert.Equal(HistoryApplyRefusal.LockTaken, (await Apply(repo, at: Leave)).Refusal);
        Assert.Equal(("old\n", "old\n", (string?)null), (Read(repo, "edit.txt"), Read(repo, "gone.txt"), Read(repo, "new.env")));
        Assert.Empty(Status(repo));
        AssertNothingLeft(repo);
    }

    /// <summary>Our lock is gone and nobody touched the index: it still has to follow, or the next commit undoes the rebase.</summary>
    [SkippableFact]
    public async Task TheLockTakenAwayAfterTheMove_TheIndexFollows()
    {
        using var repo = Repo();
        var applied = await Apply(repo, at: s => { if (s == "moved") File.Delete(Path.Combine(repo.Path, ".git", "index.lock")); });
        Assert.Equal((null, false), (applied.Refusal, applied.IndexLeft));
        AssertNew(repo);
        Assert.Empty(Status(repo));
        AssertNothingLeft(repo);
    }

    [SkippableFact]
    public async Task AnEmptyFolderOfTheUsers_Stays()
    {
        using var repo = Repo(extra: r => { Directory.CreateDirectory(Path.Combine(r.Path, "logs", "today")); r.Write("logs/today/l", "l\n"); });
        Directory.CreateDirectory(Path.Combine(repo.Path, "logs", "today"));
        var before = State(repo);
        var applied = await Apply(repo, at: s => { if (s == "stepped") File.Delete(Path.Combine(repo.Path, ".git", "index.lock")); });
        Assert.Equal(HistoryApplyRefusal.LockTaken, applied.Refusal);
        Assert.Equal(before, State(repo));
    }

    /// <summary>The user cleans up by hand half of what a dead Apply left where a file was.</summary>
    [SkippableFact]
    public async Task AFolderHalfRemovedByHand_TheFileStillGoesBack()
    {
        using var repo = FoldersRepo();
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        Directory.Delete(Path.Combine(repo.Path, "becomes-folder", "deep"), recursive: true);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
    }

    [SkippableFact]
    public async Task ARepositoryWithSha256Names_IsTheSame()
    {
        using var repo = Repo(hashes: "sha256");
        var before = State(repo);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
        Assert.Null((await Apply(repo)).Refusal);
        AssertNew(repo);
        AssertNothingLeft(repo);
    }

    /// <summary>Two texts of the user's for one file: one is on disk, the other among the copies, and its restore point stays.</summary>
    [SkippableFact]
    public async Task ATextThatHasNoPlace_KeepsItsRestorePoint()
    {
        using var repo = Repo();
        var applied = await Apply(repo,
            at: s => { if (s == "planned") repo.Write("edit.txt", Mine); },
            changed: s => { if (s == "aside" && Read(repo, "edit.txt") is null) repo.Write("edit.txt", "SECOND\n"); });
        Assert.Equal((HistoryApplyRefusal.FileInTheWay, "edit.txt"), (applied.Refusal, applied.File));
        Assert.Equal("SECOND\n", Read(repo, "edit.txt"));
        Assert.Contains(Mine, AllText(repo));
        Assert.Equal(repo.Git("rev-parse", "feature"), repo.Git("rev-parse", applied.RestorePoint!));
        AssertNothingLeft(repo);
    }

    /// <summary>The view hears the outcome and the folder, and the restore point names that folder later on.</summary>
    [SkippableFact]
    public async Task WhatRecoveryDid_IsTold()
    {
        using var repo = Repo();
        using var hang = TestTimeouts.HangToken();
        var preview = new GitHistoryPreviewService();
        var service = new GitHistoryApplyService(preview) { WorksHere = true };
        Assert.Null(await service.RecoverAsync(repo.Path, hang.Token));
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("reset", "-q", "--hard");
        repo.Git("checkout", "-q", "-f", "main");

        var note = await service.RecoverAsync(repo.Path, hang.Token);
        Assert.Equal(("asks", "feature"), (note!.Outcome, note.Branch));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(note.Kept!, "old", "edit.txt")));
        var point = Assert.Single((await new GitRestorePointService(preview).ListAsync(repo.Path, hang.Token)).Points);
        Assert.Equal(note.Kept, point.Kept);
        Assert.Null(await service.RecoverAsync(repo.Path, hang.Token));
    }

    /// <summary>The old commits and their restore point were deleted on purpose. That must not stop every other Apply.</summary>
    [SkippableFact]
    public async Task TheOldHistoryIsGone_ItStillEnds()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "planned") throw new Killed(); }));
        var old = repo.Git("rev-parse", "feature");
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        repo.Git("checkout", "-q", "-f", "main");
        repo.Git("branch", "-q", "-D", "feature");
        repo.Git("update-ref", "-d", repo.Git("for-each-ref", "--format=%(refname)", GitHistoryApplyService.RestoreRefs));
        repo.Git("reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all");
        repo.Git("prune", "--expire=now");
        Assert.NotEqual(0, repo.Run("cat-file", "-e", old).Code);
        Assert.Equal(HistoryRecovery.Asks, await Recover(repo));
        AssertNothingLeft(repo);
    }

    /// <summary>Its repository was moved, so git no longer knows the worktree. The folder is named, and nothing is given up.</summary>
    [SkippableFact]
    public async Task AWorktreeGitDoesNotKnow_IsNamed()
    {
        using var repo = Repo();
        var other = repo.Beside("other");
        repo.Git("worktree", "add", "-q", "-b", "second", other, "feature");
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, folder: other, at: s => { if (s == "stepped") throw new Killed(); }));
        var link = File.ReadAllText(Path.Combine(other, ".git"));
        File.WriteAllText(Path.Combine(other, ".git"), "gitdir: /nowhere/at/all\n");
        Assert.Equal(new HistoryRecovered(HistoryRecovery.WorktreeBroken, other), await RecoverAll(repo));
        File.WriteAllText(Path.Combine(other, ".git"), link);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(other, "edit.txt")));
    }

    /// <summary>Also on a disk that does not record when a file was made: only the number is asked for.</summary>
    [SkippableFact]
    public void TwoNamesOfOneFile_AreTold()
    {
        using var repo = Repo();
        string At(string name) => Path.Combine(repo.Path, name);
        Shell(repo, "/bin/ln", At("edit.txt"), At("second"));
        File.Copy(At("edit.txt"), At("copy"));
        File.CreateSymbolicLink(At("link"), "edit.txt");
        Assert.True(GitHistoryFileMove.Native.AreSame(At("edit.txt"), At("second")));
        Assert.False(GitHistoryFileMove.Native.AreSame(At("edit.txt"), At("copy")));
        Assert.False(GitHistoryFileMove.Native.AreSame(At("edit.txt"), At("link")));
        Assert.Null(GitHistoryFileMove.Native.AreSame(At("edit.txt"), At("nothing")));
    }

    [SkippableFact]
    public async Task AFileWeMayNotRead_DoesNotKeepTheOthers()
    {
        Skip.If(Environment.UserName == "root", "root may read everything");
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var file = Path.Combine(repo.Path, "new.env");
        File.WriteAllText(file, Mine);
        File.SetUnixFileMode(file, UnixFileMode.None);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal((Mine, "old\n", "old\n"), (Read(repo, "new.env"), Read(repo, "edit.txt"), Read(repo, "gone.txt")));
    }

    [SkippableFact]
    public async Task SomebodyMovedTheBranchToTheSameCommit_IsNotTakenForOurs()
    {
        using var repo = Scratch();
        repo.Commit("one", ("a.txt", "1\n"), ("b.txt", "1\n"));
        repo.Commit("two", ("a.txt", "2\n"), ("b.txt", "2\n"));
        var plan = new HistoryPlan([[repo.Git("rev-parse", "HEAD~1")]], [repo.Git("rev-parse", "HEAD")]);
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, plan: plan, at: s => { if (s == "stepping") throw new Killed(); }));
        repo.Git("reset", "-q", "--soft", "HEAD~1");
        var died = await KilledAt(1, on => Recover(repo, changed: s => { if (s == "shut-out") on(s); }));
        Assert.True(died);
        Assert.Equal(HistoryRecovery.Asks, await Recover(repo));
        AssertNothingLeft(repo);
        Assert.Empty(repo.Git("for-each-ref", GitHistoryApplyService.ApplyingRefs));
    }

    [SkippableFact]
    public async Task AnIndexSomebodyChangedAfterTheMove_StaysAndIsReported()
    {
        using var repo = Repo();
        repo.Write("mine.txt", "mine\n");
        void Stage(string s)
        {
            if (s != "moved") return;
            File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
            repo.Git("add", "mine.txt");
        }
        var applied = await Apply(repo, at: Stage);
        Assert.Null(applied.Refusal);
        Assert.True(applied.IndexLeft);
        Assert.Equal("mine.txt", repo.Git("ls-files", "mine.txt"));
    }

    /// <summary>git calls a file clean whose line endings went into the history as they are, whatever the attributes say.</summary>
    [SkippableFact]
    public async Task LineEndingsThatAreInTheHistory_AreNoChangeOfTheUsers()
    {
        using var repo = Repo(
            start: r => { r.Write("dos.txt", "a\r\nb\r\n"); r.Git("add", "dos.txt"); r.Git("commit", "-q", "-m", "dos"); r.Write(".gitattributes", "* text=auto\n"); },
            extra: r => { r.Git("rm", "-q", "dos.txt"); r.Write("dos2.txt", "x\n"); });
        Assert.Empty(Status(repo));
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Empty(Status(repo));
        Assert.Null((await Apply(repo)).Refusal);
        Assert.Empty(Status(repo));
    }

    [SkippableFact]
    public async Task ChangedAttributes_AreLeftToGit()
    {
        using var repo = Repo(extra: r => r.Write(".gitattributes", "*.txt eol=crlf\n"));
        await AssertRefused(repo, HistoryApplyRefusal.CannotDoFiles, ".gitattributes");
    }

    /// <summary>It cannot go back into a folder that may not be written, and does so as soon as it can.</summary>
    [SkippableTheory]
    [InlineData("removed")]
    [InlineData("changed")]
    [InlineData("added")]
    public async Task AFileThatCannotGoBackNow_GoesBackLater(string kind)
    {
        Skip.If(Environment.UserName == "root", "root may write everywhere");
        using var repo = Repo(
            start: r => { Directory.CreateDirectory(Path.Combine(r.Path, "folder")); r.Write("folder/keep.txt", "keep\n"); if (kind != "added") r.Write("folder/a.txt", "old\n"); },
            extra: r => { if (kind == "removed") File.Delete(Path.Combine(r.Path, "folder", "a.txt")); else r.Write("folder/a.txt", "new\n"); });
        var before = State(repo);
        var folder = Path.Combine(repo.Path, "folder");
        var mode = File.GetUnixFileMode(folder);
        try
        {
            var applied = await Apply(repo, at: s =>
            {
                if (s != "stepped") return;
                File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            });
            Assert.Equal((HistoryApplyRefusal.Unfinished, "folder/a.txt"), (applied.Refusal, applied.File));
            Assert.Equal("old\n", Read(repo, "edit.txt"));
            Assert.Equal(HistoryRecovery.Busy, await Recover(repo));
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal(before, State(repo));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle"));
        AssertNothingLeft(repo);
    }

    [SkippableTheory]
    [InlineData("pruned")]
    [InlineData("folder")]
    [InlineData("parent")]
    [InlineData("made again")]
    public async Task ItsWorktreeIsGone_NoOtherApplyIsStopped(string how)
    {
        using var repo = Repo();
        var other = Path.Combine(repo.Beside("trees"), "other");
        repo.Git("worktree", "add", "-q", "-b", "second", other, "feature");
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, folder: other, at: s => { if (s == "stepped") throw new Killed(); }));
        Directory.Delete(how == "parent" ? repo.Beside("trees") : other, recursive: true);
        if (how == "pruned") repo.Git("worktree", "prune");
        if (how == "made again") Directory.CreateDirectory(other);
        Assert.Equal(HistoryRecovery.Asks, await Recover(repo));
        Assert.Null((await Apply(repo)).Refusal);
    }

    [SkippableFact]
    public async Task ItsWorktreeWasMoved_ItIsFoundThere()
    {
        using var repo = Repo();
        var (other, moved) = (repo.Beside("other"), repo.Beside("moved"));
        repo.Git("worktree", "add", "-q", "-b", "second", other, "feature");
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, folder: other, at: s => { if (s == "stepped") throw new Killed(); }));
        repo.Git("worktree", "move", other, moved);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(moved, "edit.txt")));
    }

    [SkippableFact]
    public async Task ACopyOfTheRepository_RecoversItself()
    {
        using var repo = Repo();
        await Assert.ThrowsAsync<Killed>(() => Apply(repo, at: s => { if (s == "stepped") throw new Killed(); }));
        var copy = repo.Beside("copy");
        Shell(repo, "/bin/cp", "-a", repo.Path, copy);
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo, copy));
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(copy, "edit.txt")));
        Assert.Equal("new\n", Read(repo, "edit.txt"));
        Assert.Equal(HistoryRecovery.WentBack, await Recover(repo));
    }

    /// <summary>Asked from a folder that the new history does not have.</summary>
    [SkippableFact]
    public async Task FromAFolderThatGoes_ItWorks()
    {
        using var repo = Repo(
            start: r => { Directory.CreateDirectory(Path.Combine(r.Path, "folder")); r.Write("folder/a.txt", "old\n"); },
            extra: r => Directory.Delete(Path.Combine(r.Path, "folder"), recursive: true));
        Assert.Null((await Apply(repo, folder: Path.Combine(repo.Path, "folder"))).Refusal);
        AssertNew(repo);
        Assert.False(Directory.Exists(Path.Combine(repo.Path, "folder")));
    }

    [SkippableFact]
    public async Task ASubmodule_OrASparseCheckout_IsLeftToGit()
    {
        using var repo = Repo();
        repo.Git("config", "core.sparseCheckout", "true");
        await AssertRefused(repo, HistoryApplyRefusal.CannotDoFiles);
        repo.Git("config", "core.sparseCheckout", "false");
        repo.Git("update-index", "--add", "--cacheinfo", $"160000,{repo.Git("rev-parse", "HEAD")},module");
        repo.Git("commit", "-q", "-m", "module");
        var plan = new HistoryPlan([[repo.Git("rev-parse", "HEAD~1")]], [repo.Git("rev-parse", "HEAD")]);
        Assert.Equal(HistoryApplyRefusal.CannotDoFiles, (await Apply(repo, plan: plan)).Refusal);
    }

    /// <summary>It was there before ours, with the very same bytes.</summary>
    [SkippableFact]
    public async Task AFileOfTheUsersWithTheSameText_StaysTheirs()
    {
        using var repo = Repo();
        var applied = await Apply(repo, at: s => { if (s == "planned") repo.Write("new.env", "new\n"); });
        Assert.Equal((HistoryApplyRefusal.FileInTheWay, "new.env"), (applied.Refusal, applied.File));
        Assert.Equal(("new\n", "old\n", "old\n"), (Read(repo, "new.env"), Read(repo, "edit.txt"), Read(repo, "gone.txt")));
        AssertNothingLeft(repo);
    }

    private sealed class Killed : Exception;

    private static void Shell(ScratchRepo repo, string program, params string[] args)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(program, args) { WorkingDirectory = repo.Path })!;
        Assert.True(process.WaitForExit(TestTimeouts.Hang));
        Assert.Equal(0, process.ExitCode);
    }

    /// <summary>A file becomes a folder and a folder a file, besides what <see cref="Repo"/> changes.</summary>
    [SkippableFact]
    public async Task TheCopies_GoWithTheirRestorePoint_AndNoOthersDo()
    {
        using var repo = Repo();
        var first = await Apply(repo);
        var second = await GoBack(repo, first);
        var points = new GitRestorePointService(new GitHistoryPreviewService());
        async Task<string?> Kept(HistoryApplied a) => (await points.ListAsync(repo.Path)).Points.Single(p => p.Name == a.RestorePoint).Kept;
        var (firsts, seconds) = (await Kept(first), await Kept(second));
        Assert.True(Directory.Exists(firsts) && Directory.Exists(seconds));

        Assert.True(await points.DeleteAsync(repo.Path, first.RestorePoint!, first.Before!, onlyHere: null));
        Assert.Null(await points.DeleteCopiesAsync(repo.Path, first.RestorePoint!));

        Assert.Equal((false, true), (Directory.Exists(firsts), Directory.Exists(seconds)));
        Assert.Equal(seconds, await Kept(second));
    }

    private static async Task<HistoryApplied> GoBack(ScratchRepo repo, HistoryApplied to, string? folder = null, Action<string>? at = null)
    {
        using var hang = TestTimeouts.HangToken();
        var preview = new GitHistoryPreviewService();
        var files = new GitHistoryFileMove(preview) { After = s => { at?.Invoke(s); return Task.CompletedTask; } };
        return await new GitHistoryApplyService(preview, files: files) { WorksHere = true, ChangesFilesHere = true }
            .GoBackAsync(folder ?? repo.Path, to.RestorePoint!, to.After!, hang.Token);
    }

    [SkippableFact]
    public async Task GoingBack_BringsTheOldFilesBack_AndCanBeUndoneItself()
    {
        using var repo = FoldersRepo();
        var before = State(repo);
        var applied = await Apply(repo);
        var after = State(repo);
        repo.Write("mine.txt", "not committed\n");

        // This folder is not in the old history.
        var back = await GoBack(repo, applied, Path.Combine(repo.Path, "becomes-folder", "deep"));

        Assert.Null(back.Refusal);
        Assert.Equal("not committed\n", Read(repo, "mine.txt"));
        File.Delete(Path.Combine(repo.Path, "mine.txt"));
        Assert.Equal(before, State(repo));
        Assert.Null((await GoBack(repo, back)).Refusal);
        Assert.Equal(after, State(repo));
        AssertNothingLeft(repo);
    }

    [SkippableFact]
    public async Task GoingBack_StopsAtTheUsersText_AndNamesTheFile()
    {
        using var repo = Repo();
        var applied = await Apply(repo);
        repo.Write("edit.txt", "mine\n");
        var before = State(repo);

        var back = await GoBack(repo, applied);

        Assert.Equal((HistoryApplyRefusal.FileInTheWay, "edit.txt"), (back.Refusal, back.File));
        Assert.Equal(before, State(repo));
        AssertNothingLeft(repo);
    }

    [SkippableTheory]
    [InlineData("stepped", HistoryRecovery.WentBack)]
    [InlineData("moved", HistoryRecovery.Finished)]
    public async Task GoingBack_KilledHalfway_IsRecoveredLikeAnApply(string step, HistoryRecovery expected)
    {
        using var repo = Repo();
        var before = State(repo);
        var applied = await Apply(repo);
        var after = State(repo);

        await Assert.ThrowsAsync<Killed>(() => GoBack(repo, applied, at: s => { if (s == step) throw new Killed(); }));

        Assert.Equal(expected, await Recover(repo));
        Assert.Equal(expected == HistoryRecovery.WentBack ? after : before, State(repo));
        AssertNothingLeft(repo);
    }

    private static ScratchRepo FoldersRepo() => Repo(
        start: r =>
        {
            r.Write("becomes-folder", "file\n");
            Directory.CreateDirectory(Path.Combine(r.Path, "becomes-file", "deep"));
            r.Write("becomes-file/deep/x", "x\n");
        },
        extra: r =>
        {
            File.Delete(Path.Combine(r.Path, "becomes-folder"));
            Directory.CreateDirectory(Path.Combine(r.Path, "becomes-folder", "deep"));
            r.Write("becomes-folder/deep/y", "y\n");
            Directory.Delete(Path.Combine(r.Path, "becomes-file"), recursive: true);
            r.Write("becomes-file", "file\n");
        });

    private static void AssertRefs(ScratchRepo repo, HistoryRecovery recovered)
    {
        Assert.Empty(repo.Git("for-each-ref", GitHistoryApplyService.ApplyingRefs));
        Assert.Equal(recovered != HistoryRecovery.WentBack, repo.Git("for-each-ref", GitHistoryApplyService.RestoreRefs).Length > 0);
    }

    private static ScratchRepo Scratch(string hashes = "sha1")
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Apply that changes files is built for Linux first");
        return new ScratchRepo("history-files", hashes);
    }

    /// <summary><c>feature</c>, one commit on an older <c>main</c>. The rebase changes edit.txt, removes gone.txt and brings in new.env, which is ignored.</summary>
    private static ScratchRepo Repo(Action<ScratchRepo>? start = null, Action<ScratchRepo>? extra = null, string hashes = "sha1")
    {
        var repo = Scratch(hashes);
        repo.Git("checkout", "-q", "main");
        repo.Write("edit.txt", "old\n");
        repo.Write("gone.txt", "old\n");
        repo.Write(".gitignore", "*.env\n");
        start?.Invoke(repo);
        repo.Git("add", "-A");
        repo.Git("commit", "-q", "-m", "start");
        repo.Git("checkout", "-q", "-B", "feature");
        repo.Commit("one", ("one.txt", "one\n"));
        repo.Git("checkout", "-q", "main");
        repo.Write("edit.txt", "new\n");
        repo.Write("new.env", "new\n");
        File.Delete(Path.Combine(repo.Path, "gone.txt"));
        extra?.Invoke(repo);
        repo.Git("add", "-f", "new.env");
        repo.Git("add", "-A");
        repo.Git("commit", "-q", "-m", "main moved on");
        repo.Git("checkout", "-q", "feature");
        return repo;
    }

    private static async Task<HistoryApplied> Apply(
        ScratchRepo repo, bool on = true, Action<string>? at = null, Func<string, Task>? atAsync = null, string? folder = null, HistoryPlan? plan = null,
        Action<string>? changed = null)
    {
        using var hang = TestTimeouts.HangToken();
        var preview = new GitHistoryPreviewService();
        var draft = plan is null ? HistoryDraft.None : new HistoryDraft(7, 1, [new HistoryVersion("Edit", plan)]);
        folder ??= repo.Path;
        var shown = await preview.PreviewAsync(folder, "main", hang.Token, _ => draft);
        var files = new GitHistoryFileMove(preview) { After = s => { at?.Invoke(s); return atAsync?.Invoke(s) ?? Task.CompletedTask; }, Changed = changed };
        return await new GitHistoryApplyService(preview, files: files) { WorksHere = true, ChangesFilesHere = on }
            .ApplyAsync(folder, "main", new HistorySeen(shown.Head!, shown.OntoHash!, draft.Version), _ => draft, hang.Token);
    }

    private static async Task<HistoryRecovery> Recover(ScratchRepo repo, string? folder = null, Action<string>? changed = null) =>
        (await RecoverAll(repo, folder, changed)).Outcome;

    private static async Task<HistoryRecovered> RecoverAll(ScratchRepo repo, string? folder = null, Action<string>? changed = null)
    {
        using var hang = TestTimeouts.HangToken();
        return await new GitHistoryFileMove(new GitHistoryPreviewService()) { Changed = changed }.RecoverAsync(folder ?? repo.Path, hang.Token);
    }

    /// <summary>Whether there was an <paramref name="n"/>th change to be killed after.</summary>
    private static async Task<bool> KilledAt(int n, Func<Action<string>, Task> run)
    {
        var seen = 0;
        try
        {
            await run(_ => { if (++seen == n) throw new Killed(); });
            return false;
        }
        catch (Killed)
        {
            return true;
        }
    }

    private static async Task AssertRefused(ScratchRepo repo, string reason, string? file = null)
    {
        var before = State(repo);
        var applied = await Apply(repo);
        Assert.Equal((reason, file), (applied.Refusal, applied.File));
        Assert.Equal(before, State(repo));
        Assert.Empty(repo.Git("for-each-ref", "refs/beagle"));
        AssertNothingLeft(repo);
    }

    private static void AssertNew(ScratchRepo repo)
    {
        Assert.Equal(("new\n", null, "new\n", "one\n"),
            (Read(repo, "edit.txt"), Read(repo, "gone.txt"), Read(repo, "new.env"), Read(repo, "one.txt")));
        Assert.Equal(0, repo.Run("merge-base", "--is-ancestor", "main", "feature").Code);
    }

    private static void AssertNothingLeft(ScratchRepo repo)
    {
        Assert.False(File.Exists(Path.Combine(repo.Path, ".git", "index.lock")), "index.lock was left");
        Assert.False(Directory.Exists(Path.Combine(repo.Path, ".git", GitHistoryFileMove.WorkFolder)), "the plan was left");
    }

    private static string? Read(ScratchRepo repo, string file) =>
        Path.Combine(repo.Path, file) is var path && File.Exists(path) ? File.ReadAllText(path) : null;

    private static string[] Status(ScratchRepo repo) =>
        repo.Run("status", "--porcelain").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The branch, the index and every file, by content.</summary>
    private static string State(ScratchRepo repo) =>
        string.Join('\n', repo.Git("rev-parse", "feature"), repo.Git("ls-files", "--stage"), Tree(repo.Path));

    private static string Tree(string folder) => string.Join('\n', Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
        .Select(p => (Path: p, Name: Path.GetRelativePath(folder, p))).Where(e => e.Name.Split('/')[0] != ".git").OrderBy(e => e.Name, StringComparer.Ordinal)
        .Select(e => new FileInfo(e.Path).LinkTarget is { } link ? $"{e.Name} -> {link}"
            : Directory.Exists(e.Path) ? e.Name + "/" : $"{e.Name} {File.GetUnixFileMode(e.Path)} {Convert.ToHexString(File.ReadAllBytes(e.Path))}"));

    /// <summary>On disk, or among the copies that were put away.</summary>
    private static string AllText(ScratchRepo repo) => string.Concat(
        new[] { repo.Path, Path.Combine(repo.Path, ".git", GitHistoryFileMove.KeptFolder) }.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => !f.Contains("/objects/", StringComparison.Ordinal)).Select(File.ReadAllText));
}
