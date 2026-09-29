using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Verifies that SessionServer can run in local mode over an owner-only Unix domain socket
/// (the security-hardened replacement for the former loopback-TCP transport), accepting
/// JSON-RPC requests without a separate auth step — the socket permission is the access boundary.
///
/// <para>
/// Replies are read through <see cref="DaemonWireClient"/>: matched by id and bounded. A raw
/// <c>ReadLineAsync()</c> here had no deadline (a lost reply hung the whole run) and would have
/// taken a <c>$/progress</c> heartbeat for the answer.
/// </para>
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
        await using var wire = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);

        var root = await wire.RequestAsync("health");

        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.True(root.TryGetProperty("result", out var result));
        Assert.Equal("ok", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("pid").GetInt32() > 0);
    }

    [Fact]
    public async Task LocalMode_SkipsAuth()
    {
        await using var wire = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);

        // Send session.list directly without auth -- should succeed in local mode (the socket
        // permission is the access boundary, so no per-message auth handshake is required).
        var root = await wire.RequestAsync("session.list");

        Assert.False(root.TryGetProperty("error", out _),
            "session.list should succeed without auth in local mode");
        Assert.True(root.TryGetProperty("result", out var result));
        Assert.Equal(JsonValueKind.Array, result.GetProperty("sessions").ValueKind);
    }

    [Fact]
    public async Task MalformedLine_ReturnsParseError_ConnectionSurvives()
    {
        await using var wire = await DaemonWireClient.ConnectSocketAsync(_server.LocalSocketPath);

        // A single garbled line (as a flaky SSH exec channel might deliver) must NOT tear down the
        // connection. The server should reply with a JSON-RPC parse error (-32700) and keep serving.
        wire.SendLine("this is not json {{{");

        // Found by shape: a line that could not be parsed has no id to echo back.
        var errorReply = await wire.WaitForFrameAsync(
            e => e.TryGetProperty("error", out _), "the parse-error reply");
        Assert.Equal(JsonRpcProtocol.ParseError,
            errorReply.GetProperty("error").GetProperty("code").GetInt32());

        // The connection must still be alive: a valid request on the SAME socket still works.
        var health = await wire.RequestAsync("health");
        Assert.Equal("ok", health.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public async Task SeededServer_BindsIsolatedSocketPath()
    {
        await using var server = new SessionServer.SessionServer(port: 9114);
        await server.StartLocalAsync();

        Assert.NotEqual(_server.LocalSocketPath, server.LocalSocketPath);
        Assert.True(File.Exists(server.LocalSocketPath));

        // Verify connectivity on the isolated socket.
        await using var wire = await DaemonWireClient.ConnectSocketAsync(server.LocalSocketPath);
        var health = await wire.RequestAsync("health");
        Assert.Equal("ok", health.GetProperty("result").GetProperty("status").GetString());
    }
}
