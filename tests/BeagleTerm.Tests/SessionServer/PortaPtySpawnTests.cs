using System.Text;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's PTY spawn (<see cref="PortaPtySpawn"/>). Porta.Pty opens a Linux PTY with output processing off, so a
/// program's "\n" reached the window as a bare line feed and plain output drew a staircase; the spawn turns it back on
/// before the program runs.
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
            Cwd = Path.GetTempPath(),
            Environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["TERM"] = "xterm-256color" },
        };

        using var pty = await PortaPtySpawn.SpawnAsync(options, CancellationToken.None).WaitAsync(Budget);
        var text = await Task.Run(() => ReadToEnd(pty)).WaitAsync(Budget);

        Assert.Contains("one\r\ntwo\r\n", text);
        Assert.DoesNotContain("-onlcr", text);
    }

    [Fact]
    public void TheProgramStaysTheProgram_ItsArgumentsUntouched()
    {
        var options = new PtyOptions { App = "devkey", CommandLine = ["list", "a b", "$HOME"] };

        PortaPtySpawn.WithOutputProcessing(options);

        Assert.Equal("/bin/sh", options.App);
        Assert.Equal(["-c", PortaPtySpawn.OutputProcessingScript, "devkey", "list", "a b", "$HOME"], options.CommandLine);
    }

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
