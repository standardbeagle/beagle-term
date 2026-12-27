using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The stdio MCP client the worktrack adapter keeps its one long-lived session through: the handshake, a tool's
/// structured answer and refusal, the server's own ping, a slow answer that times out without ending the session (a
/// session's end would release every lease it holds), and a session that dies being started again on the next call.
/// The server is a fake on in-process pipes, and the call limit runs on a clock only the test moves: a runner whose
/// thread pool stands still for seconds cannot turn an answer that is coming into a timeout.
/// </summary>
public sealed class McpStdioClientTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    /// <summary>A fake MCP server: answers initialize, then hands each tools/call to <see cref="OnCall"/>.</summary>
    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toServer = new(PipeDirection.In);
        private readonly AnonymousPipeServerStream _toClient = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _clientWrites;
        private readonly AnonymousPipeClientStream _clientReads;
        private readonly StreamWriter _out;
        private readonly Task _loop;
        public readonly List<string> Methods = [];
        public readonly List<JsonElement> ClientReplies = [];
        public Func<string, JsonElement, long, Task>? OnCall;

        /// <summary>Awaited before each read the client makes, to hold its read loop at a chosen point.</summary>
        public Func<Task>? BeforeClientRead;

        public FakeServer()
        {
            _clientWrites = new AnonymousPipeClientStream(PipeDirection.Out, _toServer.ClientSafePipeHandle);
            _clientReads = new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle);
            _out = new StreamWriter(new LateCompletion(_toClient), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _loop = Task.Run(LoopAsync);
        }

        public McpStdioClient.Connection Connection() => new(_clientWrites, new HeldReads(this, _clientReads), process: null);

        public Task SendAsync(object frame) => _out.WriteLineAsync(JsonSerializer.Serialize(frame));

        public Task SendRawAsync(string line) => _out.WriteLineAsync(line);

        public void Hangup() => _toClient.Dispose();

        private async Task LoopAsync()
        {
            using var reader = new StreamReader(_toServer, new UTF8Encoding(false));
            try
            {
                while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
                {
                    using var doc = JsonDocument.Parse(line);
                    var f = doc.RootElement.Clone();
                    if (!f.TryGetProperty("method", out var m))
                    {
                        lock (ClientReplies) ClientReplies.Add(f);
                        continue;
                    }
                    var method = m.GetString()!;
                    lock (Methods) Methods.Add(method);
                    if (!f.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetInt64();
                    if (method == "initialize")
                        await SendAsync(new { jsonrpc = "2.0", id, result = new { protocolVersion = "2025-06-18", capabilities = new { }, serverInfo = new { name = "fake" } } });
                    else if (method == "tools/call" && OnCall is { } on)
                        await on(f.GetProperty("params").GetProperty("name").GetString()!, f.GetProperty("params").GetProperty("arguments"), id);
                }
            }
            catch (Exception) { /* the test ended the pipes */ }
        }

        /// <summary>
        /// Ends the loop BEFORE disposing what it writes with. The loop's last answer can still be in flight when the
        /// test is done with it: the client reads the bytes as soon as they are in the pipe, while the write that put
        /// them there completes later (on Windows, when the pipe I/O completion is delivered). Disposing the
        /// <see cref="StreamWriter"/> under that write throws "The stream is currently in use by a previous operation
        /// on the stream" — which CI saw fail a test whose every assertion had passed. Closing the client's ends
        /// first gives the loop end of input (and a broken pipe to any write still blocked), and once the loop has
        /// returned, nothing is writing.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            foreach (var d in new IDisposable[] { _clientWrites, _clientReads })
            {
                try { d.Dispose(); } catch (ObjectDisposedException) { } catch (IOException) { }
            }
            await _loop.WaitAsync(Bound);
            // A hung-up server's writer has nothing left to flush into.
            foreach (var d in new IDisposable[] { _out, _toClient, _toServer })
            {
                try { d.Dispose(); } catch (ObjectDisposedException) { } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// The fake's output pipe, whose writes complete a moment AFTER their bytes are readable — always, rather than
    /// only when a Windows runner's I/O completion happens to arrive late. It makes "the reply was read" never imply
    /// "the write that sent it has finished", so a fake that disposes under its own last write fails every run, not
    /// one in a few hundred.
    /// </summary>
    private sealed class LateCompletion(Stream inner) : Stream
    {
        private static readonly TimeSpan Lag = TimeSpan.FromMilliseconds(50);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await inner.WriteAsync(buffer, ct).ConfigureAwait(false);
            await inner.FlushAsync(ct).ConfigureAwait(false);
            await Task.Delay(Lag, CancellationToken.None).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>The client's end of the server's output, each read held by <see cref="FakeServer.BeforeClientRead"/>.</summary>
    private sealed class HeldReads(FakeServer server, Stream inner) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (server.BeforeClientRead is { } hold) await hold().ConfigureAwait(false);
            return await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>A clock only the test moves, which knows whether a call limit is running on it.</summary>
    private sealed class LimitClock : FakeTimeProvider
    {
        private int _running;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Counted(this, base.CreateTimer(callback, state, dueTime, period));
            Interlocked.Increment(ref _running);
            return timer;
        }

        /// <summary>The limit starts after the request is written, so the server can see a call before it is timed.</summary>
        public async Task UntilALimitRunsAsync()
        {
            using var hang = TestTimeouts.HangToken();
            while (Volatile.Read(ref _running) == 0) await Task.Delay(10, hang.Token);
        }

        private sealed class Counted(LimitClock clock, ITimer inner) : ITimer
        {
            private int _ended;
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _ended, 1) == 0) Interlocked.Decrement(ref clock._running);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static McpStdioClient ClientFor(Func<FakeServer> next, TimeProvider? time = null) =>
        new(_ => Task.FromResult(next().Connection()), "fake", time: time ?? new FakeTimeProvider());

    [Fact]
    public async Task ToolCall_ReturnsStructuredContent_AndRefusals()
    {
        await using var server = new FakeServer();
        server.OnCall = (name, args, id) => name == "echo"
            ? server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = new[] { new { type = "text", text = "ok" } }, structuredContent = new { got = args.GetProperty("x").GetInt32() } } })
            : server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = new[] { new { type = "text", text = "lease_held: {}" } }, isError = true } });
        using var client = ClientFor(() => server);

        var ok = await client.CallToolAsync("echo", new { x = 7 }, CancellationToken.None).WaitAsync(Bound);
        var refused = await client.CallToolAsync("claim", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.False(ok.IsError);
        Assert.Equal(7, ok.Structured!.Value.GetProperty("got").GetInt32());
        Assert.True(refused.IsError);
        Assert.Equal("lease_held", refused.Code);
        lock (server.Methods) Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/call", "tools/call" }, server.Methods);
    }

    [Fact]
    public async Task ServerPing_IsAnswered_AndStrayOutputIsIgnored()
    {
        await using var server = new FakeServer();
        server.OnCall = async (_, _, id) =>
        {
            await server.SendRawAsync("a log line that is not JSON");
            await server.SendAsync(new { jsonrpc = "2.0", id = 900, method = "ping" });
            await server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = Array.Empty<object>() } });
        };
        using var client = ClientFor(() => server);

        var r = await client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.False(r.IsError);
        var deadline = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < deadline)
        {
            lock (server.ClientReplies) if (server.ClientReplies.Count > 0) break;
            await Task.Delay(20);
        }
        lock (server.ClientReplies)
        {
            var pong = Assert.Single(server.ClientReplies);
            Assert.Equal(900, pong.GetProperty("id").GetInt64());
            Assert.True(pong.TryGetProperty("result", out _));
        }
    }

    [Fact]
    public async Task ASlowAnswer_TimesOutTheCall_ButKeepsTheSession()
    {
        await using var server = new FakeServer();
        var calls = 0;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnCall = (_, _, id) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                asked.TrySetResult();
                return Task.CompletedTask; // never answered in time
            }
            return server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = Array.Empty<object>(), structuredContent = new { n = 2 } } });
        };
        var connects = 0;
        var clock = new LimitClock();
        using var client = ClientFor(() => { connects++; return server; }, clock);

        var slow = client.CallToolAsync("slow", new { }, CancellationToken.None);
        await asked.Task.WaitAsync(Bound);
        await clock.UntilALimitRunsAsync();
        // The limit production runs with: not a moment before it, and then at once.
        Assert.Equal(TimeSpan.FromSeconds(60), McpStdioClient.DefaultCallTimeout);
        clock.Advance(McpStdioClient.DefaultCallTimeout - TimeSpan.FromMilliseconds(1));
        Assert.False(slow.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var late = await Assert.ThrowsAsync<SourceUnreachableException>(() => slow.WaitAsync(Bound));
        Assert.Equal("fake did not answer tools/call in 60s", late.Message);
        var second = await client.CallToolAsync("fast", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(2, second.Structured!.Value.GetProperty("n").GetInt32());
        Assert.Equal(1, connects);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task ASessionThatEnds_FailsItsCall_AndTheNextCallStartsANewOne()
    {
        var first = new FakeServer();
        first.OnCall = (_, _, _) =>
        {
            first.Hangup();
            return Task.CompletedTask;
        };
        await using var second = new FakeServer();
        second.OnCall = (_, _, id) => second.SendAsync(new { jsonrpc = "2.0", id, result = new { content = Array.Empty<object>() } });
        var servers = new Queue<FakeServer>([first, second]);
        using var client = ClientFor(() => servers.Dequeue());

        var ended = await Assert.ThrowsAsync<SourceUnreachableException>(() => client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound));
        Assert.Contains("session ended", ended.Message);
        var again = await client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.False(again.IsError);
        await first.DisposeAsync();
    }

    /// <summary>
    /// The new session's read loop may get its thread long after the call went out. Here it stands still from the
    /// handshake until the answer is already in the pipe: the call was registered before it was written, so the answer
    /// still finds it.
    /// </summary>
    [Fact]
    public async Task AnAnswerThatArrivesBeforeTheReadLoopLooks_StillReachesItsCall()
    {
        await using var server = new FakeServer();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        server.BeforeClientRead = () => Interlocked.Increment(ref reads) == 1 ? Task.CompletedTask : answered.Task;
        server.OnCall = async (_, _, id) =>
        {
            await server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = Array.Empty<object>(), structuredContent = new { n = 1 } } });
            answered.TrySetResult();
        };
        using var client = ClientFor(() => server);

        var r = await client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.Equal(1, r.Structured!.Value.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task FrameReader_SplitsLines_AndRefusesAnOversizedFrame()
    {
        var reader = new McpStdioClient.FrameReader(new StringReader("one\r\ntwo\n\nthree"), maxChars: 8);
        Assert.Equal("one", await reader.ReadAsync());
        Assert.Equal("two", await reader.ReadAsync());
        Assert.Equal("", await reader.ReadAsync());
        Assert.Equal("three", await reader.ReadAsync());
        Assert.Null(await reader.ReadAsync());

        var big = new McpStdioClient.FrameReader(new StringReader(new string('x', 9) + "\n"), maxChars: 8);
        await Assert.ThrowsAsync<InvalidDataException>(() => big.ReadAsync());
    }
}

/// <summary>
/// An MCP server's stderr is kept to its last few lines, each cut short, and never read a whole line at a time: a server
/// that writes without newlines (a progress bar, a binary dump) grew one string until the daemon ran out of memory, and
/// with it every terminal it holds.
/// </summary>
public sealed class McpStderrTailTests
{
    /// <summary>A stream that can only be read in chunks: asking it for a whole line is the unbounded read.</summary>
    private sealed class ChunkOnlyReader(string text) : TextReader
    {
        private int _at;
        public override int Read(char[] buffer, int index, int count)
        {
            var n = Math.Min(count, text.Length - _at);
            text.CopyTo(_at, buffer, index, n);
            _at += n;
            return n;
        }
        public override int Read() => _at < text.Length ? text[_at++] : -1;
        public override int Peek() => _at < text.Length ? text[_at] : -1;
        public override string ReadLine() => throw new InvalidOperationException("an unbounded line read");
        public override Task<string?> ReadLineAsync() => throw new InvalidOperationException("an unbounded line read");
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("an unbounded line read");
    }

    [Fact]
    public async Task ALineWithNoEnd_IsCutShort_NotReadWhole()
    {
        var text = "first\n" + new string('x', 10_000) + "\nlast";

        var tail = await McpStdioClient.StderrTailAsync(new ChunkOnlyReader(text)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(["first", new string('x', McpStdioClient.StderrLineChars), "last"], tail);
    }

    [Fact]
    public async Task OnlyTheLastLinesAreKept()
    {
        var text = string.Join("\n", Enumerable.Range(1, 12).Select(i => "line " + i)) + "\n";

        var tail = await McpStdioClient.StderrTailAsync(new ChunkOnlyReader(text)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Enumerable.Range(8, 5).Select(i => "line " + i), tail);
    }
}
