using System.Diagnostics;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// PtySession.Dispose is reached SYNCHRONOUSLY from inside the read loop on every natural exit:
/// ReadOutputAsync fires Exited → PtySessionManager.OnSessionExited → session.Dispose(). Dispose
/// then waited on _readTask — the very task executing it — which could only time out, burning a
/// full second of a thread per exit. The loop has nothing left to do at that point, so the wait
/// is skipped when the loop has already drained.
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public sealed class PtySessionDisposeFromExitTests : IDisposable
{
    private static readonly TransportConfig AnyConfig = new WorkspaceTransportConfig { Hostname = "test" };

    public void Dispose() => PtySession.TransportOverrideForTest = null;

    /// <summary>Transport whose reader blocks until told to EOF, so the exit drain is deterministic.</summary>
    private sealed class FakeTransport : IPtyTransport
    {
        private readonly TaskCompletionSource _eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pid => 4242;
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = new MemoryStream();
        public string TransportKind => "workspace";
        public string Host => "test";
        public int DisposeCalls;

        public FakeTransport() => ReaderStream = new EofOnSignalStream(_eof.Task);

        public event EventHandler<int>? ProcessExited;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => true;

        public void Exit(int code)
        {
            ProcessExited?.Invoke(this, code);
            _eof.TrySetResult();
        }

        public void Touch() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));

        public void Dispose() => Interlocked.Increment(ref DisposeCalls);

        private sealed class EofOnSignalStream : Stream
        {
            private readonly Task _eof;
            public EofOnSignalStream(Task eof) => _eof = eof;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                await _eof.WaitAsync(ct);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task Dispose_FromInsideTheExitedHandler_DoesNotWaitOnTheReadLoopRunningIt()
    {
        var transport = new FakeTransport();
        PtySession.TransportOverrideForTest = _ => transport;

        var session = new PtySession("dispose-from-exit");
        var disposeElapsed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += (_, _) =>
        {
            // Exactly what PtySessionManager.OnSessionExited does, on the read loop's own stack.
            var sw = Stopwatch.StartNew();
            session.Dispose();
            disposeElapsed.TrySetResult(sw.Elapsed);
        };

        await session.StartAttachedAsync(AnyConfig, "remote-1", 80, 24);
        transport.Exit(0);

        var elapsed = await disposeElapsed.Task.WaitAsync(TestTimeouts.Hang);

        // The old code waited the full 1s on itself. Anything near that is the regression: a budget,
        // reported when over (a regression shows up as a clean, repeated overrun), never failed on.
        PerfBudget.Check("Dispose from the Exited handler", elapsed, TimeSpan.FromMilliseconds(500));
        Assert.False(session.IsRunning);
        Assert.Equal(0, session.ExitCode);
        Assert.Equal(1, transport.DisposeCalls);
    }

    [Fact]
    public async Task Dispose_SurvivesATransportWhoseDisposeThrows_AndClearsRunning()
    {
        // A remote transport whose bridge dropped could throw from Dispose; the session must
        // still finish its own cleanup, or it reports IsRunning with nothing behind it.
        PtySession.TransportOverrideForTest = _ => new ThrowingDisposeTransport();

        var session = new PtySession("dispose-throws");
        await session.StartAttachedAsync(AnyConfig, "remote-1", 80, 24);
        Assert.True(session.IsRunning);

        var thrown = Record.Exception(session.Dispose);

        Assert.Null(thrown);
        Assert.False(session.IsRunning);
    }

    private sealed class ThrowingDisposeTransport : IPtyTransport
    {
        public int Pid => 1;
        public Stream ReaderStream { get; } = new MemoryStream(); // immediate EOF
        public Stream WriterStream { get; } = new MemoryStream();
        public string TransportKind => "workspace";
        public string Host => "test";
        public event EventHandler<int>? ProcessExited;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public Task StartAsync(TransportStartOptions options, CancellationToken ct = default) => Task.CompletedTask;
        public void Resize(int cols, int rows) { }
        public void Kill() { }
        public bool WaitForExit(int timeoutMs) => true;
        public void Touch()
        {
            ProcessExited?.Invoke(this, 0);
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }
        public void Dispose() => throw new InvalidOperationException("bridge is gone");
    }
}
