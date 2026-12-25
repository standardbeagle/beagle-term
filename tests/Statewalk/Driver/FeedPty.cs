using System.Collections.Concurrent;
using System.Text;
using Porta.Pty;

namespace BeagleTerm.Statewalk;

/// <summary>
/// A terminal with no program behind it: what its program prints is fed by the driver (<see cref="Feed"/>), and
/// what the daemon types into it is kept (<see cref="Typed"/>). It spawns nothing and has no OS process.
/// </summary>
sealed class FeedPty : IPtyConnection
{
    private readonly ConcurrentQueue<byte[]?> _queue = new();
    private readonly SemaphoreSlim _ready = new(0);
    private readonly MemoryStream _writes = new();
    private volatile bool _ended;
    private int _eof;
    private long _fed, _taken, _read;

    /// <param name="pid">The OS pid it claims: 0 (none) unless the daemon is to look a process tree up under it,
    /// which the driver then fakes (<see cref="BeagleTerm.SessionServer.ManagedProcess.ProcessTable"/>).</param>
    public FeedPty(int pid = 0)
    {
        Pid = pid;
        ReaderStream = new Reader(this);
        WriterStream = new Writer(this);
    }

    public Stream ReaderStream { get; }
    public Stream WriterStream { get; }
    public int Pid { get; }
    public int ExitCode => 0;
    /// <summary>Whether a live upgrade can stop the read loop (<see cref="BeagleTerm.SessionServer.ManagedProcess.FreezeAsync"/>).</summary>
    public bool SupportsCancellableRead { get; init; }
#pragma warning disable CS0067
    public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067

    /// <summary>The program prints <paramref name="text"/>.</summary>
    public void Feed(string text)
    {
        Interlocked.Increment(ref _fed);
        _queue.Enqueue(Encoding.UTF8.GetBytes(text));
        _ready.Release();
    }

    /// <summary>The daemon came back for more after the last thing printed, so that is on its screen.</summary>
    public bool IsRead => Interlocked.Read(ref _read) == Interlocked.Read(ref _fed);

    /// <summary>Everything the daemon has typed into this terminal.</summary>
    public string Typed
    {
        get { lock (_writes) return Encoding.UTF8.GetString(_writes.ToArray()); }
    }

    /// <summary>What the program does with each write that reaches it; it may print (<see cref="Feed"/>).</summary>
    public Action<string>? OnTyped { get; set; }

    private void Take(ReadOnlySpan<byte> bytes)
    {
        lock (_writes) _writes.Write(bytes);
        OnTyped?.Invoke(Encoding.UTF8.GetString(bytes));
    }

    /// <summary>
    /// A killed program is gone (<see cref="WaitForExit"/>) while its output has not ended: the daemon goes on reading it
    /// until <see cref="Finish"/>.
    /// </summary>
    public bool HoldsItsEnd { get; init; }

    /// <summary>The daemon has killed it, or it ended.</summary>
    public bool Ended => _ended;

    /// <summary>Its last words, and the end of its output.</summary>
    public void Finish(string lastWords)
    {
        Feed(lastWords);
        End();
    }

    public bool WaitForExit(int ms) => _ended;
    public void Kill()
    {
        if (HoldsItsEnd) _ended = true;
        else End();
    }
    public void Resize(int c, int r) { }
    public void Dispose() => End();

    private void End()
    {
        _ended = true;
        if (Interlocked.Exchange(ref _eof, 1) == 1) return;
        _queue.Enqueue(null);
        _ready.Release();
    }

    private sealed class Reader(FeedPty pty) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Interlocked.Exchange(ref pty._read, Interlocked.Read(ref pty._taken));
            await pty._ready.WaitAsync(ct);
            if (!pty._queue.TryDequeue(out var chunk) || chunk is null) return 0;
            Interlocked.Increment(ref pty._taken);
            chunk.CopyTo(buffer);
            return chunk.Length;
        }
        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
    }

    private sealed class Writer(FeedPty pty) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => pty.Take(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => pty.Take(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Write(buffer, offset, count); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Write(buffer.Span); return ValueTask.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }
}

static class Waits
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>Waits (bounded) until <paramref name="done"/> holds; false when it never did.</summary>
    public static async Task<bool> UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (!done())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(1);
        }
        return true;
    }
}
