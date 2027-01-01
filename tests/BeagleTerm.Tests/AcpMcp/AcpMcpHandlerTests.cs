using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Secrets;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.AcpMcp;

/// <summary>
/// <c>acp.create</c> through the daemon's handler against the mock ACP agent (Fixtures/mock-acp.js), which records
/// the <c>mcpServers</c> it was given: BeagleTerm's own server with a minted chat identity, revoked when the chat
/// closes or its agent exits; the capability filter; and a user server's secret reaching only the agent — never the
/// daemon log or the chat's transcript.
/// </summary>
public sealed class AcpMcpHandlerTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly TestTempDir _rootTemp = TestTempDir.Create("acp-mcp-h");
    private string _root => _rootTemp.Path;
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private TranscriptStore _store = null!;
    private AcpRpcHandler _handler = null!;
    private readonly List<string> _ended = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tools"));
        File.WriteAllText(Path.Combine(_root, "tools", OperatingSystem.IsWindows() ? "bctl.exe" : "bctl"), "");
        _store = new TranscriptStore(Path.Combine(_root, "transcripts"));
        _handler = new AcpRpcHandler(_clients, _store)
        {
            McpToolDirectory = Path.Combine(_root, "tools"),
            McpSecrets = new SecretLeaseCache(),
            McpEnvironment = _ => null,
            ChatCallerEnded = id => { lock (_ended) _ended.Add(id); },
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _handler.DisposeAsync();
        foreach (var c in _clients.Values) await c.DisposeAsync();
        try { await _store.FlushAsync().WaitAsync(Bound); } catch (Exception ex) when (ex is not TimeoutException) { }
        await _store.DisposeAsync();
        _rootTemp.Dispose();
    }

    private static string MockScript => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "mock-acp.js"));

    private static bool NodeAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("node"), "--version")
            { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            if (p is null) return false;
            p.WaitForExit(TestTimeouts.Hang);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    private string? MockCommand(string caps, string record)
    {
        if (!NodeAvailable() || MockScript.Contains(' ') || record.Contains(' ')) return null;
        return $"node {MockScript} --mcp-caps={caps} --record-mcp={record}";
    }

    private (ServerClient Client, MemoryStream Output) Client()
    {
        var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[client.Id] = client;
        return (client, output);
    }

    private static List<JsonElement> Lines(MemoryStream output) =>
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToList();

    private Task Call(ServerClient client, int id, string method, object @params) =>
        _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(id, method, @params))!,
            CancellationToken.None).WaitAsync(Bound);

    private static JsonElement Recorded(string file) => JsonDocument.Parse(File.ReadAllText(file)).RootElement.Clone();

    private static JsonElement Server(JsonElement record, string name) =>
        record.GetProperty("mcpServers").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    private static string? Env(JsonElement server, string name) =>
        server.GetProperty("env").EnumerateArray().FirstOrDefault(e => e.GetProperty("name").GetString() == name) is { ValueKind: JsonValueKind.Object } e
            ? e.GetProperty("value").GetString() : null;

    private static JsonElement CreatedMcp(MemoryStream output) =>
        Lines(output).Single(l => l.TryGetProperty("method", out var m) && m.GetString() == "acp.created")
            .GetProperty("params").GetProperty("mcp");

    [SkippableFact]
    public async Task Create_OffersBeagleTermAsTheChat_AndCloseRevokesTheIdentity()
    {
        var record = Path.Combine(_root, "record-1.json");
        var command = MockCommand("", record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();

        await Call(client, 1, "acp.create", new { sessionId, command, cwd = _root });

        var own = Server(Recorded(record), "beagleterm");
        Assert.False(own.TryGetProperty("type", out _));
        Assert.Equal(new[] { "mcp" }, own.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
        var callerId = "acp-" + sessionId;
        Assert.Equal(callerId, Env(own, "BEAGLE_PROCESS_ID"));
        var token = Env(own, ProcessTokens.EnvVar);
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal(callerId, ProcessTokens.ProcessOf(token));
        Assert.Equal("node chat", AgentChatCallers.Of(callerId)!.Name);
        Assert.Equal(new[] { "beagleterm" }, CreatedMcp(output).GetProperty("offered").EnumerateArray().Select(e => e.GetString()));

        await Call(client, 2, "acp.close", new { sessionId });

        Assert.Null(ProcessTokens.ProcessOf(token));
        Assert.Null(AgentChatCallers.Of(callerId));
        lock (_ended) Assert.Contains(callerId, _ended);
    }

    [SkippableFact]
    public async Task AgentExit_RevokesTheIdentity()
    {
        var record = Path.Combine(_root, "record-2.json");
        var command = MockCommand("", record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, _) = Client();
        await Call(client, 1, "acp.create", new { sessionId, command, cwd = _root });
        var token = Env(Server(Recorded(record), "beagleterm"), ProcessTokens.EnvVar);
        Assert.NotNull(ProcessTokens.ProcessOf(token));

        _handler.SimulateAgentExitedForTest(sessionId);

        Assert.Null(ProcessTokens.ProcessOf(token));
        await Call(client, 2, "acp.close", new { sessionId });
    }

    /// <summary>Stop ends the turn and the agent lets go of its call; the connection that waits is its MCP server's, and stays.</summary>
    [SkippableFact]
    public async Task ATurnThatIsOver_WaitsOnNoCard()
    {
        var command = MockCommand("", Path.Combine(_root, "record-turn.json"));
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();
        await Call(client, 1, "acp.create", new { sessionId, command, cwd = _root });
        Assert.NotNull(_handler.BeginUserWait(AgentChatCallers.CallerIdOf(sessionId), "t", "Push it?", Task.Delay(Timeout.Infinite)));
        Assert.Equal("Push it?", _handler.WaitingOn(sessionId));

        await Call(client, 2, "acp.input", new { sessionId, content = "hello" });

        Assert.True(SpinWait.SpinUntil(() => _handler.WaitingOn(sessionId) is null, Bound), "the turn's end left the wait");
        await Call(client, 3, "acp.close", new { sessionId });
    }

    [SkippableTheory]
    [InlineData("", false)]
    [InlineData("http", true)]
    public async Task HttpServers_GoOnlyToAnAgentThatAdvertisedHttp(string caps, bool offered)
    {
        var record = Path.Combine(_root, $"record-caps-{caps}.json");
        var command = MockCommand(caps, record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();

        await Call(client, 1, "acp.create", new
        {
            sessionId, command, cwd = _root,
            mcp = new { servers = new object[] { new { name = "docs", type = "http", url = "https://mcp.example/docs" } } },
        });

        var names = Recorded(record).GetProperty("mcpServers").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToList();
        Assert.Contains("beagleterm", names);
        Assert.Equal(offered, names.Contains("docs"));
        var withheld = CreatedMcp(output).GetProperty("withheld").EnumerateArray().ToList();
        Assert.Equal(!offered, withheld.Any(w => w.GetProperty("name").GetString() == "docs"
            && w.GetProperty("reason").GetString() == "transport-unsupported"));
        await Call(client, 2, "acp.close", new { sessionId });
    }

    [SkippableFact]
    public async Task BeagleTermServerOff_MintsNoIdentity()
    {
        var record = Path.Combine(_root, "record-off.json");
        var command = MockCommand("", record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, _) = Client();

        await Call(client, 1, "acp.create", new { sessionId, command, cwd = _root, mcp = new { beagleterm = false } });

        Assert.Empty(Recorded(record).GetProperty("mcpServers").EnumerateArray());
        Assert.Null(AgentChatCallers.Of("acp-" + sessionId));
        await Call(client, 2, "acp.close", new { sessionId });
    }

    [SkippableFact]
    public async Task UserServerSecret_ReachesTheAgentOnly_NeverTheLogOrTheTranscript()
    {
        var record = Path.Combine(_root, "record-secret.json");
        var command = MockCommand("", record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var secretValue = "sv-" + Guid.NewGuid().ToString("N");
        _handler.McpSecrets.Lease([new SecretLease("MOCK_MCP_KEY", [], secretValue, SecretDelivery.OnRequest, DateTimeOffset.UtcNow.AddHours(1))], replace: true);
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();

        await Call(client, 1, "acp.create", new
        {
            sessionId, command, cwd = _root,
            mcp = new { servers = new object[] { new { name = "keyed", command = "/usr/bin/keyed-mcp", secrets = new[] { "MOCK_MCP_KEY" } } } },
        });
        var token = Env(Server(Recorded(record), "beagleterm"), ProcessTokens.EnvVar)!;
        Assert.Equal(secretValue, Env(Server(Recorded(record), "keyed"), "MOCK_MCP_KEY"));
        await Call(client, 2, "acp.input", new { sessionId, content = "/mcp" });
        await Call(client, 3, "acp.close", new { sessionId });
        await _store.FlushAsync().WaitAsync(Bound);

        var log = ServerLog.ReadAllForTests();
        Assert.Contains("keyed (stdio)", log);
        Assert.DoesNotContain(secretValue, log);
        Assert.DoesNotContain(token, log);
        var wire = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain(secretValue, wire);
        Assert.DoesNotContain(token, wire);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_root, "transcripts"), "*", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(secretValue, text);
            Assert.DoesNotContain(token, text);
        }
    }

    [SkippableFact]
    public async Task UserServerWithAMissingSecret_IsWithheld_AndTheChatStillStarts()
    {
        var record = Path.Combine(_root, "record-missing.json");
        var command = MockCommand("", record);
        Skip.If(command is null, "node or a space-free fixture path unavailable");
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();

        await Call(client, 1, "acp.create", new
        {
            sessionId, command, cwd = _root,
            mcp = new { servers = new object[] { new { name = "keyed", command = "/usr/bin/keyed-mcp", secrets = new[] { "NOT_HELD_KEY" } } } },
        });

        Assert.DoesNotContain(Recorded(record).GetProperty("mcpServers").EnumerateArray(), s => s.GetProperty("name").GetString() == "keyed");
        Assert.Contains(CreatedMcp(output).GetProperty("withheld").EnumerateArray(),
            w => w.GetProperty("reason").GetString() == "secret-not-held: NOT_HELD_KEY");
        await Call(client, 2, "acp.close", new { sessionId });
    }

    [Fact]
    public async Task MalformedMcp_RefusesTheCreate_NamingTheProblem()
    {
        var sessionId = Guid.NewGuid().ToString();
        var (client, output) = Client();

        await Call(client, 1, "acp.create", new
        {
            sessionId, command = "no-such-agent-mcp", cwd = _root,
            mcp = new { servers = new object[] { new { name = "beagleterm", command = "/x" } } },
        });

        var error = Lines(output).Single(l => l.TryGetProperty("id", out var id) && id.GetInt32() == 1).GetProperty("error");
        Assert.Contains("reserved", error.GetProperty("message").GetString());
        Assert.Null(AgentChatCallers.Of("acp-" + sessionId));
    }
}
