using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Jobs;

/// <summary>
/// What becomes of a job's output (docs/features/job-endings.md). That each ending is reached by a real job is in <see cref="JobEndingsTests"/>,
/// and what may follow what in tests/Statewalk/models/job-life.kdl.
/// </summary>
public sealed class JobKeeperTests : IDisposable
{
    private readonly JobRig _rig = new();
    public void Dispose() => _rig.Dispose();

    private static JobDeclaration Keep(params string[] patterns) => new(patterns, []);

    [Fact]
    public async Task AFailure_KeepsItsScreenLogsReportsAndCrashFiles_AndNothingElse()
    {
        var job = _rig.Start(Keep("out/*.html"));
        foreach (var name in new[] { "build.log", "deep/results.trx", "core.123", "junk.bin", "cache/a" }) JobRig.Write(job.Folder, name);
        JobRig.Write(_rig.Cwd, "out/report.html");
        JobRig.Write(_rig.Cwd, "out/notes.txt");
        await _rig.EndAsync(job, exit: 3);
        Assert.Equal(["cwd/out/report.html", "screen.txt", "tmp/build.log", "tmp/core.123", "tmp/deep/results.trx"], _rig.KeptOf(job));
        Assert.Equal("the last words", File.ReadAllText(Path.Combine(_rig.Keeper.KeptOf(job), "screen.txt")));
        Assert.False(Path.Exists(job.Folder));
        Assert.True(File.Exists(Path.Combine(_rig.Cwd, "out", "report.html"))); // the person's own folder stays as it was
        Assert.Null(_rig.Lifetimes.Get(Thing.Folder(job.Folder)));
    }

    [Fact]
    public async Task APass_KeepsWhatItDeclaredOnly_AndOneWithoutAnyLeavesNoRecord()
    {
        var declared = _rig.Start(Keep("result.txt"));
        JobRig.Write(declared.Folder, "result.txt");
        JobRig.Write(declared.Folder, "build.log");
        await _rig.EndAsync(declared);
        Assert.Equal(["tmp/result.txt"], _rig.KeptOf(declared));

        var plain = _rig.Start();
        JobRig.Write(plain.Folder, "build.log");
        await _rig.EndAsync(plain);
        Assert.Null(_rig.Keeper.Find(plain.ProcessId));
        Assert.Null(_rig.Store.Read(plain.ProcessId));
        Assert.False(Path.Exists(plain.Folder));
    }

    [Fact]
    public async Task WhatWasThereBeforeItStarted_IsNotItsOutput()
    {
        File.SetLastWriteTimeUtc(JobRig.Write(_rig.Cwd, "old.html"), DateTime.UtcNow.AddHours(-1));
        var job = _rig.Start(Keep("*.html"));
        await _rig.EndAsync(job, exit: 1);
        Assert.Equal(["screen.txt"], _rig.KeptOf(job));
    }

    [Fact]
    public async Task WhatItWroteElsewhere_GoesWhenItSaidSo()
    {
        var elsewhere = Path.Combine(_rig.Cwd, "made");
        var job = _rig.Start(new JobDeclaration([], [elsewhere]));
        JobRig.Write(elsewhere, "deep/file");
        await _rig.EndAsync(job);
        Assert.False(Path.Exists(elsewhere));
    }

    [Fact]
    public async Task KeptOutput_HasALimit_AndALogThatIsTooLargeKeepsItsEnd()
    {
        var job = _rig.Start();
        using (var large = new FileStream(Path.Combine(job.Folder, "core"), FileMode.Create)) large.SetLength(JobOutput.MostKept + 1);
        var log = new byte[JobOutput.MostKept + 10];
        Array.Fill(log, (byte)'a');
        "the end"u8.CopyTo(log.AsSpan(log.Length - 7));
        File.WriteAllBytes(Path.Combine(job.Folder, "x.log"), log);
        await _rig.EndAsync(job, exit: 1);
        var now = _rig.Keeper.Find(job.ProcessId)!;
        Assert.Equal(1, now.LeftOut);
        Assert.Equal(["screen.txt", "tmp/x.log"], _rig.KeptOf(job));
        Assert.True(now.KeptBytes <= JobOutput.MostKept);
        Assert.EndsWith("the end", File.ReadAllText(Path.Combine(_rig.Keeper.KeptOf(job), "tmp", "x.log")));
        Assert.False(Path.Exists(job.Folder));
    }

    [Fact]
    public async Task AHandlerThatFails_IsTriedThreeTimes_ThenTold_UntilItIsCleared()
    {
        var job = _rig.Start();
        var tries = 0;
        _rig.Keeper.BeforeTry = _ => { tries++; throw new JobOutputException("held"); };
        var ending = _rig.Keeper.Ended(JobRig.Over(job, exit: 1));
        await _rig.PassUntilAsync(() => ending.IsCompleted);
        Assert.Equal((3, JobPhase.Stuck, "held"), (tries, _rig.Keeper.Find(job.ProcessId)!.Phase, _rig.Keeper.Find(job.ProcessId)!.Problem));
        Assert.Equal([(job.ProcessId, "held")], _rig.Left);
        Assert.Contains(_rig.Keeper.Unrepaired, j => j.ProcessId == job.ProcessId);
        Assert.NotNull(_rig.Lifetimes.Get(Thing.Folder(job.Folder))); // still on record as ours

        Assert.True(await _rig.Keeper.RepairedAsync(job.ProcessId));
        Assert.Equal((job.ProcessId, null), _rig.Left[^1]);
        Assert.False(Path.Exists(job.Folder));
        Assert.Null(_rig.Store.Read(job.ProcessId));
    }

    [Fact]
    public async Task AHandlerThatWasCutOff_GoesOnInTheNextServer()
    {
        var job = _rig.Start(Keep("result.txt"));
        JobRig.Write(job.Folder, "result.txt");
        _rig.Keeper.BeforeTry = _ => throw new JobOutputException("held");
        _ = _rig.Keeper.Ended(JobRig.Over(job, exit: 1));
        await _rig.PassUntilAsync(() => _rig.Store.Read(job.ProcessId) is { Tries: >= 1, Phase: JobPhase.Ending });

        _rig.Restart();
        var on = _rig.Keeper.GoOn(_rig.Keeper.Find(job.ProcessId)!);
        await _rig.PassUntilAsync(() => on.IsCompleted);
        Assert.Equal(["screen.txt", "tmp/result.txt"], _rig.KeptOf(job)); // the screen too, which was only in the first one's memory
        Assert.Equal((JobEnding.Failed, JobPhase.Settled), (_rig.Keeper.Find(job.ProcessId)!.Ending, _rig.Keeper.Find(job.ProcessId)!.Phase));
        Assert.False(Path.Exists(job.Folder));
    }

    [Fact]
    public async Task AServerOnItsWayOut_LeavesItsJobsToTheNext_ButNotOneThatWasCancelled()
    {
        var keeper = new JobKeeper(_rig.Store, _rig.Lifetimes) { Temporary = _rig.Temporary, ServerStopping = static () => true };
        var (goes, cancelled) = (keeper.Open("p-goes", "make", _rig.Cwd, JobDeclaration.None), keeper.Open("p-cancelled", "make", _rig.Cwd, JobDeclaration.None));
        await keeper.Ended(JobRig.Over(goes, OperationStore.States.Exited, 143));
        await keeper.Ended(JobRig.Over(cancelled, OperationStore.States.Cancelled, null)).WaitAsync(TestTimeouts.Hang);
        Assert.Equal((true, false), (Path.Exists(goes.Folder), Path.Exists(cancelled.Folder)));
        Assert.Equal(JobPhase.Running, _rig.Store.Read(goes.ProcessId)!.Phase);
    }

    [Fact]
    public void WhenNothingCanBeRecorded_NothingIsMade()
    {
        var keeper = new JobKeeper(new JobStore(JobRig.Write(_rig.Cwd, "a-file")), _rig.Lifetimes) { Temporary = _rig.Temporary };
        Assert.ThrowsAny<IOException>(() => keeper.Open("p-none", "make", _rig.Cwd, JobDeclaration.None));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_rig.Temporary));
    }

    [Fact]
    public async Task ItsFolder_IsShortEnoughForASocket()
    {
        var job = new JobKeeper(_rig.Store, _rig.Lifetimes).Open("p-short", "make", _rig.Cwd, JobDeclaration.None);
        try
        {
            if (!OperatingSystem.IsWindows()) Assert.True(job.Folder.Length + "/dotnet-diagnostic-4194304-9999999999-socket".Length < 104, job.Folder);
        }
        finally { await _rig.EndAsync(job, OperationStore.States.Cancelled, null); }
        Assert.False(Path.Exists(job.Folder));
    }

    [Theory]
    [InlineData("keep", "../out")]
    [InlineData("keep", "/etc/passwd")]
    [InlineData("keep", "*/x")]
    [InlineData("remove", "..")]
    [InlineData("remove", ".")]
    [InlineData("remove", "a/../../b")]
    [InlineData("remove", "/")]
    [InlineData("remove", "there-already")]
    public void ADeclarationThatReachesTooFar_IsRefused(string list, string path)
    {
        Directory.CreateDirectory(Path.Combine(_rig.Cwd, "there-already"));
        var spawn = JsonSerializer.SerializeToElement(new Dictionary<string, string[]> { [list] = [path] });
        Assert.Null(JobDeclaration.Read(spawn, _rig.Cwd, _rig.Temporary, out var problem));
        Assert.StartsWith(list, problem);
    }

    [Fact]
    public void ADeclaration_IsRead()
    {
        var spawn = JsonSerializer.SerializeToElement(new { keep = new[] { "out/*.html" }, remove = new[] { "made" } });
        var read = JobDeclaration.Read(spawn, _rig.Cwd, _rig.Temporary, out var problem);
        Assert.Null(problem);
        Assert.Equal(["out/*.html"], read!.Keep);
        Assert.Equal([Path.Combine(_rig.Cwd, "made")], read.Remove);
    }

    [SkippableFact]
    public async Task AFolderThatBecameALink_IsNotFollowed()
    {
        Skip.If(OperatingSystem.IsWindows(), "making a link needs a privilege on Windows");
        var mine = Directory.CreateDirectory(Path.Combine(_rig.Temporary, "..", "mine")).FullName;
        JobRig.Write(mine, "file");
        var job = _rig.Start(new JobDeclaration([], [Path.Combine(_rig.Cwd, "made", "file")]));
        Directory.CreateSymbolicLink(Path.Combine(_rig.Cwd, "made"), mine);
        var ending = _rig.Keeper.Ended(JobRig.Over(job));
        await _rig.PassUntilAsync(() => ending.IsCompleted);
        Assert.True(File.Exists(Path.Combine(mine, "file")));
        Assert.Equal(JobPhase.Stuck, _rig.Keeper.Find(job.ProcessId)!.Phase); // it is told, not followed
    }

    /// <summary>A job whose /tmp was too small puts a link to a larger disk in the place of its folder.</summary>
    [SkippableFact]
    public async Task ATemporaryFolderThatBecameALink_LosesOnlyTheLink()
    {
        Skip.If(OperatingSystem.IsWindows(), "making a link needs a privilege on Windows");
        var theirs = Directory.CreateDirectory(Path.Combine(_rig.Temporary, "..", "larger")).FullName;
        foreach (var name in new[] { "build.log", "deep/file", "result.txt" }) JobRig.Write(theirs, name);
        var job = _rig.Start(Keep("result.txt"));
        Directory.Delete(job.Folder);
        Directory.CreateSymbolicLink(job.Folder, theirs);
        await _rig.EndAsync(job, exit: 1);
        Assert.Equal(["screen.txt"], _rig.KeptOf(job));
        Assert.All(new[] { "build.log", "deep/file", "result.txt" }, name => Assert.True(File.Exists(Path.Combine(theirs, name)), name));
        Assert.False(Path.Exists(job.Folder));
    }

    [Fact]
    public async Task ARecordThatNamesAFolderThatIsNotIts_RemovesNothing()
    {
        // By its name it could be one; it is neither in the temporary directory nor on record.
        var theirs = JobRig.Write(Path.Combine(_rig.Cwd, "bj-0123abcd"), "file");
        var job = _rig.Start();
        _rig.Store.Write(job with { Folder = Path.GetDirectoryName(theirs)!, Outcome = new RunOutcome(RunOutcome.FailedVerdict, "exit-1"), Phase = JobPhase.Ending });
        _rig.Restart();
        var ending = _rig.Keeper.GoOn(_rig.Keeper.Find(job.ProcessId)!);
        await _rig.PassUntilAsync(() => ending.IsCompleted);
        Assert.Equal(JobPhase.Stuck, _rig.Keeper.Find(job.ProcessId)!.Phase);
        Assert.True(await _rig.Keeper.RepairedAsync(job.ProcessId)); // the record goes, and nothing else
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void ARecordThatDoesNotAddUp_CountsAsNone()
    {
        var job = _rig.Start();
        var outcome = new RunOutcome(RunOutcome.FailedVerdict, "exit-1");
        foreach (var damaged in new[]
        {
            job with { Folder = _rig.Cwd }, job with { Folder = "bj-0123abcd" }, job with { Cwd = "work" }, job with { Phase = JobPhase.Ending },
            job with { Phase = JobPhase.Settled, Outcome = outcome }, job with { Phase = JobPhase.Ending, Outcome = outcome, Tries = JobKeeper.Tries.Count },
        })
        {
            _rig.Store.Write(damaged);
            Assert.Null(_rig.Store.Read(job.ProcessId));
        }
        _rig.Store.Write(job);
        Assert.NotNull(_rig.Store.Read(job.ProcessId));
    }

    [Theory]
    [InlineData("not-reached")]
    [InlineData("start-unsure")]
    public async Task OneThatMayStillRun_KeepsItsFolder_UntilItIsKnownToBeGone(string why)
    {
        var job = _rig.Start();
        var given = JobRig.Over(job, OperationStore.States.CutOff, null);
        given.Cut = new OperationStore.Cut("stop", why, DateTimeOffset.UtcNow, "");
        await _rig.Keeper.Ended(given);
        Assert.Equal((JobPhase.Running, true), (_rig.Keeper.Find(job.ProcessId)!.Phase, Path.Exists(job.Folder)));
        await _rig.Keeper.Ended(given, gone: true).WaitAsync(TestTimeouts.Hang);
        Assert.False(Path.Exists(job.Folder));
    }

    /// <summary>The next server starts while this one still works, and has read its jobs.</summary>
    [Fact]
    public void WhatAnotherServerDoesWithItsJobs_IsSeen()
    {
        var other = new ProcessIdentity(int.MaxValue, 1);
        var (passes, fails) = (_rig.Start() with { By = other }, _rig.Start() with { By = other });
        _rig.Store.Write(passes);
        _rig.Store.Write(fails);
        _rig.Restart();
        Assert.Equal(2, _rig.Keeper.Unfinished(out _).Count);

        _rig.Store.Remove(passes.ProcessId);
        _rig.Store.Write(fails with { Phase = JobPhase.Settled, Ending = JobEnding.Failed, Outcome = new RunOutcome(RunOutcome.FailedVerdict, "exit-1") });
        Assert.Empty(_rig.Keeper.Unfinished(out _));
        Assert.Null(_rig.Keeper.Find(passes.ProcessId));
        Assert.Equal(JobPhase.Settled, _rig.Keeper.Find(fails.ProcessId)!.Phase);
    }

    [SkippableFact]
    public async Task APathThatIsNotItsOwnAnyMore_IsNotRemoved()
    {
        Skip.If(!OperatingSystem.IsWindows() && Environment.UserName == "root", "nothing can be held back from root");
        var made = Path.Combine(_rig.Cwd, "made");
        var first = _rig.Start(new JobDeclaration([], [made]));
        Assert.Throws<JobOutputException>(() => _rig.Start(new JobDeclaration([], [Path.Combine(made, "below")]))); // the first one still runs
        Assert.Single(Directory.EnumerateDirectories(_rig.Temporary));

        // Its path goes and its folder does not: a later run makes the path anew, and that is not for the first one to clear.
        JobRig.Write(made, "file");
        using (HoldInPlace(first.Folder))
        {
            var ending = _rig.Keeper.Ended(JobRig.Over(first, exit: 1));
            await _rig.PassUntilAsync(() => ending.IsCompleted);
        }
        Assert.False(Path.Exists(made));
        Assert.Equal(JobPhase.Stuck, _rig.Keeper.Find(first.ProcessId)!.Phase);
        Assert.Empty(_rig.Keeper.Find(first.ProcessId)!.Output.Remove);

        JobRig.Write(made, "of the person");
        Assert.Throws<JobOutputException>(() => _rig.Start(new JobDeclaration([], [made]))); // made while the command waited for its turn
        Assert.True(await _rig.Keeper.RepairedAsync(first.ProcessId));
        Assert.True(File.Exists(Path.Combine(made, "of the person")));
    }

    /// <summary>Nothing can remove the folder until this is let go.</summary>
    private static IDisposable HoldInPlace(string folder)
    {
        var file = JobRig.Write(folder, "held/file");
        if (OperatingSystem.IsWindows()) return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var held = Path.GetDirectoryName(file)!;
        File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Release(() => File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
    }

    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>The server sees that it runs at the moment in which it ends.</summary>
    [Fact]
    public async Task OneThatEndsWhileItIsTakenOver_HasEnded()
    {
        for (var i = 0; i < 50; i++)
        {
            var job = _rig.Start();
            var ends = Task.Run(() => _rig.Keeper.Ended(JobRig.Over(job, exit: 1)));
            _rig.Keeper.TakeOver(job);
            await ends.WaitAsync(TestTimeouts.Hang);
            Assert.Equal((JobPhase.Settled, JobPhase.Settled), (_rig.Keeper.Find(job.ProcessId)!.Phase, _rig.Store.Read(job.ProcessId)!.Phase));
        }
    }

    [Fact]
    public async Task AFaultOfOurs_IsTriedAndToldToo()
    {
        var job = _rig.Start();
        _rig.Keeper.BeforeTry = static _ => throw new InvalidOperationException("its own words stay in the log");
        var ending = _rig.Keeper.Ended(JobRig.Over(job, exit: 1));
        await _rig.PassUntilAsync(() => ending.IsCompleted);
        Assert.Equal((JobPhase.Stuck, "a fault in BeagleTerm (InvalidOperationException)"), (_rig.Keeper.Find(job.ProcessId)!.Phase, _rig.Keeper.Find(job.ProcessId)!.Problem));
    }

    [Fact]
    public async Task WhatAnEarlierTryKept_IsNotJudgedAgain()
    {
        var job = _rig.Start(Keep("report.log"));
        var report = Path.Combine(_rig.Cwd, "report.log");
        using (var file = new FileStream(report, FileMode.Create)) file.SetLength(6 * 1024 * 1024);
        // As the first try left it, when something else could not be removed then.
        Directory.CreateDirectory(Path.Combine(_rig.Keeper.KeptOf(job), "cwd"));
        File.Copy(report, Path.Combine(_rig.Keeper.KeptOf(job), "cwd", "report.log"));
        await _rig.EndAsync(job, exit: 1);
        var now = _rig.Keeper.Find(job.ProcessId)!;
        Assert.Equal(0, now.LeftOut);
        Assert.Equal(6 * 1024 * 1024, now.Kept.Single(k => k.Name == "cwd/report.log").Bytes);
    }

    /// <summary>The server went while it copied: half a file is no result, and takes no room from the whole one.</summary>
    [Fact]
    public async Task ACopyThatWasCutOff_IsMadeAgain()
    {
        var job = _rig.Start(Keep("result.bin"));
        using (var file = new FileStream(Path.Combine(job.Folder, "result.bin"), FileMode.Create)) file.SetLength(6 * 1024 * 1024);
        var half = Path.Combine(Path.GetDirectoryName(_rig.Keeper.KeptOf(job))!, "part");
        using (var file = new FileStream(half, FileMode.Create)) file.SetLength(5 * 1024 * 1024);
        await _rig.EndAsync(job, exit: 1);
        Assert.Equal(6 * 1024 * 1024, _rig.Keeper.Find(job.ProcessId)!.Kept.Single(k => k.Name == "tmp/result.bin").Bytes);
        Assert.Equal(0, _rig.Keeper.Find(job.ProcessId)!.LeftOut);
        Assert.False(File.Exists(half));
    }

    private static IOException Full() => new("no room", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);

    [Fact]
    public void OnAFullDisk_ItsFolderGoes_AndWhatHasNoRoomIsLeftOut()
    {
        var job = _rig.Start(Keep("page.html"));
        JobRig.Write(job.Folder, "build.log");
        JobRig.Write(_rig.Cwd, "page.html");
        var output = new JobOutput(job, _rig.Keeper.KeptOf(job), _rig.Temporary) { Copy = static (_, _) => throw Full() };
        var (kept, leftOut) = output.Settle(JobHandlers.Default.For(JobEnding.DiskFull), null);
        // One on the same disk needs no room for its new name; a copy of the person's own file does.
        Assert.Equal(["tmp/build.log"], kept.Select(k => k.Name));
        Assert.Equal(1, leftOut);
        Assert.False(Path.Exists(job.Folder));
        Assert.True(File.Exists(Path.Combine(_rig.Cwd, "page.html")));
    }

    [Fact]
    public async Task ARecordThatCannotBeReadForAMoment_IsNotGone()
    {
        var job = _rig.Start() with { By = new ProcessIdentity(int.MaxValue, 1) };
        _rig.Store.Write(job);
        _rig.Restart();
        var record = Path.Combine(Path.GetDirectoryName(_rig.Keeper.KeptOf(job))!, "job.json");
        // A folder in its place opens as little as a file that somebody holds.
        File.Move(record, record + ".away");
        Directory.CreateDirectory(record);
        Assert.Equal(job.ProcessId, Assert.Single(_rig.Keeper.Unfinished(out var all)).ProcessId);
        Assert.False(all);
        var ending = _rig.Keeper.Ended(JobRig.Over(job, exit: 1)); // it ends at that very moment
        Directory.Delete(record);
        await _rig.PassUntilAsync(() => ending.IsCompleted);
        Assert.False(Path.Exists(job.Folder));
    }

    [Fact]
    public void ADamagedRecord_GoesWithItsResult_AfterAWeek()
    {
        var job = _rig.Start();
        var folder = Path.GetDirectoryName(_rig.Keeper.KeptOf(job))!;
        File.WriteAllText(Path.Combine(folder, "job.json"), "{");
        Assert.Empty(_rig.Store.List());
        Assert.True(Directory.Exists(folder));
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - JobStore.DamagedFor - TimeSpan.FromHours(1));
        Assert.Empty(_rig.Store.List());
        Assert.False(Directory.Exists(folder));
        Assert.True(Directory.Exists(job.Folder)); // nobody can say whose that is
    }

    [Fact]
    public async Task TheSameCommandAgainAtOnce_WaitsForTheHandlerOfTheFirst()
    {
        var output = new JobDeclaration([], [Path.Combine(_rig.Cwd, "made")]);
        var first = _rig.Start(output, tmanRun: "run");
        var tman = new TaskCompletionSource<RunOutcome?>();
        _rig.Keeper.TmanOutcome = (_, _) => tman.Task;
        var ending = _rig.Keeper.Ended(JobRig.Over(first, exit: 1));
        Assert.Throws<JobOutputException>(() => _rig.Start(output));
        var wait = _rig.Keeper.HandledAsync(output, CancellationToken.None);
        Assert.False(wait.IsCompleted);
        tman.SetResult(null);
        await wait.WaitAsync(TestTimeouts.Hang);
        await ending.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(JobPhase.Running, _rig.Start(output).Phase);
    }

    [Fact]
    public void AStartThatNobodyIsSureOf_ClaimsNoPath_AndKeepsItsFolder()
    {
        var output = new JobDeclaration([], [Path.Combine(_rig.Cwd, "made")]);
        var unsure = _rig.Start(output);
        _rig.Keeper.Unsure(unsure.ProcessId);
        Assert.True(Directory.Exists(unsure.Folder));
        Assert.Empty(_rig.Store.Read(unsure.ProcessId)!.Output.Remove);
        Assert.Equal(JobPhase.Running, _rig.Start(output).Phase);
    }

    [Fact]
    public async Task TheOldestResults_MakeRoom()
    {
        var first = _rig.Start();
        await _rig.EndAsync(first, exit: 1);
        for (var i = 0; i < JobKeeper.MostResults; i++)
        {
            _rig.Time.Advance(TimeSpan.FromSeconds(1));
            await _rig.EndAsync(_rig.Start(), exit: 1);
        }
        Assert.Null(_rig.Store.Read(first.ProcessId));
        Assert.Equal(JobKeeper.MostResults, _rig.Keeper.All.Count);
    }

    [Theory]
    [InlineData(RunOutcome.Passed, null, null, "passed")]
    [InlineData(RunOutcome.FailedVerdict, "exit-2", null, "failed")]
    [InlineData(RunOutcome.FailedVerdict, RunOutcome.Crashed, null, "crashed")]
    [InlineData(RunOutcome.InfraFailed, "limit-max-time", null, "timed-out")]
    [InlineData(RunOutcome.InfraFailed, "limit-stall", null, "timed-out")]
    [InlineData(RunOutcome.InfraFailed, "limit-mem", null, "out-of-memory")]
    [InlineData(RunOutcome.InfraFailed, "lost", null, "lost")]
    [InlineData(RunOutcome.InfraFailed, "tool-missing", null, "could-not-start")]
    [InlineData(RunOutcome.Cancelled, null, RunOutcome.ByOwner, "cancelled")]
    [InlineData(RunOutcome.Cancelled, null, RunOutcome.ByRelocated, "taken-back")]
    [InlineData(RunOutcome.Unknown, "killed-137", null, "killed")]
    [InlineData(RunOutcome.Unknown, "cut-off-not-run-again", null, "lost")]
    public void AnOutcome_IsOneEnding(string outcome, string? cause, string? by, string ending) =>
        Assert.Equal(ending, JobEndings.Wire(JobEndings.Of(new RunOutcome(outcome, cause, by))));

    [Fact]
    public void EveryEnding_HasItsHandler()
    {
        foreach (var ending in Enum.GetValues<JobEnding>()) Assert.NotNull(JobHandlers.Default.For(ending));
        Assert.Equal(JobEnding.DiskFull, JobEndings.Of(new RunOutcome(RunOutcome.FailedVerdict, "exit-1"), diskFull: true));
        Assert.Equal(JobEnding.Passed, JobEndings.Of(new RunOutcome(RunOutcome.Passed), diskFull: true));
    }
}
