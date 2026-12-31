using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Agents;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.AgentTurns;

/// <summary>
/// A /claude pipes process counts its turns (B11): <c>turnStart</c> input begins one, a result
/// line in its own output ends it — however the reads chunked it — and the holder is told on
/// <c>process.turn</c>, with the ring sequence of the output that carried the result (the two
/// travel on different chains, so the page orders them by that seq, not by arrival). A PTY never
/// counts.
/// </summary>
public class ManagedProcessTurnTests
{
    [Fact]
    public async Task ATurnStart_ThenASplitResultLine_BeginsAndEndsATurn_AndTheHolderIsToldInOrder()
    {
        using var h = Harness.Create();
        h.Process.WriteTurnStart(B64("hello\n"));
        Assert.Equal("hello\n", h.Pty.Written);
        Assert.True(h.Process.Turns!.Snapshot().Running);

        h.Pty.Emit("{\"type\":\"assistant\"}\n{\"type\":\"res");
        h.Pty.Emit("ult\",\"is_error\":false}\n");
        await WaitUntilAsync(() => h.Turns().Count == 2);
        await h.Process.TurnChainForTest.WaitAsync(TestTimeouts.Hang);

        var turns = h.Turns();
        Assert.Equal("began", turns[0].GetProperty("kind").GetString());
        Assert.Equal("ended", turns[1].GetProperty("kind").GetString());
        Assert.Equal("proc-turn", turns[1].GetProperty("processId").GetString());
        Assert.Equal(1, turns[1].GetProperty("completedOrdinal").GetInt64());
        Assert.Equal("done", turns[1].GetProperty("lastOutcome").GetProperty("outcome").GetString());
        Assert.True(turns[1].GetProperty("stateVersion").GetInt64() > turns[0].GetProperty("stateVersion").GetInt64());

        // outputSeq names the output that carried the result's newline: the page has rendered the
        // result once it has consumed a frame with that seq. Frames may coalesce reads, so: the
        // first frame at or past outputSeq is where the result line is complete.
        var outputSeq = turns[1].GetProperty("outputSeq").GetInt64();
        await WaitUntilAsync(() => h.OutputFrames().Any(f => f.Seq >= outputSeq));
        var frames = h.OutputFrames();
        var through = frames.TakeWhile(f => f.Seq < outputSeq).Count();
        Assert.DoesNotContain("is_error", string.Concat(frames.Take(through).Select(f => f.Text)));
        Assert.EndsWith("\"is_error\":false}\n", string.Concat(frames.Take(through + 1).Select(f => f.Text)));
        for (var i = 1; i < frames.Count; i++) Assert.True(frames[i].Seq > frames[i - 1].Seq);
    }

    [Fact]
    public async Task APrompt_IsKeptInTheRecord_BetweenTheCliLines_AheadOfItsAnswer()
    {
        using var h = Harness.Create();
        h.Pty.Emit("{\"type\":\"sys");
        await WaitUntilAsync(() => h.OutputFrames().Count == 1);
        h.Process.WriteTurnStart(B64("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"hello\"}}\n"));
        h.Pty.Emit("tem\"}\n");
        h.Pty.Emit("{\"type\":\"result\"}\n");
        await WaitUntilAsync(() => string.Concat(h.OutputFrames().Select(f => f.Text)).EndsWith("\"result\"}\n"));

        var lines = ChatStamps.Without(string.Concat(h.OutputFrames().Select(f => f.Text))).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(["system", "user", "result"], lines.Select(l => l.GetProperty("type").GetString()));
        Assert.Equal("hello", lines[1].GetProperty("message").GetProperty("content").GetString());
        Assert.True(lines[1].GetProperty("beagleterm_seed").GetBoolean());
    }

    [Fact]
    public async Task AResultLineBeforeAnyTurnStart_EndsNothing()
    {
        using var h = Harness.Create();
        h.Pty.Emit("{\"type\":\"result\",\"is_error\":false}\n");
        await WaitUntilAsync(() => h.OutputFrames().Count == 1);
        Assert.Equal(AgentTurnSnapshot.Initial, h.Process.Turns!.Snapshot());
        Assert.Empty(h.Turns());
    }

    [Fact]
    public async Task ExitEndsTheOpenTurn_Exited()
    {
        using var h = Harness.Create();
        h.Process.WriteTurnStart(B64("x\n"));
        h.Pty.End();
        await WaitUntilAsync(() => h.Process.Turns!.Snapshot().LastOutcome is not null);
        Assert.Equal(AgentTurnOutcomes.Exited, h.Process.Turns!.Snapshot().LastOutcome!.Outcome);
    }

    [Fact]
    public void AWriteThatThrows_IsDeliveryUncertain_AndBeginsAnUncertainTurn()
    {
        using var h = Harness.Create();
        h.Pty.FailWrites = true;
        var ex = Assert.Throws<InputDeliveryUncertainException>(() => h.Process.WriteTurnStart(B64("x\n")));
        Assert.IsType<IOException>(ex.InnerException);
        var s = h.Process.Turns!.Snapshot();
        Assert.True(s.Running);
        Assert.True(s.Uncertain);
    }

    [Fact]
    public void BadBase64_BeginsNothing()
    {
        using var h = Harness.Create();
        Assert.Throws<ArgumentException>(() => h.Process.WriteTurnStart("not base64!"));
        Assert.Equal(AgentTurnSnapshot.Initial, h.Process.Turns!.Snapshot());
    }

    [Fact]
    public void APtyProcess_HasNoTurns_AndTurnStartIsPlainInput()
    {
        using var h = Harness.Create(hasScreen: true);
        Assert.Null(h.Process.Turns);
        h.Process.WriteTurnStart(B64("ls\r"));
        Assert.Equal("ls\r", h.Pty.Written);
    }

    // ── harness ─────────────────────────────────────────────────────────────────────────────

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) Assert.Fail("condition not met in time");
            await Task.Delay(10);
        }
    }

    private sealed class Harness : IDisposable
    {
        public required ScriptedPty Pty { get; init; }
        public required ManagedProcess Process { get; init; }
        public required LockedSink Sink { get; init; }

        public static Harness Create(bool hasScreen = false)
        {
            var pty = new ScriptedPty();
            var model = new ProcessModel
            {
                Id = "proc-turn",
                SessionManagerId = "sm",
                Kind = ProcessKind.Pty,
                Command = "claude",
                Name = "claude",
                StartedAt = DateTime.UtcNow,
            };
            var sink = new LockedSink();
            var client = new ServerClient(
                new StreamReader(Stream.Null),
                new StreamWriter(sink, leaveOpen: true) { AutoFlush = true });
            var process = new ManagedProcess(model, pty, onExited: null, hasScreen);
            process.AttachAndStartReading(client);
            return new Harness { Pty = pty, Process = process, Sink = sink };
        }

        private List<JsonElement> Notifications(string method)
        {
            var list = new List<JsonElement>();
            foreach (var line in Encoding.UTF8.GetString(Sink.Snapshot()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == method)
                    list.Add(doc.RootElement.GetProperty("params").Clone());
            }
            return list;
        }

        public List<JsonElement> Turns() => Notifications("process.turn");

        public List<(long Seq, string Text)> OutputFrames() => Notifications("process.output")
            .Select(p => (p.GetProperty("seq").GetInt64(),
                Encoding.UTF8.GetString(Convert.FromBase64String(p.GetProperty("data").GetString()!))))
            .ToList();

        public void Dispose() => Process.Dispose();
    }

    private sealed class LockedSink : Stream
    {
        private readonly MemoryStream _inner = new();
        public byte[] Snapshot() { lock (_inner) return _inner.ToArray(); }
        public override void Write(byte[] b, int o, int c) { lock (_inner) _inner.Write(b, o, c); }
        public override void Write(ReadOnlySpan<byte> s) { lock (_inner) _inner.Write(s); }
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) { Write(b, o, c); return Task.CompletedTask; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> m, CancellationToken ct = default) { Write(m.Span); return ValueTask.CompletedTask; }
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

    /// <summary>A pipe-like child: reads are scripted chunks (one per read), writes are recorded or fail.</summary>
    private sealed class ScriptedPty : IPtyConnection
    {
        private readonly Channel<byte[]?> _reads = Channel.CreateUnbounded<byte[]?>();
        private readonly ChunkReader _reader;
        private volatile bool _ended;
        private readonly RecordingWriter _writer = new();

        public ScriptedPty() => _reader = new ChunkReader(_reads.Reader);

        public bool FailWrites { set => _writer.Fail = value; }
        public string Written => _writer.Text;
        public void Emit(string s) => _reads.Writer.TryWrite(Encoding.UTF8.GetBytes(s));
        public void End() { _ended = true; _reads.Writer.TryWrite(null); }

        public int Pid => 4321;
        public int ExitCode => 0;
        public Stream ReaderStream => _reader;
        public Stream WriterStream => _writer;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public void Resize(int cols, int rows) { }
        public void Kill() => End();
        public bool WaitForExit(int milliseconds) => _ended;
        public void Dispose() => End();
    }

    private sealed class ChunkReader(ChannelReader<byte[]?> reads) : Stream
    {
        private bool _eof;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_eof) return 0;
            var chunk = await reads.ReadAsync(ct);
            if (chunk is null) { _eof = true; return 0; }
            chunk.CopyTo(buffer);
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
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private sealed class RecordingWriter : Stream
    {
        private readonly MemoryStream _inner = new();
        public volatile bool Fail;
        public string Text { get { lock (_inner) return Encoding.UTF8.GetString(_inner.ToArray()); } }
        public override void Write(byte[] b, int o, int c)
        {
            if (Fail) throw new IOException("broken pipe");
            lock (_inner) _inner.Write(b, o, c);
        }
        public override void Write(ReadOnlySpan<byte> s)
        {
            if (Fail) throw new IOException("broken pipe");
            lock (_inner) _inner.Write(s);
        }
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
}
