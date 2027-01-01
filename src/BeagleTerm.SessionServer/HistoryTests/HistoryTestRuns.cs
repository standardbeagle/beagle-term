using BeagleTerm.PowerShell.Git;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.HistoryTests;

/// <summary>Where the tests run: the daemon's own terminals, or a test's fake.</summary>
internal interface IHistoryTestHost
{
    /// <summary>Starts a command line in <paramref name="folder"/>; its process id.</summary>
    Task<string> StartAsync(string command, string folder, string title, CancellationToken ct);
    /// <summary>Completes when it has ended, with the end of its output.</summary>
    Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct);
    /// <summary>Ends it with all it started; false while it is still alive.</summary>
    Task<bool> StopAsync(string processId);
}

/// <summary>What is run on each commit: <paramref name="First"/> once before the first one, to install packages.</summary>
internal sealed record HistoryTestCommand(string Command, string? First = null);

/// <summary>Where a run is. Only <see cref="Done"/> is its end.</summary>
internal enum HistoryTestPhase { Preparing, Running, Stopping, Done }

/// <summary>What the command said about one set of files.</summary>
/// <param name="Outcome">In the shared vocabulary (<see cref="RunOutcome"/>): a command that could not run is no failed test.</param>
internal sealed record HistoryTestResult(string Tree, RunOutcome Outcome, int? ExitCode, string? Tail, DateTimeOffset At, long DurationMs);

/// <summary>A run as the window sees it.</summary>
/// <param name="Tree">The files it is at now; null between two commits and at the end.</param>
/// <param name="Problem">Why it ended before all commits were tested (<see cref="HistoryTestProblem"/>); null when it did not.</param>
/// <param name="Tail">What was said about that: the end of the first command's output, or git's words.</param>
internal sealed record HistoryTestRun(
    HistoryTestCommand Command, HistoryTestPhase Phase, int Total, int Finished, string? Tree, string? ProcessId, string? Problem, string? Tail);

internal static class HistoryTestProblem
{
    public const string CannotPrepare = "cannot-prepare";
    /// <summary>This machine started no command.</summary>
    public const string CannotStart = "cannot-start";
    public const string FirstFailed = "first-failed";
    public const string NoRoom = "no-room";
    public const string Stopped = "stopped";
    /// <summary>The draft or the branch is not as it was on screen any more.</summary>
    public const string Changed = "changed";
}

/// <summary>From the code that prepares a run: <see cref="HistoryTestProblem.Changed"/>.</summary>
internal sealed class HistoryTestChangedException : Exception;

/// <summary>What a run is about. A later version has a higher number.</summary>
internal sealed record HistoryTestDraft(string OntoHash, long Version)
{
    /// <summary>A proposal's: no version of the user's own draft takes commits out of it.</summary>
    public static HistoryTestDraft Nobodys(string ontoHash) => new(ontoHash, long.MaxValue);
}

/// <summary>
/// Runs a command on every commit of a draft, one after the other, and keeps what it said.
///
/// <para>
/// One run per worktree and branch at a time: they share a folder, so that packages and build output are there for the next
/// one. A result is kept for the files and the command, not for the commit: reordering the draft or a new message
/// keeps every result that is still true.
/// </para>
/// <para>
/// In memory, and gone with the daemon, like the folders (<see cref="ClearLeftovers"/>).
/// </para>
/// </summary>
internal sealed class HistoryTestRuns(string place, IHistoryTestHost host, TimeProvider? time = null, Func<string, long?>? freeBytes = null)
{
    internal const int MaxResults = 2000;
    internal const long MinFreeBytes = 1024L * 1024 * 1024;
    /// <summary>A folder nobody has tested in for this long goes.</summary>
    internal static readonly TimeSpan KeepFolder = TimeSpan.FromDays(1);

    /// <summary>This daemon's own, so what is found beside it is from one before.</summary>
    private readonly string _root = Path.Combine(place, ShortName());
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<string, long?> _free = freeBytes ?? DiskSpaceGuard.QueryFreeBytes;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Cwd, string Branch), Work> _runs = [];
    private readonly Dictionary<(string Cwd, HistoryTestCommand Command, string Tree), HistoryTestResult> _results = [];
    private readonly Queue<(string, HistoryTestCommand, string)> _order = new();

    /// <summary>Everything below is read and written under the gate, apart from the task.</summary>
    private sealed class Work
    {
        public required HistoryTestRun Run { get; set; }
        public required string Folder { get; init; }
        public required CancellationTokenSource Stop { get; init; }
        public required HistoryTestDraft Draft { get; set; }
        public IReadOnlySet<string>? Wanted { get; set; }
        public DateTimeOffset Ended { get; set; }
        public Task Loop { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// Starts a run, or returns false when there is one. <paramref name="prepare"/> makes the commits in the folder it is
    /// given, oldest first; null when it could not. Files that passed or failed already are left out unless
    /// <paramref name="again"/>.
    /// </summary>
    public bool Start(string cwd, string? branch, HistoryTestDraft draft, HistoryTestCommand command, bool again,
        Func<GitHistoryTestFolder, CancellationToken, Task<IReadOnlyList<HistoryTestCommit>?>> prepare)
    {
        lock (_gate)
        {
            var key = (cwd, branch ?? "");
            if (_runs.TryGetValue(key, out var before) && before.Run.Phase != HistoryTestPhase.Done) return false;
            var work = new Work
            {
                Run = new(command, HistoryTestPhase.Preparing, 0, 0, null, null, null, null),
                Draft = draft,
                Folder = before?.Folder ?? Path.Combine(_root, ShortName()),
                Stop = new CancellationTokenSource(),
            };
            _runs[key] = work;
            work.Loop = Task.Run(() => RunAsync(cwd, work, again, prepare));
            return true;
        }
    }

    public HistoryTestRun? RunOf(string cwd, string? branch)
    {
        lock (_gate) return _runs.TryGetValue((cwd, branch ?? ""), out var work) ? work.Run : null;
    }

    /// <summary>The runs that go on in this worktree for other branches: it may have been switched since.</summary>
    public IReadOnlyList<(string Branch, HistoryTestCommand Command)> Others(string cwd, string? branch)
    {
        lock (_gate) return [.. _runs.Where(r => r.Key.Cwd == cwd && r.Key.Branch != (branch ?? "") && r.Value.Run.Phase != HistoryTestPhase.Done)
            .Select(r => (r.Key.Branch, r.Value.Run.Command))];
    }

    public IReadOnlyList<HistoryTestResult> Results(string cwd, HistoryTestCommand command, IEnumerable<string> trees)
    {
        lock (_gate) return [.. trees.Distinct(StringComparer.Ordinal).Select(t => _results.GetValueOrDefault((cwd, command, t))).OfType<HistoryTestResult>()];
    }

    /// <summary>
    /// The draft has these files now: a run leaves out the commits that are no longer in it. Not for a look at another base, nor for
    /// one at an older version that took longer.
    /// </summary>
    public void Wants(string cwd, string? branch, HistoryTestDraft draft, IEnumerable<string> trees)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue((cwd, branch ?? ""), out var work) || work.Draft.OntoHash != draft.OntoHash || work.Draft.Version > draft.Version) return;
            (work.Draft, work.Wanted) = (draft, trees.ToHashSet(StringComparer.Ordinal));
        }
    }

    /// <summary>Stops the run and waits until its command has ended, or for as long as the host waits. False without a run.</summary>
    public async Task<bool> StopAsync(string cwd, string? branch)
    {
        Work? work;
        string? process;
        lock (_gate)
        {
            if (!_runs.TryGetValue((cwd, branch ?? ""), out work) || work.Run.Phase == HistoryTestPhase.Done) return false;
            work.Run = work.Run with { Phase = HistoryTestPhase.Stopping };
            process = work.Run.ProcessId;
        }
        // Before the process: the loop then starts no other one when this one ends.
        await work.Stop.CancelAsync().ConfigureAwait(false);
        if (process is not null) await host.StopAsync(process).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Removes folders without a run: this branch's when its draft is over, and any that is old. Nobody has to wait for the
    /// files to go, and there can be very many.
    /// </summary>
    public Task Tidy(string? cwd = null, string? branch = null)
    {
        List<string> folders = [];
        lock (_gate)
        {
            foreach (var (key, work) in _runs.ToList())
            {
                if (work.Run.Phase != HistoryTestPhase.Done) continue;
                if (key != (cwd, branch ?? "") && _time.GetUtcNow() - work.Ended < KeepFolder) continue;
                _runs.Remove(key);
                folders.Add(work.Folder);
            }
        }
        return folders.Count == 0 ? Task.CompletedTask : Task.Run(() => folders.ForEach(Delete));
    }

    /// <summary>Removes what a daemon before this one left.</summary>
    public void ClearLeftovers()
    {
        if (!Directory.Exists(place)) return;
        foreach (var folder in Directory.GetDirectories(place)) if (folder != _root) Delete(folder);
    }

    /// <summary>Test seam: ends with the run.</summary>
    internal Task LoopForTest(string cwd, string? branch)
    {
        lock (_gate) return _runs[(cwd, branch ?? "")].Loop;
    }

    private async Task RunAsync(string cwd, Work work, bool again,
        Func<GitHistoryTestFolder, CancellationToken, Task<IReadOnlyList<HistoryTestCommit>?>> prepare)
    {
        var (problem, tail, stop) = ((string?)null, (string?)null, work.Stop.Token);
        try
        {
            (problem, tail) = await TestAllAsync(cwd, work, again, prepare, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { problem = HistoryTestProblem.Stopped; }
        catch (HistoryTestChangedException) { problem = HistoryTestProblem.Changed; }
        catch (NotStartedException ex) { (problem, tail) = (HistoryTestProblem.CannotStart, ex.Message); }
        catch (Exception ex)
        {
            ServerLog.Log($"history tests: a run ended ({ex.GetType().Name}: {ex.Message})");
            problem = HistoryTestProblem.CannotPrepare;
        }
        lock (_gate)
        {
            work.Ended = _time.GetUtcNow();
            work.Run = work.Run with { Phase = HistoryTestPhase.Done, Tree = null, ProcessId = null, Problem = problem, Tail = tail };
        }
    }

    private async Task<(string? Problem, string? Tail)> TestAllAsync(string cwd, Work work, bool again,
        Func<GitHistoryTestFolder, CancellationToken, Task<IReadOnlyList<HistoryTestCommit>?>> prepare, CancellationToken stop)
    {
        var command = work.Run.Command;
        if (_free(work.Folder) < MinFreeBytes) return (HistoryTestProblem.NoRoom, null);
        var folder = new GitHistoryTestFolder(work.Folder);
        if (await prepare(folder, stop).ConfigureAwait(false) is not { } commits) return (HistoryTestProblem.CannotPrepare, null);

        List<HistoryTestCommit> todo;
        lock (_gate)
        {
            todo = [.. commits.DistinctBy(c => c.Tree).Where(c => again || !IsKnown(_results.GetValueOrDefault((cwd, command, c.Tree))))];
            if (work.Run.Phase == HistoryTestPhase.Preparing) work.Run = work.Run with { Phase = HistoryTestPhase.Running, Total = todo.Count };
        }
        var first = command.First;
        foreach (var commit in todo)
        {
            stop.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (work.Wanted?.Contains(commit.Tree) == false)
                {
                    work.Run = work.Run with { Total = work.Run.Total - 1 };
                    continue;
                }
                work.Run = work.Run with { Tree = commit.Tree };
            }
            if (_free(work.Folder) < MinFreeBytes) return (HistoryTestProblem.NoRoom, null);
            if (await folder.CheckOutAsync(commit, stop).ConfigureAwait(false) is { } said) return (HistoryTestProblem.CannotPrepare, said);
            if (first is not null)
            {
                var ready = await RunOneAsync(work, first, folder.Files, "Before the tests", stop).ConfigureAwait(false);
                if (ready.Outcome.Outcome != RunOutcome.Passed) return (HistoryTestProblem.FirstFailed, ready.Tail);
                first = null;
                // It can have changed files of the commit, such as a lock file.
                if (await folder.CheckOutAsync(commit, stop).ConfigureAwait(false) is { } saidThen) return (HistoryTestProblem.CannotPrepare, saidThen);
            }
            var began = _time.GetTimestamp();
            var (outcome, exit, tail) = await RunOneAsync(work, command.Command, folder.Files, "Test: " + commit.Subject, stop).ConfigureAwait(false);
            lock (_gate)
            {
                Keep((cwd, command, commit.Tree), new(commit.Tree, outcome, exit, tail, _time.GetUtcNow(), (long)_time.GetElapsedTime(began).TotalMilliseconds));
                work.Run = work.Run with { Finished = work.Run.Finished + 1, Tree = null };
            }
        }
        return (null, null);
    }

    /// <summary>Runs one command to its end. Throws when the run was stopped: what a stopped command said is no result.</summary>
    private async Task<(RunOutcome Outcome, int? Exit, string? Tail)> RunOneAsync(
        Work work, string line, string folder, string title, CancellationToken stop)
    {
        string process;
        try { process = await host.StartAsync(line, folder, title, stop).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nor would the next one start: the machine is full, or this server is about to end.
            throw new NotStartedException(ex.Message);
        }
        bool late;
        lock (_gate)
        {
            work.Run = work.Run with { ProcessId = process };
            late = work.Run.Phase == HistoryTestPhase.Stopping;
        }
        // Stop came while it was starting, and had no process to end.
        if (late) await host.StopAsync(process).ConfigureAwait(false);
        // Also after Stop: the folder is in use until the command has really ended.
        var (exit, tail) = await host.WaitForExitAsync(process, CancellationToken.None).ConfigureAwait(false);
        lock (_gate) work.Run = work.Run with { ProcessId = null };
        stop.ThrowIfCancellationRequested();
        return (OutcomeOf(exit, line), exit, tail);
    }

    /// <summary>
    /// What an exit says about the commit. 126 and 127 are what a shell ends with when it could not run the command, and a
    /// command can end with them too: neither says that the commit fails, so it is tested again when asked.
    /// </summary>
    private static RunOutcome OutcomeOf(int? exit, string line) =>
        exit is 126 or 127 ? new(RunOutcome.Unknown, RunOutcome.NoTestSeen) : RunOutcome.FromExit(exit, line);

    private void Keep((string, HistoryTestCommand, string) key, HistoryTestResult result)
    {
        if (!_results.ContainsKey(key)) _order.Enqueue(key);
        _results[key] = result;
        while (_order.Count > MaxResults) _results.Remove(_order.Dequeue());
    }

    private sealed class NotStartedException(string message) : Exception(message);

    /// <summary>A command that could not run said nothing about the files: it is worth another try.</summary>
    internal static bool IsKnown(HistoryTestResult? result) => result?.Outcome.Outcome is RunOutcome.Passed or RunOutcome.FailedVerdict;

    /// <summary>Short, because Windows programs often take no path of over 260 characters.</summary>
    private static string ShortName() => Guid.NewGuid().ToString("N")[..8];

    private static void Delete(string folder)
    {
        try { GitHistoryTestFolder.Delete(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"history tests: a folder stays until the next start ({ex.GetType().Name}: {ex.Message})");
        }
    }
}
