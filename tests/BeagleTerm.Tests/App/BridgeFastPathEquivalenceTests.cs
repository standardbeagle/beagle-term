using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using Xunit.Abstractions;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The bridge→frontend fast path (<see cref="BridgeFastPath"/>) must send exactly what the slow
/// path sends. Two halves: <see cref="SessionBridge.ClassifyFrame"/> (one parse per line) against
/// <see cref="JsonRpcProtocol.TryParseResponse"/> + <see cref="JsonRpcProtocol.TryParseRequest"/>,
/// and the router's direct frame writer against the dictionary-merge-serialize route.
/// </summary>
public sealed class BridgeFastPathEquivalenceTests
{
    private readonly ITestOutputHelper _output;

    public BridgeFastPathEquivalenceTests(ITestOutputHelper output) => _output = output;

    /// <summary>The options <see cref="MessageDispatcher"/> gives the production sender.</summary>
    private static JsonSerializerOptions ProductionOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // What the daemon writes: JsonRpcProtocol's default encoder, so ANSI escapes, quotes and
    // non-ASCII arrive \u-escaped; some lines are hand-written with raw UTF-8 too.
    private static string Line(string method, object @params) => JsonRpcProtocol.SerializeNotification(method, @params);

    private static readonly string Base64Chunk = Convert.ToBase64String(
        Enumerable.Range(0, 4096).Select(i => (byte)(i * 31 % 256)).ToArray());

    private static readonly string AnsiText =
        "\u001b[1;32muser@host\u001b[0m:~$ ls \"quoted\" 'single' <tag> & más — 日本語 🐶\r\n\ttab\\back";

    public static TheoryData<string, string> HotLines() => new()
    {
        { "process.output", Line("process.output", new { processId = "p-1", data = AnsiText }) },
        { "process.output", Line("process.output", new { processId = "p-1", data = Base64Chunk }) },
        { "process.output", Line("process.output", new { processId = "p-2", data = "" }) },
        { "sm.output", Line("sm.output", new { sessionId = "sm-server", executionId = "e-1", output = AnsiText }) },
        // No sessionId: the router injects one (when exactly one manager is wired).
        { "sm.output", Line("sm.output", new { executionId = "e-2", output = new { text = AnsiText, stream = "stdout" } }) },
        // Missing optional fields altogether.
        { "sm.output", Line("sm.output", new { output = "x" }) },
        { "sm.output", "{\"jsonrpc\":\"2.0\",\"method\":\"sm.output\",\"params\":{}}" },
        // Top-level keys the serializer must escape (the dictionary-key path vs the property path).
        {
            "sm.output",
            "{\"jsonrpc\":\"2.0\",\"method\":\"sm.output\",\"params\":{\"executionId\":\"e-k\",\"ключ\":1,\"a\\\"b\":2,\"<x>&'+\":3,\"t\\tab\":\"\\u001b[0m\"}}"
        },
        {
            "sm.object", Line("sm.object", new
            {
                sessionId = (string?)null,
                executionId = "e-3",
                data = new
                {
                    typeName = "System.IO.FileInfo",
                    properties = new object[]
                    {
                        new { name = "Name", value = "naïve \"file\".txt" },
                        new { name = "Length", value = 12345678901234L },
                        new { name = "Ratio", value = 0.1 },
                        new { name = "Nested", value = new { a = new[] { 1, 2, 3 }, b = (object?)null, c = true } },
                    },
                },
            })
        },
        // Raw UTF-8 (not \u-escaped), escaped key, a null, numbers in odd forms, a nested array.
        {
            "sm.object",
            "{\"jsonrpc\":\"2.0\",\"method\":\"sm.object\",\"params\":{\"executionId\":\"e-4\",\"data\":{\"ключ\":\"значение 🐶\",\"we\\\"ird\":[1e3,-0.0,1.50,null,{\"x\":[[]]}],\"esc\":\"\\u0041\\n\\/\"}}}"
        },
        { "sm.error", Line("sm.error", new { sessionId = "sm-server", executionId = "e-5", error = new { message = "Cannot find path 'C:\\nope' <because>", category = "ObjectNotFound" } }) },
        { "sm.error", Line("sm.error", new { executionId = "e-6", error = "plain" }) },
    };

    // ── The router: fast frame vs dictionary-merge-serialize ─────────────────────────────────

    [Theory]
    [MemberData(nameof(HotLines))]
    public void TheFastFrame_IsTheSlowFrame_ForEveryHotMethod(string method, string line)
    {
        var element = ParamsOf(line);
        foreach (var wiring in new[] { "one-manager", "unwired", "two-managers" })
        {
            var fast = Route(method, element, fastPath: true, wiring, out var fastSender);
            var slow = Route(method, element, fastPath: false, wiring, out var slowSender);

            Assert.Equal(1L, fastSender.FastFramesSent);
            Assert.Equal(0L, slowSender.FastFramesSent);
            AssertSameFrame(slow, fast, $"{method} ({wiring})");
        }
    }

    [Fact]
    public void ANonHotNotification_TakesTheSlowPath_EvenWithTheFastPathOn()
    {
        var element = ParamsOf(Line("sm.complete", new { executionId = "e-1", exitCode = 0 }));
        var sent = Route("sm.complete", element, fastPath: true, "one-manager", out var sender);

        Assert.Equal(0L, sender.FastFramesSent);
        var payload = JsonDocument.Parse(sent).RootElement.GetProperty("payload");
        Assert.Equal("mgr-1", payload.GetProperty("sessionId").GetString());
    }

    [Fact]
    public void AHotNotificationWithNonObjectParams_TakesTheSlowPath()
    {
        var element = ParamsOf("{\"jsonrpc\":\"2.0\",\"method\":\"sm.output\",\"params\":[1,2]}");
        var fast = Route("sm.output", element, fastPath: true, "unwired", out var sender);
        var slow = Route("sm.output", element, fastPath: false, "unwired", out _);

        Assert.Equal(0L, sender.FastFramesSent);
        Assert.Equal(slow, fast);
    }

    private static string Route(string method, JsonElement @params, bool fastPath, string wiring,
        out MessageSender sender)
    {
        var transport = new RecordingTransport();
        sender = new MessageSender(transport, ProductionOptions());
        var router = new BridgeNotificationRouter(sender, new Dictionary<string, string>
        {
            ["process.output"] = "process:output",
            ["sm.output"] = "sm:output",
            ["sm.object"] = "sm:object",
            ["sm.error"] = "sm:exec:error",
            ["sm.complete"] = "sm:complete",
        }, fastPath: fastPath);
        var bridge = new FakeBridge();
        switch (wiring)
        {
            case "one-manager":
                router.WireIfNeeded(bridge, "mgr-1");
                break;
            case "two-managers":
                router.WireIfNeeded(bridge, "mgr-1");
                router.WireIfNeeded(bridge, "mgr-2");
                break;
            default:
                router.WireIfNeeded(bridge);
                break;
        }
        bridge.Fire(method, @params);
        return Assert.Single(transport.Snapshot());
    }

    private static void AssertSameFrame(string expected, string actual, string because)
    {
        using var e = JsonDocument.Parse(expected);
        using var a = JsonDocument.Parse(actual);
        Assert.True(JsonElement.DeepEquals(e.RootElement, a.RootElement), $"{because}:\nslow {expected}\nfast {actual}");
        // Stronger than required, and true today: the same bytes (same order, same escaping).
        Assert.Equal(expected, actual);
    }

    /// <summary>The params element as the bridge's fast parse produces it: a child of the line's document.</summary>
    private static JsonElement ParamsOf(string line)
    {
        var kind = SessionBridge.ClassifyFrame(Encoding.UTF8.GetBytes(line), out _, out _, out var @params);
        Assert.Equal(SessionBridge.FrameKind.Notification, kind);
        return @params!.Value;
    }

    // ── The bridge: one parse vs response-then-request ───────────────────────────────────────

    public static TheoryData<string> ClassifiedLines() => new()
    {
        "{\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{\"clientId\":\"c-1\",\"n\":[1,2]}}",
        "{\"jsonrpc\":\"2.0\",\"id\":\"s-7\",\"result\":null}",
        "{\"jsonrpc\":\"2.0\",\"id\":8,\"error\":{\"code\":-32030,\"message\":\"gone\",\"data\":{\"holder\":\"c-2\"}}}",
        "{\"jsonrpc\":\"2.0\",\"id\":9,\"error\":{\"message\":\"no code\"}}",
        "{\"jsonrpc\":\"2.0\",\"id\":10}",
        "{\"jsonrpc\":\"2.0\",\"id\":null,\"result\":1}",
        "{\"jsonrpc\":\"2.0\",\"method\":\"$/progress\",\"params\":{\"id\":3}}",
        "{\"jsonrpc\":\"2.0\",\"method\":\"process.exited\",\"params\":{\"processId\":\"p\",\"exitCode\":0}}",
        "{\"jsonrpc\":\"2.0\",\"method\":\"server.shuttingDown\"}",
        "{\"params\":{\"a\":1},\"method\":\"sm.output\",\"jsonrpc\":\"2.0\"}",
        Line("sm.output", new { sessionId = "s", executionId = "e", output = AnsiText }),
        "{\"jsonrpc\":\"1.0\",\"method\":\"sm.output\"}",
        "{\"method\":\"sm.output\"}",
        "{\"jsonrpc\":\"2.0\",\"method\":42}",
        "{\"jsonrpc\":\"2.0\"}",
        "{\"jsonrpc\":\"2.0\",\"method\":\"x\"} trailing",
        "{\"jsonrpc\":\"2.0\",\"method\":\"x\"}   ",
        "not json",
        "{\"jsonrpc\":\"2.0\",\"method\":\"x\"",
        "",
        "   ",
    };

    [Theory]
    [MemberData(nameof(ClassifiedLines))]
    public void OneParse_ClassifiesEveryLineAsTheTwoParsesDid(string line)
    {
        var kind = SessionBridge.ClassifyFrame(Encoding.UTF8.GetBytes(line), out var response, out var method, out var @params);

        var slowResponse = JsonRpcProtocol.TryParseResponse(line);
        var slowRequest = slowResponse is null ? JsonRpcProtocol.TryParseRequest(line) : null;

        if (slowResponse is not null)
        {
            Assert.Equal(SessionBridge.FrameKind.Response, kind);
            Assert.Equal(slowResponse.Id, response!.Id);
            Assert.Equal(slowResponse.Result?.GetRawText(), response.Result?.GetRawText());
            Assert.Equal(slowResponse.Error?.Code, response.Error?.Code);
            Assert.Equal(slowResponse.Error?.Message, response.Error?.Message);
            Assert.Equal(slowResponse.Error?.Data?.GetRawText(), response.Error?.Data?.GetRawText());
        }
        else if (slowRequest is not null)
        {
            Assert.Equal(SessionBridge.FrameKind.Notification, kind);
            Assert.Equal(slowRequest.Method, method);
            Assert.Equal(slowRequest.Params?.GetRawText(), @params?.GetRawText());
        }
        else
        {
            Assert.Equal(SessionBridge.FrameKind.Unparseable, kind);
        }
    }

    /// <summary>
    /// Lines the slow path did not survive: TryGetProperty / GetString / GetInt64 threw
    /// InvalidOperationException or FormatException, which nothing caught, and the read loop —
    /// with every pending request on the bridge — ended. The single parse answers instead.
    /// </summary>
    [Theory]
    [InlineData("[1,2,3]", "Unparseable")]
    [InlineData("42", "Unparseable")]
    [InlineData("{\"jsonrpc\":2,\"method\":\"x\"}", "Unparseable")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1.5,\"result\":1}", "Response")]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":\"flat\"}", "Response")]
    public void LinesThatKilledTheSlowPath_AreAnswered(string line, string expectedKind)
    {
        // A string, not the enum: an internal type cannot appear in a public test's signature.
        var expected = Enum.Parse<SessionBridge.FrameKind>(expectedKind);
        Assert.Equal(expected, SessionBridge.ClassifyFrame(Encoding.UTF8.GetBytes(line), out var response, out _, out _));
        if (line.Contains("\"error\"")) Assert.True(response!.IsError);
    }

    // ── End to end through a real bridge, both readers ───────────────────────────────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ABridge_AnswersRequests_AndDeliversNotifications_OnEitherPath(bool fastPath, bool stringReader)
    {
        var pipe = new Pipe();
        var notifications = new ConcurrentQueue<WorkspaceNotificationEventArgs>();
        var gotTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamReader = new StreamReader(pipe.Reader.AsStream(), Encoding.UTF8);
        var writer = new StreamWriter(Stream.Null) { AutoFlush = true };
        using var bridge = stringReader
            ? new SessionBridge(new BoundedLineReader(streamReader).ReadLineAsync,
                (line, ct) => Task.CompletedTask, "test", fastPath: fastPath)
            : new SessionBridge(streamReader, writer, "test", fastPath: fastPath);
        bridge.NotificationReceived += (_, e) =>
        {
            notifications.Enqueue(e);
            if (notifications.Count == 2) gotTwo.TrySetResult();
        };
        bridge.StartReading();

        var pending = bridge.SendRequestAsync("health");
        var text = "{\"jsonrpc\":\"2.0\",\"method\":\"$/progress\",\"params\":{\"id\":1}}\r\n"
            + Line("sm.output", new { executionId = "e-1", output = AnsiText }) + "\r\n"
            + "garbage line\n"
            + "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"clientId\":\"client-ü\"}}\n"
            + "{\"jsonrpc\":\"2.0\",\"method\":\"process.exited\",\"params\":{\"processId\":\"p-1\"}}\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));

        var response = await pending.WaitAsync(TestTimeouts.Hang);
        await gotTwo.Task.WaitAsync(TestTimeouts.Hang);
        await pipe.Writer.CompleteAsync();

        Assert.Equal("client-ü", bridge.ClientId);
        Assert.Equal("client-ü", response.Result!.Value.GetProperty("clientId").GetString());
        var list = notifications.ToList();
        Assert.Equal(["sm.output", "process.exited"], list.Select(n => n.Method));
        // The params outlive the line they came from (the document is never pooled or reused).
        Assert.Equal(AnsiText, list[0].Params!.Value.GetProperty("output").GetString());
        Assert.Equal("p-1", list[1].Params!.Value.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task TheUtf8Reader_FramesAsTheStringReaderDoes()
    {
        var text = "one\r\ntwo\n\n" + AnsiText.Replace("\r\n", " ") + "\n" + new string('é', 20_000) + "🐶\nthree";
        var asText = new BoundedLineReader(new StringReader(text));
        var asUtf8 = new BoundedLineReader(new StringReader(text));
        while (true)
        {
            var expected = await asText.ReadLineAsync(default);
            var actual = await asUtf8.ReadLineUtf8Async(default);
            if (expected is null)
            {
                Assert.Null(actual);
                break;
            }
            Assert.Equal(expected, Encoding.UTF8.GetString(actual!.Value.Span));
        }
    }

    [Fact]
    public async Task TheUtf8Reader_KeepsTheFrameCeiling()
    {
        Assert.Equal("abcd", Encoding.UTF8.GetString((await new BoundedLineReader(new StringReader("abcd\n"), 4).ReadLineUtf8Async(default))!.Value.Span));
        await Assert.ThrowsAsync<IOException>(async () =>
            await new BoundedLineReader(new StringReader("abcde\n"), 4).ReadLineUtf8Async(default));
    }

    // ── Measurement: garbage per chunk, slow vs fast ─────────────────────────────────────────

    /// <summary>
    /// The audit measured ~13 bytes of garbage per byte of PTY output forwarded. This runs the
    /// GUI's whole per-line path — frame a line, classify it, route it to a frontend string — for
    /// a ~4 KB chunk of terminal output, both ways, and reports bytes per chunk. The bound is
    /// generous on purpose (an allocation count, not a timing; it does not move under load).
    /// </summary>
    [Fact]
    public async Task TheFastPath_AllocatesFarLessPerChunk()
    {
        var chunk = string.Concat(Enumerable.Repeat(AnsiText, 4096 / AnsiText.Length + 1))[..4096];
        var line = Line("process.output", new { processId = "proc-1234", data = chunk });
        const int lines = 400;
        var text = string.Concat(Enumerable.Repeat(line + "\n", lines));

        var slow = await MeasureAsync(text, lines, fastPath: false);
        var fast = await MeasureAsync(text, lines, fastPath: true);
        _output.WriteLine($"line {Encoding.UTF8.GetByteCount(line)} bytes ({chunk.Length} chars of output): slow {slow} B/chunk, fast {fast} B/chunk ({100.0 * fast / slow:F0}%)");

        Assert.True(fast < slow * 3 / 4, $"fast {fast} B/chunk vs slow {slow} B/chunk");
    }

    private static async Task<long> MeasureAsync(string text, int lines, bool fastPath)
    {
        var transport = new CountingTransport();
        var sender = new MessageSender(transport, ProductionOptions());
        var router = new BridgeNotificationRouter(sender,
            new Dictionary<string, string> { ["process.output"] = "process:output" }, fastPath: fastPath);
        var bridge = new FakeBridge();
        router.WireIfNeeded(bridge, "mgr-1");

        // Warm-up: JIT, pools, the sender's frame buffer.
        await RunAsync(new BoundedLineReader(new StringReader(text)), 20, fastPath, bridge);

        var reader = new BoundedLineReader(new StringReader(text));
        var before = GC.GetAllocatedBytesForCurrentThread();
        await RunAsync(reader, lines, fastPath, bridge);
        var after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(lines + 20, transport.Count);
        return (after - before) / lines;
    }

    /// <summary>The per-line work of SessionBridge's read loop, synchronously (StringReader never awaits).</summary>
    private static async Task RunAsync(BoundedLineReader reader, int lines, bool fastPath, FakeBridge bridge)
    {
        for (var i = 0; i < lines; i++)
        {
            if (fastPath)
            {
                var utf8 = (await reader.ReadLineUtf8Async(default))!.Value;
                SessionBridge.ClassifyFrame(utf8.Span, out _, out var method, out var @params);
                bridge.Fire(method!, @params!.Value);
            }
            else
            {
                var line = (await reader.ReadLineAsync(default))!;
                if (JsonRpcProtocol.TryParseResponse(line) is not null) throw new InvalidOperationException();
                var request = JsonRpcProtocol.TryParseRequest(line)!;
                bridge.Fire(request.Method, request.Params!.Value);
            }
        }
    }

    // ── Fakes ────────────────────────────────────────────────────────────────────────────────

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public List<string> Snapshot() => _messages.ToList();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class CountingTransport : IMessageTransport
    {
        public int Count;
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => Count++;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class FakeBridge : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public void Fire(string method, JsonElement @params) =>
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, @params));

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }
}
