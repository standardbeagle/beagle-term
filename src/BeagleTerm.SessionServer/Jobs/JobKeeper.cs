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
    /// <summary>What a start waits at most for an earlier job that still clears the same paths away.</summary>
    internal static readonly TimeSpan LongestClearing = TimeSpan.FromMinutes(1);
    /// <summary>A .NET program puts sockets in its temporary folder, and the path of one may have 104 characters on a Mac.</summary>
    private const int LongestTemporary = 40;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, JobRecord> _jobs = new(store.List().ToDictionary(j => j.ProcessId), StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task>> _handling = new(StringComparer.Ordinal);
    /// <summary>Held while two that start are compared with what the others remove.</summary>
    private readonly object _opening = new();
    /// <summary>Held while the record of a job is written or removed, one for several jobs: never while only the memory changes.</summary>
    private readonly object[] _writing = [.. Enumerable.Range(0, 16).Select(_ => new object())];
    private object WritingOf(string processId) => _writing[(uint)processId.GetHashCode() % (uint)_writing.Length];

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
    /// <exception cref="JobOutputException">What it is to remove is not its own.</exception>
    /// <exception cref="IOException"/>
    /// <param name="tmanRun">The label of the tman run it is in, which knows more of its end than its exit code says.</param>
    public JobRecord Open(string processId, string name, string cwd, JobDeclaration output, string? tmanRun = null)
    {
        cwd = Path.GetFullPath(cwd);
        string folder;
        do folder = Path.Combine(Temporary, JobRecord.NewFolderName());
        while (Path.Exists(folder));
        var job = new JobRecord(processId, name, cwd, folder, _time.GetUtcNow(), ProcessIdentity.This) { Output = output, TmanRun = tmanRun };
        if (!job.AddsUp) throw new JobOutputException("it can't be put on record where it starts"); // nobody could read it back
        lock (_opening)
        {
            // Looked at when it was asked for too, but it may have waited long for its turn since.
            if (output.Remove.FirstOrDefault(Path.Exists) is { } there) throw new JobOutputException(JobDeclaration.ThereAlready(there));
            if (_jobs.Values.Any(j => Claims(j, output) && Find(j.ProcessId) is { } now && Claims(now, output)))
                throw new JobOutputException("remove: another command that has not ended, or left something, removes the same path");
            _jobs[processId] = job;
        }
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
        return job;
    }

    /// <summary>
    /// Whoever started a command hears of its end before its handler is done, and may start the same one at once: waits for what still
    /// clears the same paths away, for a while.
    /// </summary>
    public async Task HandledAsync(JobDeclaration output, CancellationToken ct)
    {
        var clearing = _jobs.Values.Where(j => j.Phase == JobPhase.Ending && j.Output.Overlaps(output))
            .Select(j => _handling.GetValueOrDefault(j.ProcessId)?.Value).OfType<Task>().ToList();
        if (clearing.Count == 0) return;
        try { await Task.WhenAll(clearing).WaitAsync(LongestClearing, _time, ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    /// <summary>
    /// Nobody can tell whether its program was started. Its folder stays for the next server to find it, or not. What it was to remove
    /// elsewhere may never have been made, so it lays no claim to that: a later run may make it.
    /// </summary>
    public void Unsure(string processId)
    {
        while (_jobs.TryGetValue(processId, out var now) && now.Phase == JobPhase.Running)
        {
            if (!_jobs.TryUpdate(processId, now with { Output = now.Output with { Remove = [] } }, now)) continue;
            TryPersist(processId);
            return;
        }
    }

    private static bool Claims(JobRecord job, JobDeclaration output) => (job.Open || job.Phase == JobPhase.Stuck) && job.Output.Overlaps(output);

    /// <summary>Its program was not started, so there is no job.</summary>
    public void NotStarted(string processId)
    {
        if (_jobs.TryGetValue(processId, out var job) && job.Phase == JobPhase.Running) Discard(job);
    }

    private void Discard(JobRecord job)
    {
        if (TempFolder.Delete(job.Folder)) lifetimes.Forget(Thing.Folder(job.Folder));
        if (!Drop(job.ProcessId)) _jobs.TryRemove(job.ProcessId, out _);
    }

    /// <summary>A job of the server before this one still runs, and is this one's now.</summary>
    public void TakeOver(JobRecord job)
    {
        while (_jobs.TryGetValue(job.ProcessId, out var now) && now.Phase == JobPhase.Running)
        {
            if (!_jobs.TryUpdate(job.ProcessId, now with { By = ProcessIdentity.This, TmanRun = job.TmanRun }, now)) continue;
            TryPersist(job.ProcessId);
            return;
        }
    }

    /// <summary>What the disk does not take stays true in memory.</summary>
    private void TryPersist(string processId)
    {
        try { Persist(processId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"jobs: the record of {processId} could not be written ({ex.GetType().Name})", "jobs");
        }
    }

    /// <summary>Writes what is true now, not what the caller saw: whoever writes last leaves the newest.</summary>
    private void Persist(string processId)
    {
        lock (WritingOf(processId))
            if (_jobs.TryGetValue(processId, out var now)) store.Write(now);
    }

    private JobRecord TrySave(JobRecord job)
    {
        _jobs[job.ProcessId] = job;
        TryPersist(job.ProcessId);
        return job;
    }

    private JobRecord Save(JobRecord job)
    {
        _jobs[job.ProcessId] = job;
        Persist(job.ProcessId);
        return job;
    }

    private bool Drop(string processId)
    {
        lock (WritingOf(processId))
        {
            if (!store.Remove(processId)) return false;
            _jobs.TryRemove(processId, out _);
            return true;
        }
    }

    /// <summary>
    /// The job of a process, as it is now. While another server has it, the disk says so and not what was read from it once: that one goes
    /// on writing, also after this one has started.
    /// </summary>
    public JobRecord? Find(string processId)
    {
        while (true)
        {
            var known = _jobs.GetValueOrDefault(processId);
            if (known is not null && !IsAnothers(known)) return known;
            if (!store.TryRead(processId, out var read)) return known; // could not be read is not gone
            if (known is null) return read is null ? null : _jobs.GetOrAdd(processId, read);
            if (read is null ? _jobs.TryRemove(new(processId, known)) : _jobs.TryUpdate(processId, read, known)) return read;
        }
    }

    private static bool IsAnothers(JobRecord job) => job.Open && job.By != ProcessIdentity.This;

    public string KeptOf(JobRecord job) => store.KeptOf(job.ProcessId);

    /// <summary>The newest first.</summary>
    public IReadOnlyList<JobRecord> All => [.. _jobs.Values.OrderByDescending(j => j.EndedAt ?? j.StartedAt)];

    /// <summary>Those that ended badly and that nobody has marked as repaired, and those whose handler failed.</summary>
    public IReadOnlyList<JobRecord> Unrepaired => [.. All.Where(j => j.Phase == JobPhase.Stuck || (j.Phase == JobPhase.Settled && Handlers.For(j.Ending!.Value).ForRepair))];

    /// <summary>Those on disk whose end somebody still has to see to, whoever began them.</summary>
    /// <param name="all">False when the disk did not answer for some: there may be more.</param>
    public IReadOnlyList<JobRecord> Unfinished(out bool all)
    {
        foreach (var job in store.List(out all)) _jobs.TryAdd(job.ProcessId, job);
        return [.. _jobs.Values.Where(IsAnothers).Select(j => Find(j.ProcessId)).OfType<JobRecord>().Where(IsAnothers)];
    }

    /// <summary>
    /// The operation is over: its handler begins. Returns at once; the task ends with the handler. One whose record was only dropped may
    /// still run, and one that goes with this server may run again: both are left to the next server.
    /// </summary>
    /// <param name="gone">It is known not to run any more, whatever the operation says of that.</param>
    public Task Ended(OperationStore.Operation operation, bool gone = false)
    {
        if (!operation.IsDone || operation.State == OperationStore.States.Lost ) return Task.CompletedTask;
        if (!gone && operation.Cut is { MayStillRun: true }) return Task.CompletedTask;
        if (operation.State != OperationStore.States.Cancelled && ServerStopping()) return Task.CompletedTask;
        return Handle(operation.ResourceId, j => j with
        {
            Outcome = operation.Outcome, State = operation.State, ExitCode = operation.ExitCode, Cut = operation.Cut, EndedAt = _time.GetUtcNow(),
        }, operation.Tail);
    }

    /// <summary>It is about to run again under another id. Returns once nothing of this run is left to get in the way of that one.</summary>
    public Task TakenBackAsync(string processId) =>
        Handle(processId, j => j with { Outcome = new RunOutcome(RunOutcome.Cancelled, "runs-again", RunOutcome.ByRelocated), EndedAt = _time.GetUtcNow() }, null);

    /// <summary>Goes on with a handler that the server before this one had begun.</summary>
    public Task GoOn(JobRecord job) => Handle(job.ProcessId, static j => j, null);

    private Task Handle(string processId, Func<JobRecord, JobRecord> ended, string? screen)
    {
        while (true)
        {
            if (Find(processId) is not { Open: true } job) return Task.CompletedTask;
            // Seen by whoever asks for it from here on, before it is on disk.
            var next = (job.Phase == JobPhase.Running ? ended(job).To(JobPhase.Ending) : job) with { By = ProcessIdentity.This };
            if (_jobs.TryUpdate(processId, next, job)) break;
        }
        var work = new Lazy<Task>(() => Task.Run(() => HandleAsync(processId, screen)));
        return _handling.GetOrAdd(processId, work).Value;
    }

    /// <summary>From here on the handler alone changes the record, until it is settled or stuck.</summary>
    private async Task HandleAsync(string processId, string? screen)
    {
        try
        {
            if (!_jobs.TryGetValue(processId, out var job) || job.Phase != JobPhase.Ending) return;
            job = job.Ending is null ? await DecideAsync(job, screen).ConfigureAwait(false) : job;
            while (job.Phase == JobPhase.Ending)
            {
                await Task.Delay(Hurry ? TimeSpan.Zero : Tries[job.Tries], _time).ConfigureAwait(false);
                job = TryOnce(job, screen);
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

    private async Task<RunOutcome?> AskTmanAsync(string label)
    {
        try { return await TmanOutcome(label, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ServerLog.Log($"jobs: tman did not say how {label} ended: {ex.GetType().Name}: {ex.Message}", "jobs");
            return null;
        }
    }

    /// <summary>
    /// Whether the folder on its record is one that was made for it: right in the temporary directory, or on record as its own where that
    /// directory was another one then. Nothing is listed or removed for a record that says otherwise.
    /// </summary>
    private bool IsItsOwn(JobRecord job) =>
        !Path.Exists(job.Folder) || Path.GetRelativePath(Temporary, Path.GetDirectoryName(job.Folder)!) == "."
        || lifetimes.Get(Thing.Folder(job.Folder))?.Owner == LifetimeOwner.Terminal(job.ProcessId);

    private async Task<JobRecord> DecideAsync(JobRecord job, string? screen)
    {
        var outcome = job.Outcome!;
        if (job.TmanRun is { } label && outcome.Outcome is not (RunOutcome.Passed or RunOutcome.Cancelled)
            && await AskTmanAsync(label).ConfigureAwait(false) is { } proven) outcome = proven;
        var full = FreeBytes(job.Folder) < NoRoom || FreeBytes(job.Cwd) < NoRoom;
        job = job with { Outcome = outcome, Ending = JobEndings.Of(outcome, full) };
        // Before its ending is on record: a server that goes on with the handler has no screen of it. A full disk may take it later.
        try { new JobOutput(job, store.KeptOf(job.ProcessId), Temporary).KeepScreen(Handlers.For(job.Ending.Value), screen); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return TrySave(job);
    }

    private JobRecord TryOnce(JobRecord job, string? screen)
    {
        var output = new JobOutput(job, store.KeptOf(job.ProcessId), Temporary);
        var handler = Handlers.For(job.Ending!.Value);
        try
        {
            BeforeTry?.Invoke(job);
            if (!IsItsOwn(job)) throw new JobOutputException($"'{job.Folder}' is not on record as its folder, so nothing was removed");
            var (kept, leftOut) = output.Settle(handler, screen);
            lifetimes.Forget(Thing.Folder(job.Folder));
            var done = job.To(JobPhase.Settled) with { Kept = kept, LeftOut = Math.Max(leftOut, job.LeftOut), Problem = null };
            if (handler.ForRepair || kept.Count > 0) return Save(done);
            if (!Drop(job.ProcessId)) TrySave(done);
            return done;
        }
        catch (Exception ex) // whatever it is: a job whose handler broke off would be left for good
        {
            var problem = ex switch
            {
                JobOutputException => ex.Message,
                IOException or UnauthorizedAccessException => $"the disk does not take it ({ex.GetType().Name})",
                _ => $"a fault in BeagleTerm ({ex.GetType().Name})",
            };
            var failed = job with { Tries = job.Tries + 1, Problem = problem, Output = job.Output with { Remove = output.ToRemove } };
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
            var output = new JobOutput(job, store.KeptOf(processId), Temporary);
            try { if (IsItsOwn(job)) output.RemoveRest(); }
            catch (JobOutputException ex)
            {
                TrySave(job with { Problem = ex.Message, Output = job.Output with { Remove = output.ToRemove } });
                return false;
            }
            lifetimes.Forget(Thing.Folder(job.Folder));
            Left(job, null);
        }
        return Drop(processId);
    }

    /// <summary>The oldest results make room for the new ones. One whose handler failed stays: it says what is left.</summary>
    private void KeepWithin()
    {
        var (count, bytes) = (0, 0L);
        foreach (var job in All.Where(j => j.Phase == JobPhase.Settled))
        {
            (count, bytes) = (count + 1, bytes + job.KeptBytes);
            if (count <= MostResults && bytes <= MostBytes) continue;
            if (!Drop(job.ProcessId)) continue;
            ServerLog.Log($"jobs: the result of {job.ProcessId} ({job.Name}) was removed to make room for newer ones", "jobs");
        }
    }
}
