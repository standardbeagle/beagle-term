using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.HistoryTests;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Services;

/// <summary>A command on every commit of a draft: which commits, what is kept, and that Stop is an end.</summary>
public sealed class GitHistoryTestRunsTests
{
    private static readonly HistoryTestCommand Command = new("test it");

    [SkippableFact]
    public async Task EachCommitIsTested_AndAFailedOneDoesNotStopTheRest()
    {
        using var at = new Place();
        at.Host.Answers = file => file.Contains("a.txt", StringComparison.Ordinal) && !file.Contains("c.txt", StringComparison.Ordinal) ? 1 : 0;

        var run = await at.Run(Command);

        Assert.Equal((HistoryTestPhase.Done, 3, 3, null), (run.Phase, run.Total, run.Finished, run.Problem));
        Assert.Equal([RunOutcome.Passed, RunOutcome.FailedVerdict, RunOutcome.Passed], at.Results(Command).Select(r => r.Outcome.Outcome));
    }

    [SkippableFact]
    public async Task ACommandThatIsNotThere_IsNoFailedTest_AndIsTriedAgain()
    {
        using var at = new Place();
        at.Host.Answers = _ => 127;

        await at.Run(Command);

        Assert.All(at.Results(Command), r => Assert.Equal(RunOutcome.InfraFailed, r.Outcome.Outcome));
        Assert.Equal(3, (await at.Run(Command)).Total);
    }

    [SkippableFact]
    public async Task WhenTheMachineStartsNothing_TheRunEnds_AndSaysWhy()
    {
        using var at = new Place();
        at.Host.Refuses = "no room";

        var run = await at.Run(Command);

        Assert.Equal((HistoryTestProblem.CannotStart, "no room", 0), (run.Problem, run.Tail, run.Finished));
        Assert.Empty(at.Results(Command));
    }

    [SkippableFact]
    public async Task WhatIsKnown_IsNotTestedAgain_UnlessAsked_AndAnotherCommandHasItsOwnResults()
    {
        using var at = new Place();
        await at.Run(Command);

        Assert.Equal(0, (await at.Run(Command)).Total);
        Assert.Equal(3, (await at.Run(Command, again: true)).Total);
        Assert.Empty(at.Results(new("another")));
        Assert.Equal(3, (await at.Run(new("another"))).Total);
        Assert.Equal(9, at.Host.Started.Count);
    }

    [SkippableFact]
    public async Task TheFirstCommand_RunsOnce_AndWhenItFailsNothingIsTested()
    {
        using var at = new Place();
        var command = new HistoryTestCommand("test it", "install");
        await at.Run(command);
        Assert.Equal(["install", "test it", "test it", "test it"], at.Host.Started);

        at.Host.Answers = _ => 1;
        var run = await at.Run(new("test it", "install more"));
        Assert.Equal((HistoryTestProblem.FirstFailed, 0, "output"), (run.Problem, run.Finished, run.Tail));
    }

    [SkippableFact]
    public async Task Stop_EndsTheCommand_StartsNoOther_AndKeepsNoResultOfIt()
    {
        using var at = new Place();
        at.Host.Hold = true;
        at.Start(Command);
        await at.Host.Begun.Task.WaitAsync(TestTimeouts.Hang);
        Assert.False(at.Start(Command));

        Assert.True(await at.Runs.StopAsync(at.Repo.Path, "feature"));
        await at.Runs.LoopForTest(at.Repo.Path, "feature").WaitAsync(TestTimeouts.Hang);

        Assert.Equal(HistoryTestProblem.Stopped, at.Runs.RunOf(at.Repo.Path, "feature")!.Problem);
        Assert.Single(at.Host.Started);
        Assert.Empty(at.Results(Command));
        Assert.False(await at.Runs.StopAsync(at.Repo.Path, "feature"));
    }

    [SkippableFact]
    public async Task ACommitThatLeftTheDraft_IsLeftOut()
    {
        using var at = new Place();
        at.Host.Hold = true;
        at.Start(Command);
        await at.Host.Begun.Task.WaitAsync(TestTimeouts.Hang);
        at.Runs.Wants(at.Repo.Path, "feature", new("base", 3), [at.Trees[0], at.Trees[2]]);
        // A look at another base, and one at the version before that took longer.
        at.Runs.Wants(at.Repo.Path, "feature", new("another", 4), []);
        at.Runs.Wants(at.Repo.Path, "feature", new("base", 2), []);
        at.Host.Hold = false;
        at.Host.EndAll();
        await at.Runs.LoopForTest(at.Repo.Path, "feature").WaitAsync(TestTimeouts.Hang);

        Assert.Equal([at.Trees[0], at.Trees[2]], at.Results(Command).Select(r => r.Tree));
        Assert.Equal((2, 2), (at.Runs.RunOf(at.Repo.Path, "feature")!.Total, at.Runs.RunOf(at.Repo.Path, "feature")!.Finished));
    }

    [SkippableFact]
    public async Task WithLittleRoom_NothingStarts()
    {
        using var at = new Place(free: HistoryTestRuns.MinFreeBytes - 1);

        Assert.Equal(HistoryTestProblem.NoRoom, (await at.Run(Command)).Problem);

        Assert.Empty(at.Host.Started);
    }

    [SkippableFact]
    public async Task TheFolder_GoesWithTheDraft_OrAfterADay_ButNotDuringARun()
    {
        using var at = new Place();
        await at.Run(Command);
        await at.Runs.Tidy();
        Assert.Single(Directory.GetDirectories(at.Root));
        at.Time.Advance(HistoryTestRuns.KeepFolder);
        await at.Runs.Tidy();
        Assert.Empty(Directory.GetDirectories(at.Root));

        at.Host.Hold = true;
        at.Start(Command, again: true);
        await at.Host.Begun.Task.WaitAsync(TestTimeouts.Hang);
        await at.Runs.Tidy(at.Repo.Path, "feature");
        Assert.Single(Directory.GetDirectories(at.Root));
        await at.Runs.StopAsync(at.Repo.Path, "feature");
        await at.Runs.LoopForTest(at.Repo.Path, "feature").WaitAsync(TestTimeouts.Hang);
        await at.Runs.Tidy(at.Repo.Path, "feature");
        Assert.Empty(Directory.GetDirectories(at.Root));
    }

    [SkippableFact]
    public async Task WhatADaemonBeforeLeft_Goes_AndTheOwnFoldersStay()
    {
        using var at = new Place();
        await at.Run(Command);
        var own = at.Root;
        Directory.CreateDirectory(Path.Combine(at.Beside, "before", "files"));

        at.Runs.ClearLeftovers();

        Assert.Equal([own], Directory.GetDirectories(at.Beside));
    }

    /// <summary>A branch with three commits, a draft that has them in another order, and a host that only says how commands end.</summary>
    private sealed class Place : IDisposable
    {
        public Place(long free = long.MaxValue)
        {
            Repo = new ScratchRepo("history-runs");
            foreach (var name in new[] { "a", "b", "c" }) Repo.Commit(name, (name + ".txt", name + "\n"));
            Runs = new HistoryTestRuns(Beside, Host, Time, _ => free);
        }

        public ScratchRepo Repo { get; }
        public FakeHost Host { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public HistoryTestRuns Runs { get; }
        public string[] Trees { get; private set; } = [];
        public string Beside => Repo.Beside("runs");
        /// <summary>The daemon's own folder in there, with one for each run.</summary>
        public string Root => Directory.GetDirectories(Beside).Single();

        public bool Start(HistoryTestCommand command, bool again = false) => Runs.Start(Repo.Path, "feature", new("base", 2), command, again, async (folder, ct) =>
        {
            var h = Repo.Git("rev-list", "--reverse", "main..feature").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var plan = HistoryPlan.Unedited(h) with { Steps = [[h[1]], [h[0]], [h[2]]] };
            IReadOnlyList<HistoryTestCommit>? commits = null;
            await new GitHistoryPreviewService().PreviewAsync(Repo.Path, "main", _ => new HistoryDraft(0, 1, [new HistoryVersion("Plan", plan)]),
                async (_, result) => commits = await folder.PrepareAsync(Repo.Path, result, ct), ct);
            Trees = [.. commits!.Select(c => c.Tree)];
            return commits;
        });

        public async Task<HistoryTestRun> Run(HistoryTestCommand command, bool again = false)
        {
            Assert.True(Start(command, again));
            await Runs.LoopForTest(Repo.Path, "feature").WaitAsync(TestTimeouts.Hang);
            return Runs.RunOf(Repo.Path, "feature")!;
        }

        public IReadOnlyList<HistoryTestResult> Results(HistoryTestCommand command) => Runs.Results(Repo.Path, command, Trees);

        public void Dispose() => Repo.Dispose();
    }

    private sealed class FakeHost : IHistoryTestHost
    {
        private readonly Dictionary<string, TaskCompletionSource<(int?, string?)>> _running = [];
        public List<string> Started { get; } = [];
        public Func<string, int> Answers { get; set; } = _ => 0;
        public bool Hold { get; set; }
        public string? Refuses { get; set; }
        public TaskCompletionSource Begun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> StartAsync(string command, string folder, string title, CancellationToken ct)
        {
            if (Refuses is not null) throw new InvalidOperationException(Refuses);
            var end = new TaskCompletionSource<(int?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var id = "p" + Started.Count;
            lock (_running) _running[id] = end;
            Started.Add(command);
            if (!Hold) end.SetResult((Answers(string.Join(' ', Directory.GetFiles(folder).Select(Path.GetFileName))), "output"));
            else Begun.TrySetResult();
            return Task.FromResult(id);
        }

        public void EndAll() { lock (_running) foreach (var end in _running.Values) end.TrySetResult((0, "output")); }
        public Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct) { lock (_running) return _running[processId].Task; }
        public Task<bool> StopAsync(string processId) { lock (_running) _running[processId].TrySetResult((143, "ended")); return Task.FromResult(true); }
    }
}
