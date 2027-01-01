using System.Collections;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The one environment builder behind BOTH PTY id-spaces. <c>session.create</c> used to build its
/// own, without the FORCE_COLOR override <c>process.spawn</c> applied, so a CLI rendered monochrome
/// in a session.* terminal under an inherited NO_COLOR and in colour in a process.* one.
/// The parent environment is passed in, so nothing here touches the process environment.
/// </summary>
public sealed class PtyEnvironmentTests : IDisposable
{
    private readonly TestTempDir _temp = TestTempDir.Create("tooldir");

    public void Dispose() => _temp.Dispose();

    private static IDictionary Parent(params (string Key, string Value)[] vars)
    {
        var parent = new Hashtable();
        foreach (var (key, value) in vars) parent[key] = value;
        return parent;
    }

    [Fact]
    public void AnInheritedNoColor_IsOverriddenByForceColor()
    {
        var env = PtyEnvironment.Build(100, 30, overlay: null, Parent(("NO_COLOR", "1")));

        Assert.Equal("3", env["FORCE_COLOR"]);
        Assert.Equal("xterm-256color", env["TERM"]);
        Assert.Equal("truecolor", env["COLORTERM"]);
    }

    /// <summary>
    /// The terminal has the size, and keeps it right across a resize. The variables cannot, and a program that believes
    /// them (ncurses) draws for the first size for as long as it runs. An inherited pair is another terminal's.
    /// </summary>
    [Fact]
    public void ATerminal_GetsNoSizeVariables_NotEvenInheritedOnes()
    {
        var env = PtyEnvironment.Build(100, 30, overlay: null, Parent(("COLUMNS", "211"), ("LINES", "77")));

        Assert.False(env.ContainsKey("COLUMNS"));
        Assert.False(env.ContainsKey("LINES"));
    }

    [Fact]
    public void ASizeVariableSetForTheSession_Stays()
    {
        var overlay = new Dictionary<string, string?> { ["COLUMNS"] = "72", ["LINES"] = null };

        var env = PtyEnvironment.Build(100, 30, overlay, Parent(("COLUMNS", "211"), ("LINES", "77")));

        Assert.Equal("72", env["COLUMNS"]);
        Assert.False(env.ContainsKey("LINES"));
    }

    [Fact]
    public void AColourPreferenceSetForTheSession_Wins()
    {
        var overlay = new Dictionary<string, string?> { ["NO_COLOR"] = "1" };

        var env = PtyEnvironment.Build(80, 24, overlay, Parent());

        Assert.False(env.ContainsKey("FORCE_COLOR"));
        Assert.Equal("1", env["NO_COLOR"]);
    }

    [Fact]
    public void ADeletedSessionVariable_IsNotCopied_ButStillPinsTheColourChoice()
    {
        var overlay = new Dictionary<string, string?> { ["FORCE_COLOR"] = null, ["MINE"] = "yes" };

        var env = PtyEnvironment.Build(80, 24, overlay, Parent(("NO_COLOR", "1")));

        Assert.False(env.ContainsKey("FORCE_COLOR"));
        Assert.Equal("yes", env["MINE"]);
    }

    [Fact]
    public void TheSessionOverlay_ReplacesTheInheritedValue()
    {
        var overlay = new Dictionary<string, string?> { ["EDITOR"] = "hx" };

        var env = PtyEnvironment.Build(80, 24, overlay, Parent(("EDITOR", "vi")));

        Assert.Equal("hx", env["EDITOR"]);
        Assert.Single(env.Keys, k => string.Equals(k, "EDITOR", StringComparison.OrdinalIgnoreCase));
    }

    private string ToolDirectory(bool withTool)
    {
        var dir = _temp.Directory(Guid.NewGuid().ToString("N")[..8]);
        if (withTool)
            File.WriteAllText(Path.Combine(dir, OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"), "");
        return dir;
    }

    [Fact]
    public void ADirectoryThatShipsBctl_IsAppendedToPath_SoTheUsersToolsWin()
    {
        var dir = ToolDirectory(withTool: true);
        var sep = Path.PathSeparator;
        var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", $"a{sep}b")), dir);

        Assert.Equal($"a{sep}b{sep}{dir}", env["PATH"]);
    }

    [Fact]
    public void BctlsDirectory_IsNotAddedTwice()
    {
        var dir = ToolDirectory(withTool: true);
        var sep = Path.PathSeparator;
        var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", $"a{sep}{dir}")), dir);

        Assert.Equal($"a{sep}{dir}", env["PATH"]);
    }

    private string PosixToolDirectory()
    {
        var dir = _temp.Directory(Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(Path.Combine(dir, "bctl"), "");
        return dir;
    }

    [Fact]
    public void OnAPosixHost_BrowserIsBctl_SoAPagesOpensInTheWindowsBrowser()
    {
        var dir = PosixToolDirectory();
        var env = new Dictionary<string, string>();
        PtyEnvironment.SetBrowser(env, overlay: null, dir, posix: true);
        // The path alone: Vite and the `open` package spawn $BROWSER as one executable name.
        Assert.Equal(Path.Combine(dir, "bctl"), env["BROWSER"]);
    }

    [Fact]
    public void ABrowserAlreadyChosen_Wins_InheritedOrSetOrUnsetForTheSession()
    {
        var dir = PosixToolDirectory();
        var inherited = new Dictionary<string, string> { ["BROWSER"] = "wslview" };
        PtyEnvironment.SetBrowser(inherited, overlay: null, dir, posix: true);
        Assert.Equal("wslview", inherited["BROWSER"]);

        var unsetForSession = new Dictionary<string, string>();
        PtyEnvironment.SetBrowser(unsetForSession, new Dictionary<string, string?> { ["BROWSER"] = null }, dir, posix: true);
        Assert.False(unsetForSession.ContainsKey("BROWSER"));
    }

    [Fact]
    public void NoBrowser_OnWindows_OrWithoutTheTool()
    {
        var dir = PosixToolDirectory();
        var empty = ToolDirectory(withTool: false);
        var windows = new Dictionary<string, string>();
        PtyEnvironment.SetBrowser(windows, overlay: null, dir, posix: false);
        Assert.False(windows.ContainsKey("BROWSER"));

        var noTool = new Dictionary<string, string>();
        PtyEnvironment.SetBrowser(noTool, overlay: null, empty, posix: true);
        Assert.False(noTool.ContainsKey("BROWSER"));
    }

    [Fact]
    public void ADirectoryWithoutBctl_LeavesPathAlone()
    {
        var dir = ToolDirectory(withTool: false);
        var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", "a")), dir);

        Assert.Equal("a", env["PATH"]);
    }

    /// <summary>
    /// A terminal names the daemon that owns it, over whatever it inherited: a daemon started from
    /// another daemon's terminal must not hand its children the outer one's socket (bctl would
    /// then send $BROWSER's page to a daemon that does not know the terminal's process id).
    /// </summary>
    [Fact]
    public void SetDaemonSocket_NamesThisDaemon_OverAnInheritedOne()
    {
        var env = new Dictionary<string, string> { ["BEAGLE_DAEMON_SOCKET"] = "/run/user/1/beagle-term/local-server.sock" };
        PtyEnvironment.SetDaemonSocket(env, "/run/user/1/beagle-term/session-server.sock");
        Assert.Equal("/run/user/1/beagle-term/session-server.sock", env["BEAGLE_DAEMON_SOCKET"]);
        Assert.False(env.ContainsKey("BEAGLE_DAEMON_KEY"));

        var unbound = new Dictionary<string, string>();
        PtyEnvironment.SetDaemonSocket(unbound, null);
        Assert.Empty(unbound);
    }
}
