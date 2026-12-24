using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>Windows is asked to reopen the installed app's window after an update restart, and nothing else.</summary>
[Collection("ProcessEnvironment")]
public class WindowsRestartTests
{
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "http://localhost:5273", false)]
    public void OnlyTheInstalledAppsOwnWindow_IsReopened(bool defaultInstance, string? devUrl, bool applies) =>
        Assert.Equal(applies, WindowsRestart.Applies(defaultInstance, devUrl));

    [SkippableFact]
    public void Windows_HoldsTheRequest_WithNoArguments_AndNotForACrash()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows' own restart registration");
        var before = Environment.GetEnvironmentVariable("BEAGLETERM_INSTANCE");
        try
        {
            Environment.SetEnvironmentVariable("BEAGLETERM_INSTANCE", null);
            Assert.True(WindowsRestart.Register(devUrl: null));
            var arguments = new StringBuilder(1024);
            var size = arguments.Capacity;
            Assert.Equal(0, GetApplicationRestartSettings(GetCurrentProcess(), arguments, ref size, out var flags));
            Assert.Equal(("", WindowsRestart.NotAfterACrash), (arguments.ToString(), flags));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEAGLETERM_INSTANCE", before);
            _ = UnregisterApplicationRestart();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationRestartSettings(nint process, StringBuilder commandLine, ref int size, out uint flags);
    [DllImport("kernel32.dll")] private static extern int UnregisterApplicationRestart();
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
}
