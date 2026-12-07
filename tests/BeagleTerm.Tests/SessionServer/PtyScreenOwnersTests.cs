using System.Diagnostics;
using BeagleTerm.SessionServer;
using XTerm;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's answer to "who is drawing" for nested alternate screens: the youngest live process of
/// the PTY's foreground process group, named by pid and start time (PtyScreenOwners).
/// </summary>
public class PtyScreenOwnersTests
{
    [Fact]
    public void ParseStat_ReadsStateGroupAndStart_PastACommWithSpacesAndParens()
    {
        var stat = "4242 (vim (my) file) S 4000 4100 4000 34816 4100 4194304 1 2 3 4 5 6 7 8 20 0 1 0 987654 1000 200";
        var parsed = PtyScreenOwners.ParseStat(stat);
        Assert.Equal(new PtyScreenOwners.Stat('S', 4100, 987654), parsed);
    }

    [Fact]
    public void ParseStat_RefusesAShortLine()
    {
        Assert.Null(PtyScreenOwners.ParseStat("1 (x) S 0 0"));
        Assert.Null(PtyScreenOwners.ParseStat("garbage"));
    }

    [Fact]
    public void NoForegroundGroup_NamesNobody()
    {
        var owners = new PtyScreenOwners(() => -1, Environment.ProcessId);
        Assert.Null(owners.Current());
    }

    [Fact]
    public void AProcessIsAliveUntilItExits_AndAReusedPidIsNotTheSameProgram()
    {
        if (!OperatingSystem.IsLinux()) return; // /proc

        using var child = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        try
        {
            var stat = PtyScreenOwners.ReadStat(child.Id);
            Assert.NotNull(stat);
            var owners = new PtyScreenOwners(() => -1, Environment.ProcessId);
            var owner = new ScreenOwner(child.Id, stat!.Value.Start);
            Assert.True(owners.IsAlive(owner));
            Assert.False(owners.IsAlive(owner with { StartTime = owner.StartTime + 1 }));

            child.Kill();
            Assert.True(child.WaitForExit(TestTimeouts.Hang));
            Assert.False(owners.IsAlive(owner));
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    [Fact]
    public void TheYoungestProcessOfTheForegroundGroup_IsTheOwner()
    {
        if (!OperatingSystem.IsLinux()) return; // /proc

        // A child of this process, in this process's group: under a root that is the child itself,
        // the only member of the group is the child.
        using var child = Process.Start(new ProcessStartInfo("sleep", "30") { UseShellExecute = false })!;
        try
        {
            var group = PtyScreenOwners.ReadStat(child.Id)!.Value.Group;
            var owners = new PtyScreenOwners(() => group, child.Id);
            var owner = owners.Current();
            Assert.Equal(child.Id, owner?.Pid);
            Assert.True(owners.IsAlive(owner!.Value));
        }
        finally
        {
            child.Kill();
            child.WaitForExit(TestTimeouts.Hang);
        }
    }
}
