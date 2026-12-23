using System.Diagnostics;
using System.Runtime.InteropServices;
using BeagleTerm.Utilities;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

public class BoundedProcessOutputTests
{
    private static Process Start(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    [Fact]
    public async Task HungChild_ReturnsNullAndIsKilled()
    {
        using var p = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Start("ping", "-n", "60", "127.0.0.1")
            : Start("sleep", "60");

        var result = await Task.Run(() => BoundedProcessOutput.ReadStdoutOrKill(p, TimeSpan.FromMilliseconds(300)))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Null(result);
        Assert.True(p.WaitForExit(TestTimeouts.Hang), "hung child must be killed on expiry");
    }

    [Fact]
    public async Task QuickChild_ReturnsOutput()
    {
        using var p = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Start("cmd", "/c", "echo hello")
            : Start("echo", "hello");

        var result = await Task.Run(() => BoundedProcessOutput.ReadStdoutOrKill(p, TestTimeouts.Hang))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Contains("hello", result);
    }
}
