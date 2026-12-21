using System.Text;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Ctrl+Z in a terminal with no shell behind it (a command launched straight from the command bar)
/// used to hang the program for good: Claude Code gave the terminal back, sent itself SIGTSTP — which
/// Linux discards for an orphaned process group — and waited for a SIGCONT nobody sends.
/// </summary>
public sealed class ShelllessSuspendTests
{
    [Fact]
    public void LeadsOwnSession_IsReadPastAParenthesisedComm()
    {
        Assert.True(ShelllessSuspend.LeadsOwnSession(4242, "4242 (we (ird) name) S 1 4242 4242 34816 4242 0"));
    }

    [Fact]
    public void AShellsJob_DoesNotLeadItsSession()
    {
        // A job under an interactive shell: its own group, the shell's session.
        Assert.False(ShelllessSuspend.LeadsOwnSession(5000, "5000 (vim) T 4999 5000 4242 34816 5000 0"));
    }

    [Fact]
    public void Garbage_DoesNotLeadAnything()
    {
        Assert.False(ShelllessSuspend.LeadsOwnSession(1, "no parens here"));
        Assert.False(ShelllessSuspend.LeadsOwnSession(1, "1 (x) S 0"));
    }

    // Keys are read with head, not `read -n1`: bash's read turns ISIG back on, and ^Z would then be
    // eaten by the line discipline as a (discarded) signal instead of reaching the program, which is
    // not what a raw-mode program like Claude Code sees. Traps run between commands, so every wait is
    // a loop of short sleeps.
    private const string Wait = "for i in $(seq 100); do sleep 0.1; done";

    [SkippableFact]
    public async Task OnLinux_AProgramThatSuspendsItselfWithNoShell_IsResumed()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux job control");

        // Claude Code's shape: raw keys; on ^Z give the terminal back, catch SIGCONT, stop the own
        // group, wait; on resume take the terminal back.
        var output = await RunAndPressCtrlZ(
            "stty raw -echo; echo READY; head -c1 >/dev/null; stty sane; " +
            "trap 'stty raw -echo; echo RESUMED; exit 0' CONT; kill -TSTP 0; echo WAITING; " +
            Wait + "; echo NEVER-RESUMED",
            until: "RESUMED", within: TestTimeouts.Hang);

        Assert.Contains("RESUMED", output);
    }

    [SkippableFact]
    public async Task OnLinux_AProgramThatUsesCtrlZAsAKey_IsNotSignalled()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux job control");

        // An editor's undo: ^Z read raw, terminal kept raw. A SIGCONT here would be a spurious one.
        var output = await RunAndPressCtrlZ(
            "trap 'echo SPURIOUS-SIGCONT' CONT; stty raw -echo; echo READY; head -c1 >/dev/null; " +
            "echo UNDID; " + Wait,
            until: "SPURIOUS-SIGCONT", within: ShelllessSuspend.Window);

        Assert.Contains("UNDID", output);
        Assert.DoesNotContain("SPURIOUS-SIGCONT", output);
    }

    private static async Task<string> RunAndPressCtrlZ(string script, string until, TimeSpan within)
    {
        using var pty = await PtyProvider.SpawnAsync(new PtyOptions
        {
            Name = "shellless-suspend", Cols = 80, Rows = 24, Cwd = AppContext.BaseDirectory,
            App = "/bin/bash", CommandLine = ["-c", script],
            Environment = new Dictionary<string, string>(),
        }, CancellationToken.None);

        var output = new StringBuilder();
        _ = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                int n;
                while ((n = await pty.ReaderStream.ReadAsync(buf)) > 0)
                    lock (output) output.Append(Encoding.UTF8.GetString(buf, 0, n));
            }
            catch { }
        });

        async Task<bool> Saw(string marker, TimeSpan bound)
        {
            var deadline = DateTime.UtcNow + bound;
            while (DateTime.UtcNow < deadline)
            {
                lock (output) if (output.ToString().Contains(marker)) return true;
                await Task.Delay(25);
            }
            return false;
        }

        try
        {
            Assert.True(await Saw("READY", TestTimeouts.Hang), "script never started");

            byte[] ctrlZ = [0x1A];
            ShelllessSuspend.WatchIfSuspendKey(pty.Pid, ctrlZ, "test");
            pty.WriterStream.Write(ctrlZ);
            pty.WriterStream.Flush();

            await Saw(until, within);
            lock (output) return output.ToString();
        }
        finally
        {
            pty.Kill();
        }
    }
}
