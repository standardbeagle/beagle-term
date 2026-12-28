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
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "beagle-term", "logs")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "beagle-term");

    [Fact]
    public void DefaultInstance_LogsAtTheRoot()
    {
        // Asked of a machine that configures nothing: this test host points BEAGLE_LOG_DIR at its own root.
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

    /// <summary>
    /// %APPDATA% can be copied at every sign-in, or be on a network share. And %LOCALAPPDATA%\BeagleTerm is the installer's
    /// folder, which an uninstall deletes.
    /// </summary>
    [Fact]
    public void OnWindows_BothLogsAreLocal_AndTheEarlierFoldersAreStillKnown()
    {
        var none = TestPathSettingsIsolation.Unconfigured();
        const string local = "/u/AppData/Local/beagle-term/logs";
        Assert.Equal(local, Slashes(BeagleTermPaths.LogDirectoryFor(null, none, local)));
        Assert.Equal(local + "/instances/dev/server.log", Slashes(BeagleTermPaths.ServerLogPathFor(null, "dev", "/u", none, local)));
        // Without a local folder, and on other systems, each log is where it was.
        Assert.Equal("/u/.beagle-term-dev/server.log", Slashes(BeagleTermPaths.ServerLogPathFor(null, "dev", "/u", none, windowsLogRoot: null)));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var formerWindow = BeagleTermPaths.FormerLogDirectoryFor("dev", none);
        var formerServer = BeagleTermPaths.FormerServerLogPathFor(null, "dev", home, none);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BeagleTerm", "instances", "dev"), formerWindow);
            Assert.Equal(Path.Combine(home, ".beagle-term-dev", "server.log"), formerServer);
        }
        else
        {
            Assert.Null(formerWindow);
            Assert.Null(formerServer);
        }
    }

    /// <summary>A folder the user or a test named is the only one looked at.</summary>
    [Fact]
    public void ANamedLogFolder_HasNoEarlierOne()
    {
        var named = PathSettings.Resolve(v => v == "BEAGLE_LOG_DIR" ? Path.GetFullPath("/l") : null, null, null, "/u");
        Assert.Null(BeagleTermPaths.FormerLogDirectoryFor(null, named));
        Assert.Null(BeagleTermPaths.FormerServerLogPathFor(null, null, "/u", named));
        Assert.Null(BeagleTermPaths.FormerServerLogPathFor("/x/exact.log", null, "/u", TestPathSettingsIsolation.Unconfigured()));
        Assert.Equal("/l/server.log", Slashes(BeagleTermPaths.ServerLogPathFor(null, null, "/u", named, "/local"))[^"/l/server.log".Length..]);
    }

    /// <summary>The earlier folder's logs end by the same age rule, and nothing else there is touched.</summary>
    [Fact]
    public void TheEarlierFoldersLogs_StillEndByAge()
    {
        using var dir = TestTempDir.Create("formerlogs");
        var now = DateTime.UtcNow;
        string Put(string name, TimeSpan age)
        {
            var path = Path.Combine(dir.Path, name);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, now - age);
            return path;
        }
        var old = Put("debug-20250101-000000-1.log", DiagnosticLog.MaxAge + TimeSpan.FromDays(1));
        var recent = Put("debug-20250102-000000-2.log", TimeSpan.FromDays(1));
        var other = Put("notes.txt", DiagnosticLog.MaxAge + TimeSpan.FromDays(1));

        DiagnosticLog.PruneOldLogs(dir.Path, Path.Combine(dir.Path, "elsewhere.log"), now);
        DiagnosticLog.PruneOldLogs(Path.Combine(dir.Path, "never-there"), "x", now);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }

    private static string Slashes(string path) => path.Replace('\\', '/');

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
