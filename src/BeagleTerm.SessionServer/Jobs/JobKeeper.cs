using System.Collections.Concurrent;
using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>
/// Sees to it that nothing a job wrote is left without a use (docs/features/job-endings.md). Each job gets its own temporary folder; when it
/// has ended, in whatever way, the handler of that <see cref="JobEnding"/> keeps what is worth it with the job's result and removes the
/// rest. The server does it, since a job that was killed can't; what is open is on disk, so the next server goes on with it.
/// </summary>
internal sealed class JobKeeper(JobStore store, LifetimeStore lifetimes, TimeProvider? time = null)
{
    /// <summary>How long it waits before each try of a handler: what still holds a file has often gone a moment later.</summary>
    internal static readonly IReadOnlyList<TimeSpan> Tries = [TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    /// <summary>Results beyond these go, the oldest first.</summary>
    internal const int MostResults = 200;
    internal const long MostBytes = 500L * 1024 * 1024;
    /// <summary>With less room than this on its disk, a job that failed did so for want of it.</summary>
    internal const long NoRoom = 1024 * 1024;
    /// <summary>A .NET program puts sockets in its temporary folder, and the path of one may have 104 characters on a Mac.</summary>
    private const int LongestTemporary = 40;
    private const string FolderPrefix = "bj-";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, JobRecord> _jobs = new(store.List().ToDictionary(j => j.ProcessId), StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task>> _handling = new(StringComparer.Ordinal);

    public JobHandlers Handlers { get; init; } = JobHandlers.Default;
    public string Temporary { get; init; } = ShortTemporary();
    /// <summary>The free bytes of the disk a folder is on; null when that can't be told.</summary>
    public Func<string, long?> FreeBytes { get; set; } = DiskFree;
    /// <summary>What tman has on record of how the run with this label ended; null when it says nothing.</summary>
    public Func<string, CancellationToken, Task<RunOutcome?>> TmanOutcome { get; set; } = static (_, _) => Task.FromResult<RunOutcome?>(null);
    /// <summary>The server is on its way out and takes its programs with it: what becomes of them is the next one's to find out.</summary>
    public Func<bool> ServerStopping { get; init; } = static () => false;

    /// <summary>A handler failed for good, with what is left (<see cref="JobRecord.Problem"/>), or that is gone after all (null).</summary>
    public Action<JobRecord, string?> Left { get; init; } = static (_, _) => { };

    /// <summary>Called before each step of a handler, so a test can make it fail.</summary>
    internal Action<JobRecord>? BeforeTry { get; set; }

    /// <summary>Test seam: a handler is tried again at once.</summary>
    internal bool Hurry { get; set; }

    private static string ShortTemporary()
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        return folder.Length > LongestTemporary && !OperatingSystem.IsWindows() && Directory.Exists("/tmp") ? "/tmp" : folder;
    }

    private static long? DiskFree(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Puts a job on record that is about to start, and makes its folder. When this throws, it must not start.</summary>
    /// <exception cref="IOException"/>
    /// <param name="tmanRun">The label of the tman run it is in, which knows more of its end than its exit code says.</param>
    public JobRecord Open(string processId, string name, string cwd, JobDeclaration output, string? tmanRun = null)
    {
        string folder;
        do folder = Path.Combine(Temporary, FolderPrefix + Guid.NewGuid().ToString("N")[..8]);
        while (Path.Exists(folder));
        var job = new JobRecord(processId, name, cwd, folder, _time.GetUtcNow(), ProcessIdentity.This) { Output = output, TmanRun = tmanRun };
        try
        {
            store.Write(job);
            lifetimes.Write(Thing.Folder(folder), LifetimeOwner.Terminal(processId), LifetimeEnd.Outlives("the handler of its job's ending removes it"));
            JobStore.MakeFolder(folder);
        }
        catch
        {
            Discard(job);
            throw;
        }
        return _jobs[processId] = job;
    }

    /// <summary>Its program was not started, so there is no job.</summary>
    public void NotStarted(string processId)
    {
        if (_jobs.TryGetValue(processId, out var job) && job.Phase == JobPhase.Running) Discard(job);
    }

    private void Discard(JobRecord job)
    {
        _jobs.TryRemove(job.ProcessId, out _);
        if (TempFolder.Delete(job.Folder)) lifetimes.Forget(Thing.Folder(job.Folder));
        store.Remove(job.ProcessId);
    }

    /// <summary>A job of the server before this one still runs, and is this one's now.</summary>
    public void TakeOver(JobRecord job) => TrySave(job with { By = ProcessIdentity.This });

    /// <summary>What the disk does not take stays true in memory.</summary>
    private JobRecord TrySave(JobRecord job)
    {
        try { return Save(job); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"jobs: the record of {job.ProcessId} could not be written ({ex.GetType().Name})", "jobs");
            return job;
        }
    }

    private JobRecord Save(JobRecord job)
    {
        _jobs[job.ProcessId] = job;
        store.Write(job);
        return job;
    }

    /// <summary>The job of a process; also one the server before this one wrote down after this one had started.</summary>
    public JobRecord? Find(string processId)
    {
        if (_jobs.TryGetValue(processId, out var known)) return known;
        return store.Read(processId) is { } read ? _jobs.GetOrAdd(processId, read) : null;
    }

    public string KeptOf(JobRecord job) => store.KeptOf(job.ProcessId);

    /// <summary>The newest first.</summary>
    public IReadOnlyList<JobRecord> All => [.. _jobs.Values.OrderByDescending(j => j.EndedAt ?? j.StartedAt)];

    /// <summary>Those that ended badly and that nobody has marked as repaired, and those whose handler failed.</summary>
    public IReadOnlyList<JobRecord> Unrepaired => [.. All.Where(j => j.Phase == JobPhase.Stuck || (j.Phase == JobPhase.Settled && Handlers.For(j.Ending!.Value).ForRepair))];

    /// <summary>Those on disk whose end somebody still has to see to, whoever began them.</summary>
    public IReadOnlyList<JobRecord> Unfinished()
    {
        foreach (var job in store.List()) _jobs.TryAdd(job.ProcessId, job);
        return [.. _jobs.Values.Where(j => j.Open && j.By != ProcessIdentity.This)];
    }

    /// <summary>
    /// The operation is over: its handler begins. Returns at once; the task ends with the handler. One whose record was only dropped may
    /// still run, and one that goes with this server may run again: both are left to the next server.
    /// </summary>
    public Task Ended(OperationStore.Operation operation)
    {
        if (!operation.IsDone || operation.State == OperationStore.States.Lost || Find(operation.ResourceId) is not { } job) return Task.CompletedTask;
        if (operation.State != OperationStore.States.Cancelled && ServerStopping()) return Task.CompletedTask;
        return Handle(job, j => j with
        {
            Outcome = operation.Outcome, State = operation.State, ExitCode = operation.ExitCode, Cut = operation.Cut, EndedAt = _time.GetUtcNow(),
        }, operation.Tail);
    }

    /// <summary>It is about to run again under another id. Returns once nothing of this run is left to get in the way of that one.</summary>
    public Task TakenBackAsync(string processId) => Find(processId) is { } job
        ? Handle(job, j => j with { Outcome = new RunOutcome(RunOutcome.Cancelled, "runs-again", RunOutcome.ByRelocated), EndedAt = _time.GetUtcNow() }, null)
        : Task.CompletedTask;

    /// <summary>Goes on with a handler that the server before this one had begun.</summary>
    public Task GoOn(JobRecord job) => Handle(job, static j => j, null);

    private Task Handle(JobRecord job, Func<JobRecord, JobRecord> ended, string? screen)
    {
        if (!job.Open) return Task.CompletedTask;
        // Seen by whoever asks for it from here on, before it is on disk.
        if (job.Phase == JobPhase.Running) _jobs.TryUpdate(job.ProcessId, ended(job).To(JobPhase.Ending), job);
        var work = new Lazy<Task>(() => Task.Run(() => HandleAsync(job.ProcessId, screen)));
        var begun = _handling.GetOrAdd(job.ProcessId, work);
        return begun.Value;
    }

    private async Task HandleAsync(string processId, string? screen)
    {
        try
        {
            var job = _jobs[processId];
            job = job.Ending is null ? await DecideAsync(job, screen).ConfigureAwait(false) : job;
            var output = new JobOutput(job, store.KeptOf(processId), Temporary);
            while (job.Phase == JobPhase.Ending)
            {
                await Task.Delay(Hurry ? TimeSpan.Zero : Tries[job.Tries], _time).ConfigureAwait(false);
                job = TryOnce(job, output, screen);
            }
            KeepWithin();
        }
        catch (Exception ex)
        {
            // The record stays as it is, and the next server goes on from there.
            ServerLog.Log($"jobs: the ending of {processId} could not be handled: {ex.GetType().Name}: {ex.Message}", "jobs");
        }
        finally { _handling.TryRemove(processId, out _); }
    }

    private async Task<JobRecord> DecideAsync(JobRecord job, string? screen)
    {
        var outcome = job.Outcome!;
        if (job.TmanRun is { } label && outcome.Outcome is not (RunOutcome.Passed or RunOutcome.Cancelled)
            && await TmanOutcome(label, CancellationToken.None).ConfigureAwait(false) is { } proven) outcome = proven;
        var full = FreeBytes(job.Folder) < NoRoom || FreeBytes(job.Cwd) < NoRoom;
        job = job with { Outcome = outcome, Ending = JobEndings.Of(outcome, full) };
        // Before its ending is on record: a server that goes on with the handler has no screen of it. A full disk may take it later.
        try { new JobOutput(job, store.KeptOf(job.ProcessId), Temporary).KeepScreen(Handlers.For(job.Ending.Value), screen); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return TrySave(job);
    }

    private JobRecord TryOnce(JobRecord job, JobOutput output, string? screen)
    {
        var handler = Handlers.For(job.Ending!.Value);
        try
        {
            BeforeTry?.Invoke(job);
            var (kept, leftOut) = output.Settle(handler, screen);
            lifetimes.Forget(Thing.Folder(job.Folder));
            var done = job.To(JobPhase.Settled) with { Kept = kept, LeftOut = Math.Max(leftOut, job.LeftOut), Problem = null };
            if (handler.ForRepair || kept.Count > 0) return Save(done);
            _jobs.TryRemove(job.ProcessId, out _);
            store.Remove(job.ProcessId);
            return done;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var problem = ex is JobOutputException ? ex.Message : $"the disk does not take it ({ex.GetType().Name})";
            var failed = job with { Tries = job.Tries + 1, Problem = problem };
            failed = failed.To(failed.Tries < Tries.Count ? JobPhase.Ending : JobPhase.Stuck);
            ServerLog.Log($"jobs: what {job.ProcessId} ({job.Name}, {JobEndings.Wire(job.Ending!.Value)}) left could not be cleared, try {failed.Tries} of {Tries.Count}: {problem}", "jobs");
            failed = TrySave(failed);
            if (failed.Phase == JobPhase.Stuck) Left(failed, problem);
            return failed;
        }
    }

    /// <summary>
    /// Somebody has repaired what made it fail, or needs its output no more: it goes, and so does what its handler could not remove.
    /// </summary>
    /// <returns>Null when there is no such job; false when it has not ended, or something of it is left (<see cref="JobRecord.Problem"/>).</returns>
    public async Task<bool?> RepairedAsync(string processId)
    {
        if (Find(processId) is null) return null;
        if (_handling.TryGetValue(processId, out var handling)) await handling.Value.ConfigureAwait(false);
        if (!_jobs.TryGetValue(processId, out var job)) return true;
        if (job.Open) return false;
        if (job.Phase == JobPhase.Stuck)
        {
            try { new JobOutput(job, store.KeptOf(processId), Temporary).RemoveRest(); }
            catch (JobOutputException ex)
            {
                _jobs[processId] = job with { Problem = ex.Message };
                return false;
            }
            lifetimes.Forget(Thing.Folder(job.Folder));
            Left(job, null);
        }
        if (!store.Remove(processId)) return false;
        _jobs.TryRemove(processId, out _);
        return true;
    }

    /// <summary>The oldest results make room for the new ones. One whose handler failed stays: it says what is left.</summary>
    private void KeepWithin()
    {
        var (count, bytes) = (0, 0L);
        foreach (var job in All.Where(j => j.Phase == JobPhase.Settled))
        {
            (count, bytes) = (count + 1, bytes + job.KeptBytes);
            if (count <= MostResults && bytes <= MostBytes) continue;
            if (!store.Remove(job.ProcessId)) continue;
            _jobs.TryRemove(job.ProcessId, out _);
            ServerLog.Log($"jobs: the result of {job.ProcessId} ({job.Name}) was removed to make room for newer ones", "jobs");
        }
    }
}
