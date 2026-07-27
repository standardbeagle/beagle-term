using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Deterministic in-process tests for <see cref="ManagedSession"/>'s attach/replay/append delivery
/// path (epic: harden session detach/reattach output buffering). No real PTY or shell — a fake
/// <see cref="IPtyConnection"/> feeds controlled output and a stream-backed <see cref="ServerClient"/>
/// captures (or fails) the delivered notifications — so these run on Windows CI.
///
/// Covers:
///  - single-lock ordering: buffered output replays strictly before live output, in order, with no
///    gaps or duplicates (task: serialize attach/replay/append under one lock);
///  - replay failure recovery: a write failure at chunk N of M leaves chunks N..M buffered for the
///    next attach instead of consuming them (task: restore unsent chunks when replay write fails).
/// </summary>
public class ManagedSessionDeliveryTests
{
    // ---- fakes -------------------------------------------------------------

    /// <summary>A blocking, feedable stream standing in for the PTY master reader.</summary>
    private sealed class QueueStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _pos;

        public void Feed(byte[] data) => _chunks.Writer.TryWrite(data);
        public void CompleteFeeding() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_current is null || _pos >= _current.Length)
            {
                try { _current = await _chunks.Reader.ReadAsync(ct); _pos = 0; }
                catch (ChannelClosedException) { return 0; } // completed + drained => EOF
            }
            int n = Math.Min(buffer.Length, _current.Length - _pos);
            _current.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long o, SeekOrigin w) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class FakePtyConnection : IPtyConnection
    {
        public QueueStream Reader { get; } = new();
        public Stream ReaderStream => Reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4242;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() => Reader.CompleteFeeding();
        // Suppress unused-event warning; these tests exercise output delivery, not exit signalling.
        private void SuppressUnused() => ProcessExited?.Invoke(this, null!);
    }

    /// <summary>Base stream that fails once <paramref name="failAfterLines"/> full lines have been
    /// written, modelling a socket that dies mid-replay. Line boundary = '\n' byte.</summary>
    private sealed class FaultingStream : Stream
    {
        private readonly int _failAfterLines;
        private int _newlinesSeen;
        public FaultingStream(int failAfterLines) => _failAfterLines = failAfterLines;

        private void Guard(ReadOnlySpan<byte> data)
        {
            if (_newlinesSeen >= _failAfterLines)
                throw new IOException("simulated transport failure");
            foreach (var b in data) if (b == (byte)'\n') _newlinesSeen++;
        }
        public override void Write(byte[] b, int o, int c) => Guard(b.AsSpan(o, c));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { Guard(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct)
        { Guard(b.AsSpan(o, c)); return Task.CompletedTask; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>Thread-safe write sink — the read loop delivers on its own thread while the test
    /// polls the captured bytes, so appends and snapshots must be serialized.</summary>
    private sealed class CaptureStream : Stream
    {
        private readonly List<byte> _bytes = new();
        private readonly object _gate = new();
        public byte[] Snapshot() { lock (_gate) return _bytes.ToArray(); }
        private void Append(ReadOnlySpan<byte> data) { lock (_gate) _bytes.AddRange(data.ToArray()); }
        public override void Write(byte[] b, int o, int c) => Append(b.AsSpan(o, c));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { Append(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct)
        { Append(b.AsSpan(o, c)); return Task.CompletedTask; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c) => 0;
        public override long Seek(long o, SeekOrigin w) => 0;
        public override void SetLength(long v) { }
    }

    private static ServerClient CaptureClient(CaptureStream sink)
        => new(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });

    private static ServerClient FaultingClient(int failAfterLines)
        => new(new StreamReader(Stream.Null), new StreamWriter(new FaultingStream(failAfterLines), new UTF8Encoding(false)) { AutoFlush = true });

    /// <summary>Parses captured output notifications into their decoded UTF-8 payloads, in order.</summary>
    private static List<string> DecodeOutputs(CaptureStream sink)
    {
        var text = Encoding.UTF8.GetString(sink.Snapshot());
        var outputs = new List<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var m) || m.GetString() != "output") continue;
            var b64 = root.GetProperty("params").GetProperty("data").GetString()!;
            outputs.Add(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
        }
        return outputs;
    }

    private static ManagedSession NewSession(FakePtyConnection pty)
        => new("sess-1", "test", "bash", "/tmp", pty);

    private static async Task PollAsync(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }

    // ---- tests -------------------------------------------------------------

    [Fact]
    public async Task BufferedOutput_ReplaysBeforeLiveOutput_InOrder_NoGapsOrDuplicates()
    {
        var pty = new FakePtyConnection();
        var session = NewSession(pty);
        try
        {
            session.StartReading();

            // 1) Detached: feed 5 chunks -> all buffer.
            for (int i = 0; i < 5; i++)
                pty.Reader.Feed(Encoding.UTF8.GetBytes($"buffered-{i};"));
            await PollAsync(() => session.BufferedChunkCount == 5);

            // 2) Attach and replay the buffered output.
            var sink = new CaptureStream();
            var client = CaptureClient(sink);
            session.Attach(client);
            await session.ReplayBufferedOutputAsync();
            await PollAsync(() => session.BufferedChunkCount == 0);

            // 3) Live: feed 5 more while attached -> delivered by the read loop.
            for (int i = 5; i < 10; i++)
                pty.Reader.Feed(Encoding.UTF8.GetBytes($"live-{i};"));
            await PollAsync(() => DecodeOutputs(sink).Count >= 10);

            // Concatenated payloads must be buffered-first, then live, strictly in order.
            var combined = string.Concat(DecodeOutputs(sink));
            var expected = string.Concat(
                Enumerable.Range(0, 5).Select(i => $"buffered-{i};")
                .Concat(Enumerable.Range(5, 5).Select(i => $"live-{i};")));
            Assert.Equal(expected, combined);
        }
        finally { session.Dispose(); }
    }

    [Fact]
    public async Task ReplayWriteFailure_RetainsUnsentChunks_ForNextAttach()
    {
        const int M = 6;
        const int K = 2; // client dies after 2 delivered chunks

        var pty = new FakePtyConnection();
        var session = NewSession(pty);
        try
        {
            session.StartReading();

            for (int i = 0; i < M; i++)
                pty.Reader.Feed(Encoding.UTF8.GetBytes($"chunk-{i};"));
            await PollAsync(() => session.BufferedChunkCount == M);

            // Attach a client that faults after K lines, then replay.
            var faulting = FaultingClient(failAfterLines: K);
            session.Attach(faulting);
            await session.ReplayBufferedOutputAsync();

            // Failure detached the client and left the unsent tail buffered (chunks K..M-1).
            Assert.Null(session.AttachedClientId);
            Assert.Equal(M - K, session.BufferedChunkCount);

            // Reattach a healthy client: the retained tail replays, in order, with no loss.
            var sink = new CaptureStream();
            var good = CaptureClient(sink);
            session.Attach(good);
            await session.ReplayBufferedOutputAsync();
            await PollAsync(() => session.BufferedChunkCount == 0);

            var delivered = DecodeOutputs(sink);
            var expectedTail = Enumerable.Range(K, M - K).Select(i => $"chunk-{i};").ToList();
            Assert.Equal(expectedTail, delivered);
        }
        finally { session.Dispose(); }
    }

    [Fact]
    public async Task AttachDuringContinuousOutput_DeliversContiguousMonotonicSequence()
    {
        // Stress the single-lock path: feed continuously from a background task while attaching
        // partway through. The delivered sequence must be contiguous and monotonic (no gaps, no
        // duplicates, no reordering) regardless of where the attach lands.
        var pty = new FakePtyConnection();
        var session = NewSession(pty);
        try
        {
            session.StartReading();
            const int total = 200;

            var feeder = Task.Run(() =>
            {
                for (int i = 0; i < total; i++)
                    pty.Reader.Feed(Encoding.UTF8.GetBytes($"[{i}]"));
            });

            // Let some output buffer, then attach mid-stream.
            await Task.Delay(15);
            var sink = new CaptureStream();
            var client = CaptureClient(sink);
            session.Attach(client);
            await session.ReplayBufferedOutputAsync();

            await feeder;
            await PollAsync(() => string.Concat(DecodeOutputs(sink)).Count(c => c == ']') >= total, 8000);

            // Reconstruct the ordered index sequence delivered and assert 0,1,2,...,total-1.
            var combined = string.Concat(DecodeOutputs(sink));
            var indices = System.Text.RegularExpressions.Regex.Matches(combined, @"\[(\d+)\]")
                .Select(m => int.Parse(m.Groups[1].Value)).ToList();
            Assert.Equal(Enumerable.Range(0, total).ToList(), indices);
        }
        finally { session.Dispose(); }
    }
}
