using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The host owns the services it injects (F025) and releases every non-output stream record after
/// delivering it (F014).
/// </summary>
public class PowerShellHostOwnershipTests
{
    private sealed class TrackedService : IDisposable
    {
        public int Disposals;
        public void Dispose() => Disposals++;
    }

    [Fact]
    public void Dispose_DisposesInjectedServices()
    {
        var service = new TrackedService();
        var host = new PowerShellHost("OwnershipTest",
            services: [new ServiceRegistration("__TrackedService", service, "ApiFunctions.ps1", "test")],
            noPsBashProfile: true);

        Assert.Equal(0, service.Disposals);
        host.Dispose();
        Assert.Equal(1, service.Disposals);

        host.Dispose();
        Assert.Equal(1, service.Disposals);
    }

    [Fact]
    public void FailedConstruction_DisposesInjectedServices()
    {
        var service = new TrackedService();

        Assert.ThrowsAny<Exception>(() => new PowerShellHost("OwnershipFail",
            services: [new ServiceRegistration("__TrackedService", service, "DoesNotExist.ps1", "test")],
            noPsBashProfile: true));

        Assert.Equal(1, service.Disposals);
    }

    [Fact]
    public async Task ExecuteAsync_DeliversEveryRecordOfEveryStream()
    {
        using var host = new PowerShellHost("StreamTest", noPsBashProfile: true);
        var blocks = new List<OutputBlock>();
        var errors = new List<string>();
        const int n = 200;

        await host.ExecuteAsync(
            "$VerbosePreference='Continue'; $DebugPreference='Continue'; " +
            $"1..{n} | ForEach-Object {{ Write-Warning \"w$_\"; Write-Verbose \"v$_\"; Write-Debug \"d$_\"; " +
            "Write-Information \"i$_\" -InformationAction Continue; Write-Error \"e$_\" -ErrorAction Continue }",
            b => { lock (blocks) blocks.Add(b); },
            _ => { },
            e => { lock (errors) errors.Add(e); }).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(n, errors.Count);
        Assert.Equal(n, blocks.Count(b => b.Stream == OutputStream.Warning));
        Assert.Equal(n, blocks.Count(b => b.Stream == OutputStream.Verbose));
        Assert.Equal(n, blocks.Count(b => b.Stream == OutputStream.Debug));
        Assert.Equal(n, blocks.Count(b => b.Stream == OutputStream.Information));
        Assert.Contains(blocks, b => b.Stream == OutputStream.Warning && b.Content == $"w{n}");
    }
}
