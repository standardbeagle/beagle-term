using System.Diagnostics;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A web host that cannot start says which setting to change and exits. A runtime directory too long for a socket used
/// to end it with an unhandled exception, which on Linux is an abort and a core dump. The real program, with its own
/// HOME, runtime and temp directories.
/// </summary>
public sealed class WebHostStartFailureTests
{
    private static readonly string WebDll = Path.Combine(AppContext.BaseDirectory, "beagle-web.dll");

    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task ARuntimeDirectoryTooLongForASocket_IsNamed_AndTheHostExits_RatherThanAborting()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "an abort is a Linux process's end");
        Skip.IfNot(File.Exists(WebDll), "beagle-web was not built beside the tests");

        var root = TestTemp.CreateSubdirectory("webstart-");
        var runtime = Path.Combine(root.FullName, new string('r', 120));
        var psi = new ProcessStartInfo(LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { WebDll, "--instance", "startfails" },
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in PathSettings.All) psi.Environment.Remove(setting.Variable);
        foreach (var xdg in new[] { "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(xdg);
        psi.Environment["HOME"] = Path.Combine(root.FullName, "home");
        psi.Environment["TMPDIR"] = root.FullName;
        psi.Environment[PathSettings.InfoFor(PathSetting.Runtime).Variable] = runtime;

        using var host = Process.Start(psi)!;
        try
        {
            using var cts = new CancellationTokenSource(TestTimeouts.Hang);
            var said = await host.StandardError.ReadToEndAsync(cts.Token);
            await host.WaitForExitAsync(cts.Token);
            Assert.True(host.ExitCode == 1, $"exit {host.ExitCode}: {said}");
            Assert.Contains(PathSettings.InfoFor(PathSetting.Runtime).Variable, said);
            Assert.Contains("too long to hold a Unix domain socket path", said);
            Assert.DoesNotContain("Unhandled exception", said);
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            root.Delete(recursive: true);
        }
    }
}
