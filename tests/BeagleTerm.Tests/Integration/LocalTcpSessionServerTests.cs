using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies that SessionServer can run in local mode over an owner-only Unix domain socket
/// (the security-hardened replacement for the former loopback-TCP transport), accepting
/// JSON-RPC requests without a separate auth step — the socket permission is the access boundary.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class LocalTcpSessionServerTests : IAsyncLifetime
{
    private SessionServer.SessionServer _server = null!;

    public async Task InitializeAsync()
    {
        // Nonzero seed → isolated socket path, so this class doesn't collide with other
        // parallel integration classes that also spin up a local daemon.
        _server = new SessionServer.SessionServer(port: 9104);
        await _server.StartLocalAsync();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
    }

    [Fact]
    public void StartLocal_BindsSocket()
    {
        Assert.False(string.IsNullOrEmpty(_server.LocalSocketPath),
            "LocalSocketPath should be set after StartLocalAsync");
        Assert.True(File.Exists(_server.LocalSocketPath),
            "The Unix domain socket file should exist after StartLocalAsync");
    }

    [Fact]
    public async Task Health_ReturnsOkOverSocket()
    {
        await using var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };

        var request = JsonRpcProtocol.SerializeRequest(1, "health");
        await writer.WriteLineAsync(request);

        var responseLine = await reader.ReadLineAsync();
        Assert.NotNull(responseLine);

        var doc = JsonDocument.Parse(responseLine!);
        var root = doc.RootElement;

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.True(root.TryGetProperty("result", out var result));
        Assert.Equal("ok", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("pid").GetInt32() > 0);
    }

    [Fact]
    public async Task LocalMode_SkipsAuth()
    {
        await using var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };

        // Send session.list directly without auth -- should succeed in local mode (the socket
        // permission is the access boundary, so no per-message auth handshake is required).
        var request = JsonRpcProtocol.SerializeRequest(1, "session.list");
        await writer.WriteLineAsync(request);

        var responseLine = await reader.ReadLineAsync();
        Assert.NotNull(responseLine);

        var doc = JsonDocument.Parse(responseLine!);
        var root = doc.RootElement;

        Assert.False(root.TryGetProperty("error", out _),
            "session.list should succeed without auth in local mode");
        Assert.True(root.TryGetProperty("result", out var result));
        Assert.Equal(JsonValueKind.Array, result.GetProperty("sessions").ValueKind);
    }

    [Fact]
    public async Task MalformedLine_ReturnsParseError_ConnectionSurvives()
    {
        await using var stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };

        // A single garbled line (as a flaky SSH exec channel might deliver) must NOT tear down the
        // connection. The server should reply with a JSON-RPC parse error (-32700) and keep serving.
        await writer.WriteLineAsync("this is not json {{{");

        var errorLine = await reader.ReadLineAsync();
        Assert.NotNull(errorLine);
        var errorDoc = JsonDocument.Parse(errorLine!);
        Assert.True(errorDoc.RootElement.TryGetProperty("error", out var error),
            "malformed input should produce a JSON-RPC error response, not a silent disconnect");
        Assert.Equal(JsonRpcProtocol.ParseError, error.GetProperty("code").GetInt32());

        // The connection must still be alive: a valid request on the SAME socket still works.
        await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(2, "health"));
        var healthLine = await reader.ReadLineAsync();
        Assert.NotNull(healthLine);
        var healthDoc = JsonDocument.Parse(healthLine!);
        Assert.Equal("ok",
            healthDoc.RootElement.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public async Task SeededServer_BindsIsolatedSocketPath()
    {
        await using var server = new SessionServer.SessionServer(port: 9114);
        await server.StartLocalAsync();

        Assert.NotEqual(_server.LocalSocketPath, server.LocalSocketPath);
        Assert.True(File.Exists(server.LocalSocketPath));

        // Verify connectivity on the isolated socket.
        await using var stream = await UdsTestClient.ConnectAsync(server.LocalSocketPath);
        using var reader = new StreamReader(stream, leaveOpen: true);
        await using var writer = new StreamWriter(stream, leaveOpen: true) { AutoFlush = true };

        await writer.WriteLineAsync(JsonRpcProtocol.SerializeRequest(1, "health"));

        var responseLine = await reader.ReadLineAsync();
        Assert.NotNull(responseLine);

        var doc = JsonDocument.Parse(responseLine!);
        Assert.Equal("ok", doc.RootElement.GetProperty("result").GetProperty("status").GetString());
    }
}
