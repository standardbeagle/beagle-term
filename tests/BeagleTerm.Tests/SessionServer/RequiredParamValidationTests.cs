using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.RpcValidation;

/// <summary>
/// Tests that RPC handlers reject missing required parameters with InvalidParams
/// instead of silently substituting defaults.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class RequiredParamValidationTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9103);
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

    private static void AssertInvalidParams(JsonElement response, string expectedSubstring)
    {
        Assert.True(response.TryGetProperty("error", out var error),
            "Expected an error response");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains(expectedSubstring, message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- FileRpcHandler: file.write missing content ----

    [Fact]
    public async Task FileWrite_MissingContent_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("file.write", new { path = "/tmp/test.txt" });

        AssertInvalidParams(response, "content");
    }

    [Fact]
    public async Task FileWrite_EmptyContent_Succeeds()
    {
        // Empty string is a valid content value (user intentionally writing empty file).
        // Only null (missing param) should be rejected.
        var response = await SendRequestAsync("file.write", new
        {
            path = Path.Combine(Path.GetTempPath(), $"beagle-test-{Guid.NewGuid():N}.txt"),
            content = ""
        });

        Assert.True(response.TryGetProperty("result", out var result),
            "Expected a success response for empty-string content");
        Assert.True(result.GetProperty("success").GetBoolean());
    }

    // ---- AiRpcHandler: ai.create missing sessionId ----

    [Fact]
    public async Task AiCreate_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("ai.create", new { command = "claude" });

        AssertInvalidParams(response, "sessionId");
    }

    // ---- CopilotRpcHandler: copilot.create missing sessionId ----

    [Fact]
    public async Task CopilotCreate_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("copilot.create", new { model = "gpt-4.1" });

        AssertInvalidParams(response, "sessionId");
    }

    // ---- AcpRpcHandler: acp.create / acp.input / acp.close missing params ----

    [Fact]
    public async Task AcpCreate_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.create", new { command = "gemini" });

        AssertInvalidParams(response, "sessionId");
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
    public async Task AcpClose_MissingSessionId_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("acp.close", new { });

        AssertInvalidParams(response, "sessionId");
    }

    // ---- SessionRpcHandler: session.create missing cols/rows ----

    [Fact]
    public async Task SessionCreate_MissingCols_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("session.create", new { rows = 24 });

        AssertInvalidParams(response, "cols");
    }

    [Fact]
    public async Task SessionCreate_MissingRows_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("session.create", new { cols = 80 });

        AssertInvalidParams(response, "rows");
    }

    [Fact]
    public async Task SessionCreate_MissingBothColsAndRows_ReturnsInvalidParams()
    {
        var response = await SendRequestAsync("session.create", new { command = "bash" });

        AssertInvalidParams(response, "cols");
    }
}
