using System.Runtime.Versioning;
using System.Text;
using Porta.Pty;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.ProcessExit;

/// <summary>
/// A command that exits immediately must report the code it exited with. Porta.Pty watches the
/// child from its own constructor, so such a command raises ProcessExited before ManagedProcess can
/// subscribe; the code is still on the connection and has to be read from there.
/// </summary>
public class ProcessExitCodeTests
{
    /// <summary>A connection whose child is already gone and whose exit event nobody saw.</summary>
    private sealed class AlreadyExitedPty(int exitCode, Stream? output = null, int exitSignal = 0) : IPtyConnection
    {
        public Stream ReaderStream { get; } = output ?? new MemoryStream();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4243;
        public int ExitCode => exitCode;
        public int ExitSignal => exitSignal;
#pragma warning disable CS0067 // The point: the event fired before anyone subscribed, so it never fires again.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }

    private static ProcessModel Model() => new()
    {
        Id = "p-fast",
        SessionManagerId = "sm",
        Kind = ProcessKind.Pty,
        Command = "sh",
        Name = "sh",
        StartedAt = DateTime.UtcNow,
    };

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    [InlineData(127)]
    public async Task AChildThatExitedBeforeSubscription_ReportsItsOwnExitCode_PromptlyAndNotZero(int code)
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new ManagedProcess(Model(), new AlreadyExitedPty(code),
            (_, _, c) => exited.TrySetResult(c));

        process.AttachAndStartReading(null);

        // Well inside the five seconds the read loop used to wait for an event that was not coming.
        // How soon is a budget (reported, never failed); the code is the verdict.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(code, await exited.Task.WaitAsync(TestTimeouts.Hang));
        PerfBudget.Check("exit reported for a child that exited before subscription", sw.Elapsed, TimeSpan.FromSeconds(3));
        Assert.Equal(code, process.Model.ExitCode);
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
    }

    /// <summary>
    /// A program a signal ended has no exit code of its own: the library says 0 and the signal apart, and 0 alone read
    /// as a run that passed. It is reported as a shell would, which <c>RunOutcome</c> knows (137: killed).
    /// </summary>
    [SkippableTheory]
    [InlineData("kill -KILL $$", 137)]
    [InlineData("kill -TERM $$", 143)]
    [InlineData("exit 3", 3)]
    public async Task AProgramEndedByASignal_IsNotReportedAsZero(string script, int code)
    {
        Skip.If(OperatingSystem.IsWindows(), "signals are Unix-only");
        var connection = await PortaPtySpawn.SpawnAsync(new PtyOptions
        {
            Name = "sh", App = "/bin/sh", CommandLine = ["-c", "sleep 0.2; " + script], Cols = 80, Rows = 24,
            Cwd = AppContext.BaseDirectory, Environment = new Dictionary<string, string>(),
        }, CancellationToken.None);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new ManagedProcess(Model(), connection, (_, _, c) => exited.TrySetResult(c));
        process.AttachAndStartReading(null);
        Assert.Equal(code, await exited.Task.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>
    /// A crash that dumped core has the eighth bit of its wait status set (0x8b: SIGSEGV with a dump), which is no part of
    /// the signal. By value and not with a program that crashes: a crash made on purpose is a core dump and a crash alarm
    /// on the machine that runs the tests. This is the decoding for a terminal taken over in a live upgrade; for the
    /// others Porta.Pty does the same itself, and programs that really end by a signal are in the test above.
    /// </summary>
    [Theory]
    [SupportedOSPlatform("linux")] // AdoptedPtyConnection is; the decoding is arithmetic and holds anywhere
    [InlineData(0x8b, 139)] // SIGSEGV, core dumped
    [InlineData(0x0b, 139)] // SIGSEGV, no core
    [InlineData(0x86, 134)] // SIGABRT, core dumped
    [InlineData(0x09, 137)]
    [InlineData(0x0300, 3)]
    [InlineData(0x8b00, 139)] // a shell that says its program crashed: an exit code of its own
    [InlineData(0, 0)]
    public async Task AWaitStatus_IsReportedAsAShellWould_WithOrWithoutACoreDump(int status, int reported)
    {
        var (code, signal) = AdoptedPtyConnection.Ended(status);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new ManagedProcess(Model(), new AlreadyExitedPty(code, exitSignal: signal),
            (_, _, c) => exited.TrySetResult(c));
        process.AttachAndStartReading(null);
        Assert.Equal(reported, await exited.Task.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>
    /// On Windows the output does not end with the program, so nothing ever looked for the code: a command that was
    /// over before the daemon listened (<c>cmd /c echo ready</c>) stayed "running" for good.
    /// </summary>
    [Fact]
    public async Task AChildThatExitedBeforeSubscription_IsReported_WhenItsOutputNeverEnds()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var process = new ManagedProcess(Model(), new AlreadyExitedPty(4, new NeverEndingStream()),
            (_, _, c) => exited.TrySetResult(c));

        process.AttachAndStartReading(null);

        Assert.Equal(4, await exited.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
    }

    /// <summary>A Windows terminal whose program is over: what it wrote is still in the pipe, and the pipe stays open.</summary>
    [Fact]
    public async Task WhatAnEndedProgramStillHadInThePipe_ArrivesBeforeItsExit()
    {
        var pty = new OpenPty { Ended = true };
        pty.Write("ready\r\n");
        ManagedProcess? process = null;
        var screenAtExit = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        process = new ManagedProcess(Model(), pty, (_, _, _) => screenAtExit.TrySetResult(process!.ScreenTextForSummary(5)));
        using var _ = process;

        process.AttachAndStartReading(null);

        Assert.Contains("ready", await screenAtExit.Task.WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>The program ends as the daemon asks: the event and the answer both tell of it, and it is reported once.</summary>
    [Fact]
    public async Task AnExitToldByTheEventAndByTheAnswer_IsReportedOnce()
    {
        var reports = 0;
        var pty = new OpenPty();
        pty.EndsWhenAsked = true;
        using var process = new ManagedProcess(Model(), pty, (_, _, _) => Interlocked.Increment(ref reports));

        process.AttachAndStartReading(null);
        await process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, pty.Raised); // the event did fire while the daemon asked
        pty.RaiseExited(); // and once more, after the report

        Assert.Equal(1, Volatile.Read(ref reports));
        Assert.Equal(4, process.Model.ExitCode);
    }

    /// <summary>A live upgrade that is called off reads on: an end nobody told of meanwhile is asked for again.</summary>
    [Fact]
    public async Task AnExitMissedWhileFrozen_IsReportedAfterTheThaw()
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pty = new OpenPty();
        using var process = new ManagedProcess(Model(), pty, (_, _, c) => exited.TrySetResult(c));
        process.AttachAndStartReading(null);
        Assert.True(await process.FreezeAsync(TestTimeouts.Hang), "the read did not stop");

        pty.Ended = true;
        await process.ThawAsync();

        Assert.Equal(4, await exited.Task.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
    }

    /// <summary>A terminal whose output never ends by itself, as on Windows; its program ends (code 4) when the test says so.</summary>
    private sealed class OpenPty : IPtyConnection
    {
        private readonly System.IO.Pipelines.Pipe _output = new();
        public volatile bool Ended;
        /// <summary>The program ends between the question and its answer, and the event says so on the way.</summary>
        public bool EndsWhenAsked;
        public int Raised;

        public OpenPty() => ReaderStream = _output.Reader.AsStream();
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public bool SupportsCancellableRead => true;
        public int Pid => 4246;
        public int ExitCode => 4;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;

        public void Write(string text) => _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask().Wait(TestTimeouts.Hang);

        public bool WaitForExit(int ms)
        {
            if (EndsWhenAsked && !Ended)
            {
                Ended = true;
                RaiseExited();
            }
            return Ended;
        }

        public void RaiseExited()
        {
            Raised++;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                binder: null, args: [4], culture: null)!);
        }

        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }
}
