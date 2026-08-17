using BeagleTerm.Sessions;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Path rules belong to the SESSION's host, not to the process asking. These pin the two things
/// that silently produce wrong answers when taken from ambient state: case sensitivity, and the
/// <c>~</c> alias.
/// </summary>
public sealed class PathDialectTests
{
    // --- case sensitivity ---------------------------------------------------

    [Fact]
    public void Posix_IsCaseSensitive_EvenWhenTheGuiIsWindows()
    {
        // The failure this prevents: `OperatingSystem.IsWindows() ? OrdinalIgnoreCase : Ordinal`
        // in a Windows GUI attached to a Linux session, making /srv/App == /srv/app. A
        // containment check then passes for a directory that is not the one it names.
        var posix = PathDialect.Posix();

        Assert.False(posix.PathEquals("/srv/App", "/srv/app"));
        Assert.False(posix.IsUnder("/srv/App/x", "/srv/app"));
        Assert.Equal(StringComparison.Ordinal, posix.Comparison);
    }

    [Fact]
    public void Windows_IsCaseInsensitive_EvenWhenTheGuiIsLinux()
    {
        var win = PathDialect.Windows();

        Assert.True(win.PathEquals(@"C:\Users\Andy", @"c:\users\andy"));
        Assert.True(win.IsUnder(@"C:\Users\Andy\src", @"c:\users\andy"));
    }

    [Fact]
    public void UnknownPlatform_FallsBackToCaseSensitive()
    {
        // Erring toward Ordinal refuses an uncertain match instead of inventing one.
        Assert.False(PathDialect.For("Bespoke9000").PathEquals("/a/B", "/a/b"));
    }

    // --- separators and absoluteness ---------------------------------------

    [Theory]
    [InlineData("/srv/app", true)]
    [InlineData("srv/app", false)]
    [InlineData(@"C:\srv", false)] // a Windows path is NOT absolute on a POSIX host
    public void Posix_Absoluteness(string path, bool expected)
        => Assert.Equal(expected, PathDialect.Posix().IsAbsolute(path));

    [Theory]
    [InlineData(@"C:\srv", true)]
    [InlineData("C:/srv", true)]
    [InlineData(@"\\server\share", true)]
    [InlineData("/srv/app", false)] // ...and vice versa
    [InlineData(@"srv\app", false)]
    public void Windows_Absoluteness(string path, bool expected)
        => Assert.Equal(expected, PathDialect.Windows().IsAbsolute(path));

    [Fact]
    public void Join_UsesTheSessionsSeparator_NotTheHosts()
    {
        Assert.Equal("/home/andy/src", PathDialect.Posix().Join("/home/andy", "src"));
        Assert.Equal(@"C:\Users\andy\src", PathDialect.Windows().Join(@"C:\Users\andy\", @"\src"));
    }

    // --- the ~ alias --------------------------------------------------------

    [Fact]
    public void Expand_ResolvesAgainstTheSessionsHome()
    {
        var wsl = PathDialect.Posix(home: "/home/andy");

        Assert.Equal("/home/andy", wsl.Expand("~"));
        Assert.Equal("/home/andy/src", wsl.Expand("~/src"));
        Assert.Equal("/srv/other", wsl.Expand("/srv/other"));
    }

    [Fact]
    public void Expand_WithoutAHome_ReturnsNullRatherThanGuessing()
    {
        // Only the session's host knows its home. A GUI-side guess is how `~` became the GUI's
        // own home directory on a remote session.
        Assert.Null(PathDialect.Posix().Expand("~/src"));
    }

    [Fact]
    public void TwoSessionsInTheirOwnHomes_RenderIdenticallyButAreNotEqual()
    {
        // The exact trap the E2E comparisons fell into: both prompts read "~".
        var wsl = PathDialect.Posix(home: "/home/andy");
        var win = PathDialect.Windows(home: @"C:\Users\andy");

        Assert.Equal("~", wsl.Collapse("/home/andy"));
        Assert.Equal("~", win.Collapse(@"C:\Users\andy"));

        // Same rendering, different directories on different machines.
        Assert.NotEqual(wsl.Expand("~"), win.Expand("~"));
    }

    [Fact]
    public void Collapse_OnlyAtASegmentBoundary()
    {
        var d = PathDialect.Posix(home: "/home/andy");

        Assert.Equal("~/src", d.Collapse("/home/andy/src"));
        // /home/andy2 is a different user, not a child of /home/andy.
        Assert.Equal("/home/andy2", d.Collapse("/home/andy2"));
    }

    [Fact]
    public void Cmd_HasNoHomeAlias()
    {
        // cmd.exe expands nothing, so `~` there is a literal directory name.
        var cmd = PathDialect.Windows(ShellFamily.Cmd, home: @"C:\Users\andy");

        Assert.False(cmd.SupportsHomeAlias);
        Assert.False(cmd.IsHomeAlias("~"));
        Assert.Equal("~", cmd.Expand("~"));
        Assert.Equal(@"C:\Users\andy", cmd.Collapse(@"C:\Users\andy"));
    }

    [Fact]
    public void PathEquals_TreatsAnAliasAndItsExpansionAsTheSameDirectory()
    {
        var d = PathDialect.Posix(home: "/home/andy");
        Assert.True(d.PathEquals("~/src", "/home/andy/src"));
    }

    [Fact]
    public void IsUnder_RequiresASegmentBoundary()
    {
        var d = PathDialect.Posix();
        Assert.True(d.IsUnder("/srv/app/sub", "/srv/app"));
        Assert.True(d.IsUnder("/srv/app", "/srv/app"));
        Assert.False(d.IsUnder("/srv/apps", "/srv/app"));
    }

    // --- built from what the session reports --------------------------------

    [Theory]
    [InlineData("Win32NT", null, false)]
    [InlineData("Unix", null, true)]
    public void For_DerivesCasingFromTheReportedPlatform(string platform, string? shell, bool caseSensitive)
        => Assert.Equal(caseSensitive, PathDialect.For(platform, shell).CaseSensitive);

    [Theory]
    [InlineData("/usr/bin/zsh", ShellFamily.Posix)]
    [InlineData("/bin/bash", ShellFamily.Posix)]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe", ShellFamily.PowerShell)]
    [InlineData(@"C:\Windows\System32\cmd.exe", ShellFamily.Cmd)]
    public void For_ClassifiesTheShellFromItsLeafName(string shell, ShellFamily expected)
        => Assert.Equal(expected, PathDialect.For(shell.Contains(':') ? "Win32NT" : "Unix", shell).Shell);

    [Fact]
    public void SessionLocation_ResolvesCwdInItsOwnDialect()
    {
        var wsl = new SessionLocation
        {
            Cwd = "~/src", Home = "/home/andy", Platform = "Unix", Shell = "/bin/bash"
        };
        Assert.Equal("/home/andy/src", wsl.AbsoluteCwd);

        // An alias with no reported home is unresolvable — null, never a local substitute.
        Assert.Null(new SessionLocation { Cwd = "~", Platform = "Unix" }.AbsoluteCwd);

        // A Windows path reported by a POSIX session is not absolute there.
        Assert.Null(new SessionLocation { Cwd = @"C:\Users\andy", Platform = "Unix" }.AbsoluteCwd);
    }
}
