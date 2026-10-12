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
            timeout: TimeSpan.FromSeconds(5),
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
    public void ClearAllJobs_WithMultipleJobs_ClearsAll()
    {
        _manager.StartJob("Start-Sleep 60");
        _manager.StartJob("Start-Sleep 60");
        _manager.StartJob("Start-Sleep 60");
        Assert.Equal(3, _manager.GetJobs().Count);

        _manager.ClearAllJobs();

        Assert.Empty(_manager.GetJobs());
    }
}
