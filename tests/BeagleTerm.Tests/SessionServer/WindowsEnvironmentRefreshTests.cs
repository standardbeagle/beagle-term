using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <see cref="WindowsEnvironmentRefresh.RebuildPath"/>: the PATH the daemon takes when the user's changes - Explorer's
/// order (Machine, then User, expanded), then what the daemon had beyond those.
/// </summary>
public sealed class WindowsEnvironmentRefreshTests
{
    private static string Expand(string s) => s.Replace("%USERPROFILE%", @"C:\Users\u", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void AnEntryInstalledAfterTheDaemonStarted_IsAdded_AndTheDaemonsOwnEntriesKept()
    {
        var rebuilt = WindowsEnvironmentRefresh.RebuildPath(
            machine: @"C:\Windows\system32;C:\Windows",
            user: @"%USERPROFILE%\.local\bin;C:\Users\u\AppData\Roaming\npm",
            current: @"C:\Windows\system32;C:\Windows;C:\Program Files\BeagleTerm",
            Expand);

        Assert.Equal(@"C:\Windows\system32;C:\Windows;C:\Users\u\.local\bin;C:\Users\u\AppData\Roaming\npm;C:\Program Files\BeagleTerm",
            rebuilt);
    }

    [Fact]
    public void Duplicates_DifferingInCaseOrATrailingSeparator_AppearOnce()
    {
        var rebuilt = WindowsEnvironmentRefresh.RebuildPath(@"C:\Tools\", @"c:\tools;C:\Other", @"C:\TOOLS;C:\Other\", Expand);

        Assert.Equal(@"C:\Tools\;C:\Other", rebuilt);
    }

    [Fact]
    public void AnUnreadableScope_LeavesWhatTheOtherAndTheDaemonHave()
    {
        Assert.Equal(@"C:\a;C:\b", WindowsEnvironmentRefresh.RebuildPath(null, @"C:\a", @"C:\b", Expand));
        Assert.Equal(@"C:\b", WindowsEnvironmentRefresh.RebuildPath(null, null, @"C:\b", Expand));
    }
}
