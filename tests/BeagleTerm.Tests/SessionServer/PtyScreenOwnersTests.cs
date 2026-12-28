using System.Diagnostics;
using System.Runtime.InteropServices;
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
        var parsed = ProcStat.Parse(System.Text.Encoding.UTF8.GetBytes(stat))!.Value;
        Assert.Equal(('S', 4100, 987654L), (parsed.State, parsed.Group, parsed.Start));
    }

    [Fact]
    public void ParseStat_RefusesAShortLine()
    {
        Assert.Null(ProcStat.Parse("1 (x) S 0 0"u8));
        Assert.Null(ProcStat.Parse("garbage"u8));
    }

    [Fact]
    public void NoForegroundGroup_NamesNobody()
    {
        var owners = new PtyScreenOwners(() => -1, Environment.ProcessId);
        Assert.Null(owners.Current());
    }

    /// <summary>
    /// A short-lived child in a process group of its own (<c>setsid</c>), killed AS A GROUP and reaped
    /// on dispose, however the test ends: an assertion that throws must not leave a <c>sleep</c>
    /// behind on the runner. The sleep outlives any assertion here and ends by itself regardless.
    /// </summary>
    private sealed class ChildGroup : IDisposable
    {
        public Process Process { get; }

        public ChildGroup()
        {
            // setsid execs the sleep in place (the child is not a group leader), so the pid is the
            // sleep's and it leads its own group and session.
            Process = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("setsid"), "sleep 5") { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false })!;
        }

        public int Pid => Process.Id;

        public void Kill()
        {
            kill(-Pid, SigKill); // the whole group
            Process.WaitForExit(TestTimeouts.Hang); // reaped, so it is not a zombie either
        }

        public void Dispose()
        {
            try { if (!Process.HasExited) Kill(); }
            finally { Process.Dispose(); }
        }

        private const int SigKill = 9;

        [DllImport("libc", SetLastError = true)]
        private static extern int kill(int pid, int sig);
    }

    /// <summary>The child's stat once setsid has made it its group's leader (it races the exec).</summary>
    private static PtyScreenOwners.Stat StatOnceLeading(ChildGroup child)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (true)
        {
            if (PtyScreenOwners.ReadStat(child.Pid) is { Group: var g } stat && g == child.Pid) return stat;
            Assert.True(DateTime.UtcNow < deadline, "the child never led its own process group");
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void AProcessIsAliveUntilItExits_AndAReusedPidIsNotTheSameProgram()
    {
        if (!OperatingSystem.IsLinux()) return; // /proc

        using var child = new ChildGroup();
        var stat = StatOnceLeading(child);
        var owners = new PtyScreenOwners(() => -1, Environment.ProcessId);
        var owner = new ScreenOwner(child.Pid, stat.Start);
        Assert.True(owners.IsAlive(owner));
        Assert.False(owners.IsAlive(owner with { StartTime = owner.StartTime + 1 }));

        child.Kill();
        Assert.False(owners.IsAlive(owner));
    }

    [Fact]
    public void TheYoungestProcessOfTheForegroundGroup_IsTheOwner()
    {
        if (!OperatingSystem.IsLinux()) return; // /proc

        // The child leads a group of its own, so under it as the root it is the group's only member.
        using var child = new ChildGroup();
        var group = StatOnceLeading(child).Group;
        var owners = new PtyScreenOwners(() => group, child.Pid);
        var owner = owners.Current();
        Assert.Equal(child.Pid, owner?.Pid);
        Assert.True(owners.IsAlive(owner!.Value));
    }
}
