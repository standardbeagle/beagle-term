using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// A background job runs with its pane's environment and cannot write the environment of anything
/// else (production-readiness R3). Jobs used to open a default runspace: no variable of the pane
/// that started them, and every <c>$env:X = …</c> inside one landed in the process environment all
/// sessions in the daemon share.
/// </summary>
public class BeagleJobEnvironmentTests
{
    private static readonly TimeSpan JobTimeout = TestTimeouts.Hang;

    private static string NativeEcho(string name) => OperatingSystem.IsWindows()
        ? $"((cmd /c \"echo [%{name}%]\") | Out-String).Trim()"
        : $"((sh -c 'echo \"[${name}]\"') | Out-String).Trim()";

    private static async Task<List<string>> RunJobAsync(BeagleJobManager manager, string script)
    {
        var job = manager.StartJob(script);
        await job.Finished.WaitAsync(JobTimeout);
        var output = job.Receive();
        Assert.True(job.State == BeagleJobState.Completed, $"job {job.State}: {string.Join("; ", output.Errors)}");
        return output.Output.Select(o => o.ToString() ?? "").ToList();
    }

    [Fact]
    public async Task AJobSeesTheVariablesItsPaneHadWhenItStarted_IncludingToNativeChildren()
    {
        const string name = "BEAGLE_R3_PANE";
        var pane = SessionManagerInstance.NewSessionEnvironment();
        pane.Set(name, "pane-value");
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        var output = await RunJobAsync(manager, $"$env:{name}; {NativeEcho(name)}");

        Assert.Equal(["pane-value", "[pane-value]"], output);
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public async Task AJobsEnvironmentWritesNeverReachThePaneOrTheProcess()
    {
        const string name = "BEAGLE_R3_JOBWRITE";
        var pane = SessionManagerInstance.NewSessionEnvironment();
        var other = SessionManagerInstance.NewSessionEnvironment();
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        var output = await RunJobAsync(manager, $"$env:{name} = 'job-value'; $env:{name}");

        Assert.Equal(["job-value"], output);
        Assert.Null(pane.Get(name));
        Assert.Null(other.Get(name));
        Assert.Null(Environment.GetEnvironmentVariable(name));
    }

    [Fact]
    public async Task AVariableUnsetInThePaneIsUnsetInTheJob()
    {
        // PATH is set in every process, so it is a variable the pane can genuinely remove.
        var pane = SessionManagerInstance.NewSessionEnvironment();
        pane.Remove("PATH");
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        var output = await RunJobAsync(manager, "[string]::IsNullOrEmpty($env:PATH)");

        Assert.Equal(["True"], output);
        Assert.False(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PATH")));
    }

    [Fact]
    public async Task TwoJobsFromOnePaneStartedWithDifferentValuesDoNotSeeEachOther()
    {
        const string name = "BEAGLE_R3_ACCOUNT";
        var pane = SessionManagerInstance.NewSessionEnvironment();
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        pane.Set(name, "account-a");
        var first = manager.StartJob($"Start-Sleep -Milliseconds 300; $env:{name}");
        pane.Set(name, "account-b");
        var second = manager.StartJob($"$env:{name}");

        await Task.WhenAll(first.Finished, second.Finished).WaitAsync(JobTimeout);

        Assert.Equal("account-a", first.Receive().Output.Single().ToString());
        Assert.Equal("account-b", second.Receive().Output.Single().ToString());
    }

    [Fact]
    public async Task APaneChangeAfterTheJobStartedIsNotSeenByTheRunningJob()
    {
        const string name = "BEAGLE_R3_LATER";
        var pane = SessionManagerInstance.NewSessionEnvironment();
        pane.Set(name, "at-start");
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        var job = manager.StartJob($"Start-Sleep -Milliseconds 500; $env:{name}");
        pane.Set(name, "changed-later");
        await job.Finished.WaitAsync(JobTimeout);

        Assert.Equal("at-start", job.Receive().Output.Single().ToString());
    }

    [Fact]
    public void AStoppedJobWithAnEnvironmentCanBeCancelledAndDisposed()
    {
        var pane = SessionManagerInstance.NewSessionEnvironment();
        pane.Set("BEAGLE_R3_STOP", "x");
        using var manager = new BeagleJobManager(ownerEnvironment: pane);

        var job = manager.StartJob("Start-Sleep 60");
        manager.StopJob(job.Id);

        Assert.Equal(BeagleJobState.Stopped, job.State);
        Assert.True(manager.RemoveJob(job.Id));
    }
}
