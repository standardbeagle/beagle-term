using System.Collections.Concurrent;
using System.Text;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using Porta.Pty;

namespace BeagleTerm.Tests.Helpers;

/// <summary>A terminal of the daemon's whose program is the test: it prints what it is fed, and no process runs under it.</summary>
internal sealed class FedTerminal : IDisposable
{
    private readonly Pty _pty = new();

    public FedTerminal(string command, TimeProvider? clock = null)
    {
        var model = new ProcessModel
        {
            Id = "fed-" + Guid.NewGuid().ToString("N")[..8], SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        // Nothing runs under a fake (pid 1 would "find" the developer's own agents).
        clock ??= TimeProvider.System;
        Process = new ManagedProcess(model, _pty, onExited: null) { ProcessTable = () => [], StatusClock = clock, OutputClock = clock };
        Process.AttachAndStartReading(null);
    }

    public ManagedProcess Process { get; }

    /// <summary>The program prints <paramref name="text"/>; returns once the daemon has read all of it.</summary>
    public async Task FeedAsync(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        foreach (var chunk in bytes.Chunk(1024)) _pty.Feed(chunk);
        for (var until = DateTime.UtcNow + TestTimeouts.Hang; !_pty.IsRead; await Task.Delay(2))
            if (DateTime.UtcNow > until) throw new TimeoutException("the daemon did not read what the terminal printed");
    }

    public void Type(string keys) => Process.WriteInput(Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), fromUser: true);

    public void Dispose() => Process.Dispose();

    private sealed class Pty : IPtyConnection
    {
        private readonly ConcurrentQueue<byte[]> _queue = new();
        private readonly SemaphoreSlim _ready = new(0);
        private long _fed, _asked;

        public Pty() => ReaderStream = new Reader(this);

        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = Stream.Null;
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        /// <summary>The daemon came back for more after the last chunk, so it has taken in that one.</summary>
        public bool IsRead => Interlocked.Read(ref _asked) > Interlocked.Read(ref _fed);
        public void Feed(byte[] chunk) { Interlocked.Increment(ref _fed); _queue.Enqueue(chunk); _ready.Release(); }
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class Reader(Pty pty) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                Interlocked.Increment(ref pty._asked);
                await pty._ready.WaitAsync(ct);
                pty._queue.TryDequeue(out var chunk);
                chunk!.CopyTo(buffer);
                return chunk.Length;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { }
            public override void Write(byte[] b, int o, int c) { }
        }
    }
}
