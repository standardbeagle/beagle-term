using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;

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
    private readonly ConcurrentQueue<object> _output = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly CancellationTokenSource _cts = new();
    // Entries refused by the cap, not yet reported to a reader. Written from PowerShell stream
    // callbacks (any thread) and read/cleared by Receive.
    private int _droppedCount;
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
            return;
        }
        queue.Enqueue(item);
    }

    // Test seams: drive the cap without spinning up a real runspace pipeline per case.
    internal void RecordOutputForTest(object item) => EnqueueCapped(_output, item);
    internal void RecordErrorForTest(string message) => EnqueueCapped(_errors, message);
    internal void RecordWarningForTest(string message) => EnqueueCapped(_warnings, message);

    /// <summary>
    /// Start executing the job asynchronously
    /// </summary>
    public void Start()
    {
        _powershell.AddScript(Command);

        // Wire up output collection
        var outputCollection = new PSDataCollection<PSObject>();
        outputCollection.DataAdded += (sender, e) =>
        {
            var collection = (PSDataCollection<PSObject>)sender!;
            var item = collection[e.Index];
            EnqueueCapped(_output, item?.BaseObject ?? item?.ToString() ?? "null");
        };

        _powershell.Streams.Error.DataAdded += (sender, e) =>
        {
            var collection = (PSDataCollection<ErrorRecord>)sender!;
            var error = collection[e.Index];
            EnqueueCapped(_errors, error.Exception?.Message ?? error.ToString());
        };

        _powershell.Streams.Warning.DataAdded += (sender, e) =>
        {
            var collection = (PSDataCollection<WarningRecord>)sender!;
            var warning = collection[e.Index];
            EnqueueCapped(_warnings, warning.Message);
        };

        // Start async execution
        var asyncResult = _powershell.BeginInvoke<PSObject, PSObject>(null, outputCollection);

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
                output.Add(item);
            while (_errors.TryDequeue(out var error))
                errors.Add(error);
            while (_warnings.TryDequeue(out var warning))
                warnings.Add(warning);

            // Consume the tally with the data: this reader has been told, so a later read must
            // not re-report the same loss.
            dropped = Interlocked.Exchange(ref _droppedCount, 0);
        }

        return new JobOutput(output, errors, warnings, HasMoreData, dropped);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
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
public record JobOutput(
    List<object> Output,
    List<string> Errors,
    List<string> Warnings,
    bool HasMoreData,
    int DroppedCount = 0);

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
