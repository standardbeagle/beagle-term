using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
        => new("sess-1", "test", "bash", "/work", pty);

    private static async Task PollAsync(Func<bool> cond)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed > TestTimeouts.Hang)
                throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }

    /// <summary>Counts non-overlapping occurrences of <paramref name="needle"/>.</summary>
    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // ---- tests -------------------------------------------------------------

    /// <summary>
    /// Attach paints the screen, and live output follows it in order with nothing lost or
    /// duplicated.
    ///
    /// <para>
    /// This used to assert that the buffered CHUNKS replayed verbatim ahead of the live ones.
    /// Attach now paints the emulator's screen instead — the same change already made for the
    /// <c>process.*</c> id-space, so one tmux contract stops having two mechanisms. The invariant
    /// worth protecting is unchanged and still asserted: everything written before the attach is
    /// present, everything written after follows it, and nothing appears twice.
    /// </para>
    /// </summary>
    [Fact]
    public async Task AttachPaintsScreen_ThenLiveOutputFollows_InOrderNoDuplicates()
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

            // 2) Attach: the screen is painted and the ring released.
            var sink = new CaptureStream();
            var client = CaptureClient(sink);
            session.Attach(client);
            await session.ReplayBufferedOutputAsync();
            await PollAsync(() => session.BufferedChunkCount == 0);

            // 3) Live: feed 5 more while attached -> delivered by the read loop.
            for (int i = 5; i < 10; i++)
                pty.Reader.Feed(Encoding.UTF8.GetBytes($"live-{i};"));
            await PollAsync(() => string.Concat(DecodeOutputs(sink)).Contains("live-9;"));

            var combined = string.Concat(DecodeOutputs(sink));

            // Everything written before the attach is on the painted screen...
            for (int i = 0; i < 5; i++)
                Assert.Contains($"buffered-{i};", combined, StringComparison.Ordinal);

            // ...the live output follows it, strictly in order...
            var lastBuffered = combined.LastIndexOf("buffered-4;", StringComparison.Ordinal);
            var firstLive = combined.IndexOf("live-5;", StringComparison.Ordinal);
            Assert.True(lastBuffered >= 0 && firstLive > lastBuffered,
                $"live output must follow the painted screen; got: {combined}");

            for (int i = 5; i < 9; i++)
            {
                var a = combined.IndexOf($"live-{i};", StringComparison.Ordinal);
                var b = combined.IndexOf($"live-{i + 1};", StringComparison.Ordinal);
                Assert.True(a >= 0 && b > a, $"live output out of order at {i}: {combined}");
            }

            // ...and nothing is delivered twice: the ring is released once the screen is painted.
            for (int i = 5; i < 10; i++)
                Assert.Equal(1, CountOccurrences(combined, $"live-{i};"));
        }
        finally { session.Dispose(); }
    }

    /// <summary>
    /// A delivery that fails must leave the output recoverable for the next attach rather than
    /// consuming it.
    ///
    /// <para>
    /// The mechanism changed — a failed snapshot falls back to draining the ring, and a failed
    /// drain retains its unsent chunks — but the guarantee is the same one this test was written
    /// for: a client dying mid-delivery does not cost the user output.
    /// </para>
    /// </summary>
    [Fact]
    public async Task DeliveryFailure_LeavesOutputRecoverable_ForNextAttach()
    {
        const int M = 6;

        // Fail on the FIRST write. The delivery is now a single painted screen rather than one
        // line per buffered chunk, so a client that survives two lines would never exercise the
        // failure path at all — it would simply receive the snapshot and succeed.
        const int K = 0;

        var pty = new FakePtyConnection();
        var session = NewSession(pty);
        try
        {
            session.StartReading();

            for (int i = 0; i < M; i++)
                pty.Reader.Feed(Encoding.UTF8.GetBytes($"chunk-{i};"));
            await PollAsync(() => session.BufferedChunkCount == M);

            // Attach a client that faults, then deliver.
            var faulting = FaultingClient(failAfterLines: K);
            session.Attach(faulting);
            await session.ReplayBufferedOutputAsync();

            // The failure detached the client and did NOT consume the output.
            Assert.Null(session.AttachedClientId);
            Assert.True(session.BufferedChunkCount > 0,
                "a failed delivery must retain the output for the next attach");

            // Reattach a healthy client: everything written is delivered, with no loss.
            var sink = new CaptureStream();
            var good = CaptureClient(sink);
            session.Attach(good);
            await session.ReplayBufferedOutputAsync();

            await PollAsync(() => Enumerable.Range(0, M)
                .All(i => string.Concat(DecodeOutputs(sink)).Contains($"chunk-{i};")));

            var combined = string.Concat(DecodeOutputs(sink));
            for (int i = 0; i < M; i++)
                Assert.Contains($"chunk-{i};", combined, StringComparison.Ordinal);
        }
        finally { session.Dispose(); }
    }

    /// <summary>
    /// Attach must not steal a session from a client that is alive and healthy — the rule the
    /// <c>process.*</c> id-space already enforced while <c>session.attach</c> overwrote the holder
    /// unconditionally, so one GUI could silently take another's terminal. A holder whose
    /// transport has died is a different case: taking over from it is a restart, not a theft.
    /// </summary>
    [Fact]
    public async Task Attach_RefusesToStealFromAHealthyClient_ButTakesOverAFaultedOne()
    {
        var pty = new FakePtyConnection();
        var session = NewSession(pty);
        try
        {
            session.StartReading();

            var sinkA = new CaptureStream();
            var a = CaptureClient(sinkA);
            Assert.True(session.Attach(a, expectPaint: false));

            var sinkB = new CaptureStream();
            var b = CaptureClient(sinkB);
            Assert.False(session.Attach(b, expectPaint: false), "a live client must not be displaced");
            Assert.Equal(a.Id, session.AttachedClientId);

            pty.Reader.Feed(Encoding.UTF8.GetBytes("still-a;"));
            await PollAsync(() => string.Concat(DecodeOutputs(sinkA)).Contains("still-a;"));
            Assert.Empty(DecodeOutputs(sinkB));

            // Re-attaching the holder itself is always allowed (a reload behind the same bridge).
            Assert.True(session.Attach(a, expectPaint: false));

            // A holder whose transport died is taken over.
            await a.DisposeAsync();
            Assert.True(session.Attach(b, expectPaint: false));
            Assert.Equal(b.Id, session.AttachedClientId);

            pty.Reader.Feed(Encoding.UTF8.GetBytes("now-b;"));
            await PollAsync(() => string.Concat(DecodeOutputs(sinkB)).Contains("now-b;"));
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
            await PollAsync(() => string.Concat(DecodeOutputs(sink)).Count(c => c == ']') >= total);

            // Reconstruct the ordered index sequence delivered and assert 0,1,2,...,total-1.
            var outputs = DecodeOutputs(sink);
            var combined = string.Concat(outputs);
            var indices = System.Text.RegularExpressions.Regex.Matches(combined, @"\[(\d+)\]")
                .Select(m => int.Parse(m.Groups[1].Value)).ToList();
            // Report the raw notifications, not just the concatenated indices. When this broke
            // (a duplicated chunk spliced into the sequence) the concatenation could not say
            // WHICH notification carried the duplicate — the attach-time screen paint, or a ring
            // chunk the paint should have superseded — and those have opposite causes. Keeping
            // the boundaries visible is the difference between a diagnosis and another guess.
            if (!indices.SequenceEqual(Enumerable.Range(0, total)))
            {
                var head = string.Join("\n", outputs.Take(4)
                    .Select((o, i) => $"  [{i}] {(o.Length > 120 ? o[..120] + "..." : o)}"));
                Assert.Fail($"sequence broke; first {Math.Min(4, outputs.Count)} of {outputs.Count} " +
                            $"output notifications:\n{head}\nindices: {string.Join(",", indices.Take(8))}");
            }
            Assert.Equal(Enumerable.Range(0, total).ToList(), indices);
        }
        finally { session.Dispose(); }
    }
}
