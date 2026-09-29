using System.Net.Sockets;
using System.Text.Json;
using Xunit;
using BeagleTerm.Terminal;

namespace BeagleTerm.Tests.Terminal;

// The socket path is built under XDG_RUNTIME_DIR / BEAGLETERM_INSTANCE, which
// SocketPathBuilderTests and the discovery tests repoint (and SocketPathBuilderTests deletes its
// directory on dispose). Running beside them, DisposeAsync_DeletesSocketFile built its socket in a
// directory that was then removed under it. Same collection, so they never overlap.
[Collection("LocalServerDiscoveryNamespace")]
public class TerminalSocketTests : IAsyncLifetime
{
    private TerminalSocket? _socket;

    /// <summary>
    /// A fixed name is a fixed socket path: a leftover file from a crashed run, or another test
    /// process on the machine, would collide. SocketPathBuilder shortens long names deterministically.
    /// </summary>
    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_socket != null)
            await _socket.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_CreatesSocketFile()
    {
        _socket = new TerminalSocket(Unique("test-start"));
        await _socket.StartAsync();

        Assert.True(File.Exists(_socket.SocketPath));
    }

    [Fact]
    public async Task StartAsync_SetsAuthKey()
    {
        _socket = new TerminalSocket(Unique("test-key"));
        await _socket.StartAsync();

        Assert.False(string.IsNullOrEmpty(_socket.AuthKey));
        Assert.Equal(43, _socket.AuthKey.Length); // 32 bytes -> base64url
    }

    [Fact]
    public async Task DisposeAsync_DeletesSocketFile()
    {
        _socket = new TerminalSocket(Unique("test-dispose"));
        await _socket.StartAsync();
        var path = _socket.SocketPath;

        Assert.True(File.Exists(path));

        await _socket.DisposeAsync();
        _socket = null; // Prevent double-dispose in DisposeAsync

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Connect_AuthenticateAndCallSessionInfo()
    {
        var sessionId = Unique("test-info");
        _socket = new TerminalSocket(sessionId);
        await _socket.StartAsync();

        // Connect a client
        using var clientSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await clientSocket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));

        var stream = new NetworkStream(clientSocket);
        var reader = new StreamReader(stream);
        var writer = new StreamWriter(stream) { AutoFlush = true };

        // Authenticate
        var authRequest = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "auth",
            @params = new { key = _socket.AuthKey }
        });
        await writer.WriteLineAsync(authRequest);

        var authResponse = await reader.ReadLineAsync();
        Assert.NotNull(authResponse);

        using var authDoc = JsonDocument.Parse(authResponse);
        Assert.True(authDoc.RootElement.GetProperty("result").GetProperty("authenticated").GetBoolean());

        // Call session.info
        var infoRequest = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "session.info"
        });
        await writer.WriteLineAsync(infoRequest);

        var infoResponse = await reader.ReadLineAsync();
        Assert.NotNull(infoResponse);

        using var infoDoc = JsonDocument.Parse(infoResponse);
        var result = infoDoc.RootElement.GetProperty("result");
        Assert.Equal(sessionId, result.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task Connect_RejectBadKey()
    {
        _socket = new TerminalSocket(Unique("test-badkey"));
        await _socket.StartAsync();

        using var clientSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await clientSocket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));

        var stream = new NetworkStream(clientSocket);
        var reader = new StreamReader(stream);
        var writer = new StreamWriter(stream) { AutoFlush = true };

        // Send auth with wrong key
        var authRequest = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "auth",
            @params = new { key = "wrong-key-definitely-not-valid-xxxxxxxxxxx" }
        });
        await writer.WriteLineAsync(authRequest);

        var response = await reader.ReadLineAsync();
        Assert.NotNull(response);

        using var doc = JsonDocument.Parse(response);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.AuthFailed, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Connect_RejectPreAuthMethods()
    {
        _socket = new TerminalSocket(Unique("test-preauth"));
        await _socket.StartAsync();

        using var clientSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await clientSocket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));

        var stream = new NetworkStream(clientSocket);
        var reader = new StreamReader(stream);
        var writer = new StreamWriter(stream) { AutoFlush = true };

        // Try calling session.info before auth
        var infoRequest = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "session.info"
        });
        await writer.WriteLineAsync(infoRequest);

        var response = await reader.ReadLineAsync();
        Assert.NotNull(response);

        using var doc = JsonDocument.Parse(response);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.AuthRequired, error.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task EventPubSub_DeliversBetweenClients()
    {
        _socket = new TerminalSocket(Unique("test-events"));
        await _socket.StartAsync();

        // Connect publisher
        using var pubSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await pubSocket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));
        var pubStream = new NetworkStream(pubSocket);
        var pubReader = new StreamReader(pubStream);
        var pubWriter = new StreamWriter(pubStream) { AutoFlush = true };

        // Connect subscriber
        using var subSocket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await subSocket.ConnectAsync(new UnixDomainSocketEndPoint(_socket.SocketPath));
        var subStream = new NetworkStream(subSocket);
        var subReader = new StreamReader(subStream);
        var subWriter = new StreamWriter(subStream) { AutoFlush = true };

        // Authenticate both
        async Task Authenticate(StreamWriter w, StreamReader r, string key)
        {
            var req = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "auth", @params = new { key } });
            await w.WriteLineAsync(req);
            await r.ReadLineAsync(); // consume auth response
        }

        await Authenticate(pubWriter, pubReader, _socket.AuthKey);
        await Authenticate(subWriter, subReader, _socket.AuthKey);

        // Subscribe
        var subReq = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "event.subscribe",
            @params = new { topic = "updates" }
        });
        await subWriter.WriteLineAsync(subReq);
        await subReader.ReadLineAsync(); // consume subscribe response

        // Publish
        var pubReq = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "event.publish",
            @params = new { topic = "updates", data = new { value = 42 } }
        });
        await pubWriter.WriteLineAsync(pubReq);
        await pubReader.ReadLineAsync(); // consume publish response

        // Subscriber should receive the notification
        var notification = await subReader.ReadLineAsync();
        Assert.NotNull(notification);
        Assert.Contains("event.delivery", notification);
        Assert.Contains("updates", notification);
    }

    [Fact]
    public void IsLocalhostUrl_ValidLocalhostUrls_ReturnsTrue()
    {
        Assert.True(TerminalSocket.IsLocalhostUrl("http://localhost:3000"));
        Assert.True(TerminalSocket.IsLocalhostUrl("https://localhost:8080/path"));
        Assert.True(TerminalSocket.IsLocalhostUrl("http://127.0.0.1:5000"));
        Assert.True(TerminalSocket.IsLocalhostUrl("http://[::1]:9090"));
    }

    [Fact]
    public void IsLocalhostUrl_NonLocalhostUrls_ReturnsFalse()
    {
        Assert.False(TerminalSocket.IsLocalhostUrl("http://example.com"));
        Assert.False(TerminalSocket.IsLocalhostUrl("https://google.com"));
        Assert.False(TerminalSocket.IsLocalhostUrl("http://192.168.1.1:8080"));
        Assert.False(TerminalSocket.IsLocalhostUrl("ftp://localhost:21"));
        Assert.False(TerminalSocket.IsLocalhostUrl("not-a-url"));
        Assert.False(TerminalSocket.IsLocalhostUrl(""));
    }
}
