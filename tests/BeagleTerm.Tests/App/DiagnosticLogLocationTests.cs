using BeagleTerm.Utilities;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Where the GUI's debug log goes: per instance, and never the user's real directory from a test.
/// </summary>
public class DiagnosticLogLocationTests
{
    private static string Root => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeagleTerm")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "beagle-term");

    [Fact]
    public void DefaultInstance_KeepsTheHistoricalDirectory()
    {
        // The installed app is the default instance: an upgrade must not move its logs. Asked of a
        // machine that configures nothing: this test host points BEAGLE_LOG_DIR at its own root.
        var unconfigured = TestPathSettingsIsolation.Unconfigured();
        Assert.Equal(Root, BeagleTermPaths.LogDirectoryFor(null, unconfigured));
        Assert.Equal(Root, BeagleTermPaths.LogDirectoryFor("default", unconfigured));
        Assert.Equal(Root, BeagleTermPaths.LogDirectoryFor("  ", unconfigured));
        // And the logger asks exactly that rule of the process's own settings.
        Assert.Equal(BeagleTermPaths.LogDirectoryFor(null, PathSettings.Current), DiagnosticLog.DirectoryFor(null, null));
    }

    [Fact]
    public void NamedInstance_LogsUnderItsOwnDirectory()
    {
        var unconfigured = TestPathSettingsIsolation.Unconfigured();
        Assert.Equal(Path.Combine(Root, "instances", "dev"), BeagleTermPaths.LogDirectoryFor("dev", unconfigured));
        Assert.Equal(Path.Combine(Root, "instances", "e2e"), BeagleTermPaths.LogDirectoryFor("E2E", unconfigured));
        // Normalised like every other path component the instance name becomes.
        Assert.Equal(Path.Combine(Root, "instances", "etc"), BeagleTermPaths.LogDirectoryFor("../../etc", unconfigured));
        Assert.Equal(BeagleTermPaths.LogDirectoryFor("dev", PathSettings.Current), DiagnosticLog.DirectoryFor("dev", null));
    }

    [Fact]
    public void Override_WinsOverTheInstance()
    {
        var dir = Path.GetFullPath(Path.Combine("/work", "somewhere-else"));
        Assert.Equal(dir, DiagnosticLog.DirectoryFor("dev", dir));
        Assert.Equal(dir, DiagnosticLog.DirectoryFor(null, dir));
    }

    [Fact]
    public void TestHost_NeverWritesTheUsersLogDirectory()
    {
        // The module initializer points the logger at a temp directory before any test runs, so
        // no test host appends to (or prunes) the real app's logs.
        var current = Path.GetFullPath(DiagnosticLog.CurrentPath);
        Assert.StartsWith(Path.GetFullPath(TestDebugLogIsolation.Directory), current, StringComparison.OrdinalIgnoreCase);
        Assert.False(
            string.Equals(Path.GetDirectoryName(current), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase),
            $"A test host wrote the user's real log directory: {current}");
    }
}
