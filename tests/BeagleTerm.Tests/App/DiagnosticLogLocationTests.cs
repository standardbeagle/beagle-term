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
        // The installed app is the default instance: an upgrade must not move its logs.
        Assert.Equal(Root, DiagnosticLog.DirectoryFor(null, null));
        Assert.Equal(Root, DiagnosticLog.DirectoryFor("default", null));
        Assert.Equal(Root, DiagnosticLog.DirectoryFor("  ", null));
    }

    [Fact]
    public void NamedInstance_LogsUnderItsOwnDirectory()
    {
        Assert.Equal(Path.Combine(Root, "instances", "dev"), DiagnosticLog.DirectoryFor("dev", null));
        Assert.Equal(Path.Combine(Root, "instances", "e2e"), DiagnosticLog.DirectoryFor("E2E", null));
        // Normalised like every other path component the instance name becomes.
        Assert.Equal(Path.Combine(Root, "instances", "etc"), DiagnosticLog.DirectoryFor("../../etc", null));
    }

    [Fact]
    public void Override_WinsOverTheInstance()
    {
        var dir = Path.Combine(Path.GetTempPath(), "somewhere-else");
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
