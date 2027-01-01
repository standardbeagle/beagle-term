using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>
/// The turn work fold (design §4.6) end to end: a real in-process daemon, the real <c>acp.*</c> handler
/// and a real (mock) agent (<c>Fixtures/mock-acp.js</c>, whose <c>/tool</c> prompt reports one tool call
/// the way opencode does — announced as <c>bash</c>, renamed to the command, completed). Skips rather
/// than lies when node is unavailable.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public sealed class AcpTurnFoldIntegrationTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9172);
        await _server.StartLocalAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private sealed class Conn(System.Net.Sockets.NetworkStream stream) : IAsyncDisposable
    {
        public StreamReader Reader { get; } = new(stream, leaveOpen: true);
        public StreamWriter Writer { get; } = new(stream, leaveOpen: true) { AutoFlush = true };
        public List<JsonElement> Notifications { get; } = [];

        public ValueTask DisposeAsync()
        {
            Writer.Dispose();
            Reader.Dispose();
            stream.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<Conn> ConnectAsync() => new(await UdsTestClient.ConnectAsync(_server.LocalSocketPath));

    private static string? Method(JsonElement e) => e.TryGetProperty("method", out var m) ? m.GetString() : null;

    private static async Task<JsonElement?> ReadOneAsync(Conn conn, CancellationToken ct)
    {
        var line = await conn.Reader.ReadLineAsync(ct);
        Assert.NotNull(line);
        var el = JsonDocument.Parse(line!).RootElement.Clone();
        if (Method(el) is { } m && m != "$/progress") conn.Notifications.Add(el);
        return el;
    }

    private async Task<JsonElement> RequestAsync(Conn conn, string method, object parameters)
    {
        var id = Interlocked.Increment(ref _requestId);
        await conn.Writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(id, method, parameters));
        using var timeout = TestTimeouts.HangToken();
        while (true)
        {
            var el = (await ReadOneAsync(conn, timeout.Token))!.Value;
            if (el.TryGetProperty("id", out var replyId) && replyId.ValueKind == JsonValueKind.Number && replyId.GetInt32() == id)
                return el;
        }
    }

    private static async Task ReadUntilAsync(Conn conn, Func<List<JsonElement>, bool> done)
    {
        using var timeout = TestTimeouts.HangToken();
        while (!done(conn.Notifications)) await ReadOneAsync(conn, timeout.Token);
    }

    private static IEnumerable<JsonElement> Folds(IEnumerable<JsonElement> stream) => stream
        .Where(e => Method(e) == "acp.turnFold")
        .Select(e => e.GetProperty("params").GetProperty("fold"));

    /// <summary>What the call printed: said once while it ran, and again from the record.</summary>
    private static void AssertOneOutput(IEnumerable<JsonElement> stream)
    {
        var result = Assert.Single(stream, e => Method(e) == "acp.callResult").GetProperty("params");
        Assert.Equal(("tc-mock-1", "entry-a entry-b"), (result.GetProperty("id").GetString(), result.GetProperty("output").GetString()));
    }

    [SkippableFact]
    public async Task AToolUsingTurn_SendsRunningFolds_ThenOneCompletedFold_BeforeTheIdle_AndTheReplayCarriesIt()
    {
        var command = MockAcpCommand();
        Skip.If(command is null, "Node or a space-free mock-acp.js path is unavailable");

        await using (var conn = await ConnectAsync())
        {
            var created = await RequestAsync(conn, "acp.create", new { sessionId = "fold-1", command, cwd = AppContext.BaseDirectory });
            Assert.False(created.TryGetProperty("error", out _), "create must succeed");
            await ReadUntilAsync(conn, n => n.Any(e => Method(e) == "acp.created"));

            var input = await RequestAsync(conn, "acp.input", new { sessionId = "fold-1", content = "/tool" });
            Assert.False(input.TryGetProperty("error", out _));
            await ReadUntilAsync(conn, n => n.Any(e => Method(e) == "acp.idle"));

            var folds = Folds(conn.Notifications).ToList();
            Assert.Contains(folds, f => f.GetProperty("state").GetString() == "running");
            var final = Assert.Single(folds, f => f.GetProperty("state").GetString() != "running");
            Assert.Equal("completed", final.GetProperty("state").GetString());
            Assert.Equal(1, final.GetProperty("counts").GetProperty("commands").GetInt32());
            var row = Assert.Single(final.GetProperty("rows").EnumerateArray());
            Assert.Equal("ls", row.GetProperty("title").GetString());
            Assert.Equal("completed", row.GetProperty("status").GetString());
            Assert.True(row.GetProperty("folded").GetBoolean());
            AssertOneOutput(conn.Notifications);

            var order = conn.Notifications.Select(Method).ToList();
            var finalIndex = conn.Notifications.FindIndex(e => Method(e) == "acp.turnFold"
                && e.GetProperty("params").GetProperty("fold").GetProperty("state").GetString() == "completed");
            Assert.True(finalIndex >= 0 && finalIndex < order.IndexOf("acp.idle"), "the final fold goes out ahead of the idle");
        }

        // A new window attaching replays the settled fold (it was journaled); nothing is running now.
        await using var again = await ConnectAsync();
        // The daemon releases the dropped client asynchronously; retry the attach until it has.
        using (var timeout = TestTimeouts.HangToken())
        {
            while (true)
            {
                var r = await RequestAsync(again, "acp.attach", new { sessionId = "fold-1", correlationId = "c2" });
                if (!r.TryGetProperty("error", out _)) break;
                again.Notifications.Clear();
                await Task.Delay(50, timeout.Token);
            }
        }
        await ReadUntilAsync(again, n => n.Any(e => Method(e) == "acp.attached"));
        var replayed = Folds(again.Notifications).ToList();
        Assert.Single(replayed);
        Assert.Equal("completed", replayed[0].GetProperty("state").GetString());
        AssertOneOutput(again.Notifications);
        var attached = again.Notifications.First(e => Method(e) == "acp.attached").GetProperty("params");
        Assert.True(!attached.TryGetProperty("turnFold", out var tf) || tf.ValueKind == JsonValueKind.Null);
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
