using System.Reflection;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The periodic process-index prune must never take a process whose exit has not been reported.
///
/// A PTY's exit event marks the model Exited at once, but <c>onExited</c> — which sends
/// <c>process.exited</c> to the owner — runs only when the read loop ends, and on Windows ConPTY
/// the reader does not see EOF when the child exits: the loop drains until its 2s cancel. The
/// prune read "Exited" as "reported", removed the owner inside that window, and the notification
/// that followed had nobody to go to. Measured in a full E2E run: exit at ~09:22:55.0, prune at
/// 55.457, <c>process.exited</c> logged at 57.028 and never seen by the GUI — a pwsh that had
/// accepted <c>exit</c> stayed "running" in its terminal. One sweep every 2 minutes against a 2s
/// window is why it struck one test in a hundred, a different one each run.
/// </summary>
public class ExitNotificationSweepTests
{
    [Fact]
    public async Task Prune_LeavesAnExitedProcessWhoseExitIsStillDraining()
    {
        var pty = new OpenReaderPty();
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new ManagedProcess(NewModel("p-draining"), pty,
            onExited: (_, _, code) => reported.TrySetResult(code));
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);
        process.AttachAndStartReading(null);

        // The child exits; its reader stays open, as a ConPTY reader does.
        pty.RaiseExited(0);
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
        Assert.False(process.ExitReported);

        Assert.Equal(0, handler.PruneExitedProcesses());

        // Once the drain ends the exit is reported, and only then may the prune take it.
        Assert.Equal(0, await reported.Task.WaitAsync(TestTimeouts.Hang));
        await WaitUntilAsync(() => process.ExitReported, TestTimeouts.Hang);
        Assert.Equal(1, handler.PruneExitedProcesses());

        process.Dispose();
    }

    [Fact]
    public void Prune_TakesADisposedExitedProcess_TheBackstopItExistsFor()
    {
        var pty = new OpenReaderPty();
        var process = new ManagedProcess(NewModel("p-disposed"), pty, onExited: null);
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);
        process.AttachAndStartReading(null);

        process.Dispose();

        Assert.True(process.ExitReported);
        Assert.Equal(1, handler.PruneExitedProcesses());
    }

    /// <summary>
    /// What a caller waits for before it says a process has ended (a /claude handover): not the exit, which the model has at
    /// once, but the end of everything the daemon does about it.
    /// </summary>
    [Fact]
    public async Task ExitSettled_WaitsForTheReport_NotForTheExit()
    {
        var pty = new OpenReaderPty();
        ManagedProcess? process = null;
        bool? settledDuringReport = null;
        process = new ManagedProcess(NewModel("p-settling"), pty,
            onExited: (_, _, _) => settledDuringReport = process!.ExitSettled.IsCompleted);
        process.AttachAndStartReading(null);

        pty.RaiseExited(0);
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
        Assert.False(process.ExitSettled.IsCompleted);

        await process.ExitSettled.WaitAsync(TestTimeouts.Hang);
        Assert.False(settledDuringReport);
        process.Dispose();
    }

    [Fact]
    public void ExitSettled_CompletesForADisposedProcess_WhichReportsNothing()
    {
        var process = new ManagedProcess(NewModel("p-let-go"), new OpenReaderPty(), onExited: null);
        process.AttachAndStartReading(null);
        process.Dispose();
        Assert.True(process.ExitSettled.IsCompleted);
    }

    /// <summary>
    /// Output reached EOF while the child lived on (the read loop then gives up waiting for an
    /// exit), and the child exited later. Only the read loop ever reported an exit, and it had
    /// already ended without a code — so <c>onExited</c> never ran: no <c>process.exited</c>, an
    /// operation record stuck at Running, a suspension entry never removed. The exit event now
    /// reports when it arrives second.
    /// </summary>
    [Fact]
    public async Task ExitAfterTheReadLoopEnded_IsStillReported_Once()
    {
        var pty = new EofThenLaterExitPty();
        var reports = 0;
        var reported = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new ManagedProcess(NewModel("p-late-exit"), pty, onExited: (_, _, code) =>
        {
            Interlocked.Increment(ref reports);
            reported.TrySetResult(code);
        })
        { ExitWaitPolls = 1 };
        process.AttachAndStartReading(null);

        // The read loop ends with nothing known: not reported, and not prunable (not Exited).
        await WaitUntilAsync(() => process.ExitReported, TestTimeouts.Hang);
        Assert.NotEqual(ProcessModelState.Exited, process.Model.State);
        Assert.False(reported.Task.IsCompleted);

        pty.ExitNow(9);

        Assert.Equal(9, await reported.Task.WaitAsync(TestTimeouts.Hang));
        Assert.True(process.ExitReported);
        pty.ExitNow(9); // a duplicate event changes nothing
        Assert.Equal(1, Volatile.Read(ref reports));

        process.Dispose();
    }

    /// <summary>
    /// A process disposed wholesale (its manager swept or stopped) never reaches OnProcessExited,
    /// and the prune took its index entry but left its operation record Running — a state Reap
    /// never collects — for the daemon's lifetime.
    /// </summary>
    [Fact]
    public void Prune_OfADisposedProcess_FinishesItsOperationRecord()
    {
        var operations = new OperationStore();
        var pty = new OpenReaderPty();
        var process = new ManagedProcess(NewModel("p-swept"), pty, onExited: null);
        var handler = new ProcessRpcHandler(new(), new(), operations: operations);
        handler.SeedProcessForTest(process);
        operations.Begin("process", "p-swept", "sm", "pwsh");
        process.AttachAndStartReading(null);

        process.Dispose();

        Assert.Equal(1, handler.PruneExitedProcesses());
        Assert.Equal(0, operations.RunningCount);
        var op = operations.Get(OperationStore.IdForProcess("p-swept"))!;
        Assert.True(op.IsDone);
        // Nobody heard how it ended: no code, never a -1 of the bookkeeping's own.
        Assert.Null(op.ExitCode);
        Assert.Equal((BeagleTerm.Utilities.RunOutcome.Unknown, BeagleTerm.Utilities.RunOutcome.ExitUnknown), (op.Outcome!.Outcome, op.Outcome.Cause));
    }

    /// <summary>
    /// The prune kept its own shorter copy of the exit bookkeeping and never forgot the tmux pane:
    /// a terminal disposed with its swept manager stayed in list-panes, and %N kept resolving to a
    /// process that no longer existed.
    /// </summary>
    [Fact]
    public void Prune_OfADisposedProcess_ForgetsItsPane()
    {
        var pty = new OpenReaderPty();
        var process = new ManagedProcess(NewModel("p-paned"), pty, onExited: null);
        var handler = new ProcessRpcHandler(new(), new());
        handler.SeedProcessForTest(process);
        var number = handler.Panes.Allocate();
        handler.Panes.Bind("p-paned", number, window: number);
        process.AttachAndStartReading(null);

        process.Dispose();

        Assert.Equal(1, handler.PruneExitedProcesses());
        Assert.False(handler.Panes.TryGet("p-paned", out _));
        Assert.Null(handler.Panes.ResolveProcess(PaneRegistry.PaneId(number)));
        Assert.DoesNotContain(number, handler.Panes.Windows());
    }

    private static ProcessModel NewModel(string id) => new()
    {
        Id = id,
        SessionManagerId = "sm",
        Kind = ProcessKind.Pty,
        Command = "pwsh",
        Name = "pwsh",
        StartedAt = DateTime.UtcNow
    };

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition never held");
            await Task.Delay(20);
        }
    }

    /// <summary>A PTY whose reader never reaches EOF on its own — only cancellation or dispose ends a read.</summary>
    private sealed class OpenReaderPty : IPtyConnection
    {
        private readonly BlockingReader _reader = new();
        private volatile bool _ended;

        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => _ended;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { _ended = true; _reader.Close(); }

        public void RaiseExited(int code)
        {
            _ended = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!);
        }
    }

    /// <summary>A PTY whose output is at EOF at once while its child stays alive until <see cref="ExitNow"/>.</summary>
    private sealed class EofThenLaterExitPty : IPtyConnection
    {
        private volatile bool _exited;

        public Stream ReaderStream => Stream.Null;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4243;
        public int ExitCode => 9;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => _exited;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }

        public void ExitNow(int code)
        {
            _exited = true;
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!);
        }
    }

    private sealed class BlockingReader : Stream
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await _closed.Task.WaitAsync(ct);
            return 0;
        }

        public override void Close() { _closed.TrySetResult(); base.Close(); }
        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
