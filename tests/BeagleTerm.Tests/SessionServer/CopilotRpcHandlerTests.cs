using System.Net.Sockets;
using System.Text.Json;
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
