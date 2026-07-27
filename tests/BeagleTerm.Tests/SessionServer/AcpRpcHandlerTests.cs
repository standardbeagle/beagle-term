using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Acp;

/// <summary>
/// Tests for AcpRpcHandler via the local UDS SessionServer. These cover RPC
/// routing and fail-fast parameter validation that never spawn an agent
/// process; the full create -> prompt -> idle lifecycle (which requires a real
/// or mock agent) is covered by AcpServiceLifecycleTests.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class AcpRpcHandlerTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9104);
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

    private static void AssertInvalidParams(JsonElement response, string? expectedSubstring = null)
    {
        Assert.True(response.TryGetProperty("error", out var error), "Expected an error response");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        if (expectedSubstring is not null)
            Assert.Contains(expectedSubstring, error.GetProperty("message").GetString(),
                StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownAcpMethod_ReturnsMethodNotFound()
    {
        var response = await SendRequestAsync("acp.nonexistent");

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Equal(JsonRpcProtocol.MethodNotFound, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task AcpInput_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new { content = "hello" });
        AssertInvalidParams(response, "sessionId");
    }

    [Fact]
    public async Task AcpInput_MissingContent_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new { sessionId = "x" });
        AssertInvalidParams(response, "content");
    }

    [Fact]
    public async Task AcpInput_UnknownSession_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.input", new
        {
            sessionId = "does-not-exist",
            content = "hello"
        });
        AssertInvalidParams(response, "not found");
    }

    [Fact]
    public async Task AcpClose_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.close", new { });
        AssertInvalidParams(response, "sessionId");
    }

    // Abort and permissionResponse intentionally do NOT reject missing params
    // (unlike copilot.abort) — they degrade to a no-op { ok = true }. Pin that
    // contract so a future change to add validation is a conscious decision.

    [Fact]
    public async Task AcpAbort_MissingSessionId_ReturnsOkNoOp()
    {
        var response = await SendRequestAsync("acp.abort", new { });

        Assert.False(response.TryGetProperty("error", out _), "abort must not reject missing sessionId");
        Assert.True(response.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task AcpPermissionResponse_MissingParams_ReturnsOkNoOp()
    {
        var response = await SendRequestAsync("acp.permissionResponse", new { });

        Assert.False(response.TryGetProperty("error", out _), "permissionResponse must not reject missing params");
        Assert.True(response.GetProperty("result").GetProperty("ok").GetBoolean());
    }
}
