using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Tests for the /session-file HTTP proxy endpoint in ViewFileServer.
/// Covers local file serving, remote file serving via bridge, path validation,
/// and error handling for missing parameters.
/// </summary>
public class SessionFileProxyTests : IAsyncLifetime, IDisposable
{
    private readonly HttpListener _listener;
    private readonly HttpClient _client;
    private readonly ViewFileServer _fileServer;
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _bridgeManager;
    private readonly SessionContextManager _contextManager;
    private readonly int _port;
    private CancellationTokenSource _cts = new();
    private Task? _listenerTask;

    public SessionFileProxyTests()
    {
        _port = FindFreePort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _client = new HttpClient { BaseAddress = new Uri($"http://localhost:{_port}") };
        _fileServer = new ViewFileServer();
        _sessionManager = new SessionManager();
        _bridgeManager = new FakeBridgeManager();
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
    }

    public Task InitializeAsync()
    {
        _listener.Start();
        _listenerTask = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    var handled = await _fileServer.HandleSessionFileRequestAsync(
                        context, _contextManager, _cts.Token);
                    if (!handled)
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                    }
                }
                catch (HttpListenerException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        if (_listenerTask != null)
        {
            try { await _listenerTask; } catch { /* expected */ }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _sessionManager.Dispose();
        _contextManager.Dispose();
        _cts.Dispose();
    }

    [Fact]
    public async Task MissingPath_Returns400()
    {
        var response = await _client.GetAsync("/session-file?session=abc");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("path", body);
    }

    [Fact]
    public async Task MissingSession_Returns400()
    {
        var response = await _client.GetAsync("/session-file?path=/tmp/file.txt");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("session", body);
    }

    [Fact]
    public async Task TraversalPath_Returns400()
    {
        var response = await _client.GetAsync("/session-file?path=../../etc/passwd&session=abc");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("traversal", body);
    }

    [Fact]
    public async Task NonexistentPath_Returns404()
    {
        var response = await _client.GetAsync("/session-file?path=/nonexistent/file.txt&session=default");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task LocalFile_ReturnsContent()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            var content = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            File.WriteAllBytes(tmpFile, content);
            var pngFile = tmpFile + ".png";
            File.Move(tmpFile, pngFile);
            tmpFile = pngFile;

            var response = await _client.GetAsync(
                $"/session-file?path={Uri.EscapeDataString(tmpFile)}&session=default");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(content, body);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task LocalTextFile_ReturnsCorrectMimeType()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "hello world");
            var txtFile = tmpFile + ".txt";
            File.Move(tmpFile, txtFile);
            tmpFile = txtFile;

            var response = await _client.GetAsync(
                $"/session-file?path={Uri.EscapeDataString(tmpFile)}&session=default");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("hello world", body);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    [Fact]
    public async Task RemoteSession_ProxiesThroughBridge()
    {
        var sessionId = "remote-session-1";
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _contextManager.RegisterBridgeSession(sessionId, config);

        var fileContent = new byte[] { 1, 2, 3, 4, 5 };
        var base64 = Convert.ToBase64String(fileContent);
        var resultJson = JsonSerializer.Serialize(new { content = base64, mimeType = "image/png", size = fileContent.Length });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var response = await _client.GetAsync(
            $"/session-file?path=/home/user/image.png&session={sessionId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(fileContent, body);

        var lastRequest = _bridgeManager.Bridge.SentRequests.Last();
        Assert.Equal("file.serve", lastRequest.Method);
    }

    [Fact]
    public async Task RemoteSession_BridgeError_Returns404()
    {
        var sessionId = "remote-session-2";
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _contextManager.RegisterBridgeSession(sessionId, config);

        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32600, "File not found: /no/such/file")));

        var response = await _client.GetAsync(
            $"/session-file?path=/no/such/file&session={sessionId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UnrelatedPath_NotHandled()
    {
        var response = await _client.GetAsync("/other-path");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ResponseHeaders_DenyCorsAndIncludeCacheControl()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "test");

            var response = await _client.GetAsync(
                $"/session-file?path={Uri.EscapeDataString(tmpFile)}&session=default");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.True(response.Headers.Contains("Cache-Control"));
            Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").First());
        }
        finally
        {
            File.Delete(tmpFile);
        }
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// Unit tests for BridgeSessionContext.ServeFileAsync without HTTP.
/// </summary>
public class BridgeSessionServeFileTests : IDisposable
{
    private readonly FakeBridgeManager _manager;
    private readonly BridgeSessionContext _context;

    public BridgeSessionServeFileTests()
    {
        _manager = new FakeBridgeManager();
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        _context = new BridgeSessionContext(_manager, config, "test-session");
    }

    public void Dispose()
    {
        _context.Dispose();
    }

    [Fact]
    public async Task ServeFileAsync_Success_ReturnsBytes()
    {
        var content = new byte[] { 10, 20, 30 };
        var base64 = Convert.ToBase64String(content);
        var resultJson = JsonSerializer.Serialize(new { content = base64, mimeType = "application/pdf", size = content.Length });
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (bytes, mimeType, error) = await _context.ServeFileAsync("/tmp/doc.pdf");

        Assert.Null(error);
        Assert.Equal(content, bytes);
        Assert.Equal("application/pdf", mimeType);
        Assert.Equal("file.serve", _manager.Bridge.SentRequests.Last().Method);
    }

    [Fact]
    public async Task ServeFileAsync_Error_ReturnsErrorMessage()
    {
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32600, "Access denied")));

        var (bytes, mimeType, error) = await _context.ServeFileAsync("/etc/shadow");

        Assert.Null(bytes);
        Assert.Null(mimeType);
        Assert.Equal("Access denied", error);
    }

    [Fact]
    public async Task ServeFileAsync_EmptyContent_ReturnsEmptyFile()
    {
        var resultJson = JsonSerializer.Serialize(new { content = "", mimeType = "text/plain", size = 0 });
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (bytes, _, error) = await _context.ServeFileAsync("/empty");

        Assert.NotNull(bytes);
        Assert.Empty(bytes);
        Assert.Null(error);
    }

    [Fact]
    public async Task ServeFileAsync_MissingContent_ReturnsError()
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L,
            JsonDocument.Parse("""{"mimeType":"text/plain","size":0}""").RootElement, null));

        var (bytes, _, error) = await _context.ServeFileAsync("/missing-content");

        Assert.Null(bytes);
        Assert.Equal("Empty content from remote", error);
    }

    [Fact]
    public async Task ServeFileAsync_DefaultMimeType_WhenMissing()
    {
        var content = new byte[] { 1 };
        var base64 = Convert.ToBase64String(content);
        var resultJson = $"{{\"content\":\"{base64}\",\"size\":1}}";
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (_, mimeType, error) = await _context.ServeFileAsync("/unknown");

        Assert.Null(error);
        Assert.Equal("application/octet-stream", mimeType);
    }
}
