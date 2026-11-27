using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Panes;

/// <summary>
/// Every terminal looks like a tmux pane when the payload carries the shim: TMUX in tmux's shape,
/// TMUX_PANE, and the shim directory FIRST on PATH — and not at all without the shim, when the
/// session opted out, or when the session set TMUX itself.
/// </summary>
public sealed class FakeTmuxEnvironmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "beagle-faketmux-" + Guid.NewGuid().ToString("N"));
    private readonly string _bare = Path.Combine(Path.GetTempPath(), "beagle-faketmux-bare-" + Guid.NewGuid().ToString("N"));
    private string ShimDir => Path.Combine(_dir, FakeTmuxEnvironment.ShimDirName);

    public FakeTmuxEnvironmentTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FakeTmuxEnvironment.ShimPath(_dir))!);
        File.WriteAllText(FakeTmuxEnvironment.ShimPath(_dir), "");
        Directory.CreateDirectory(_bare);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_bare, recursive: true); } catch (IOException) { }
    }

    private static string Sep => Path.PathSeparator.ToString();

    private static Dictionary<string, string> Env(params (string Key, string Value)[] vars)
    {
        var env = new Dictionary<string, string> { ["PATH"] = string.Join(Sep, "/usr/bin", "/bin") };
        foreach (var (k, v) in vars) env[k] = v;
        return env;
    }

    [Fact]
    public void WithTheShim_TheTerminalIsAPane()
    {
        var env = Env();
        FakeTmuxEnvironment.Apply(env, overlay: null, paneId: "%4", directory: _dir, daemonPid: 4242);

        Assert.Equal("%4", env["TMUX_PANE"]);
        var tmux = env["TMUX"].Split(',');
        Assert.Equal(3, tmux.Length);
        Assert.Equal(Path.Combine(ShimDir, "default"), tmux[0]);
        Assert.Equal("4242", tmux[1]);
        Assert.Equal("0", tmux[2]);
        Assert.Equal(ShimDir, env["PATH"].Split(Path.PathSeparator)[0]);
        Assert.EndsWith(string.Join(Sep, "/usr/bin", "/bin"), env["PATH"]);
    }

    [Fact]
    public void APane_SaysItRendersHyperlinks()
    {
        // TMUX alone makes agy (and other supports-hyperlinks users) print raw, hard-wrapped URLs.
        var env = Env();
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);
        Assert.Equal("1", env[FakeTmuxEnvironment.ForceHyperlinkVar]);
    }

    [Fact]
    public void AHyperlinkChoiceTheUserMade_Stays()
    {
        var inherited = Env((FakeTmuxEnvironment.ForceHyperlinkVar, "0"));
        FakeTmuxEnvironment.Apply(inherited, null, "%1", _dir);
        Assert.Equal("0", inherited[FakeTmuxEnvironment.ForceHyperlinkVar]);

        var session = Env();
        var overlay = new Dictionary<string, string?> { [FakeTmuxEnvironment.ForceHyperlinkVar] = "0" };
        FakeTmuxEnvironment.Apply(session, overlay, "%1", _dir);
        Assert.False(session.ContainsKey(FakeTmuxEnvironment.ForceHyperlinkVar));
    }

    [Fact]
    public void TheDaemonsOwnPid_IsTheDefault()
    {
        var env = Env();
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);
        Assert.Equal(Environment.ProcessId.ToString(), env["TMUX"].Split(',')[1]);
    }

    [Fact]
    public void WithoutTheShim_NothingChanges()
    {
        var env = Env();
        var before = new Dictionary<string, string>(env);
        FakeTmuxEnvironment.Apply(env, null, "%1", _bare);
        Assert.Equal(before, env);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData(" off ")]
    public void TheOptOut_TurnsItOff(string value)
    {
        var env = Env((FakeTmuxEnvironment.OptOutVar, value));
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);
        Assert.False(env.ContainsKey("TMUX"));
        Assert.False(env.ContainsKey("TMUX_PANE"));
        Assert.DoesNotContain(ShimDir, env["PATH"]);
    }

    [Fact]
    public void AnyOtherOptOutValue_LeavesItOn()
    {
        var env = Env((FakeTmuxEnvironment.OptOutVar, "on"));
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);
        Assert.Equal("%1", env["TMUX_PANE"]);
    }

    [Fact]
    public void ASessionThatSetTmuxItself_IsLeftAlone()
    {
        var env = Env(("TMUX", "/tmp/tmux-1000/default,77,0"));
        var overlay = new Dictionary<string, string?> { ["TMUX"] = "/tmp/tmux-1000/default,77,0" };
        FakeTmuxEnvironment.Apply(env, overlay, "%1", _dir);
        Assert.Equal("/tmp/tmux-1000/default,77,0", env["TMUX"]);
        Assert.False(env.ContainsKey("TMUX_PANE"));
    }

    [Fact]
    public void AnInheritedTmux_IsOverwritten()
    {
        // A daemon started from inside a real tmux: its terminals are not panes of that tmux.
        var env = Env(("TMUX", "/tmp/tmux-1000/default,77,0"), ("TMUX_PANE", "%0"));
        FakeTmuxEnvironment.Apply(env, overlay: new Dictionary<string, string?>(), "%9", _dir);
        Assert.StartsWith(Path.Combine(ShimDir, "default") + ",", env["TMUX"]);
        Assert.Equal("%9", env["TMUX_PANE"]);
    }

    [Fact]
    public void TheShimDirectory_IsOnPathOnce_AndFirst()
    {
        var env = Env();
        env["PATH"] = string.Join(Sep, "/usr/bin", ShimDir, "/bin", ShimDir + Path.DirectorySeparatorChar);
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);
        FakeTmuxEnvironment.Apply(env, null, "%1", _dir);

        var entries = env["PATH"].Split(Path.PathSeparator);
        Assert.Equal([ShimDir, "/usr/bin", "/bin"], entries);
    }

    [Fact]
    public void MakeToolsExecutable_IsANoOpOnWindows_AndWithoutTools()
    {
        Assert.Equal(0, PtyEnvironment.MakeToolsExecutable(_bare));
        Assert.Equal(0, PtyEnvironment.MakeToolsExecutable(""));
        if (OperatingSystem.IsWindows()) Assert.Equal(0, PtyEnvironment.MakeToolsExecutable(_dir));
    }

    [SkippableFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void MakeToolsExecutable_RestoresTheBitAnArchiveDropped()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes");
        var ctl = Path.Combine(_dir, "beaglectl");
        File.WriteAllText(ctl, "");
        var readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(ctl, readable);
        File.SetUnixFileMode(FakeTmuxEnvironment.ShimPath(_dir), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        Assert.Equal(2, PtyEnvironment.MakeToolsExecutable(_dir));
        Assert.Equal(readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute,
            File.GetUnixFileMode(ctl));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(FakeTmuxEnvironment.ShimPath(_dir)));
        Assert.Equal(0, PtyEnvironment.MakeToolsExecutable(_dir));
    }

    [Fact]
    public void AnEmptyPath_BecomesTheShimDirectory()
    {
        var env = new Dictionary<string, string>();
        FakeTmuxEnvironment.PrependPath(env, ShimDir);
        Assert.Equal(ShimDir, env["PATH"]);
    }
}
