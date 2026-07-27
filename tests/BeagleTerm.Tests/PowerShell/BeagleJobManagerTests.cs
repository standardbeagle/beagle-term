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
