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

    private readonly Runspace _runspace;
    private readonly System.Management.Automation.PowerShell _powershell;
    private readonly PSDataCollection<PSObject> _sdkOutput = new();
    private readonly EventSubscriptionTracker _subscriptions = new();
    private readonly ConcurrentQueue<object> _output = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly CancellationTokenSource _cts = new();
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
    private bool _disposed;

    public int Id { get; }
    public Guid InstanceId { get; } = Guid.NewGuid();
    public string Name { get; }
    public string Command { get; }
    public DateTime StartTime { get; } = DateTime.UtcNow;
    public DateTime? EndTime { get; private set; }
    public BeagleJobState State { get; private set; } = BeagleJobState.Running;
    public bool HasMoreData => !_output.IsEmpty || !_errors.IsEmpty || !_warnings.IsEmpty;

    public BeagleJob(int id, string name, string command, string? workingDirectory)
    {
        Id = id;
        Name = name;
        Command = command;

        var iss = InitialSessionState.CreateDefault();
        _runspace = RunspaceFactory.CreateRunspace(iss);
        _runspace.Open();

        // Set working directory if provided
        if (!string.IsNullOrEmpty(workingDirectory))
        {
            using var setLocationPs = System.Management.Automation.PowerShell.Create();
            setLocationPs.Runspace = _runspace;
            setLocationPs.AddCommand("Set-Location").AddParameter("Path", workingDirectory);
            setLocationPs.Invoke();
        }

        _powershell = System.Management.Automation.PowerShell.Create();
        _powershell.Runspace = _runspace;
    }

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
            Interlocked.Increment(ref _droppedCount);
            Interlocked.Increment(ref _droppedTotal);
            return;
        }
        queue.Enqueue(item);
    }

    // Test seams: drive the cap without spinning up a real runspace pipeline per case.
    internal void RecordOutputForTest(object item) => EnqueueCapped(_output, item);
    internal void RecordErrorForTest(string message) => EnqueueCapped(_errors, message);
    internal void RecordWarningForTest(string message) => EnqueueCapped(_warnings, message);

    /// <summary>
    /// Records still held by the SDK's own output / error / warning collections. Zero whenever the
    /// job is idle between writes: every record is moved out as it arrives (see <see cref="Start"/>).
    /// </summary>
    internal int SdkRetainedCount =>
        _sdkOutput.Count + _powershell.Streams.Error.Count + _powershell.Streams.Warning.Count;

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
        EventHandler<DataAddedEventArgs> onOutput = (sender, _) =>
        {
            foreach (var item in ((PSDataCollection<PSObject>)sender!).ReadAll())
                EnqueueCapped(_output, item?.BaseObject ?? item?.ToString() ?? "null");
        };
        EventHandler<DataAddedEventArgs> onError = (sender, _) =>
        {
            foreach (var error in ((PSDataCollection<ErrorRecord>)sender!).ReadAll())
                EnqueueCapped(_errors, error.Exception?.Message ?? error.ToString());
        };
        EventHandler<DataAddedEventArgs> onWarning = (sender, _) =>
        {
            foreach (var warning in ((PSDataCollection<WarningRecord>)sender!).ReadAll())
                EnqueueCapped(_warnings, warning.Message);
        };

        _subscriptions.Track(() => _sdkOutput.DataAdded += onOutput, () => _sdkOutput.DataAdded -= onOutput);
        _subscriptions.Track(
            () => _powershell.Streams.Error.DataAdded += onError,
            () => _powershell.Streams.Error.DataAdded -= onError);
        _subscriptions.Track(
            () => _powershell.Streams.Warning.DataAdded += onWarning,
            () => _powershell.Streams.Warning.DataAdded -= onWarning);

        // Start async execution
        var asyncResult = _powershell.BeginInvoke<PSObject, PSObject>(null, _sdkOutput);

        // Monitor completion in background
        Task.Run(async () =>
        {
            try
            {
                while (!asyncResult.IsCompleted && !_cts.Token.IsCancellationRequested)
                {
                    await Task.Delay(100, _cts.Token);
                }

                if (_cts.Token.IsCancellationRequested)
                {
                    _powershell.Stop();
                    State = BeagleJobState.Stopped;
                }
                else
                {
                    _powershell.EndInvoke(asyncResult);
                    State = _powershell.HadErrors ? BeagleJobState.Failed : BeagleJobState.Completed;
                }
            }
            catch (OperationCanceledException)
            {
                State = BeagleJobState.Stopped;
            }
            catch (Exception)
            {
                State = BeagleJobState.Failed;
            }
            finally
            {
                EndTime = DateTime.UtcNow;
            }
        });
    }

    /// <summary>
    /// Stop the running job
    /// </summary>
    public void Stop()
    {
        if (State == BeagleJobState.Running)
        {
            _cts.Cancel();
            _powershell.Stop();
            State = BeagleJobState.Stopped;
            EndTime = DateTime.UtcNow;
        }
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
                }
                while (_errors.TryDequeue(out var error))
                {
                    errors.Add(error);
                    _errorsConsumed++;
                }
                while (_warnings.TryDequeue(out var warning))
                {
                    warnings.Add(warning);
                    _warningsConsumed++;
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

        _cts.Cancel();
        _subscriptions.Dispose();
        _powershell.Dispose();
        try { _runspace.Close(); } catch { /* best effort */ }
        _runspace.Dispose();
        _cts.Dispose();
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
    private bool _disposed;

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

    public BeagleJobManager(Func<string>? getWorkingDirectory = null)
    {
        _getWorkingDirectory = getWorkingDirectory;

        // Start background polling for state changes
        Task.Run(PollJobStates);
    }

    private async Task PollJobStates()
    {
        var lastStates = new Dictionary<int, BeagleJobState>();

        while (!_disposed)
        {
            try
            {
                foreach (var job in _jobs.Values)
                {
                    if (!lastStates.TryGetValue(job.Id, out var lastState) || lastState != job.State)
                    {
                        lastStates[job.Id] = job.State;
                        JobStateChanged?.Invoke(job);
                    }

                    // Notify when output is available (but don't read it to avoid memory issues)
                    // The UI can then fetch output explicitly via ReceiveJob
                    if (job.HasMoreData)
                    {
                        JobOutputAvailable?.Invoke(job.Id, job.InstanceId);
                    }
                }

                await Task.Delay(1000);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Job polling error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Start a new job
    /// </summary>
    public BeagleJob StartJob(string scriptBlock, string? name = null)
    {
        var id = Interlocked.Increment(ref _nextJobId);
        var jobName = name ?? $"Job{id}";
        var workingDir = _getWorkingDirectory?.Invoke();

        var job = new BeagleJob(id, jobName, scriptBlock, workingDir);
        _jobs[id] = job;

        JobCreated?.Invoke(job);
        job.Start();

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
            job.Stop();
            JobStateChanged?.Invoke(job);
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

        var startTime = DateTime.UtcNow;
        while (job.State == BeagleJobState.Running)
        {
            if (timeoutMs > 0 && (DateTime.UtcNow - startTime).TotalMilliseconds > timeoutMs)
                return job;

            await Task.Delay(100);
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
