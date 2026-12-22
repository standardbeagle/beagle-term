using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// On a host with no runtime directory the daemon's socket directory is a predictable name in <c>/tmp</c>, and another user
/// can make it first. What they put there is not the daemon's word: a pid file that names one of our own processes got it
/// killed at the next restart, a FIFO in its place held the connect for ever, and an upgrade read out the key beside a
/// planted socket and sent it there.
/// </summary>
public sealed class PlantedEndpointFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine("/tmp", "btpe-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<Process> _started = [];

    public PlantedEndpointFilesTests()
    {
        if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(_dir, (UnixFileMode)0x1C0);
    }

    public void Dispose()
    {
        foreach (var p in _started)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Process Sh(string script)
    {
        var psi = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        var p = Process.Start(psi)!;
        _started.Add(p);
        return p;
    }

    private void Kill() => Assert.True(
        Sh($"SOCK='{_dir}/session-server.sock'; {RemoteConnectionBase.KillDaemonByPidFileScript}").WaitForExit(TestTimeouts.Hang),
        "the stop waits on what is in place of the pid file");

    private string PidFile => Path.Combine(_dir, "session-server.pid");

    [SkippableFact]
    public void TheDaemonItsOwnPidFileNames_IsStopped()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var daemon = Sh("exec sleep 300");
        File.WriteAllText(PidFile, $"{daemon.Id}\n");

        Kill();

        Assert.True(daemon.WaitForExit(TestTimeouts.Hang));
    }

    /// <summary>A link stands for what a test cannot make: a file this user does not own. Neither is read.</summary>
    [SkippableFact]
    public void AProcessALinkedPidFileNames_IsNotSignalled()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        var bystander = Sh("exec sleep 300");
        var elsewhere = Path.Combine(_dir, "elsewhere");
        File.WriteAllText(elsewhere, $"{bystander.Id}\n");
        File.CreateSymbolicLink(PidFile, elsewhere);

        Kill();

        Assert.False(bystander.HasExited);
    }

    [SkippableFact]
    public void AFifoInPlaceOfThePidFile_HoldsNothingUp()
    {
        Skip.If(OperatingSystem.IsWindows(), "a POSIX shell script");
        Assert.True(Sh($"mkfifo '{PidFile}'").WaitForExit(TestTimeouts.Hang));

        Kill();
    }

    /// <summary>No script reads the pid file by itself: the check is in one place.</summary>
    [Fact]
    public void EveryScriptReadsThePidFile_TheOneCheckedWay()
    {
        foreach (var script in new[]
        {
            RemoteConnectionBase.KillDaemonByPidFileScript, RemoteConnectionBase.RemoteStaleSocketCleanupScript,
            RemoteConnectionBase.RemoteSocketPidReadScript, RemoteConnectionBase.StopUnboundDaemonScript,
        })
            Assert.DoesNotContain("$(cat ", script);
    }

    [SkippableFact]
    public async Task AnUpgrade_SendsTheKeyToNoSocketInADirectoryOthersCanWriteIn()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix modes");
        var socketPath = Path.Combine(_dir, "session-server.sock");
        using var planted = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        planted.Bind(new UnixDomainSocketEndPoint(socketPath));
        planted.Listen(1);
        File.WriteAllText(socketPath + ".key", "the-key");
        File.SetUnixFileMode(_dir, (UnixFileMode)0x1FF); // 0777
        var heard = ReadAllAsync(planted);

        var (code, line) = await LiveUpgradeClient.RequestAsync(local: false, socketPath, command: null).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, code);
        Assert.Contains("unsafe", line);
        planted.Dispose();
        Assert.DoesNotContain("the-key", await heard.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>What the first client sends before it goes, answering nothing.</summary>
    private static async Task<string> ReadAllAsync(Socket listener)
    {
        var heard = new StringBuilder();
        try
        {
            using var client = await listener.AcceptAsync();
            var buffer = new byte[4096];
            var n = await client.ReceiveAsync(buffer); // the first line is where the key would be
            heard.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        return heard.ToString();
    }
}
