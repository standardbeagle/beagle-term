using System.Text.RegularExpressions;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.InstallerScript;

/// <summary>
/// Nothing BeagleTerm launches runs with the install directory as its working directory. Every child inherits it (the
/// daemon, shells, tman, ssh, the WebView), and on Windows a working directory is a handle that pins the directory
/// against the next install's swap. Text checks over the launchers, so they run everywhere.
/// </summary>
public class LaunchDirectoryTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "install-windows.ps1"))) return dir.FullName;
        throw new DirectoryNotFoundException("repository root not found above the test directory");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepoRoot(), .. parts]));

    [Fact]
    public void TheDeployStartsTheWindowAndTheWebHostOutsideTheInstallDirectory()
    {
        var script = Read("scripts", "push-windows-apply.ps1");
        Assert.Contains("$launchDir = $env:USERPROFILE", script);
        var launches = Regex.Matches(script, @"Start-InteractiveTask\s[^\r\n]*").Select(m => m.Value).ToList();
        Assert.Equal(2, launches.Count);
        Assert.All(launches, l => Assert.Contains("-WorkingDirectory $launchDir", l));
    }

    [Fact]
    public void TheStartMenuShortcutDoesNotStartInTheInstallDirectory()
    {
        var script = Read("scripts", "install-windows.ps1");
        Assert.Contains("$shortcut.WorkingDirectory = $env:USERPROFILE", script);
        Assert.DoesNotContain("WorkingDirectory = $appDir", script);
    }

    [Fact]
    public void NoProcessIsStartedWithTheAppDirectoryAsItsWorkingDirectory()
    {
        var offenders = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"WorkingDirectory\s*=\s*AppContext\.BaseDirectory|Start\(exe, arguments, AppContext\.BaseDirectory"))
            .ToList();
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("src/BeagleTerm/Program.cs")]
    [InlineData("src/BeagleTerm.SessionServer/Program.cs")]
    [InlineData("src/BeagleTerm.Web/Program.cs")]
    public void EachProcessLeavesItsInstallDirectoryAtStartUp(string program)
    {
        Assert.Contains("LaunchDirectory.LeaveInstallDirectory();", Read(program.Split('/')));
    }

    [Fact]
    public void IsInsideMatchesTheDirectoryAndItsDescendantsOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "bt-app");
        Assert.True(LaunchDirectory.IsInside(root, root));
        Assert.True(LaunchDirectory.IsInside(root + Path.DirectorySeparatorChar, root));
        Assert.True(LaunchDirectory.IsInside(Path.Combine(root, "wwwroot", "x"), root));
        Assert.False(LaunchDirectory.IsInside(root + ".new", root));
        Assert.False(LaunchDirectory.IsInside(Path.GetTempPath(), root));
        Assert.False(LaunchDirectory.IsInside("", root));
    }

    [Fact]
    public void ChildrenStartInAnExistingDirectoryThatIsNotTheApp()
    {
        var dir = LaunchDirectory.ForChildren();
        Assert.True(Directory.Exists(dir));
        Assert.False(LaunchDirectory.IsInside(dir, AppContext.BaseDirectory));
    }

    /// <summary>
    /// The daemon's directory is under no user project: a tool that claims same-named processes by working directory
    /// (agnt's duplicate scanner, started from <c>~</c>) stopped a daemon that ran in <c>~</c>, with every terminal it held.
    /// </summary>
    [Fact]
    public void TheDaemonRunsOutsideHomeAndTheApp()
    {
        var dir = LaunchDirectory.ForDaemon();
        Assert.True(Directory.Exists(dir));
        if (!OperatingSystem.IsWindows()) Assert.Equal("/", dir);
        else Assert.Equal(Path.GetPathRoot(dir), dir);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home)) Assert.False(LaunchDirectory.IsInside(dir, home));
        Assert.False(LaunchDirectory.IsInside(dir, AppContext.BaseDirectory));
        // ...while what it starts for the user still starts at home.
        Assert.NotEqual(dir, LaunchDirectory.ForChildren());
    }

    [Theory]
    [InlineData("src/BeagleTerm/Pty/Transport/LocalSessionBridge.cs")]
    [InlineData("src/BeagleTerm.SessionServer/SessionServer.LiveUpgrade.cs")]
    [InlineData("src/BeagleTerm.SessionServer/RunspaceHost/RunspaceHostLauncher.cs")]
    public void EveryDaemonLaunchNamesTheDaemonDirectory(string launcher)
    {
        Assert.Contains("WorkingDirectory = LaunchDirectory.ForDaemon(),", Read(launcher.Split('/')));
    }

    [Fact]
    public void BothDaemonModesEnterTheDaemonDirectoryAsABackstop()
    {
        var program = Read("src", "BeagleTerm.SessionServer", "Program.cs");
        foreach (var mode in new[] { "RunDaemonAsync", "RunLocalAsync" })
        {
            var body = program[program.IndexOf($"static async Task<int> {mode}(", StringComparison.Ordinal)..];
            var firstStatement = body[(body.IndexOf('{') + 1)..].TrimStart();
            while (firstStatement.StartsWith("//", StringComparison.Ordinal))
                firstStatement = firstStatement[(firstStatement.IndexOf('\n') + 1)..].TrimStart();
            Assert.StartsWith("LaunchDirectory.EnterDaemonDirectory();", firstStatement);
        }
    }

    /// <summary>
    /// Nothing in the daemon falls back to its own working directory for a child the user sees: that is <c>/</c> now,
    /// and a terminal opened without a folder starts at home.
    /// </summary>
    [Fact]
    public void TheDaemonNeverFallsBackToItsOwnWorkingDirectoryForAChild()
    {
        var offenders = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "BeagleTerm.SessionServer"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\?\s*Environment\.CurrentDirectory\s*:|\(\)\s*=>\s*Environment\.CurrentDirectory"))
            .ToList();
        Assert.Empty(offenders);
    }
}
