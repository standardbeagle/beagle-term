using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Where a local PTY starts when nobody could name a directory.
///
/// <para>
/// This used to be <c>Environment.CurrentDirectory</c> — the GUI process's own working
/// directory, which is wherever the app was launched from and is <c>C:\Windows\System32</c> for
/// an elevated or shell-activated start. The session server states the opposite rule for its own
/// PTYs, in a comment naming the same hazard: "then $HOME. Never use Environment.CurrentDirectory".
/// The two sides now agree.
/// </para>
/// </summary>
public class LocalPtyStartDirectoryTests
{
    private static string Home => System.Environment.GetFolderPath(
        System.Environment.SpecialFolder.UserProfile);

    [Fact]
    public void RequestedDirectoryWins()
    {
        // The common case: the session said where it is, and that answer is used verbatim.
        using var dir = TestTempDir.Create("pty-start");
        var requested = dir.Path;
        Assert.Equal(requested, LocalPtyTransport.ResolveStartDirectory(requested));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void UnresolvedDirectoryFallsBackToHome_NotTheProcessCwd(string? requested)
    {
        // Empty is included deliberately: an unresolved cwd reached this as "" for as long as the
        // GUI held a cached string, and `?? ` would have passed that straight to the spawn.
        Assert.Equal(Home, LocalPtyTransport.ResolveStartDirectory(requested));
    }
}
