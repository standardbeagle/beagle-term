using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

public class BeagleJobManagerTests : IDisposable
{
    private readonly BeagleJobManager _manager = new();

    public void Dispose() => _manager.Dispose();

    [Fact]
    public void StartJob_ReturnsRunningJob()
    {
        var job = _manager.StartJob("Start-Sleep 60");

        Assert.NotNull(job);
        Assert.Equal(BeagleJobState.Running, job.State);
    }

    [Fact]
    public void ClearAllJobs_EmptyManager_Succeeds()
    {
        // Should not throw on empty manager
        _manager.ClearAllJobs();

        Assert.Empty(_manager.GetJobs());
    }

    [Fact]
    public void ClearAllJobs_WithRunningJob_StopsAndClearsJob()
    {
        _manager.StartJob("Start-Sleep 60");
        Assert.Single(_manager.GetJobs());

        _manager.ClearAllJobs();

        Assert.Empty(_manager.GetJobs());
    }

    [Fact]
    public async Task ClearAllJobs_WithRunningJob_JobStateBecomesStoppedOrDisposed()
    {
        var job = _manager.StartJob("Start-Sleep 60");
        Assert.Equal(BeagleJobState.Running, job.State);

        _manager.ClearAllJobs();

        // Wait for the background stop task to propagate — JobStateChanged fires via polling task
        await EventWaiters.WaitForConditionAsync(
            () => job.State != BeagleJobState.Running,
            timeout: TestTimeouts.Hang,
            description: "job state change from Running after ClearAllJobs");

        Assert.NotEqual(BeagleJobState.Running, job.State);
    }

    [Fact]
    public async Task ClearAllJobs_WithCompletedJob_ClearsJobList()
    {
        var job = _manager.StartJob("Write-Output 'done'");

        // Wait for the job to complete
        var completed = await _manager.WaitJob(job.Id, timeoutMs: 5000);
        Assert.NotNull(completed);
        Assert.Equal(BeagleJobState.Completed, completed.State);

        _manager.ClearAllJobs();

        Assert.Empty(_manager.GetJobs());
    }

    [Fact]
    public void Stop_RightAfterStart_NeverThrows()
    {
        // PowerShell.Stop() on a pipeline InvokeAsync is still setting up threw a
        // NullReferenceException out of BeagleJob.Stop (ClearAllJobs_IsIdempotent, ~1 in 4 runs).
        for (var i = 0; i < 25; i++)
        {
            var job = _manager.StartJob("Start-Sleep 60");
            job.Stop();
            Assert.Equal(BeagleJobState.Stopped, job.State);
        }
        _manager.ClearAllJobs();
    }

    [Fact]
    public void ClearAllJobs_IsIdempotent()
    {
        _manager.StartJob("Start-Sleep 60");

        _manager.ClearAllJobs();
        _manager.ClearAllJobs(); // Second call must not throw

        Assert.Empty(_manager.GetJobs());
    }

    [Fact]
    public void ClearAllJobs_ManagerRemainsUsable()
    {
        _manager.StartJob("Start-Sleep 60");
        _manager.ClearAllJobs();

        // Should be able to start a new job after clearing
        var newJob = _manager.StartJob("Write-Output 'after-clear'");

        Assert.NotNull(newJob);
        Assert.Single(_manager.GetJobs());
    }

    /// <summary>
    /// A REAL pipeline, not the Record*ForTest seams: the cap on the job's own queues was already
    /// tested and already held, while the SDK collections those queues were copied from kept every
    /// record. Only a running job has SDK collections to leak.
    /// </summary>
    [Fact]
    public async Task RunningJob_DoesNotRetainRecordsInTheSdkCollections()
    {
        var job = _manager.StartJob(
            "1..500 | ForEach-Object { $_; Write-Warning \"w$_\"; Write-Error \"e$_\" }");

        var completed = await _manager.WaitJob(job.Id, timeoutMs: 30_000);
        Assert.NotNull(completed);
        Assert.NotEqual(BeagleJobState.Running, completed.State);

        Assert.Equal(0, job.SdkRetainedCount);

        var received = job.Receive();
        Assert.Equal(500, received.Output.Count);
        Assert.Equal(1, received.Output[0]);
        Assert.Equal(500, received.Output[^1]);
        Assert.Equal(500, received.Warnings.Count);
        Assert.Equal("w1", received.Warnings[0]);
        Assert.Equal(500, received.Errors.Count);
    }

    [Fact]
    public async Task CompletingJob_AnnouncesItsTransitionExactlyOnce()
    {
        var states = new System.Collections.Concurrent.ConcurrentQueue<BeagleJobState>();
        Action<BeagleJob> onState = j => states.Enqueue(j.State);
        _manager.JobStateChanged += onState;
        try
        {
            var job = _manager.StartJob("Write-Output 'done'");
            await job.Finished.WaitAsync(TestTimeouts.Hang);

            await EventWaiters.WaitForConditionAsync(
                () => !states.IsEmpty, TestTimeouts.Hang, "job state notification");
            Assert.Equal(BeagleJobState.Completed, job.State);
            Assert.NotNull(job.EndTime);

            // Stopping a finished job is not a second transition.
            _manager.StopJob(job.Id);
            Assert.Equal(new[] { BeagleJobState.Completed }, states.ToArray());
        }
        finally
        {
            _manager.JobStateChanged -= onState;
        }
    }

    [Fact]
    public async Task StopJob_AnnouncesStoppedOnceAndReleasesWaiters()
    {
        var states = new System.Collections.Concurrent.ConcurrentQueue<BeagleJobState>();
        Action<BeagleJob> onState = j => states.Enqueue(j.State);
        _manager.JobStateChanged += onState;
        try
        {
            var job = _manager.StartJob("Start-Sleep 60");
            var wait = _manager.WaitJob(job.Id);
            Assert.False(wait.IsCompleted);

            _manager.StopJob(job.Id);

            var waited = await wait.WaitAsync(TestTimeouts.Hang);
            Assert.Equal(BeagleJobState.Stopped, waited!.State);
            // The pipeline's own completion lands after Stop and must not rewrite the state.
            await Task.Delay(200);
            Assert.Equal(BeagleJobState.Stopped, job.State);
            Assert.Equal(new[] { BeagleJobState.Stopped }, states.ToArray());
        }
        finally
        {
            _manager.JobStateChanged -= onState;
        }
    }

    [Fact]
    public async Task WaitJob_Timeout_ReturnsTheStillRunningJob()
    {
        var job = _manager.StartJob("Start-Sleep 60");

        var waited = await _manager.WaitJob(job.Id, timeoutMs: 100).WaitAsync(TestTimeouts.Hang);

        Assert.Same(job, waited);
        Assert.Equal(BeagleJobState.Running, waited!.State);
    }

    [Fact]
    public async Task FailingJob_EndsFailed()
    {
        var job = _manager.StartJob("Write-Error 'boom'");

        var waited = await _manager.WaitJob(job.Id, timeoutMs: 30_000);

        Assert.Equal(BeagleJobState.Failed, waited!.State);
    }

    /// <summary>
    /// Output is announced when it arrives, not re-announced every second while it sits unread:
    /// a cursor reader never drains the queues, so the old 1s level poll pinged forever.
    /// </summary>
    [Fact]
    public async Task OutputAvailable_IsRaisedOnArrival_NotRepeatedWhileIdle()
    {
        var count = 0;
        Action<int, Guid> onOutput = (_, _) => Interlocked.Increment(ref count);
        _manager.JobOutputAvailable += onOutput;
        try
        {
            var job = _manager.StartJob("Write-Output 'first'; Start-Sleep 60");
            await EventWaiters.WaitForConditionAsync(
                () => Volatile.Read(ref count) > 0, TestTimeouts.Hang, "output-available notification");
            Assert.True(job.HasMoreData);

            // The old poll would have re-announced at least once in this window.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.Equal(1, Volatile.Read(ref count));
        }
        finally
        {
            _manager.JobOutputAvailable -= onOutput;
        }
    }

    [Fact]
    public async Task Dispose_EndsARunningJobStopped()
    {
        using var manager = new BeagleJobManager();
        var job = manager.StartJob("Start-Sleep 60");

        manager.Dispose();

        await job.Finished.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(BeagleJobState.Stopped, job.State);
    }

    [Fact]
    public void ClearAllJobs_WithMultipleJobs_ClearsAll()
    {
        _manager.StartJob("Start-Sleep 60");
        _manager.StartJob("Start-Sleep 60");
        _manager.StartJob("Start-Sleep 60");
        Assert.Equal(3, _manager.GetJobs().Count);

        _manager.ClearAllJobs();

        Assert.Empty(_manager.GetJobs());
    }

    // A job starts in its pane's directory taken literally: `-Path` read `app[1]` as a pattern
    // (matching `app1`), found nothing, and the job ran wherever the runspace happened to be.
    [Fact]
    public async Task AJob_StartsInItsPanesDirectory_EvenOneWithWildcardCharacters()
    {
        using var dirTmp = TestTempDir.Create("job-cwd");
        var dir = dirTmp.Path;
        var bracketed = Directory.CreateDirectory(Path.Combine(dir, "app[1]")).FullName;
        using var manager = new BeagleJobManager(getWorkingDirectory: () => bracketed);
        var job = manager.StartJob("(Get-Location).ProviderPath");
        await job.Finished.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(bracketed.TrimEnd(Path.DirectorySeparatorChar),
            job.Receive().Output.Single().ToString()?.TrimEnd(Path.DirectorySeparatorChar));
    }

    // A finished job kept its open runspace and pipeline until Remove-Job — a runspace per job
    // ever run, for the life of the session. It now lets them go as it finishes, and its output
    // stays receivable.
    [Fact]
    public async Task CompletedJob_ReleasesItsRunspace_AndItsOutputStaysReceivable()
    {
        var job = _manager.StartJob("1..3");
        await job.Finished.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(BeagleJobState.Completed, job.State);
        Assert.True(job.ExecutionReleased);
        Assert.Equal(new object[] { 1, 2, 3 }, job.Receive(keep: true).Output);
        Assert.Equal(new object[] { 1, 2, 3 }, job.Receive().Output);
        Assert.Equal(0, job.RetainedBytes);
    }

    [Fact]
    public void StoppedJob_ReleasesItsRunspace()
    {
        var job = _manager.StartJob("Start-Sleep 60");
        _manager.StopJob(job.Id);

        Assert.Equal(BeagleJobState.Stopped, job.State);
        Assert.True(job.ExecutionReleased);
    }

    [Fact]
    public async Task FinishedJobs_PastTheCap_EvictOldestFirst_NeverARunningJob()
    {
        _manager.FinishedJobLimit = 2;
        var removed = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        _manager.JobRemoved += removed.Enqueue;

        var running = _manager.StartJob("Start-Sleep 60");
        var finished = new List<BeagleJob>();
        for (var i = 0; i < 4; i++)
        {
            var job = _manager.StartJob($"'job{i}'");
            await job.Finished.WaitAsync(TestTimeouts.Hang);
            finished.Add(job);

            // Each finishing job evicts on its own thread, after Finished: without this wait two
            // evictions overlap, and the order of their events says nothing about which job went first.
            var expected = Math.Max(0, finished.Count - _manager.FinishedJobLimit);
            await EventWaiters.WaitForConditionAsync(
                () => removed.Count >= expected,
                timeout: TestTimeouts.Hang,
                description: $"{expected} finished job(s) evicted down to the cap");
        }

        var kept = _manager.GetJobs().Select(j => j.Id).OrderBy(id => id).ToArray();
        Assert.Equal(new[] { running.Id, finished[2].Id, finished[3].Id }, kept);
        Assert.Equal(new[] { finished[0].InstanceId, finished[1].InstanceId }, removed.ToArray());
        Assert.Equal(BeagleJobState.Running, running.State);
    }

    [Fact]
    public async Task FinishedJobs_PastTheByteBudget_AreEvicted()
    {
        _manager.FinishedBytesLimit = 1; // any finished job holding output is over it
        var first = _manager.StartJob("'a'");
        await first.Finished.WaitAsync(TestTimeouts.Hang);
        var second = _manager.StartJob("'b'");
        await second.Finished.WaitAsync(TestTimeouts.Hang);

        await EventWaiters.WaitForConditionAsync(
            () => _manager.GetJob(first.Id) is null && _manager.GetJob(second.Id) is null,
            timeout: TestTimeouts.Hang,
            description: "finished jobs over the byte budget evicted");
    }
}
