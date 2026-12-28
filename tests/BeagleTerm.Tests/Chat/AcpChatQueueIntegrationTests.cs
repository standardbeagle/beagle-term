using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The prompt queue (design §6.1) end to end: a real in-process daemon, the real <c>acp.*</c> handler and a
/// real (mock) agent process (<c>Fixtures/mock-acp.js</c>, whose <c>/slow &lt;ms&gt;</c> prompt holds a turn
/// open and ends it "cancelled" on <c>session/cancel</c>). Skips rather than lies when node is unavailable.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AcpChatQueueIntegrationTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9171);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn : IAsyncDisposable
    {
        public required NetworkStream Stream { get; init; }
        public required StreamReader Reader { get; init; }
        public required StreamWriter Writer { get; init; }
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            Stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync()
    {
        var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        return new Conn
        {
            Stream = stream,
            Reader = new StreamReader(stream, leaveOpen: true),
            Writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true },
        };
    }

    private static bool IsProgress(JsonElement e)
        => e.TryGetProperty("method", out var m) && m.GetString() == "$/progress";

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object parameters)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(id, method, parameters));
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("id", out var replyId) && replyId.ValueKind == JsonValueKind.Number && replyId.GetInt32() == id)
                return el;
            if (el.TryGetProperty("method", out _) && !IsProgress(el)) conn.Notifications.Add(el);
        }
    }

    /// <summary>Reads notifications (keeping every one) until <paramref name="done"/> holds of what was read.</summary>
    private static async Task ReadUntilAsync(Conn conn, Func<List<JsonElement>, bool> done)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!done(conn.Notifications))
        {
            var line = await conn.Reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var el = JsonDocument.Parse(line!).RootElement.Clone();
            if (el.TryGetProperty("method", out _) && !IsProgress(el)) conn.Notifications.Add(el);
        }
    }

    private static string? Method(JsonElement e) => e.TryGetProperty("method", out var m) ? m.GetString() : null;

    private static List<string> Deltas(IEnumerable<JsonElement> stream) => stream
        .Where(e => Method(e) == "acp.delta")
        .Select(e => e.GetProperty("params").GetProperty("content").GetString() ?? "")
        .ToList();

    /// <summary>The prompts the daemon handed to the agent from the queue, in order (<c>sent</c> on <c>acp.queue</c>).</summary>
    private static List<string> Sent(IEnumerable<JsonElement> stream) => stream
        .Where(e => Method(e) == "acp.queue"
            && e.GetProperty("params").TryGetProperty("sent", out var s) && s.ValueKind == JsonValueKind.Object)
        .Select(e => e.GetProperty("params").GetProperty("sent").GetProperty("text").GetString() ?? "")
        .ToList();

    private static string? Outcome(JsonElement idle)
        => idle.GetProperty("params").GetProperty("turnState").TryGetProperty("lastOutcome", out var last)
           && last.TryGetProperty("outcome", out var o) ? o.GetString() : null;

    private async Task<Conn> CreateChatAsync(string sessionId, string command)
    {
        var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new { sessionId, command, cwd = AppContext.BaseDirectory });
        Assert.False(created.TryGetProperty("error", out _), "create must succeed");
        await ReadUntilAsync(conn, n => n.Any(e => Method(e) == "acp.created"));
        var queues = conn.Notifications.First(e => Method(e) == "acp.created").GetProperty("params");
        Assert.True(queues.TryGetProperty("queues", out var q) && q.GetBoolean(), "the daemon says it keeps a queue");
        return conn;
    }

    /// <summary>A talk about a project ("Plan work") names its model: the agent is on it before it answers the first prompt.</summary>
    [SkippableFact]
    public async Task AChatStartedOnAModel_IsOnIt_BeforeItsFirstPrompt_AndAnEffortTheAgentHasNotIsSaid()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new
            { sessionId = "on-model", command, cwd = AppContext.BaseDirectory, initialPrompt = "first", model = "mock/model-b", effort = "high" });
        Assert.False(created.TryGetProperty("error", out _));
        await ReadUntilAsync(conn, n => Deltas(n).Any(d => d.Contains("Echo: first", StringComparison.Ordinal)));

        var on = conn.Notifications.FindIndex(e => Method(e) == "acp.configOptions" && e.GetRawText().Contains("\"currentValue\":\"mock/model-b\"", StringComparison.Ordinal));
        Assert.InRange(on, 0, conn.Notifications.FindIndex(e => Method(e) == "acp.delta") - 1);
        Assert.Contains(conn.Notifications, e => Method(e) == "acp.error" && e.GetRawText().Contains("uses its own setting", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AModelTheAgentNeverAnswersAbout_DoesNotHoldTheChat()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var handler = (BeagleTerm.SessionServer.AcpRpcHandler)typeof(BeagleTerm.SessionServer.SessionServer)
            .GetField("_acpHandler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_server)!;
        handler.SettingWait = TimeSpan.FromMilliseconds(50);
        await using var conn = await ConnectAsync();
        var created = await RequestAsync(conn, "acp.create", new { sessionId = "silent", command, cwd = AppContext.BaseDirectory, initialPrompt = "first", model = "mock/silent" });
        Assert.False(created.TryGetProperty("error", out _));
        await ReadUntilAsync(conn, n => Deltas(n).Any(d => d.Contains("Echo: first", StringComparison.Ordinal)));
        Assert.Contains(conn.Notifications, e => Method(e) == "acp.error" && e.GetRawText().Contains("could not be set", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task PromptsQueuedDuringATurn_AreSentOnePerTurnEnd_InOrder()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await CreateChatAsync("queue-order", command!);

        var input = await RequestAsync(conn, "acp.input", new { sessionId = "queue-order", content = "/slow 1500" });
        Assert.False(input.TryGetProperty("error", out _));

        var first = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-order", op = "add", text = "first" });
        var second = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-order", op = "add", text = "second" });
        Assert.False(first.TryGetProperty("error", out _));
        var items = second.GetProperty("result").GetProperty("queue").GetProperty("items");
        Assert.Equal(["first", "second"], items.EnumerateArray().Select(i => i.GetProperty("text").GetString()).ToArray());

        await ReadUntilAsync(conn, n => Deltas(n).Contains("Echo: second"));

        Assert.Equal(["first", "second"], Sent(conn.Notifications));
        var deltas = Deltas(conn.Notifications);
        var slowDone = deltas.IndexOf("Slow: done");
        var echoFirst = deltas.IndexOf("Echo: first");
        var echoSecond = deltas.IndexOf("Echo: second");
        Assert.True(slowDone >= 0 && slowDone < echoFirst && echoFirst < echoSecond,
            $"one prompt per turn end, in order: {string.Join(" | ", deltas)}");

        // Each queued prompt began its own turn only after the previous turn's idle.
        var methods = conn.Notifications.Select(Method).ToList();
        var sentAt = conn.Notifications.Select((e, i) => (e, i))
            .Where(x => Method(x.e) == "acp.queue" && x.e.GetProperty("params").TryGetProperty("sent", out var s)
                && s.ValueKind == JsonValueKind.Object).Select(x => x.i).ToList();
        var idles = methods.Select((m, i) => (m, i)).Where(x => x.m == "acp.idle").Select(x => x.i).ToList();
        Assert.True(idles.Count >= 2 && idles[0] < sentAt[0] && idles[1] < sentAt[1],
            $"sent before its turn's predecessor ended: {string.Join(",", methods)}");
    }

    [SkippableFact]
    public async Task InterruptAndSend_CancelsTheTurn_AndSendsOnceItEndsCancelled()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        await using var conn = await CreateChatAsync("queue-interrupt", command!);

        await RequestAsync(conn, "acp.input", new { sessionId = "queue-interrupt", content = "/slow 60000" });
        await ReadUntilAsync(conn, n => Deltas(n).Contains("Slow: start"));

        var reply = await RequestAsync(conn, "acp.queue", new { sessionId = "queue-interrupt", op = "interrupt", text = "urgent" });
        Assert.False(reply.TryGetProperty("error", out _));

        await ReadUntilAsync(conn, n => Deltas(n).Contains("Echo: urgent"));
        Assert.Equal(["urgent"], Sent(conn.Notifications));
        Assert.DoesNotContain("Slow: done", Deltas(conn.Notifications));

        // The stopped turn ended as a cancellation, and the prompt went only after it.
        var idle = conn.Notifications.First(e => Method(e) == "acp.idle");
        Assert.Equal("cancelled", Outcome(idle));
        var idleAt = conn.Notifications.IndexOf(idle);
        var sentAt = conn.Notifications.FindIndex(e => Method(e) == "acp.queue"
            && e.GetProperty("params").TryGetProperty("sent", out var s) && s.ValueKind == JsonValueKind.Object);
        Assert.True(idleAt < sentAt);
    }

    [SkippableFact]
    public async Task Attach_CarriesTheQueue_AndCloseForgetsIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");
        var conn = await CreateChatAsync("queue-attach", command!);
        await RequestAsync(conn, "acp.input", new { sessionId = "queue-attach", content = "/slow 60000" });
        await RequestAsync(conn, "acp.queue", new { sessionId = "queue-attach", op = "add", text = "kept" });
        await conn.DisposeAsync();

        await using var again = await ConnectAsync();
        // The daemon releases the dropped client asynchronously; retry the attach until it has.
        using (var timeout = TestTimeouts.HangToken())
        {
            while (true)
            {
                var r = await RequestAsync(again, "acp.attach", new { sessionId = "queue-attach", correlationId = "c2" });
                if (!r.TryGetProperty("error", out _)) break;
                await Task.Delay(50, timeout.Token);
            }
        }
        await ReadUntilAsync(again, n => n.Any(e => Method(e) == "acp.attached"));
        var attached = again.Notifications.First(e => Method(e) == "acp.attached");
        var items = attached.GetProperty("params").GetProperty("queue").GetProperty("items");
        Assert.Equal("kept", items[0].GetProperty("text").GetString());

        var closed = await RequestAsync(again, "acp.close", new { sessionId = "queue-attach" });
        Assert.False(closed.TryGetProperty("error", out _));
        var gone = await RequestAsync(again, "acp.queue", new { sessionId = "queue-attach", op = "resume" });
        // A closed chat is forgotten by the journal: the op is refused, not applied to a ghost queue.
        Assert.True(gone.TryGetProperty("error", out _));
    }

    private static string? MockAcpCommand()
    {
        var script = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));
        if (!File.Exists(script) || script.Contains(' ')) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                FileName = BeagleTerm.Utilities.LaunchDirectory.Program("node"),
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;
            if (!p.WaitForExit(TestTimeouts.Hang) || p.ExitCode != 0) return null;
        }
        catch { return null; }
        return $"node {script}";
    }
}
