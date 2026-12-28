using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A terminal whose program never started is ended and said to have failed to start (<see cref="ProgramNeverRan"/>). A program
/// that runs is left alone, however quiet. The two look the same from outside but for the flag the kernel keeps.
/// </summary>
public class ProgramNeverRanTests
{
    /// <summary>A program that prints nothing and does not end by itself, whether or not it is killed.</summary>
    private sealed class QuietPty : IPtyConnection
    {
        /// <summary>The ends of the program itself, and those of everything in its terminal (<see cref="PtyTermination"/> asks for both on Windows).</summary>
        public int Kills, TreeKills;
        public Stream ReaderStream { get; } = new NeverEndingStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4245;
        public int ExitCode => 0;
        public bool SupportsCancellableRead => true;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => false;
        public void Kill() => Interlocked.Increment(ref Kills);
        // The interface's own version calls Kill, so one end on Windows counted as two.
        public Task KillAsync(bool entireProcessTree = true, TimeSpan? grace = null)
        {
            Interlocked.Increment(ref entireProcessTree ? ref TreeKills : ref Kills);
            return Task.CompletedTask;
        }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }

        public void ExitNow(int code) => ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
            typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null, [code], null)!);
    }

    private sealed class Terminal : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly QuietPty Pty = new();
        public readonly TaskCompletionSource<int> Reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManagedProcess Process;
        public int Reports, Looks;

        public Terminal(bool neverRan, Action<Terminal>? atTheLook = null)
        {
            Process = new ManagedProcess(new ProcessModel
            {
                Id = "never-ran", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "claude", Name = "claude", Cols = 80, Rows = 24,
                StartedAt = DateTime.UtcNow,
            }, Pty, (_, _, code) => { Interlocked.Increment(ref Reports); Reported.TrySetResult(code); })
            {
                StartClock = Clock,
                DrainClock = Clock,
                NeverRanProbe = _ => { Interlocked.Increment(ref Looks); atTheLook?.Invoke(this); return neverRan; },
            };
            Process.StartReading();
        }

        /// <summary>Runs the clock until the end is reported: what is left of the output is waited for first.</summary>
        public async Task<int> EndAsync()
        {
            var until = DateTime.UtcNow + TestTimeouts.Hang;
            while (!Reported.Task.IsCompleted)
            {
                Assert.True(DateTime.UtcNow < until, "the end was never reported");
                Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10);
            }
            return await Reported.Task;
        }

        public void Dispose() => Process.Dispose();
    }

    [Fact]
    public async Task AProgramThatNeverStarted_IsEnded_AndSaidToHaveNeverRun_ThoughItCannotBeKilled()
    {
        using var t = new Terminal(neverRan: true);
        t.Clock.Advance(ProgramNeverRan.Limit - TimeSpan.FromSeconds(1));
        Assert.Equal(0, t.Looks);
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, t.Looks);
        Assert.True(t.Process.IsRunning);

        t.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.True(t.Process.NeverRan);
        Assert.False(t.Process.ExitCodeKnown);
        var endedOnce = (1, OperatingSystem.IsWindows() ? 1 : 0);
        Assert.Equal(endedOnce, (t.Pty.Kills, t.Pty.TreeKills));
        await t.EndAsync();
        t.Pty.ExitNow(137); // the kill lands after all: nothing more to say
        t.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, t.Reports);
        Assert.Equal(endedOnce, (t.Pty.Kills, t.Pty.TreeKills));
    }

    [Fact]
    public void AProgramThatRunsAndSaysNothing_IsLeftAlone_AndNotLookedAtAgain()
    {
        using var t = new Terminal(neverRan: false);
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(1, t.Looks);
        Assert.Equal((0, 0), (t.Pty.Kills, t.Pty.TreeKills));
        Assert.True(t.Process.IsRunning);
    }

    [Fact]
    public async Task AProgramThatEndsAsItIsLookedAt_KeepsItsOwnEnd()
    {
        using var t = new Terminal(neverRan: true, atTheLook: x => { if (x.Looks == 2) x.Pty.ExitNow(3); });
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, t.Looks);

        Assert.False(t.Process.NeverRan);
        Assert.Equal((0, 0), (t.Pty.Kills, t.Pty.TreeKills));
        Assert.Equal(3, await t.EndAsync());
    }

    /// <summary>The job-control parent makes a copy of itself for a moment when its program ends.</summary>
    [Fact]
    public void ACopyThatIsGoneASecondLater_IsNoStuckStart()
    {
        using var t = new Terminal(neverRan: true);
        t.Process.NeverRanProbe = _ => Interlocked.Increment(ref t.Looks) == 1;
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(2, t.Looks);
        Assert.Equal((0, 0), (t.Pty.Kills, t.Pty.TreeKills));
        Assert.True(t.Process.IsRunning);
    }

    [Fact]
    public void OneThatEndedBefore_OrWasClosed_IsNotLookedAt()
    {
        using (var ended = new Terminal(neverRan: true))
        {
            ended.Pty.ExitNow(0);
            ended.Clock.Advance(ProgramNeverRan.Limit);
            Assert.Equal(0, ended.Looks);
        }
        var closed = new Terminal(neverRan: true);
        closed.Dispose();
        closed.Clock.Advance(ProgramNeverRan.Limit);
        Assert.Equal(0, closed.Looks);
    }

    [Theory]
    [InlineData("77 (a) b) S 5 77 77 0 -1 4194368 0", true)] // 0x400040
    [InlineData("77 (sh) D 5 77 77 0 -1 64 0", true)]
    [InlineData("77 (sh) S 5 77 77 0 -1 4194304 0", false)] // it has become its program
    [InlineData("77 (sh) S 6 77 77 0 -1 64 0", false)] // another's child: the number was given out again
    [InlineData("77 (sh) Z 5 77 77 0 -1 64 0", false)] // it has ended
    [InlineData("77 (sh) S 5", false)]
    [InlineData("", false)]
    public void TheKernelsFlagDecides(string stat, bool copy)
    {
        var line = ProcStat.Parse(Encoding.UTF8.GetBytes(stat + " 0 0 0 7 3 0 0 20 0 1 0 500 1000 200 0\n"));
        Assert.Equal(copy, line is { } read && ProgramNeverRan.IsCopyOf(read, 5));
    }

    [Theory]
    [InlineData("59 0x1 0x2", Architecture.X64, true)]
    [InlineData("322 0x1", Architecture.X64, true)]
    [InlineData("221 0x1", Architecture.Arm64, true)]
    [InlineData("59 0x1", Architecture.Arm64, false)]
    [InlineData("61 0xffffffffffffffff 0x7ffd", Architecture.X64, false)] // bash waits for what the script started
    [InlineData("running\n", Architecture.X64, false)]
    [InlineData("", Architecture.X64, false)]
    public void AJobIsStuckOnlyInsideExec(string syscall, Architecture on, bool stuck) => Assert.Equal(stuck, ProgramNeverRan.IsInExec(syscall, on));

    /// <summary>bash runs a script without a <c>#!</c> line in the copy it made of itself: it runs, and is left alone.</summary>
    [SkippableFact]
    public async Task AScriptWithoutAFirstLine_IsRunByBashItself_AndIsNoStuckStart()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the flag is Linux's");
        if (JobControlParent.FindBash() is not { } bash) throw new SkipException("no bash");
        using var dir = TestTempDir.Create("never-ran");
        var script = Path.Combine(dir.Path, "deploy");
        await File.WriteAllTextAsync(script, "echo up\nwhile :; do sleep 1; done\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var env = new Dictionary<string, string>();
        var (app, args) = JobControlParent.Wrap(bash, script, null, env);
        // In a terminal, as the daemon runs it: without one bash has no job control and makes no group for the job.
        var pty = await PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            Name = "never-ran-test", Cols = 80, Rows = 24, Cwd = dir.Path, App = app, CommandLine = args, Environment = env,
        }, CancellationToken.None);
        try
        {
            var (output, buffer) = ("", new byte[256]);
            while (!output.Contains("up", StringComparison.Ordinal))
            {
                var read = await pty.ReaderStream.ReadAsync(buffer).AsTask().WaitAsync(TestTimeouts.Hang);
                Assert.True(read > 0, $"the script ended: {output}");
                output += Encoding.UTF8.GetString(buffer, 0, read);
            }
            var job = JobControlParent.ProgramOf(pty.Pid);
            Assert.NotNull(job);
            Assert.True(ProgramNeverRan.IsCopyOf(job.Value, pty.Pid)); // by the flag alone it would be ended
            Assert.False(ProgramNeverRan.IsStuckJob(job.Value, pty.Pid));
        }
        finally
        {
            PtyTermination.Terminate(pty, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(7));
            pty.Dispose();
        }
    }

    [Fact]
    public async Task ATerminalThatIsBeingHandedOver_IsNotJudged_UntilThatIsCalledOff()
    {
        using var t = new Terminal(neverRan: true);
        Assert.True(await t.Process.FreezeAsync(TestTimeouts.Hang));
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, t.Looks);

        await t.Process.ThawAsync();
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(t.Process.NeverRan);
    }

    /// <summary>The handover starts between the last look and the word.</summary>
    [Fact]
    public void AHandoverThatStartsDuringTheLastLook_KeepsTheTerminal()
    {
        using var t = new Terminal(neverRan: true, atTheLook: x => { if (x.Looks == 2) _ = x.Process.FreezeAsync(TestTimeouts.Hang); });
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(2, t.Looks);
        Assert.False(t.Process.NeverRan);
        Assert.Equal((0, 0), (t.Pty.Kills, t.Pty.TreeKills));
    }

    [Fact]
    public async Task AStartCalledFailed_IsNotHandedToAnotherDaemon()
    {
        using var t = new Terminal(neverRan: true);
        t.Clock.Advance(ProgramNeverRan.Limit);
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(t.Process.NeverRan);

        Assert.False(await t.Process.FreezeAsync(TestTimeouts.Hang));
        Assert.False(t.Process.IsFrozen);
    }

    /// <summary>A subshell is a copy of its shell that never becomes a program: the state a stuck start is in.</summary>
    [SkippableFact]
    public async Task ARealCopyIsTold_FromARealProgram()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the flag is Linux's");
        using var shell = Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "( while :; do sleep 1; done ) & echo $!; wait" }, RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory,
        })!;
        try
        {
            var copy = int.Parse((await shell.StandardOutput.ReadLineAsync().WaitAsync(TestTimeouts.Hang))!);
            Assert.True(ProgramNeverRan.IsCopyOf(copy, shell.Id));
            Assert.False(ProgramNeverRan.IsCopyOf(shell.Id, Environment.ProcessId));
        }
        finally { shell.Kill(entireProcessTree: true); }
    }
}
