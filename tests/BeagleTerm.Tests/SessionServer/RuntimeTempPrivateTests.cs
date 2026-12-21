using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The runtime temp sweep lists only this app's private runtime temp directory, never the shared <c>$TMPDIR</c>. It
/// used to list <c>$TMPDIR</c> and delete <c>dotnet-diagnostic-*</c>, <c>clr-debug-pipe-*</c> and
/// <c>CoreFxPipe_PSHost.*</c> entries by name. That tied an internal process to outside state, and a name match in a
/// shared directory can remove another instance's or another user's live endpoint. This app's processes are launched
/// with <c>TMPDIR</c> pointing at <c>&lt;socket dir&gt;/rt</c> instead, and put the user's own value back at startup.
/// </summary>
public class RuntimeTempPrivateTests : IDisposable
{
    // Short on purpose: <dir>/rt must leave room for an endpoint name in a 107-byte socket path, and a runner's
    // $TMPDIR can be deep enough that nothing under it does. So on Unix this is a 0700 directory directly in /tmp.
    private readonly string _bd = ShortPrivateDirectory();

    private static string ShortPrivateDirectory()
    {
        if (OperatingSystem.IsWindows()) return Directory.CreateTempSubdirectory("btrt").FullName;
        var dir = Path.Combine("/tmp", "btrt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return dir;
    }

    public void Dispose()
    {
        try { Directory.Delete(_bd, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [SkippableFact]
    public void TheSweep_NeverListsTheSharedTempDirectory()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the sweep runs on Linux only");
        var dir = RuntimeTempSweeper.SweepDirectory();

        Assert.NotEqual(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), dir is null ? null : Path.TrimEndingDirectorySeparator(dir));
        if (dir is not null) Assert.Equal("rt", Path.GetFileName(dir));
    }

    [Fact]
    public void TheRemoteStart_LaunchesTheDaemonWithThePrivateTempDir_AndRestoresItsOwn()
    {
        var script = RemoteConnectionBase.DaemonStartScript("~/.beagle-term/workspace-server", "workspace-server", 10);

        var launch = script.IndexOf("--daemon </dev/null", StringComparison.Ordinal);
        var redirect = script.IndexOf("TMPDIR=\"$_RT\"; export TMPDIR", StringComparison.Ordinal);
        var restore = script.IndexOf("unset BEAGLE_USER_TMPDIR", StringComparison.Ordinal);
        Assert.True(redirect >= 0 && redirect < launch, "TMPDIR is pointed at $_BD/rt before the launch");
        Assert.True(restore > launch, "the start script's own TMPDIR is restored after the launch");
    }

    [SkippableFact]
    public void TheLaunchScript_PointsTmpdirAtAPrivateDirectory_AndCarriesTheUsersValue()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var output = RunSh(
            $"_BD='{_bd}'; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript +
            "echo \"in=$TMPDIR|$BEAGLE_USER_TMPDIR\"; " + RemoteConnectionBase.RuntimeTempRestoreScript +
            "echo \"out=$TMPDIR|${BEAGLE_USER_TMPDIR-none}\"");

        Assert.Contains($"in={_bd}/rt|+/user/tmp", output);
        Assert.Contains("out=/user/tmp|none", output);
        Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(Path.Combine(_bd, "rt")) & (UnixFileMode)0x1FF);
    }

    [SkippableFact]
    public void TheLaunchScript_SaysTheUserHadNoTmpdir_AndUnsetsItAgain()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var output = RunSh(
            $"_BD='{_bd}'; unset TMPDIR; " + RemoteConnectionBase.RuntimeTempLaunchScript +
            "echo \"in=$BEAGLE_USER_TMPDIR\"; " + RemoteConnectionBase.RuntimeTempRestoreScript +
            "echo \"out=${TMPDIR-unset}\"");

        Assert.Contains("in=-", output);
        Assert.Contains("out=unset", output);
    }

    [SkippableFact]
    public void TheLaunchScript_LeavesTmpdirAlone_WhenTheDirectoryIsALink()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_bd, "elsewhere")).FullName;
        var bd = Path.Combine(_bd, "b");
        Directory.CreateDirectory(bd);
        File.CreateSymbolicLink(Path.Combine(bd, "rt"), elsewhere);

        var output = RunSh(
            $"_BD='{bd}'; TMPDIR=/user/tmp; " + RemoteConnectionBase.RuntimeTempLaunchScript + "echo \"in=$TMPDIR\"");

        Assert.Contains("in=/user/tmp", output);
    }

    private static string RunSh(string script)
    {
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds), "sh did not exit");
        return stdout.Result + stderr.Result;
    }
}
