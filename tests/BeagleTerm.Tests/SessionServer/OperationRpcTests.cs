using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.OperationRpc;

/// <summary>
/// operation.* over the daemon's own socket: the methods exist, answer a client that owns nothing,
/// and distinguish "no such operation" from "not finished".
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class OperationRpcTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9143);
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

    private async Task<JsonElement> SendAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await _writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));
        var line = await _reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(line);
        return JsonDocument.Parse(line!).RootElement;
    }

    [Fact]
    public async Task List_OnAFreshDaemon_IsEmpty()
    {
        var response = await SendAsync("operation.list");

        var result = response.GetProperty("result");
        Assert.Equal(0, result.GetProperty("operations").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("daemonInstanceId").GetString()));
    }

    [Theory]
    [InlineData("operation.get")]
    [InlineData("operation.wait")]
    [InlineData("operation.cancel")]
    public async Task UnknownOperation_IsNotFound_NotAHang(string method)
    {
        var response = await SendAsync(method, new { operationId = "op-nope", timeoutMs = 60_000 });

        var error = response.GetProperty("error");
        Assert.Equal("not-found", error.GetProperty("data").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("operation.get")]
    [InlineData("operation.wait")]
    [InlineData("operation.cancel")]
    public async Task MissingOperationId_IsRefused(string method)
    {
        var response = await SendAsync(method, new { });

        Assert.True(response.TryGetProperty("error", out var error));
        Assert.Contains("operationId", error.GetProperty("message").GetString());
    }
}
