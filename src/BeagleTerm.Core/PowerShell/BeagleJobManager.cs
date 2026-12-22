using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Represents a background job that runs in its own runspace
/// </summary>
public sealed class BeagleJob : IDisposable
{
    /// <summary>
    /// Entries retained per stream (output / errors / warnings). A job's queues are drained only
    /// when someone reads it, so a runaway job (<c>while($true){"spam"}</c>, a chatty build, a
    /// tail) would otherwise grow the daemon's heap until it was killed.
    ///
    /// Unlike the PTY and background-output caps — which keep the newest tail — this keeps the
    /// OLDEST entries and drops newer overflow. A job's early output is its diagnostically
    /// valuable part (the failing command, the first error); once a runaway job has emitted a
    /// million lines, line 999,999 says nothing line 1,000 didn't. Keeping the head also means a
    /// job that floods cannot push its own opening output out of view.
    /// </summary>
    public const int MaxRetainedPerStream = 10_000;

    /// <summary>
    /// Estimated bytes retained across all three streams. The entry cap alone bounds the COUNT, and
    /// entries are not alike: ten thousand <c>Get-Content -Raw</c> results are ten thousand files.
    /// Past this an entry is refused and counted as dropped, the same as past the entry cap.
    /// </summary>
    public const long MaxRetainedBytes = 16L * 1024 * 1024;

    /// <summary>Size charged for a retained object whose size cannot be read off it.</summary>
    internal const int NominalObjectBytes = 256;

    // Stop() retries for a pipeline still starting up (see Stop): about 200ms in all.
    private const int StopStartupRetries = 20;
    private static readonly TimeSpan StopStartupRetryDelay = TimeSpan.FromMilliseconds(10);

    private readonly Runspace _runspace;
    private readonly System.Management.Automation.PowerShell _powershell;
    // Set once the runspace and pipeline have been let go (see ReleaseExecution). A finished job
    // keeps only its retained output: a runspace per finished job, held until someone ran
    // Remove-Job, was the largest thing a session accumulated.
    private int _executionReleased;
    private long _retainedBytes;
    private readonly PSDataCollection<PSObject> _sdkOutput = new();
    private readonly EventSubscriptionTracker _subscriptions = new();
    private readonly ConcurrentQueue<object> _output = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    // Entries refused by the cap, not yet reported to a reader. Written from PowerShell stream
    // callbacks (any thread) and read/cleared by Receive.
    private int _droppedCount;
    // Every entry ever refused by the cap. Never reset: a cursor read reports the job's whole
    // loss each time, so the reader replaces its figure instead of adding to it.
    private int _droppedTotal;
    // Entries a consuming read has removed from the head of each stream. A retained entry's
    // absolute position is (consumed + its index in the queue), which is what a cursor names.
    private int _outputConsumed, _errorsConsumed, _warningsConsumed;
    // Serializes readers with each other. Writers only ever append, so they need no lock for a
    // reader's positions to stay valid.
    private readonly object _readLock = new();
    private volatile bool _disposed;

    // Completion is pushed, not polled: the pipeline's own task ends the job (see Start), and
    // whoever ends it first — that task, Stop, or Dispose — wins the single Running -> terminal
    // transition in TryFinish.
    private readonly object _stateLock = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopRequested;
    private readonly Action<BeagleJob>? _onStateChanged;
    private readonly Action<BeagleJob>? _onOutputAvailable;
    // 1 while an output-available notification is scheduled; arrivals inside that window ride it.
    private int _outputSignalPending;

    /// <summary>
    /// How long output arrivals are coalesced into one output-available notification. A job
    /// streaming thousands of lines a second raises a handful of notifications, and a job that
    /// has gone quiet raises none — the manager used to re-announce pending output every second
    /// for as long as nobody consumed it, which a cursor reader never does.
    /// </summary>
    internal static readonly TimeSpan OutputSignalCoalesce = TimeSpan.FromMilliseconds(200);

    public int Id { get; }
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string Name { get; }
    public string Command { get; }
    public DateTime StartTime { get; } = DateTime.UtcNow;
    public DateTime? EndTime { get; private set; }
    public BeagleJobState State { get; private set; } = BeagleJobState.Running;
    public bool HasMoreData => !_output.IsEmpty || !_errors.IsEmpty || !_warnings.IsEmpty;

    /// <summary>The user has seen how it ended (as <see cref="BackgroundProcess.Seen"/>): kept as long as the job is.</summary>
    public bool Seen { get; private set; }

    /// <summary>Records that its end was seen; while it runs there is no end to see.</summary>
    public void MarkSeen()
    {
        if (State != BeagleJobState.Running) Seen = true;
    }

    /// <summary>Completes when the job leaves <see cref="BeagleJobState.Running"/>.</summary>
    public Task Finished => _finished.Task;

    /// <param name="onStateChanged">
    /// Called once, on the job's transition out of Running (never while it is being disposed).
    /// </param>
    /// <param name="onOutputAvailable">
    /// Called after output arrives, coalesced over <see cref="OutputSignalCoalesce"/>.
    /// </param>
    /// <param name="environment">
    /// This job's own environment (a <see cref="SessionEnvironment.Fork"/> of its owner's), or null
    /// for a job that shares the process environment. With one, the job's Env: drive and its native
    /// commands read and write it instead of the process: without that the job ran with none of its
    /// pane's variables, and its writes landed in the environment every session in the daemon shares.
    /// </param>
    public BeagleJob(
        int id, string name, string command, string? workingDirectory,
        Action<BeagleJob>? onStateChanged = null, Action<BeagleJob>? onOutputAvailable = null,
        SessionEnvironment? environment = null)
    {
        Id = id;
        Name = name;
        Command = command;
        _onStateChanged = onStateChanged;
        _onOutputAvailable = onOutputAvailable;

        var iss = InitialSessionState.CreateDefault();
        if (environment is not null)
        {
            iss.Providers.Remove(SessionEnvironmentProvider.ProviderName, null);
            iss.Providers.Add(new SessionStateProviderEntry(
                SessionEnvironmentProvider.ProviderName, typeof(SessionEnvironmentProvider), null));
        }
        _runspace = RunspaceFactory.CreateRunspace(iss);
        _runspace.Open();

        if (environment is not null)
        {
            try
            {
                SessionEnvironmentProvider.Bind(
                    _runspace.SessionStateProxy.Provider.GetOne(SessionEnvironmentProvider.ProviderName),
                    environment);
                SessionEnvironmentCommandBinder.Install(_runspace, environment);
            }
            catch
            {
                // An unbound job would write the shared process environment: refuse to start it.
                try { _runspace.Close(); } catch { /* best effort */ }
                _runspace.Dispose();
                throw;
            }
        }

        try
        {
            // Set working directory if provided
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                using var setLocationPs = System.Management.Automation.PowerShell.Create();
                setLocationPs.Runspace = _runspace;
                setLocationPs.AddCommand("Set-Location").AddParameter("LiteralPath", workingDirectory);
                setLocationPs.Invoke();
            }

            _powershell = System.Management.Automation.PowerShell.Create();
            _powershell.Runspace = _runspace;
        }
        catch
        {
            // The job never existed for anyone to Remove-Job: its open runspace would leak.
            try { _runspace.Close(); } catch { /* best effort */ }
            _runspace.Dispose();
            _sdkOutput.Dispose();
            throw;
        }
    }

    /// <summary>True once the job's runspace and pipeline have been released.</summary>
    internal bool ExecutionReleased => Volatile.Read(ref _executionReleased) == 1;

    /// <summary>Estimated bytes held in the three streams right now.</summary>
    public long RetainedBytes => Interlocked.Read(ref _retainedBytes);

    /// <summary>
    /// What one retained entry is charged against <see cref="MaxRetainedBytes"/>. Must give the
    /// same answer at enqueue and at dequeue, so it reads only immutable shape (a string's length,
    /// an array's length), never contents that could change.
    /// </summary>
    internal static long EstimateBytes(object? item) => item switch
    {
        null => 8,
        string s => 24L + 2L * s.Length,
        byte[] b => 24L + b.LongLength,
        Array a => 24L + 8L * a.LongLength,
        _ => NominalObjectBytes,
    };

    /// <summary>
    /// Enqueues onto a capped stream, counting (not storing) anything past
    /// <see cref="MaxRetainedPerStream"/>. Bounding on the WRITE side is what makes the cap a
    /// memory guarantee: trimming after the fact would still let a burst allocate first.
    /// </summary>
    private void EnqueueCapped<T>(ConcurrentQueue<T> queue, T item)
    {
        // Approximate under concurrent writers — Count and Enqueue are not atomic together — but
        // the only cost of a race is a handful of entries either side of the cap, which is
        // irrelevant to the OOM this prevents.
        if (queue.Count >= MaxRetainedPerStream)
        {
            CountDropped();
            return;
        }

        // Charge first, refund on refusal: concurrent writers can never together exceed the cap.
        var size = EstimateBytes(item);
        if (Interlocked.Add(ref _retainedBytes, size) > MaxRetainedBytes)
        {
            Interlocked.Add(ref _retainedBytes, -size);
            CountDropped();
            return;
        }
        queue.Enqueue(item);
    }

    private void CountDropped()
    {
        Interlocked.Increment(ref _droppedCount);
        Interlocked.Increment(ref _droppedTotal);
    }

    private void Refund(object? item) => Interlocked.Add(ref _retainedBytes, -EstimateBytes(item));

    // Test seams: drive the cap without spinning up a real runspace pipeline per case.
    internal void RecordOutputForTest(object item) => EnqueueCapped(_output, item);
    internal void RecordErrorForTest(string message) => EnqueueCapped(_errors, message);
    internal void RecordWarningForTest(string message) => EnqueueCapped(_warnings, message);

    /// <summary>
    /// Records still held by the SDK's own output / error / warning collections. Zero whenever the
    /// job is idle between writes: every record is moved out as it arrives (see <see cref="Start"/>).
    /// </summary>
    internal int SdkRetainedCount =>
        ExecutionReleased ? _sdkRetainedAtRelease : CountSdkRetained();

    private int CountSdkRetained() =>
        _sdkOutput.Count + _powershell.Streams.Error.Count + _powershell.Streams.Warning.Count;

    // What the SDK collections still held when the pipeline was released, before the final
    // drain — so SdkRetainedCount keeps proving drain-on-arrival rather than reading zero
    // because the collections were disposed.
    private int _sdkRetainedAtRelease;

    private void DrainOutput()
    {
        foreach (var item in _sdkOutput.ReadAll())
            EnqueueCapped(_output, item?.BaseObject ?? item?.ToString() ?? "null");
    }

    private void DrainErrors()
    {
        foreach (var error in _powershell.Streams.Error.ReadAll())
            EnqueueCapped(_errors, error.Exception?.Message ?? error.ToString());
    }

    private void DrainWarnings()
    {
        foreach (var warning in _powershell.Streams.Warning.ReadAll())
            EnqueueCapped(_warnings, warning.Message);
    }

    /// <summary>
    /// Start executing the job asynchronously
    /// </summary>
    public void Start()
    {
        _powershell.AddScript(Command);

        // Each record is DRAINED from the SDK collection as it arrives (ReadAll removes what it
        // returns). Reading by index left every record in the SDK's own list for the life of the
        // job, so the cap on our queues bounded the copy and not the original: a job that never
        // stopped emitting grew the daemon's heap exactly as if there were no cap at all.
        EventHandler<DataAddedEventArgs> onOutput = (_, _) => OnStreamData(DrainOutput);
        EventHandler<DataAddedEventArgs> onError = (_, _) => OnStreamData(DrainErrors);
        EventHandler<DataAddedEventArgs> onWarning = (_, _) => OnStreamData(DrainWarnings);

        _subscriptions.Track(() => _sdkOutput.DataAdded += onOutput, () => _sdkOutput.DataAdded -= onOutput);
        _subscriptions.Track(
            () => _powershell.Streams.Error.DataAdded += onError,
            () => _powershell.Streams.Error.DataAdded -= onError);
        _subscriptions.Track(
            () => _powershell.Streams.Warning.DataAdded += onWarning,
            () => _powershell.Streams.Warning.DataAdded -= onWarning);

        // The pipeline's own task (BeginInvoke/EndInvoke underneath) ends the job. This replaced a
        // 100ms IsCompleted poll per running job: a job now finishes the moment its pipeline does,
        // and a long-running job costs nothing while it runs.
        _powershell.InvokeAsync<PSObject, PSObject>(null, _sdkOutput)
            .ContinueWith(OnPipelineFinished, CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void OnStreamData(Action drain)
    {
        // Once released, ReleaseExecution's own final drain has (or will have) taken everything.
        if (ExecutionReleased) return;
        try { drain(); }
        catch (ObjectDisposedException) { /* released under us: the final drain covered it */ }
        SignalOutput();
    }

    /// <summary>
    /// Lets go of everything a finished job no longer needs — its pipeline and runspace — keeping
    /// only the retained output, so <c>Receive-Job</c> works exactly as before. Runs once, from
    /// whichever comes first: the pipeline's completion, Stop, or Dispose.
    /// </summary>
    private void ReleaseExecution()
    {
        if (Interlocked.Exchange(ref _executionReleased, 1) == 1) return;

        try
        {
            _sdkRetainedAtRelease = CountSdkRetained();
            // Anything a stream raised no DataAdded for (or that raced the flag) is kept, not lost.
            DrainOutput();
            DrainErrors();
            DrainWarnings();
        }
        catch (ObjectDisposedException) { /* best effort */ }

        _subscriptions.Dispose();
        try { _powershell.Dispose(); } catch { /* best effort */ }
        try { _runspace.Close(); } catch { /* best effort */ }
        try { _runspace.Dispose(); } catch { /* best effort */ }
        try { _sdkOutput.Dispose(); } catch { /* best effort */ }
    }

    private void OnPipelineFinished(Task<PSDataCollection<PSObject>> pipeline)
    {
        // Read unconditionally: it marks a faulted pipeline's exception observed even on the
        // stop path, where the fault (PipelineStoppedException) is expected.
        var fault = pipeline.Exception?.InnerException;

        BeagleJobState final;
        if (_stopRequested)
            final = BeagleJobState.Stopped;
        else if (pipeline.IsFaulted)
            final = fault is PipelineStoppedException ? BeagleJobState.Stopped : BeagleJobState.Failed;
        else if (pipeline.IsCanceled)
            final = BeagleJobState.Stopped;
        else
        {
            bool hadErrors;
            try { hadErrors = _powershell.HadErrors; }
            catch (ObjectDisposedException) { hadErrors = false; }
            final = hadErrors ? BeagleJobState.Failed : BeagleJobState.Completed;
        }

        // Released BEFORE the transition is announced: whoever is woken by Finished (WaitJob,
        // the manager's eviction) sees a job that holds nothing but its output.
        ReleaseExecution();
        TryFinish(final);
    }

    /// <summary>
    /// The one Running -> terminal transition. First caller wins; the rest are no-ops, so the
    /// pipeline's completion arriving after a Stop cannot rewrite Stopped as Failed.
    /// </summary>
    private bool TryFinish(BeagleJobState final, bool notify = true)
    {
        lock (_stateLock)
        {
            if (State != BeagleJobState.Running) return false;
            // EndTime before State: a reader that sees the terminal state sees when it ended.
            EndTime = DateTime.UtcNow;
            State = final;
        }
        _finished.TrySetResult();
        if (notify && !_disposed) _onStateChanged?.Invoke(this);
        return true;
    }

    /// <summary>
    /// Schedules one output-available notification unless one is already pending. The pending
    /// flag is cleared BEFORE the callback runs, so output arriving during it schedules the next.
    /// </summary>
    private void SignalOutput()
    {
        if (_onOutputAvailable is null || _disposed) return;
        if (Interlocked.Exchange(ref _outputSignalPending, 1) == 1) return;
        _ = RaiseOutputAvailableAsync();
    }

    private async Task RaiseOutputAvailableAsync()
    {
        await Task.Delay(OutputSignalCoalesce).ConfigureAwait(false);
        Volatile.Write(ref _outputSignalPending, 0);
        if (!_disposed) _onOutputAvailable?.Invoke(this);
    }

    /// <summary>
    /// Stop the running job
    /// </summary>
    public void Stop()
    {
        if (State != BeagleJobState.Running) return;
        _stopRequested = true;
        // Stop() returns once the pipeline has stopped. The pipeline may have finished — and
        // been released — between the state check and here.
        //
        // A Stop() that lands while InvokeAsync is still setting the pipeline up throws a
        // NullReferenceException from inside the SDK (seen ~1 run in 4 under load on a job
        // stopped right after it started). It is retried briefly; if the pipeline still cannot
        // be reached, ReleaseExecution's Runspace.Close below stops it all the same.
        for (var attempt = 0; !ExecutionReleased; attempt++)
        {
            try { _powershell.Stop(); break; }
            catch (ObjectDisposedException) { break; }
            catch (NullReferenceException) when (attempt < StopStartupRetries)
            {
                Thread.Sleep(StopStartupRetryDelay);
            }
            catch (NullReferenceException) { break; }
        }
        ReleaseExecution();
        TryFinish(BeagleJobState.Stopped);
    }

    /// <summary>
    /// Receive output from the job
    /// </summary>
    public JobOutput Receive(bool keep = false)
    {
        var output = new List<object>();
        var errors = new List<string>();
        var warnings = new List<string>();

        int dropped;

        lock (_readLock)
        {
            if (keep)
            {
                // Peek without removing — so the drop tally must survive for the reader that
                // actually consumes, or the loss would be reported to a peeker and then lost.
                output.AddRange(_output.ToArray());
                errors.AddRange(_errors.ToArray());
                warnings.AddRange(_warnings.ToArray());
                dropped = Volatile.Read(ref _droppedCount);
            }
            else
            {
                // Dequeue all
                while (_output.TryDequeue(out var item))
                {
                    output.Add(item);
                    _outputConsumed++;
                    Refund(item);
                }
                while (_errors.TryDequeue(out var error))
                {
                    errors.Add(error);
                    _errorsConsumed++;
                    Refund(error);
                }
                while (_warnings.TryDequeue(out var warning))
                {
                    warnings.Add(warning);
                    _warningsConsumed++;
                    Refund(warning);
                }

                // Consume the tally with the data: this reader has been told, so a later read must
                // not re-report the same loss.
                dropped = Interlocked.Exchange(ref _droppedCount, 0);
            }

            return new JobOutput(output, errors, warnings, HasMoreData, dropped);
        }
    }

    /// <summary>
    /// Reads what has arrived since <paramref name="after"/> without consuming anything, and
    /// returns the cursor to pass next time.
    ///
    /// <para>
    /// This is the read a viewer that stays open needs. <see cref="Receive"/> offers a snapshot
    /// (<c>keep</c>) or a consuming read, and a viewer that refreshes cannot use either: the
    /// snapshot returns everything it already has, which it then showed twice, and consuming
    /// takes the output away from <c>Receive-Job</c> and from any other viewer. A cursor read
    /// repeats nothing and removes nothing.
    /// </para>
    /// <para>
    /// <see cref="JobOutput.DroppedCount"/> here is the job's TOTAL loss, not the loss since the
    /// last read — replace, do not add.
    /// </para>
    /// </summary>
    public JobOutput ReceiveAfter(JobOutputCursor after)
    {
        lock (_readLock)
        {
            var (output, outputNext) = Slice(_output, _outputConsumed, after.Output);
            var (errors, errorsNext) = Slice(_errors, _errorsConsumed, after.Errors);
            var (warnings, warningsNext) = Slice(_warnings, _warningsConsumed, after.Warnings);
            return new JobOutput(output, errors, warnings, HasMoreData, Volatile.Read(ref _droppedTotal),
                new JobOutputCursor(outputNext, errorsNext, warningsNext));
        }
    }

    /// <summary>
    /// The retained entries at absolute position <paramref name="after"/> or later. Entries a
    /// consuming read already took are simply gone: the slice starts at whatever is left.
    /// </summary>
    private static (List<T> Items, int Next) Slice<T>(ConcurrentQueue<T> queue, int consumed, int after)
    {
        var retained = queue.ToArray();
        var skip = (int)Math.Clamp((long)after - consumed, 0, retained.Length);
        return (retained.Skip(skip).ToList(), consumed + retained.Length);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // A job disposed while running ends Stopped, as it did when a monitor loop noticed the
        // cancellation — and WaitJob callers are released rather than left on a dead job.
        _stopRequested = true;
        TryFinish(BeagleJobState.Stopped, notify: false);
        ReleaseExecution();
    }
}

/// <param name="DroppedCount">
/// Entries discarded because the job exceeded <see cref="BeagleJob.MaxRetainedPerStream"/>,
/// summed across the output/error/warning streams. Non-zero means this is a partial view —
/// surface it rather than presenting the retained head as the complete job output.
/// </param>
/// <param name="Next">
/// Set by a cursor read (<see cref="BeagleJob.ReceiveAfter"/>): where the next one starts.
/// </param>
public record JobOutput(
    List<object> Output,
    List<string> Errors,
    List<string> Warnings,
    bool HasMoreData,
    int DroppedCount = 0,
    JobOutputCursor? Next = null);

/// <summary>
/// A reader's position in a job's three streams: how many entries of each it has been given,
/// counted from the start of the job (not from the head of what is currently retained).
/// </summary>
public readonly record struct JobOutputCursor(int Output, int Errors, int Warnings);

public enum BeagleJobState
{
    NotStarted,
    Running,
    Completed,
    Failed,
    Stopped
}

/// <summary>
/// Manages Beagle jobs - provides Start-Job, Get-Job, etc. functionality
/// </summary>
public sealed class BeagleJobManager : IDisposable
{
    private readonly ConcurrentDictionary<int, BeagleJob> _jobs = new();
    private int _nextJobId = 1;
    private readonly Func<string>? _getWorkingDirectory;
    private volatile bool _disposed;

    /// <summary>
    /// Event fired when a job is created
    /// </summary>
    public event Action<BeagleJob>? JobCreated;

    /// <summary>
    /// Event fired when a job state changes
    /// </summary>
    public event Action<BeagleJob>? JobStateChanged;

    /// <summary>
    /// Event fired when a job is removed (passes the job's InstanceId)
    /// </summary>
    public event Action<Guid>? JobRemoved;

    /// <summary>
    /// Event fired when job output is available (signals availability without reading data)
    /// Parameters: jobId, instanceId
    /// </summary>
    public event Action<int, Guid>? JobOutputAvailable;

    /// <summary>
    /// No background work of its own: a job reports its own transition and its own output (see
    /// <see cref="BeagleJob"/>). There is one manager per session manager plus one per spare host,
    /// so this used to be a 1s polling loop per manager for the life of the daemon, jobs or not.
    /// </summary>
    /// <param name="ownerEnvironment">
    /// The environment of the session whose jobs these are. Each job starts from a copy of it taken
    /// at launch (<see cref="SessionEnvironment.Fork"/>), so it inherits the pane's variables and
    /// cannot leak its own writes. Null when the owner has none and shares the process environment.
    /// </param>
    public BeagleJobManager(Func<string>? getWorkingDirectory = null, SessionEnvironment? ownerEnvironment = null)
    {
        _getWorkingDirectory = getWorkingDirectory;
        _ownerEnvironment = ownerEnvironment;
    }

    private readonly SessionEnvironment? _ownerEnvironment;

    /// <summary>
    /// Finished jobs kept per manager. Nothing removes a finished job but <c>Remove-Job</c>, and a
    /// session that starts a job every few minutes for a week would otherwise keep all of them.
    /// Past the cap the OLDEST finished job is removed (raising <see cref="JobRemoved"/>); a running
    /// job is never evicted.
    /// </summary>
    public const int MaxFinishedJobs = 50;

    /// <summary>
    /// Estimated retained output across all finished jobs of a manager
    /// (<see cref="BeagleJob.RetainedBytes"/>); oldest finished jobs are evicted past it.
    /// </summary>
    public const long MaxFinishedRetainedBytes = 64L * 1024 * 1024;

    private readonly object _evictLock = new();

    // Test seams: exercising the real caps would take fifty runspaces.
    internal int FinishedJobLimit { get; set; } = MaxFinishedJobs;
    internal long FinishedBytesLimit { get; set; } = MaxFinishedRetainedBytes;

    private void OnJobStateChanged(BeagleJob job)
    {
        if (_disposed) return;
        try { JobStateChanged?.Invoke(job); }
        catch (Exception ex) { Console.Error.WriteLine($"Job state notification error: {ex.Message}"); }
        EvictFinishedJobs();
    }

    /// <summary>
    /// Removes the oldest finished jobs until both <see cref="MaxFinishedJobs"/> and
    /// <see cref="MaxFinishedRetainedBytes"/> hold. Their unread output goes with them — the
    /// price of a bound; the newest are the ones a user is about to Receive-Job.
    /// </summary>
    internal void EvictFinishedJobs()
    {
        var evicted = new List<BeagleJob>();
        lock (_evictLock)
        {
            var finished = _jobs.Values
                .Where(j => j.State is not (BeagleJobState.Running or BeagleJobState.NotStarted))
                .OrderBy(j => j.EndTime ?? DateTime.MinValue)
                .ThenBy(j => j.Id)
                .ToList();
            var count = finished.Count;
            var bytes = finished.Sum(j => j.RetainedBytes);

            foreach (var job in finished)
            {
                if (count <= FinishedJobLimit && bytes <= FinishedBytesLimit)
                    break;
                count--;
                bytes -= job.RetainedBytes;
                if (_jobs.TryRemove(new KeyValuePair<int, BeagleJob>(job.Id, job)))
                    evicted.Add(job);
            }
        }

        foreach (var job in evicted)
        {
            var instanceId = job.InstanceId;
            job.Dispose();
            try { JobRemoved?.Invoke(instanceId); }
            catch (Exception ex) { Console.Error.WriteLine($"Job removed notification error: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Signals that output is waiting without reading it — the UI fetches it explicitly
    /// (ReceiveJob / a cursor read), so a chatty job never copies its output into a notification.
    /// </summary>
    private void OnJobOutputAvailable(BeagleJob job)
    {
        if (_disposed || !_jobs.ContainsKey(job.Id)) return;
        try { JobOutputAvailable?.Invoke(job.Id, job.InstanceId); }
        catch (Exception ex) { Console.Error.WriteLine($"Job output notification error: {ex.Message}"); }
    }

    /// <summary>
    /// Start a new job
    /// </summary>
    public BeagleJob StartJob(string scriptBlock, string? name = null)
    {
        var id = Interlocked.Increment(ref _nextJobId);
        var jobName = name ?? $"Job{id}";
        var workingDir = _getWorkingDirectory?.Invoke();

        var job = new BeagleJob(id, jobName, scriptBlock, workingDir, OnJobStateChanged, OnJobOutputAvailable,
            _ownerEnvironment?.Fork());
        _jobs[id] = job;

        JobCreated?.Invoke(job);
        try
        {
            job.Start();
        }
        catch
        {
            // A job whose pipeline never started would sit Running, holding its runspace, forever.
            _jobs.TryRemove(id, out _);
            job.Dispose();
            JobRemoved?.Invoke(job.InstanceId);
            throw;
        }

        return job;
    }

    /// <summary>
    /// Get a job by ID
    /// </summary>
    public BeagleJob? GetJob(int id)
    {
        return _jobs.TryGetValue(id, out var job) ? job : null;
    }

    /// <summary>
    /// Get a job by instance ID
    /// </summary>
    public BeagleJob? GetJobByInstanceId(Guid instanceId)
    {
        return _jobs.Values.FirstOrDefault(j => j.InstanceId == instanceId);
    }

    /// <summary>
    /// Get all jobs
    /// </summary>
    public IReadOnlyList<BeagleJob> GetJobs()
    {
        return _jobs.Values.ToList();
    }

    /// <summary>
    /// Get jobs by state
    /// </summary>
    public IReadOnlyList<BeagleJob> GetJobs(BeagleJobState state)
    {
        return _jobs.Values.Where(j => j.State == state).ToList();
    }

    /// <summary>
    /// Receive output from a job
    /// </summary>
    public JobOutput? ReceiveJob(int id, bool keep = false)
    {
        return _jobs.TryGetValue(id, out var job) ? job.Receive(keep) : null;
    }

    /// <summary>Non-consuming read of what a job produced after <paramref name="after"/>.</summary>
    public JobOutput? ReceiveJobAfter(int id, JobOutputCursor after)
    {
        return _jobs.TryGetValue(id, out var job) ? job.ReceiveAfter(after) : null;
    }

    /// <summary>
    /// Stop a running job
    /// </summary>
    public bool StopJob(int id)
    {
        if (_jobs.TryGetValue(id, out var job))
        {
            // A running job announces its own transition to Stopped; one that had already
            // finished has nothing new to announce (announcing again re-raised "Job Completed").
            job.Stop();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Remove a job
    /// </summary>
    public bool RemoveJob(int id, bool force = false)
    {
        if (_jobs.TryGetValue(id, out var job))
        {
            if (job.State == BeagleJobState.Running && !force)
            {
                return false;
            }

            var instanceId = job.InstanceId;
            job.Stop();
            job.Dispose();
            _jobs.TryRemove(id, out _);
            JobRemoved?.Invoke(instanceId);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Wait for a job to complete
    /// </summary>
    public async Task<BeagleJob?> WaitJob(int id, int timeoutMs = -1)
    {
        if (!_jobs.TryGetValue(id, out var job))
            return null;

        // A timeout returns the job still Running, as before; no positive timeout waits for good.
        if (timeoutMs > 0)
        {
            try { await job.Finished.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        else
        {
            await job.Finished.ConfigureAwait(false);
        }

        return job;
    }

    /// <summary>
    /// Stop all running jobs and clear the job list. Used by closeAllSessions to reset
    /// state between E2E test runs so stale jobs don't re-appear in the next session.
    /// </summary>
    public void ClearAllJobs()
    {
        foreach (var job in _jobs.Values)
        {
            job.Stop();
            job.Dispose();
        }
        _jobs.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var job in _jobs.Values)
        {
            job.Dispose();
        }
        _jobs.Clear();
    }
}
