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
public sealed class PtyEnvironmentTests
{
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
        Assert.Equal("100", env["COLUMNS"]);
        Assert.Equal("30", env["LINES"]);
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

    private static string ToolDirectory(bool withTool)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagle-tooldir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        if (withTool)
            File.WriteAllText(Path.Combine(dir, OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl"), "");
        return dir;
    }

    [Fact]
    public void ADirectoryThatShipsBeaglectl_IsAppendedToPath_SoTheUsersToolsWin()
    {
        var dir = ToolDirectory(withTool: true);
        try
        {
            var sep = Path.PathSeparator;
            var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", $"a{sep}b")), dir);

            Assert.Equal($"a{sep}b{sep}{dir}", env["PATH"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void BeaglectlsDirectory_IsNotAddedTwice()
    {
        var dir = ToolDirectory(withTool: true);
        try
        {
            var sep = Path.PathSeparator;
            var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", $"a{sep}{dir}")), dir);

            Assert.Equal($"a{sep}{dir}", env["PATH"]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ADirectoryWithoutBeaglectl_LeavesPathAlone()
    {
        var dir = ToolDirectory(withTool: false);
        try
        {
            var env = PtyEnvironment.Build(80, 24, null, Parent(("PATH", "a")), dir);

            Assert.Equal("a", env["PATH"]);
        }
        finally { Directory.Delete(dir, true); }
    }
}
