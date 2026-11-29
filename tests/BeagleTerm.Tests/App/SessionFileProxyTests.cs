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
    private HttpListener _listener = null!;
    private HttpClient _client = null!;
    private readonly ViewFileServer _fileServer;
    private readonly SessionManager _sessionManager;
    private readonly FakeBridgeManager _bridgeManager;
    private readonly SessionContextManager _contextManager;
    private CancellationTokenSource _cts = new();
    private Task? _listenerTask;

    public SessionFileProxyTests()
    {
        _fileServer = new ViewFileServer();
        _sessionManager = new SessionManager();
        _bridgeManager = new FakeBridgeManager();
        _contextManager = new SessionContextManager(_bridgeManager, _bridgeManager);
    }

    public Task InitializeAsync()
    {
        // HttpListener cannot bind port 0, so a port is probed and then bound, and another
        // process on the machine (parallel gates share build hosts) can take it in between.
        // Losing that race is not what these tests are about: take a fresh port and try again.
        for (var attempt = 1; ; attempt++)
        {
            var port = FindFreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                continue; // a listener whose Start failed holds nothing; closing it would bind again
            }
            _listener = listener;
            _client = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
            break;
        }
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
        _listener?.Stop();
        if (_listenerTask != null)
        {
            try { await _listenerTask; } catch { /* expected */ }
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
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
    public async Task UnknownSession_FailsClosed_AndNeverReadsLocalFile()
    {
        var tmpFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tmpFile, "local secret");

            var response = await _client.GetAsync(
                $"/session-file?path={Uri.EscapeDataString(tmpFile)}&session=never-registered");

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("local secret", body);
            Assert.Empty(_bridgeManager.Bridge.SentRequests);
        }
        finally
        {
            File.Delete(tmpFile);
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
        var sessionId = "headers-session";
        _contextManager.RegisterBridgeSession(sessionId, new WslTransportConfig { Distro = "Ubuntu" });
        var resultJson = JsonSerializer.Serialize(new { content = Convert.ToBase64String([1, 2]), mimeType = "text/plain", size = 2 });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var response = await _client.GetAsync($"/session-file?path=/tmp/x.txt&session={sessionId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.True(response.Headers.Contains("Cache-Control"));
        Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").First());
    }

    // A text body served without a charset is decoded as windows-1252: every UTF-8 file previewed
    // as mojibake (`ðŸš€` for the rocket emoji). The header the browser receives must name UTF-8.
    [Fact]
    public async Task TextFile_IsServedWithAUtf8Charset_SoItDecodesIntact()
    {
        var sessionId = "charset-session";
        _contextManager.RegisterBridgeSession(sessionId, new WslTransportConfig { Distro = "Ubuntu" });
        var text = "\U0001F680 docs\n\u251C\u2500\u2500 README.md\n";
        var resultJson = JsonSerializer.Serialize(new
        {
            content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)),
            mimeType = "text/markdown",
        });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var response = await _client.GetAsync($"/session-file?path=/tmp/README.md&session={sessionId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Equal(text, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("text/plain", new byte[] { 0x41 }, "text/plain; charset=utf-8")]
    [InlineData("text/markdown", new byte[] { 0xEF, 0xBB, 0xBF, 0x41 }, "text/markdown; charset=utf-8")]
    [InlineData("application/json", new byte[] { 0x7B }, "application/json; charset=utf-8")]
    [InlineData("image/svg+xml", new byte[] { 0x3C }, "image/svg+xml; charset=utf-8")]
    [InlineData("application/typescript", new byte[] { 0x41 }, "application/typescript; charset=utf-8")]
    // A UTF-16 file with a BOM is declared as what it is, rather than as UTF-8 the body contradicts.
    [InlineData("text/plain", new byte[] { 0xFF, 0xFE, 0x41, 0x00 }, "text/plain; charset=utf-16le")]
    [InlineData("text/plain", new byte[] { 0xFE, 0xFF, 0x00, 0x41 }, "text/plain; charset=utf-16be")]
    // Already says: left alone. Binary: never given a charset.
    [InlineData("text/html; charset=iso-8859-1", new byte[] { 0x41 }, "text/html; charset=iso-8859-1")]
    [InlineData("image/png", new byte[] { 0x89, 0x50 }, "image/png")]
    [InlineData("application/pdf", new byte[] { 0x25 }, "application/pdf")]
    [InlineData("application/octet-stream", new byte[] { 0xFF, 0xFE }, "application/octet-stream")]
    public void WithCharset_NamesTheEncodingOfTextOnly(string contentType, byte[] body, string expected)
    {
        Assert.Equal(expected, ServedContent.WithCharset(contentType, body));
    }

    [Fact]
    public void HeaderContentType_ARangeThatCannotSeeTheBom_IsLabelledUtf8()
    {
        var mid = new ServedContent(206, [0xFF, 0xFE], "text/plain", "bytes 10-11/100");
        var head = new ServedContent(206, [0xFF, 0xFE], "text/plain", "bytes 0-1/100");
        Assert.Equal("text/plain; charset=utf-8", mid.HeaderContentType);
        Assert.Equal("text/plain; charset=utf-16le", head.HeaderContentType);
    }

    [Theory]
    [InlineData("bytes=0-", 0L, null)]
    [InlineData("bytes=100-199", 100L, 199L)]
    [InlineData("BYTES=5-5", 5L, 5L)]
    public void TryParseRange_AcceptsASingleRange(string header, long start, long? end)
    {
        Assert.True(ViewFileServer.TryParseRange(header, out var s, out var e));
        Assert.Equal(start, s);
        Assert.Equal(end, e);
    }

    [Theory]
    [InlineData("bytes=-500")]
    [InlineData("bytes=0-10,20-30")]
    [InlineData("bytes=10-5")]
    [InlineData("items=0-1")]
    [InlineData("bytes=a-b")]
    [InlineData("bytes=")]
    public void TryParseRange_RefusesWhatItCannotServeExactly(string header)
    {
        Assert.False(ViewFileServer.TryParseRange(header, out _, out _));
    }

    [Fact]
    public async Task RangeRequest_IsAnswered206_WithContentRange_AndOnlyTheSlice()
    {
        var sessionId = "range-session";
        _contextManager.RegisterBridgeSession(sessionId, new WslTransportConfig { Distro = "Ubuntu" });
        var slice = new byte[] { 9, 8, 7 };
        var resultJson = JsonSerializer.Serialize(new
        {
            content = Convert.ToBase64String(slice), mimeType = "video/mp4", size = 3, offset = 10, totalSize = 5_000_000_000L
        });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/session-file?path=/v/big.mp4&session={sessionId}");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 12);
        var response = await _client.SendAsync(req);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 10-12/5000000000", response.Content.Headers.ContentRange!.ToString());
        Assert.Equal("bytes", response.Headers.AcceptRanges.Single());
        Assert.Equal(slice, await response.Content.ReadAsByteArrayAsync());
        var sent = _bridgeManager.Bridge.SentRequests.Last();
        Assert.Equal("file.serve", sent.Method);
        Assert.Contains("\"offset\":10", JsonSerializer.Serialize(sent.Params));
        Assert.Contains("\"length\":3", JsonSerializer.Serialize(sent.Params));
    }

    [Fact]
    public async Task RangeRequest_AnUnsupportedRange_Is416_NotTheWholeFile()
    {
        var sessionId = "range-session-2";
        _contextManager.RegisterBridgeSession(sessionId, new WslTransportConfig { Distro = "Ubuntu" });

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/session-file?path=/v/a.mp4&session={sessionId}");
        req.Headers.TryAddWithoutValidation("Range", "bytes=-500");
        var response = await _client.SendAsync(req);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
        Assert.Empty(_bridgeManager.Bridge.SentRequests);
    }

    [Fact]
    public async Task RangeRequest_ToAHostThatIgnoresRanges_IsAnError_NotAWholeFileLabelledAsASlice()
    {
        var sessionId = "range-session-3";
        _contextManager.RegisterBridgeSession(sessionId, new WslTransportConfig { Distro = "Ubuntu" });
        // An older daemon: no totalSize, whole file in content.
        var resultJson = JsonSerializer.Serialize(new { content = Convert.ToBase64String([1, 2, 3, 4]), mimeType = "video/mp4", size = 4 });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        using var req = new HttpRequestMessage(HttpMethod.Get, $"/session-file?path=/v/a.mp4&session={sessionId}");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(2, null);
        var response = await _client.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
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

        var (bytes, mimeType, error) = await _context.Files.ServeFileAsync("/tmp/doc.pdf");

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

        var (bytes, mimeType, error) = await _context.Files.ServeFileAsync("/etc/shadow");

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

        var (bytes, _, error) = await _context.Files.ServeFileAsync("/empty");

        Assert.NotNull(bytes);
        Assert.Empty(bytes);
        Assert.Null(error);
    }

    [Fact]
    public async Task ServeFileAsync_MissingContent_ReturnsError()
    {
        _manager.Bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L,
            JsonDocument.Parse("""{"mimeType":"text/plain","size":0}""").RootElement, null));

        var (bytes, _, error) = await _context.Files.ServeFileAsync("/missing-content");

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

        var (_, mimeType, error) = await _context.Files.ServeFileAsync("/unknown");

        Assert.Null(error);
        Assert.Equal("application/octet-stream", mimeType);
    }

    [Fact]
    public async Task ServeRangeAsync_ReturnsTheSlice_AndTheTotal_AndSendsOffsetAndLength()
    {
        var resultJson = JsonSerializer.Serialize(new
        {
            content = Convert.ToBase64String([5, 6]), mimeType = "audio/mp4", size = 2, offset = 40, totalSize = 99
        });
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (bytes, mime, total, error) = await _context.Files.ServeRangeAsync("/a.m4a", 40, 2);

        Assert.Null(error);
        Assert.Equal(new byte[] { 5, 6 }, bytes);
        Assert.Equal("audio/mp4", mime);
        Assert.Equal(99, total);
        var sent = JsonSerializer.SerializeToElement(_manager.Bridge.SentRequests.Last().Params);
        Assert.Equal(40, sent.GetProperty("offset").GetInt64());
        Assert.Equal(2, sent.GetProperty("length").GetInt64());
    }

    [Fact]
    public async Task ServeRangeAsync_FromAHostThatSentTheWholeFile_IsRefused()
    {
        var resultJson = JsonSerializer.Serialize(new { content = Convert.ToBase64String([1, 2, 3]), mimeType = "video/mp4", size = 3 });
        _manager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        var (bytes, _, _, error) = await _context.Files.ServeRangeAsync("/a.mp4", 1, 2);

        Assert.Null(bytes);
        Assert.NotNull(error);
    }
}
