using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

// Same namespace as the rest of this directory. BeagleTerm.Tests.Copilot is excluded from the
// fast gate wholesale (it holds the SDK-backed suites); this class is an in-process TCP server
// test like its siblings and runs in the `tman test` tier under Category=Integration.
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Tests for CopilotRpcHandler via the local TCP SessionServer.
/// These test the RPC routing and error handling; actual SDK calls require
/// a running Copilot CLI and are covered by CopilotServiceIntegrationTests.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class CopilotRpcHandlerTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9102);
        await _server.StartLocalAsync();

        _stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
    }

    public async Task DisposeAsync()
    {
        _writer.Dispose();
        _reader.Dispose();
        _stream.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<JsonElement> SendRequestAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        var request = parameters != null
            ? JsonRpcProtocol.SerializeRequest(id, method, parameters)
            : JsonRpcProtocol.SerializeRequest(id, method);
        await _writer.WriteLineAsync(request);

        var responseLine = await _reader.ReadLineAsync();
        Assert.NotNull(responseLine);
        return JsonDocument.Parse(responseLine!).RootElement;
    }

    [Fact]
    public async Task UnknownCopilotMethod_ReturnsMethodNotFound()
    {
        var response = await SendRequestAsync("copilot.nonexistent");

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.MethodNotFound, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new { content = "hello" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_MissingContent_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new { sessionId = "nonexistent" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotSend_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.send", new
        {
            sessionId = "does-not-exist",
            content = "hello"
        });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("not found", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task CopilotAbort_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.abort", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotAbort_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.abort", new { sessionId = "unknown" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotKill_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.kill", new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task CopilotKill_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.kill", new { sessionId = "unknown" });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
    }
}

/// <summary>
/// Pins the attach ordering the GUI depends on, mirroring the ACP assertion in
/// <c>AcpReconnectSurvivalTests.ReattachingReplaysWhatTheAgentSaidWhileTheGuiWasGone</c>:
/// the synthesized <c>copilot.created</c>, bound to THIS attach's correlation id, must precede
/// the replayed backlog — the frontend binds its sessionId on created and drops notifications
/// for sessions it has not been told about, so the order is load bearing, not cosmetic.
/// The journal is seeded directly so no Copilot SDK/subprocess is involved.
/// </summary>
public sealed class CopilotAttachOrderingTests
{
    [Fact]
    public async Task Attach_EmitsCreatedWithThisAttachsCorrelationId_BeforeTheReplay()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        var buffered = JsonRpcProtocol.SerializeNotification(
            "copilot.delta", new { sessionId = "att-1", content = "while-away" });
        handler.SeedDetachedJournalSessionForTest("att-1", "gpt-4.1", buffered);

        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var request = JsonRpcProtocol.TryParseRequest(
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"att-1","correlationId":"corr-2"}}""")!;
        await handler.HandleAsync("copilot.attach", client, request, CancellationToken.None);

        var lines = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();

        // [0] the response, [1] the synthesized created bound to THIS attach, [2] the backlog.
        Assert.True(lines[0].TryGetProperty("id", out var id) && id.GetInt32() == 1,
            "the response must precede everything, so the GUI's request settles first");
        Assert.Equal("copilot.created", lines[1].GetProperty("method").GetString());
        Assert.Equal("corr-2", lines[1].GetProperty("params").GetProperty("correlationId").GetString());
        Assert.Equal("copilot.delta", lines[2].GetProperty("method").GetString());
        Assert.Contains("while-away", lines[2].GetProperty("params").GetProperty("content").GetString());
    }
}

/// <summary>
/// Copilot never marked a session exited — ACP and AI did — so <c>PruneExitedSessions</c> was a
/// no-op for it and a dead chat stayed in the journal for the daemon's lifetime. The shutdown
/// path is driven through its test seam; no SDK/subprocess is involved.
/// </summary>
public sealed class CopilotSessionExitTests
{
    private static async Task<List<JsonElement>> CallAsync(CopilotRpcHandler handler, string json)
    {
        var output = new MemoryStream();
        var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), writer);

        var request = JsonRpcProtocol.TryParseRequest(json)!;
        await handler.HandleAsync(request.Method, client, request, CancellationToken.None);

        return Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task AShutDownSessionIsMarkedExited_AndTheSweepPrunesIt()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-1", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-1", content = "x" }));

        // Nothing has exited yet, so a sweep with a cutoff in the future must keep it.
        Assert.Equal(0, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));

        handler.SimulateSessionShutdownForTest("gone-1");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":1,"method":"copilot.list"}""");
        var entry = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray().Single();
        Assert.True(entry.GetProperty("exited").GetBoolean(),
            "copilot.list must report the session as exited, not still running");

        // Kept, not dropped, so a reattaching client is told; the sweep is what drops it.
        Assert.Equal(1, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(0, handler.PruneExitedSessions(DateTime.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public async Task ShutdownIsReplayedToADetachedOwnerOnAttach()
    {
        // The owner was disconnected when the session died. The exit must be in the transcript
        // it gets back, or the GUI shows a chat that is silently dead.
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-2", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-2", content = "x" }));
        handler.SimulateSessionShutdownForTest("gone-2");

        var lines = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.attach","params":{"sessionId":"gone-2","correlationId":"c"}}""");

        Assert.True(lines[0].GetProperty("result").GetProperty("exited").GetBoolean());
        Assert.Contains(lines, l =>
            l.TryGetProperty("method", out var m) && m.GetString() == "copilot.exited");
    }

    [Fact]
    public async Task AFailedCreateReusingALiveIdDoesNotForgetTheLiveSession()
    {
        // Both maps are keyed by a client-chosen id. A create that reuses a live session's id
        // and fails late (client start, CreateSessionAsync) used to roll back unconditionally
        // and Forget the OTHER session: gone from copilot.list, attach said missing, its SDK
        // handle still running. Whether the create fails at client start (no CLI on this box)
        // or at the id collision (CLI present), the live entry must survive.
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("dup-1", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "dup-1", content = "x" }));

        var create = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.create","params":{"sessionId":"dup-1"}}""");
        Assert.True(create[0].TryGetProperty("error", out _), "the create must be refused, not silently succeed");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
        var ids = list[0].GetProperty("result").GetProperty("sessions").EnumerateArray()
            .Select(s => s.GetProperty("sessionId").GetString()).ToList();
        Assert.Contains("dup-1", ids);
    }

    [Fact]
    public async Task KillingAnAlreadyExitedSessionForgetsItInsteadOfFailing()
    {
        var handler = new CopilotRpcHandler(new ConcurrentDictionary<string, ServerClient>());
        handler.SeedDetachedJournalSessionForTest("gone-3", "gpt-4.1",
            JsonRpcProtocol.SerializeNotification("copilot.delta", new { sessionId = "gone-3", content = "x" }));
        handler.SimulateSessionShutdownForTest("gone-3");

        var kill = await CallAsync(handler,
            """{"jsonrpc":"2.0","id":1,"method":"copilot.kill","params":{"sessionId":"gone-3"}}""");
        Assert.True(kill[0].TryGetProperty("result", out _), "closing an exited chat is not an error");

        var list = await CallAsync(handler, """{"jsonrpc":"2.0","id":2,"method":"copilot.list"}""");
        Assert.Empty(list[0].GetProperty("result").GetProperty("sessions").EnumerateArray());
    }
}
