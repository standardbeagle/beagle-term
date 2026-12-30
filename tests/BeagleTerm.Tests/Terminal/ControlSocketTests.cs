using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Terminal;

public class ControlSocketTests : IAsyncLifetime
{
    private ControlSocket _socket = null!;

    public async Task InitializeAsync()
    {
        _socket = new ControlSocket(paths: PrivatePaths.Scratch());

        // Wire up a simple exec handler for testing
        _socket.ExecHandler = (command, sessionId) =>
        {
            return Task.FromResult(new ControlExecResult
            {
                Success = true,
                Outputs = [new OutputBlock { Content = $"echo: {command}", Stream = OutputStream.Stdout }],
                Objects = [],
                Errors = []
            });
        };

        _socket.VarGetHandler = (name, sessionId) =>
        {
            return Task.FromResult<object?>(name switch
            {
                "__LastResult" => "test-value",
                _ => null
            });
        };

        _socket.SessionListHandler = () =>
        [
            new ControlSessionInfo { Id = "session-1", Name = "Default", Cwd = "/work" }
        ];

        _socket.StatusHandler = (sessionId) => Task.FromResult(new ControlStatusResult
        {
            Cwd = "/home/test",
            IsRunning = false,
            SessionCount = 1,
            Pid = Environment.ProcessId
        });

        _socket.JobListHandler = _ => Task.FromResult<IReadOnlyList<object>>([]);

        await _socket.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _socket.DisposeAsync();
    }

    [Fact]
    public void SocketPath_IsNotEmpty()
    {
        Assert.NotEmpty(_socket.SocketPath);
        Assert.EndsWith("control.sock", _socket.SocketPath);
    }

    [Fact]
    public async Task DisposeAsync_DeletesSocketFile()
    {
        var path = _socket.SocketPath;
        Assert.True(File.Exists(path));

        await _socket.DisposeAsync();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void AuthKey_IsNotEmpty()
    {
        Assert.NotEmpty(_socket.AuthKey);
    }

    [Fact]
    public async Task Auth_SucceedsWithCorrectKey()
    {
        using var client = await ConnectClient();

        var result = await CallRpc(client, "auth", new { key = _socket.AuthKey });
        Assert.True(result.GetProperty("authenticated").GetBoolean());
    }

    [Fact]
    public async Task Auth_FailsWithWrongKey()
    {
        using var client = await ConnectClient();

        var (_, error) = await CallRpcWithError(client, "auth", new { key = "wrong-key" });
        Assert.NotNull(error);
        Assert.Equal(-32001, error.Value.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Exec_ReturnsOutput()
    {
        using var client = await ConnectClient();
        await Authenticate(client);

        var result = await CallRpc(client, "exec", new { command = "hello world" });
        Assert.True(result.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task VarGet_ReturnsValue()
    {
        using var client = await ConnectClient();
        await Authenticate(client);

        var result = await CallRpc(client, "var.get", new { name = "__LastResult" });
        Assert.Equal("__LastResult", result.GetProperty("name").GetString());
        Assert.Equal("test-value", result.GetProperty("value").GetString());
    }

    [Fact]
    public async Task SessionList_ReturnsSessions()
    {
        using var client = await ConnectClient();
        await Authenticate(client);

        var result = await CallRpc(client, "session.list", null);
        var sessions = result.GetProperty("sessions");
        Assert.Equal(JsonValueKind.Array, sessions.ValueKind);
        Assert.Equal(1, sessions.GetArrayLength());
    }

    [Fact]
    public async Task Status_ReturnsStatus()
    {
        using var client = await ConnectClient();
        await Authenticate(client);

        var result = await CallRpc(client, "status", null);
        Assert.Equal("/home/test", result.GetProperty("cwd").GetString());
        Assert.Equal(Environment.ProcessId, result.GetProperty("pid").GetInt32());
    }

    [Fact]
    public async Task Unauthenticated_RejectsRequests()
    {
        using var client = await ConnectClient();

        var (_, error) = await CallRpcWithError(client, "exec", new { command = "test" });
        Assert.NotNull(error);
        Assert.Equal(-32000, error.Value.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownMethod_ReturnsError()
    {
        using var client = await ConnectClient();
        await Authenticate(client);

        var (_, error) = await CallRpcWithError(client, "nonexistent.method", null);
        Assert.NotNull(error);
        Assert.Equal(-32601, error.Value.GetProperty("code").GetInt32());
    }

    // --- Helpers ---

    private async Task<Socket> ConnectClient()
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));
        return socket;
    }

    private async Task Authenticate(Socket client)
    {
        var result = await CallRpc(client, "auth", new { key = _socket.AuthKey });
        Assert.True(result.GetProperty("authenticated").GetBoolean());
    }

    private static async Task<JsonElement> CallRpc(Socket client, string method, object? @params)
    {
        var (result, error) = await CallRpcWithError(client, method, @params);
        if (error.HasValue)
            throw new Exception($"RPC error: {error.Value}");
        return result;
    }

    private static async Task<(JsonElement Result, JsonElement? Error)> CallRpcWithError(
        Socket client, string method, object? @params)
    {
        var request = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
        };
        if (@params != null)
            request["params"] = @params;

        var json = JsonSerializer.Serialize(request) + "\n";
        var sendBytes = Encoding.UTF8.GetBytes(json);
        await client.SendAsync(sendBytes, SocketFlags.None);

        // Read response (simple: read until newline)
        var buffer = new byte[65536];
        var received = await client.ReceiveAsync(buffer, SocketFlags.None);
        var response = Encoding.UTF8.GetString(buffer, 0, received).Trim();

        using var doc = JsonDocument.Parse(response);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var error))
            return (default, error.Clone());

        if (root.TryGetProperty("result", out var result))
            return (result.Clone(), null);

        throw new Exception($"Invalid response: {response}");
    }
}

public class ControlSocketInfoTests
{
    [Fact]
    public void GetInfoPath_IsControlJson_InTheStateDirectory()
    {
        using var paths = PrivatePaths.Create();
        var path = ControlSocketInfo.GetInfoPath(paths: paths);
        Assert.Equal(Path.Combine(BeagleTerm.Utilities.BeagleTermPaths.StateDirectory(paths), "control.json"), path);
    }

    [Fact]
    public void WriteAndRead_RoundTrips()
    {
        using var paths = PrivatePaths.Create();
        ControlSocketInfo.Write("/work/test.sock", "test-key-123", 12345, paths: paths);

        var info = ControlSocketInfo.Read(paths: paths);
        Assert.NotNull(info);
        Assert.Equal("/work/test.sock", info.SocketPath);
        Assert.Equal("test-key-123", info.AuthKey);
        Assert.Equal(12345, info.Pid);

        ControlSocketInfo.Delete(paths: paths);
        Assert.Null(ControlSocketInfo.Read(paths: paths));
    }
}
