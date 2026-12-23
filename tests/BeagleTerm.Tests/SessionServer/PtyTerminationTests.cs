using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>process.kill</c> and <c>session.close</c> must end the child even when it ignores the polite
/// kill — on Linux Porta.Pty only sends SIGHUP, and a program that ignores it used to be reported
/// "killed" and keep running with nothing left that could reach it. The hard kill is injected here
/// (the real one only ever signals this daemon's own Linux children), so this runs anywhere.
/// </summary>
public sealed class PtyTerminationTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(50);

    [SkippableFact]
    public async Task OnWindows_ClosingATerminal_EndsWhatRanInIt_NotJustTheShell()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows PTY behaviour");
        // Measured before the fix: the provider's Kill ended the shell and a `ping -t` it had
        // started kept running, owned by nothing.
        using var pty = await PtyProvider.SpawnAsync(new PtyOptions
        {
            Name = "tree-kill", Cols = 80, Rows = 24, Cwd = Environment.CurrentDirectory,
            App = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            CommandLine = ["-NoProfile", "-Command", "& ping.exe -t 127.0.0.1"],
            Environment = new Dictionary<string, string>(),
        }, CancellationToken.None);
        _ = Task.Run(async () => { var buf = new byte[4096]; try { while (await pty.ReaderStream.ReadAsync(buf) > 0) { } } catch { } });

        System.Diagnostics.Process? child = null;
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (child is null && DateTime.UtcNow < deadline)
        {
            child = System.Diagnostics.Process.GetProcessesByName("PING")
                .FirstOrDefault(p => PtyTermination.WindowsParentOf(p.Id) == pty.Pid);
            if (child is null) await Task.Delay(200);
        }
        Skip.If(child is null, "the shell never started its child (cannot exercise the kill)");

        PtyTermination.Terminate(pty, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));

        Assert.True(child!.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds), "the shell's child outlived the terminal");
    }

    [SkippableFact]
    public void OnWindows_TheParentCheckNamesOnlyThisProcessesOwnChildren()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows parent lookup");
        using var own = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            FileName = Path.Combine(Environment.SystemDirectory, "ping.exe"),
            Arguments = "-n 30 127.0.0.1", UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            Assert.Equal(Environment.ProcessId, PtyTermination.WindowsParentOf(own.Id));
            // This process is not its own parent's child: a pid that is not ours is never claimed.
            Assert.NotEqual(Environment.ProcessId, PtyTermination.WindowsParentOf(Environment.ProcessId));
        }
        finally
        {
            own.Kill();
            own.WaitForExit(5_000);
        }
    }

    [Fact]
    public void AChildThatHonoursThePoliteKill_IsNeverKilledHard()
    {
        var pty = new StubbornPty { ExitsOnPoliteKill = true };
        var hardKills = 0;

        var outcome = PtyTermination.Terminate(pty, Short, Short, _ => { hardKills++; return true; });

        Assert.Equal(PtyTermination.Outcome.Exited, outcome);
        Assert.True(pty.PolitelyKilled);
        Assert.Equal(0, hardKills);
    }

    [Fact]
    public void AChildThatIgnoresThePoliteKill_IsKilledHard()
    {
        var pty = new StubbornPty();
        int? killedPid = null;

        var outcome = PtyTermination.Terminate(pty, Short, Short, pid =>
        {
            killedPid = pid;
            pty.Exited = true;
            return true;
        });

        Assert.Equal(PtyTermination.Outcome.Forced, outcome);
        Assert.Equal(pty.Pid, killedPid);
    }

    [Fact]
    public void AnExitThatIsNeverConfirmed_IsReportedAsSuch_NotAsKilled()
    {
        var pty = new StubbornPty();

        var outcome = PtyTermination.Terminate(pty, Short, Short, _ => true);

        Assert.Equal(PtyTermination.Outcome.Unconfirmed, outcome);
    }

    [Fact]
    public void AStrictStop_StillReportsARefusedPoliteKill()
    {
        var pty = new StubbornPty { RefuseKill = true };

        Assert.Throws<IOException>(() =>
            PtyTermination.Terminate(pty, Short, Short, _ => true, rethrowRefusedKill: true));
    }

    [Fact]
    public void TheRealHardKill_NeverSignalsAProcessThatIsNotThisDaemonsChild()
    {
        // The test host's own pid is nobody's child of ours; neither is a made-up one.
        Assert.False(PtyTermination.HardKillOwnChild(Environment.ProcessId));
        Assert.False(PtyTermination.HardKillOwnChild(4242));
    }

    private sealed class StubbornPty : IPtyConnection
    {
        public bool ExitsOnPoliteKill { get; init; }
        public bool RefuseKill { get; init; }
        public bool PolitelyKilled { get; private set; }
        public volatile bool Exited;

        public Stream ReaderStream { get; } = new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => Exited;

        public void Kill()
        {
            if (RefuseKill) throw new IOException("kill refused");
            PolitelyKilled = true;
            if (ExitsOnPoliteKill) Exited = true;
        }

        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
