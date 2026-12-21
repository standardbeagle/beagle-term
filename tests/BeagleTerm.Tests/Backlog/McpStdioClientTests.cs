using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>
/// The stdio MCP client the worktrack adapter keeps its one long-lived session through: the handshake, a tool's
/// structured answer and refusal, the server's own ping, a slow answer that times out without ending the session (a
/// session's end would release every lease it holds), and a session that dies being started again on the next call.
/// The server is a fake on in-process pipes.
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

        public FakeServer()
        {
            _clientWrites = new AnonymousPipeClientStream(PipeDirection.Out, _toServer.ClientSafePipeHandle);
            _clientReads = new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle);
            _out = new StreamWriter(_toClient, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _loop = Task.Run(LoopAsync);
        }

        public McpStdioClient.Connection Connection() => new(_clientWrites, _clientReads, process: null);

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

        public async ValueTask DisposeAsync()
        {
            // A hung-up server's writer has nothing left to flush into.
            foreach (var d in new IDisposable[] { _out, _toClient, _toServer, _clientWrites, _clientReads })
            {
                try { d.Dispose(); } catch (ObjectDisposedException) { } catch (IOException) { }
            }
            await _loop.WaitAsync(Bound);
        }
    }

    private static McpStdioClient ClientFor(Func<FakeServer> next, TimeSpan? timeout = null) =>
        new(_ => Task.FromResult(next().Connection()), "fake", timeout);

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
        server.OnCall = (_, _, id) =>
            Interlocked.Increment(ref calls) == 1
                ? Task.CompletedTask // never answered in time
                : server.SendAsync(new { jsonrpc = "2.0", id, result = new { content = Array.Empty<object>(), structuredContent = new { n = 2 } } });
        var connects = 0;
        using var client = ClientFor(() => { connects++; return server; }, TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<SourceUnreachableException>(() => client.CallToolAsync("slow", new { }, CancellationToken.None).WaitAsync(Bound));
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
        using var client = ClientFor(() => servers.Dequeue(), TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<SourceUnreachableException>(() => client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound));
        var again = await client.CallToolAsync("t", new { }, CancellationToken.None).WaitAsync(Bound);

        Assert.False(again.IsError);
        await first.DisposeAsync();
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
