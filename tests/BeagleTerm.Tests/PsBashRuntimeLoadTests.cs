using System.Management.Automation;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests;

/// <summary>
/// The per-runspace settings ps-bash's own host applies (SdkRunspace.Create) that a PowerShellHost
/// must apply too when it brings in the embedded ps-bash runtime.
/// </summary>
public class PsBashRuntimeLoadTests : IDisposable
{
    private readonly PowerShellHost _host = new("PsBashRuntimeLoadTest", noPsBashProfile: true);

    public void Dispose() => _host.Dispose();

    private static T? Invoke<T>(Runspace runspace, string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddScript(script);
        var result = ps.Invoke();
        return result.Count == 0 ? default : (T?)result[0]?.BaseObject;
    }

    [Fact]
    public void Runtime_Loads()
    {
        Assert.True(_host.PsBashModuleLoaded, _host.PsBashLoadError);
    }

    [Fact]
    public void OutputEncoding_IsTheRawBytesCodec()
    {
        // Without it, bytes ps-bash carries as escaped markers (`cat` of a binary file) become U+FFFD
        // when piped into a native command.
        Assert.Same(PsBash.Core.RawBytes.Encoding, _host.GetVariable("OutputEncoding"));
    }

    [Fact]
    public void GrepAndSed_ResolveToTheCmdlets_NotTheFunctionProxies()
    {
        // The proxies add a steppable-pipeline hop that stops `grep -q` ending its producer early.
        var runspace = _host.GetRunspace();
        Assert.Equal("Cmdlet", Invoke<object>(runspace, "(Get-Command Invoke-BashGrep).CommandType")?.ToString());
        Assert.Equal("Cmdlet", Invoke<object>(runspace, "(Get-Command Invoke-BashSed).CommandType")?.ToString());
    }

    [Fact]
    public void PsBashFormatData_IsLoaded()
    {
        var runspace = _host.GetRunspace();
        Assert.NotNull(Invoke<object>(runspace, "Get-FormatData -TypeName PsBash.LsEntry"));
    }

    [SkippableFact]
    public void ExecutionPolicy_IsBypass_OnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "execution policy is a Windows-only concept");
        var runspace = _host.GetRunspace();
        Assert.Equal("Bypass", Invoke<object>(runspace, "Get-ExecutionPolicy")?.ToString());
    }

    [Fact]
    public async Task TranspiledBashPipeline_StillRuns()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        var command = PowerShellHost.TranspileBashStatic("echo 'alpha beta' | grep beta")!;

        await _host.ExecuteAsync(command, outputs.Add, objects.Add, errors.Add)
            .WaitAsync(TestTimeouts.Hang);

        Assert.True(outputs.Count > 0 || objects.Count > 0,
            $"no output from `{command}`; errors: [{string.Join(" | ", errors)}]");
    }

    [Fact]
    public async Task Dispose_StopsBackgroundJobs()
    {
        // `cmd &` runs on a PowerShell instance ps-bash keeps in its module scope; disposing the
        // session runspace does not stop it, so before PowerShellHost asked ps-bash to tear its job
        // state down (Remove-BashBgState) every session that backgrounded anything left its jobs
        // running for the life of the daemon. ps-bash 0.15 replaced the shared RunspacePool with a
        // PowerShell per job (`$script:BashBgJobs`), so this checks the job, not the mechanism.
        var host = new PowerShellHost("PsBashBgPoolTest", noPsBashProfile: true);
        System.Management.Automation.PowerShell? job;
        try
        {
            var command = PowerShellHost.TranspileBashStatic("sleep 30 &")
                ?? throw new InvalidOperationException("`sleep 30 &` did not transpile");
            await host.ExecuteAsync(command, _ => { }, _ => { }, _ => { })
                .WaitAsync(TestTimeouts.Hang);
            job = Invoke<System.Management.Automation.PowerShell>(host.GetRunspace(),
                "& (Get-Module PsBash) { @($script:BashBgJobs)[0].PowerShell }");
            Assert.NotNull(job);
            Assert.Equal(PSInvocationState.Running, job!.InvocationStateInfo.State);
        }
        finally
        {
            host.Dispose();
        }

        Assert.NotEqual(PSInvocationState.Running, job.InvocationStateInfo.State);
    }
}
