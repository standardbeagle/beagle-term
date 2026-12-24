using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>Windows is asked to reopen the installed app's window after an update restart, and nothing else.</summary>
public class WindowsRestartTests
{
    [Theory]
    [InlineData(true, null, "BeagleTerm.exe", true, true)]
    [InlineData(false, null, "BeagleTerm.exe", true, false)]
    [InlineData(true, "http://localhost:5273", "BeagleTerm.exe", true, false)]
    [InlineData(true, null, "dotnet.exe", true, false)]
    [InlineData(true, null, "BeagleTerm.exe", false, false)]
    public void OnlyTheInstalledAppsOwnWindow_IsReopened(bool defaultInstance, string? devUrl, string program, bool installed, bool applies)
    {
        using var tmp = TestTempDir.Create("restart");
        // As AppContext.BaseDirectory gives it, with a separator at the end.
        var folder = tmp.Path + Path.DirectorySeparatorChar;
        File.WriteAllText(tmp.File("BeagleTerm.exe"), "");
        if (installed) File.WriteAllText(tmp.File("BeagleTerm.SessionServer.dll"), "");
        Assert.Equal(applies, WindowsRestart.Applies(defaultInstance, devUrl, tmp.File(program), folder));
    }

    [SkippableFact]
    public void Windows_HoldsTheRequest_WithWhoStartsIt_AndNotForACrash()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows' own restart registration");
        try
        {
            Assert.True(WindowsRestart.Ask());
            var arguments = new StringBuilder(1024);
            var size = arguments.Capacity;
            Assert.Equal(0, GetApplicationRestartSettings(GetCurrentProcess(), arguments, ref size, out var flags));
            Assert.Equal(("--after-restart", WindowsRestart.NotAfterACrashOrHang), (arguments.ToString(), flags));
        }
        finally
        {
            _ = UnregisterApplicationRestart();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationRestartSettings(nint process, StringBuilder commandLine, ref int size, out uint flags);
    [DllImport("kernel32.dll")] private static extern int UnregisterApplicationRestart();
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
}
