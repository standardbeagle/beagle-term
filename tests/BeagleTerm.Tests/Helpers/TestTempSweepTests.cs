using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A test host's temp root outlives the host when its exit handler never runs (killed by the runner, or
/// by vstest when it is slow to exit); the next host removes it, and nothing whose owner may still be
/// alive. The rule is <c>scripts/run-temp.ps1</c>'s: pid plus start time on this machine.
/// </summary>
public sealed class TestTempSweepTests : IDisposable
{
    private readonly DirectoryInfo _temp = TestTemp.CreateSubdirectory("sweep-");

    public void Dispose()
    {
        try { _temp.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Root(string name, object? owner)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp.FullName, TestTemp.TestHostPrefix + name)).FullName;
        File.WriteAllText(Path.Combine(dir, "beagle-test-x.db"), "x");
        if (owner is not null) File.WriteAllText(Path.Combine(dir, "owner.json"), JsonSerializer.Serialize(owner));
        return dir;
    }

    private static long StartTicksOf(Process p) => p.StartTime.ToUniversalTime().Ticks;

    /// <summary>
    /// A child that has run and exited, with the start time it had: what an exited owner's
    /// <c>owner.json</c> records. <paramref name="onceTheChildMayExit"/> runs at the earliest moment the
    /// child is allowed to exit, which is where a loaded machine can let it finish and be reaped.
    /// </summary>
    private static (int Pid, long StartTicks) ExitedChild(Action<Process>? onceTheChildMayExit = null)
    {
        // The child waits on its stdin, so it is still there while its start time is read; closing
        // stdin is what lets it exit.
        using var child = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { OperatingSystem.IsWindows() ? "/c" : "-c", OperatingSystem.IsWindows() ? "set /p x=" : "read x" },
            UseShellExecute = false,
            RedirectStandardInput = true,
        })!;
        var startTicks = StartTicksOf(child);
        child.StandardInput.Close();
        onceTheChildMayExit?.Invoke(child);
        Assert.True(child.WaitForExit(TestTimeouts.Hang), "the child never exited");
        return (child.Id, startTicks);
    }

    [Fact]
    public void ARootWhoseOwnerHasExited_IsRemoved()
    {
        var (pid, startTicks) = ExitedChild();
        var root = Root("gone", new { pid, startTicks, machine = Environment.MachineName });

        Assert.Equal(1, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.False(Directory.Exists(root));
    }

    /// <summary>
    /// The exited-owner case above once failed under load: its child ran <c>exit 0</c> and was reaped
    /// before its start time was read, and <c>Process.StartTime</c> threw. This forces that ordering:
    /// the child is waited for and reaped at the first moment it may exit.
    /// </summary>
    [Fact]
    public void AnExitedChild_HasItsStartTime_EvenWhenItIsReapedAtTheFirstMomentItMayExit()
    {
        var (pid, startTicks) = ExitedChild(child => Assert.True(child.WaitForExit(TestTimeouts.Hang), "the child never exited"));

        Assert.True(pid > 0);
        Assert.True(startTicks > 0);
    }

    [Fact]
    public void ARootWhosePidNowBelongsToAnotherProcess_IsRemoved()
    {
        using var other = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { OperatingSystem.IsWindows() ? "/c" : "-c", OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >NUL" : "exec sleep 30" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        try
        {
            var reused = Root("reused-other", new
            {
                pid = other.Id,
                startTicks = StartTicksOf(other) - TimeSpan.TicksPerHour,
                machine = Environment.MachineName,
            });

            Assert.Equal(1, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
            Assert.False(Directory.Exists(reused));
        }
        finally
        {
            try { other.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            other.WaitForExit(TestTimeouts.Hang);
        }
    }

    [Fact]
    public void ALiveOwnersRoot_AndOneWithNoCheckableOwner_AreKept()
    {
        using var self = Process.GetCurrentProcess();
        var live = Root("live", new { pid = Environment.ProcessId, startTicks = StartTicksOf(self), machine = Environment.MachineName });
        var elsewhere = Root("elsewhere", new { pid = 1, startTicks = 0L, machine = "another-machine" });
        var noOwner = Root("no-owner", owner: null);

        Assert.Equal(0, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(elsewhere));
        Assert.True(Directory.Exists(noOwner));
    }

    [Fact]
    public void ARootWithNoCheckableOwner_IsRemovedOnceItIsADayOld()
    {
        var noOwner = Root("old", owner: null);
        Directory.SetLastWriteTimeUtc(noOwner, DateTime.UtcNow - TimeSpan.FromHours(25));

        Assert.Equal(1, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.False(Directory.Exists(noOwner));
    }

    [Fact]
    public void OnlyTestHostRootsAreLookedAt()
    {
        var other = Directory.CreateDirectory(Path.Combine(_temp.FullName, "beagle-run-20261220-abc")).FullName;
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow - TimeSpan.FromDays(3));

        Assert.Equal(0, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void ALeftoverOfAnEarlierProcessWithThisPid_IsRemoved()
    {
        using var self = Process.GetCurrentProcess();
        var leftover = Root("same-pid", new
        {
            pid = Environment.ProcessId,
            startTicks = StartTicksOf(self) - TimeSpan.TicksPerHour,
            machine = Environment.MachineName,
        });

        Assert.Equal(1, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.False(Directory.Exists(leftover));
    }

    /// <summary>A root an earlier build's host left under its old name goes by the same rule.</summary>
    [Fact]
    public void ARootWithTheOldName_IsSweptToo()
    {
        var (pid, startTicks) = ExitedChild();
        var old = Directory.CreateDirectory(Path.Combine(_temp.FullName, TestTemp.OldTestHostPrefix + "1-x")).FullName;
        File.WriteAllText(Path.Combine(old, "owner.json"),
            JsonSerializer.Serialize(new { pid, startTicks, machine = Environment.MachineName }));

        Assert.Equal(1, TestTemp.SweepDeadTestHostRoots(_temp.FullName));
        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public void AnOwnedDirectory_IsPrivate_NamesItsOwner_AndIsKeptWhileItLives()
    {
        var a = TestTemp.CreateOwnedDirectory(_temp.FullName, ShortSocketDir.Prefix + "x-");
        var b = TestTemp.CreateOwnedDirectory(_temp.FullName, ShortSocketDir.Prefix + "x-");

        Assert.NotEqual(a, b);
        Assert.True(File.Exists(Path.Combine(a, "owner.json")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(a));
        Assert.Equal(TestTemp.OwnerState.Alive, TestTemp.OwnerStateOf(a));
        Assert.Equal(0, TestTemp.SweepDeadOwnedDirectories(_temp.FullName, ShortSocketDir.Prefix));
        Assert.True(Directory.Exists(a));
    }

    /// <summary>A killed host never disposes its short socket directories; the next host's sweep takes them.</summary>
    [Fact]
    public void ShortSocketDirectories_OfAGoneOwner_AreSwept_AndNothingElse()
    {
        var (pid, startTicks) = ExitedChild();
        var gone = Directory.CreateDirectory(Path.Combine(_temp.FullName, ShortSocketDir.Prefix + "gone")).FullName;
        File.WriteAllText(Path.Combine(gone, "owner.json"),
            JsonSerializer.Serialize(new { pid, startTicks, machine = Environment.MachineName }));
        var hostRoot = Root("not-a-socket-dir", new { pid, startTicks, machine = Environment.MachineName });

        // Someone else's directory that happens to start the same: no owner to prove gone, however old.
        var foreign = Directory.CreateDirectory(Path.Combine(_temp.FullName, ShortSocketDir.Prefix + "foreign")).FullName;
        Directory.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(1, TestTemp.SweepDeadOwnedDirectories(_temp.FullName, ShortSocketDir.Prefix, onlyProvenDead: true));
        Assert.False(Directory.Exists(gone));
        Assert.True(Directory.Exists(hostRoot));
        Assert.True(Directory.Exists(foreign));
    }
}
