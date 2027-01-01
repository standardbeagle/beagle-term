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
