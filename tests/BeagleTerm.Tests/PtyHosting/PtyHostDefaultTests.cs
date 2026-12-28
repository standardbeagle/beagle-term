using BeagleTerm.SessionServer.PtyHost;
using Xunit;

namespace BeagleTerm.Tests.PtyHosting;

/// <summary>What <c>BEAGLE_PTY_HOST</c> sends to the PTY host, and what goes there when nobody set it (docs/design/live-upgrade.md §10.1).</summary>
[Collection("ProcessEnvironment")]
public sealed class PtyHostDefaultTests : IDisposable
{
    private readonly string? _before = Environment.GetEnvironmentVariable(PtyHostRouting.EnvVar);

    public void Dispose() => Environment.SetEnvironmentVariable(PtyHostRouting.EnvVar, _before);

    private static bool? TerminalsWith(string? setting)
    {
        Environment.SetEnvironmentVariable(PtyHostRouting.EnvVar, setting);
        return PtyHostRouting.FromEnvironment()?.Terminals;
    }

    [Fact]
    public void OnSendsEverything_OffNothing()
    {
        Assert.True(TerminalsWith("on"));
        Assert.Null(TerminalsWith("off"));
    }

    [Fact]
    public void NotSet_WindowsSendsEverything_LinuxPipesProcessesOnly_WhenTheHostIsBesideTheServer()
    {
        var host = Path.Combine(AppContext.BaseDirectory, PtyHostRouting.HostDirName, PtyHostRouting.HostDll);
        Assert.True(File.Exists(host), "the tests are built with the host beside them");
        bool? expected = OperatingSystem.IsWindows() ? true : OperatingSystem.IsLinux() ? false : null;
        Assert.Equal(expected, TerminalsWith(null));
    }
}
