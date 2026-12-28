using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The "child" of a read-only terminal (docs/features/readonly-terminals.md): no process and no PTY,
/// only the bytes a feeding client sends (<c>process.feed</c>), presented as an
/// <see cref="IPtyConnection"/> so a <see cref="ManagedProcess"/> wraps it unchanged. Its output goes
/// through the same pump as any terminal's — the ring, the screen (<c>PtyScreen</c>), token and secret
/// redaction, attach painting the current screen, <c>term read</c>, <c>term watch</c> — so a feed is a
/// terminal in every way a reader can see, and in none a writer can use: <see cref="WriterStream"/>
/// refuses every byte (the input writer refuses first, <c>read-only</c>; this is the backstop).
///
/// <para>
/// <b>Bounded.</b> At most <see cref="MaxChunkBytes"/> per feed, and a feed is accepted only while
/// fewer than <see cref="PauseBytes"/> are waiting to be read: past that it waits (the feeder's
/// request is answered late, and the RPC heartbeat keeps its deadline alive) until the terminal's read
/// loop has taken them. The read loop in turn waits for a window that stops acknowledging output
/// (<see cref="PtyOutputPump"/>), so a flood backs up into the FEEDER — never into the daemon. What one
/// terminal holds here is under <c>PauseBytes + MaxChunkBytes</c>.
/// </para>
/// <para>
/// <b>Ending.</b> <see cref="End"/> stops accepting bytes. With <c>close: false</c> (the default, "keep")
/// the read side never reaches EOF: the terminal stays live with its final screen until someone kills it.
/// With <c>close: true</c> the read side reaches EOF once the buffered bytes are read, and only then is
/// the exit raised (code 0) — so the last bytes are on the screen before the terminal reads as exited.
/// <see cref="Kill"/> (process.kill, the user closing the tile) raises the exit at once.
/// </para>
/// </summary>
internal sealed class FeedConnection : IPtyConnection
{
    /// <summary>The most one <c>process.feed</c> may carry, decoded (the read loop's own read size).</summary>
    internal const int MaxChunkBytes = 32 * 1024;

    /// <summary>A feed waits while this many bytes are waiting to be read.</summary>
    internal const int PauseBytes = 256 * 1024;

    /// <summary>The exit code of a terminal ended by <see cref="Kill"/> (128 + SIGTERM, as a shell reports it).</summary>
    internal const int KilledExitCode = 143;

    private readonly object _lock = new();
    private readonly Queue<byte[]> _chunks = new();
    private int _headOffset;
    private long _buffered;
    private long _fed;
    private TaskCompletionSource? _dataAvailable;
    private TaskCompletionSource? _spaceAvailable;
    private readonly SemaphoreSlim _feedGate = new(1, 1);

    // Open → Ended (no more bytes; maybe closing) → exit raised.
    private bool _ended;
    private bool _closing;
    private int _closeCode; // what the reader ends it with: 0, or a kill's code
    private int _exitRaised;
    private int _exitCode;
    private readonly ManualResetEventSlim _exited = new(false);
    private EventHandler<PtyExitedEventArgs>? _processExited;

    public FeedConnection()
    {
        ReaderStream = new FeedReader(this);
    }

    public Stream ReaderStream { get; }

    /// <summary>Who created a read-only terminal, and what its end does.</summary>
    internal sealed record Creator(string ClientId, string? ProcessId, bool CloseOnEnd);

    /// <summary>
    /// Who may feed it. Kept here, set before the terminal can be found and never taken away: a list beside the
    /// process index was out of step with it while a terminal was made or exited.
    /// </summary>
    internal Creator? Feeder { get; set; }

    /// <summary>Refuses every write: nothing typed into a read-only terminal goes anywhere.</summary>
    public Stream WriterStream { get; } = RefusingWriter.Instance;

    /// <summary>No process: 0, which every pid-reading path treats as "none" (never signalled).</summary>
    public int Pid => 0;

    public int ExitCode => Volatile.Read(ref _exitCode);

    public event EventHandler<PtyExitedEventArgs>? ProcessExited
    {
        add { lock (_lock) _processExited += value; }
        remove { lock (_lock) _processExited -= value; }
    }

    /// <summary>The feeder is done: no more bytes will be accepted.</summary>
    public bool IsEnded { get { lock (_lock) return _ended; } }

    /// <summary>Bytes accepted and not yet read by the terminal (diagnostics, tests).</summary>
    public long BufferedBytes { get { lock (_lock) return _buffered; } }

    /// <summary>Every byte ever accepted.</summary>
    public long FedBytes { get { lock (_lock) return _fed; } }

    /// <summary>What became of one feed.</summary>
    internal enum FeedResult { Accepted, Ended }

    /// <summary>
    /// Queues <paramref name="data"/> for the terminal, waiting while <see cref="PauseBytes"/> are already
    /// waiting. <see cref="FeedResult.Ended"/> when the terminal stopped taking bytes before (or while)
    /// it waited; nothing of that chunk was taken then.
    /// </summary>
    /// <exception cref="ArgumentException">Larger than <see cref="MaxChunkBytes"/>.</exception>
    /// <exception cref="OperationCanceledException">The feeder went away while it waited.</exception>
    public async Task<FeedResult> FeedAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.Length > MaxChunkBytes)
            throw new ArgumentException($"At most {MaxChunkBytes} bytes per feed", nameof(data));
        // One feed at a time: the order of chunks IS the stream.
        await _feedGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                Task wait;
                lock (_lock)
                {
                    if (_ended) return FeedResult.Ended;
                    if (_buffered < PauseBytes)
                    {
                        if (data.Length > 0)
                        {
                            _chunks.Enqueue(data.ToArray());
                            _buffered += data.Length;
                            _fed += data.Length;
                            SignalLocked(ref _dataAvailable);
                        }
                        return FeedResult.Accepted;
                    }
                    wait = (_spaceAvailable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally { _feedGate.Release(); }
    }

    /// <summary>
    /// No more bytes. <paramref name="close"/>: the terminal exits (code 0) once what is buffered has been
    /// read; otherwise it stays live with its final screen. Idempotent; a later call can still turn a kept
    /// terminal into a closing one.
    /// </summary>
    public void End(bool close)
    {
        lock (_lock)
        {
            _ended = true;
            if (close) _closing = true;
            // Wake a feed parked on space (it reads Ended) and the reader (it may now see EOF).
            SignalLocked(ref _spaceAvailable);
            SignalLocked(ref _dataAvailable);
        }
    }

    /// <summary>process.kill: ends the terminal now. The reader still drains what is buffered, then sees EOF.</summary>
    public void Kill()
    {
        // Before the reader is woken: it can see the end first, and it raises the exit then.
        lock (_lock) _closeCode = KilledExitCode;
        End(close: true);
        RaiseExit(KilledExitCode);
    }

    public bool WaitForExit(int milliseconds) => _exited.Wait(milliseconds);

    /// <summary>No geometry to change: the screen is resized by the process, and there is no PTY.</summary>
    public void Resize(int cols, int rows) { }

    public void Dispose()
    {
        lock (_lock)
        {
            _ended = true;
            _closing = true;
            _chunks.Clear();
            _buffered = 0;
            _headOffset = 0;
            SignalLocked(ref _spaceAvailable);
            SignalLocked(ref _dataAvailable);
        }
    }

    private void RaiseExit(int code)
    {
        if (Interlocked.Exchange(ref _exitRaised, 1) == 1) return;
        Volatile.Write(ref _exitCode, code);
        _exited.Set();
        EventHandler<PtyExitedEventArgs>? handlers;
        lock (_lock) handlers = _processExited;
        handlers?.Invoke(this, PipeProcessConnection.MakeExitedArgs(code));
    }

    private static void SignalLocked(ref TaskCompletionSource? signal)
    {
        var s = signal;
        signal = null;
        s?.TrySetResult();
    }

    /// <summary>The read side: what the terminal's read loop reads. 0 is EOF, after a close has drained.</summary>
    private async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0) return 0;
        int code;
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_buffered > 0)
                {
                    var copied = 0;
                    while (copied < buffer.Length && _chunks.Count > 0)
                    {
                        var head = _chunks.Peek();
                        var n = Math.Min(head.Length - _headOffset, buffer.Length - copied);
                        head.AsSpan(_headOffset, n).CopyTo(buffer.Span[copied..]);
                        copied += n;
                        _headOffset += n;
                        if (_headOffset == head.Length)
                        {
                            _chunks.Dequeue();
                            _headOffset = 0;
                        }
                    }
                    _buffered -= copied;
                    if (_buffered < PauseBytes) SignalLocked(ref _spaceAvailable);
                    return copied;
                }
                code = _closeCode;
                if (_closing) break;
                wait = (_dataAvailable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
        // Closed and drained: the terminal ends here, with every byte it was sent on its screen.
        RaiseExit(code);
        return 0;
    }

    private sealed class FeedReader(FeedConnection owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            owner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            owner.ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The input side of a read-only terminal: every write is refused.</summary>
    private sealed class RefusingWriter : Stream
    {
        public static readonly RefusingWriter Instance = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new ReadOnlyTerminalException();
        public override void Write(ReadOnlySpan<byte> buffer) => throw new ReadOnlyTerminalException();
    }
}

/// <summary>A write reached a read-only terminal. The input writer refuses before this (<c>read-only</c>).</summary>
internal sealed class ReadOnlyTerminalException() : InvalidOperationException("This terminal is read-only");
