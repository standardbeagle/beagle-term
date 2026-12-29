using System.Text;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's PTY spawn (<see cref="PortaPtySpawn"/>). Porta.Pty 1.0.7 opened a Linux PTY with output processing
/// off, so a program's "\n" reached the window as a bare line feed and plain output drew a staircase, and it left the
/// master inheritable, so every later child held every other terminal's master open. The spawn used to repair both
/// (an <c>stty opost onlcr</c> wrapper, <c>PtyCloexec</c>); Porta.Pty 2.2.x does both itself, and these hold it to that.
/// </summary>
public class PortaPtySpawnTests
{
    private static readonly TimeSpan Budget = TestTimeouts.Hang;

    [SkippableFact]
    public async Task ALineFeed_ReachesTheScreenAsCarriageReturnLineFeed_FromTheFirstWrite()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the missing translation is Porta.Pty's Linux termios");
        var options = new PtyOptions
        {
            App = "/bin/sh",
            CommandLine = ["-c", "printf 'one\\ntwo\\n'; stty -a"],
            Cols = 120,
            Rows = 30,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["TERM"] = "xterm-256color" },
        };

        using var pty = await PortaPtySpawn.SpawnAsync(options, CancellationToken.None).WaitAsync(Budget);
        var text = await Task.Run(() => ReadToEnd(pty)).WaitAsync(Budget);

        Assert.Contains("one\r\ntwo\r\n", text);
        Assert.DoesNotContain("-onlcr", text);
    }

    [SkippableFact]
    public async Task TheMaster_IsCloseOnExec_SoNoOtherChildInheritsIt()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "close-on-exec is a Unix property");
        using var pty = await PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            App = "/bin/sh",
            CommandLine = ["-c", "exec sleep 30"],
            Cols = 80,
            Rows = 24,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" },
        }, CancellationToken.None).WaitAsync(Budget);

        var flags = -1;
        Assert.True(PortaDescriptor.Of(pty)!.With(fd => { flags = fcntl(fd, FGetFd, 0); return true; }));
        Assert.True(flags >= 0, "F_GETFD failed");
        Assert.NotEqual(0, flags & FdCloexec);
    }

    [SkippableFact]
    public async Task TheProgramIsSpawnedItself_NotUnderAShellWrapper()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "reads the child's argv from /proc");
        using var pty = await PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            App = "sleep",
            CommandLine = ["30"],
            Cols = 80,
            Rows = 24,
            Cwd = AppContext.BaseDirectory,
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" },
        }, CancellationToken.None).WaitAsync(Budget);

        var deadline = DateTime.UtcNow + Budget;
        string cmdline;
        do
        {
            cmdline = File.ReadAllText($"/proc/{pty.Pid}/cmdline").Replace('\0', ' ').Trim();
            if (cmdline == "sleep 30") break;
            await Task.Delay(20);
        } while (DateTime.UtcNow < deadline);
        Assert.Equal("sleep 30", cmdline);
    }

    private const int FGetFd = 1;
    private const int FdCloexec = 1;

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);

    private static string ReadToEnd(IPtyConnection pty)
    {
        var sb = new StringBuilder();
        var buffer = new byte[4096];
        while (true)
        {
            int n;
            // A Linux master reads EIO once the slave's last holder is gone: that is the end of the output.
            try { n = pty.ReaderStream.Read(buffer, 0, buffer.Length); }
            catch (IOException) { break; }
            if (n <= 0) break;
            sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
        }
        return sb.ToString();
    }
}
