using System.Reflection;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;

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
        Assert.Equal(0, await reported.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await WaitUntilAsync(() => process.ExitReported, TimeSpan.FromSeconds(5));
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

        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => _reader.Close();

        public void RaiseExited(int code) =>
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null, args: new object[] { code }, culture: null)!);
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
