using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Copilot;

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
