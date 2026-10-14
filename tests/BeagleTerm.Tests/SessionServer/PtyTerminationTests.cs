using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;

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
