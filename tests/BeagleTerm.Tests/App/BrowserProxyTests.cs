using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using BeagleTerm.App.Browser;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The browser-panel proxy against a real in-process target. What matters is what reaches the
/// iframe: frameable, bridge injected, redirects kept inside the proxy, Host pinned.
/// </summary>
public sealed class BrowserProxyTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly HttpListener _target = new();
    private readonly CancellationTokenSource _stop = new();
    private BrowserProxy _proxy = null!;
    private HttpClient _http = null!;
    private int _targetPort;

    public Task InitializeAsync()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _targetPort = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _target.Prefixes.Add($"http://127.0.0.1:{_targetPort}/");
        _target.Start();
        _ = Task.Run(ServeTargetAsync);
        _proxy = BrowserProxy.Start(new Uri($"http://127.0.0.1:{_targetPort}/"));
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Bound };
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _stop.Cancel();
        _http.Dispose();
        _proxy.Dispose();
        _target.Close();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task APortTakenBeforeItIsBound_IsReplacedByAnother()
    {
        var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        try
        {
            var takenPort = ((IPEndPoint)taken.LocalEndpoint).Port;
            var asked = 0;
            using var proxy = BrowserProxy.Start(new Uri($"http://127.0.0.1:{_targetPort}/"), null, () =>
            {
                if (asked++ == 0) return takenPort;
                var free = new TcpListener(IPAddress.Loopback, 0);
                free.Start();
                try { return ((IPEndPoint)free.LocalEndpoint).Port; }
                finally { free.Stop(); }
            });
            Assert.NotEqual(takenPort, proxy.Port);
            Assert.True(asked >= 2);
            using var response = await _http.GetAsync(proxy.BaseUrl + "/");
            Assert.NotEqual(HttpStatusCode.BadGateway, response.StatusCode);
        }
        finally { taken.Stop(); }
    }

    private async Task ServeTargetAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await _target.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Respond(c));
        }
    }

    private void Respond(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath;
        var res = c.Response;
        if (c.Request.IsWebSocketRequest) { _ = EchoSocket(c); return; }
        switch (path)
        {
            case "/":
                res.Headers["X-Frame-Options"] = "DENY";
                res.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; script-src 'self'";
                res.AppendHeader("Set-Cookie", "sid=abc; Path=/; Domain=example.test; Secure; HttpOnly");
                Write(res, "text/html; charset=utf-8",
                    "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'\"><title>t</title></head><body>hi</body></html>");
                break;
            case "/bare":
                Write(res, "text/html", "<p>no head</p>");
                break;
            case "/app.js":
                Write(res, "text/javascript", "console.log('x')");
                break;
            case "/echo":
                Write(res, "text/plain", $"{c.Request.HttpMethod}|{c.Request.Headers["Origin"]}|{new StreamReader(c.Request.InputStream).ReadToEnd()}");
                break;
            case "/same":
                res.StatusCode = 302;
                res.RedirectLocation = $"http://127.0.0.1:{_targetPort}/app.js?x=1";
                res.Close();
                break;
            case "/clip.webm":
                // Python's http.server: the whole file, a length, and no notion of Range.
                WriteBytes(res, "video/webm", Clip);
                break;
            case "/ranged.webm":
                ServeRanged(c.Request, res);
                break;
            case "/truncated.webm":
                // Promises the whole clip, sends half, and drops the connection.
                res.ContentType = "video/webm";
                res.ContentLength64 = Clip.Length;
                res.OutputStream.Write(Clip, 0, Clip.Length / 2);
                res.OutputStream.Flush();
                res.Abort();
                break;
            case "/away":
                res.StatusCode = 302;
                res.RedirectLocation = "https://example.test/login";
                res.Close();
                break;
            default:
                res.StatusCode = 404;
                Write(res, "text/plain", "missing");
                break;
        }
    }

    private static void Write(HttpListenerResponse res, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        res.ContentType = type;
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes);
        res.Close();
    }

    /// <summary>A binary "video": larger than any one buffer, and every byte position distinct enough to check.</summary>
    private static readonly byte[] Clip = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31 + (i >> 8))).ToArray();

    private static void WriteBytes(HttpListenerResponse res, string type, byte[] bytes)
    {
        res.ContentType = type;
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes);
        res.Close();
    }

    // A server that honours a single byte range, as a media server or most static servers do.
    private static void ServeRanged(HttpListenerRequest req, HttpListenerResponse res)
    {
        res.Headers["Accept-Ranges"] = "bytes";
        var range = req.Headers["Range"];
        if (range is null || !range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            WriteBytes(res, "video/webm", Clip);
            return;
        }
        var parts = range["bytes=".Length..].Split('-');
        var first = long.Parse(parts[0]);
        var last = parts[1].Length > 0 ? Math.Min(long.Parse(parts[1]), Clip.Length - 1) : Clip.Length - 1;
        res.StatusCode = 206;
        res.Headers["Content-Range"] = $"bytes {first}-{last}/{Clip.Length}";
        WriteBytes(res, "video/webm", Clip[(int)first..((int)last + 1)]);
    }

    private static async Task EchoSocket(HttpListenerContext c)
    {
        var ws = (await c.AcceptWebSocketAsync(null)).WebSocket;
        var buf = new byte[1024];
        var r = await ws.ReceiveAsync(buf, CancellationToken.None);
        if (r.MessageType != WebSocketMessageType.Close)
            await ws.SendAsync(buf.AsMemory(0, r.Count), r.MessageType, true, CancellationToken.None);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    }

    private Task<HttpResponseMessage> Get(string path) => _http.GetAsync(_proxy.BaseUrl + path);

    [Fact]
    public async Task Page_IsFrameable_AndCarriesTheBridge()
    {
        using var res = await Get("/");
        var html = await res.Content.ReadAsStringAsync();

        Assert.False(res.Headers.Contains("X-Frame-Options"), "frame blocking must be stripped");
        Assert.False(res.Headers.Contains("Content-Security-Policy"), "a page policy would block the bridge");
        Assert.DoesNotContain("default-src 'none'", html);
        Assert.Contains("<head><script src=\"/__beagle/bridge.js\"></script>", html);
        Assert.Contains("<title>t</title>", html);
    }

    [Fact]
    public async Task BridgeScript_IsServedByTheProxy()
    {
        using var res = await Get(BrowserProxy.BridgePath);
        var js = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("__beagleBridge", js);
        Assert.StartsWith("text/javascript", res.Content.Headers.ContentType!.ToString());
    }

    [Fact]
    public async Task Cookie_LosesDomainAndSecure_ButKeepsTheRest()
    {
        using var res = await Get("/");
        var cookie = Assert.Single(res.Headers.GetValues("Set-Cookie"));
        Assert.Equal("sid=abc; Path=/; HttpOnly", cookie);
    }

    [Theory]
    [InlineData("<p>x</p>", "<script src=\"/__beagle/bridge.js\"></script><p>x</p>")]
    [InlineData("<html lang=en><body>x</body></html>", "<html lang=en><script src=\"/__beagle/bridge.js\"></script><body>x</body></html>")]
    [InlineData("<HEAD><title>t</title></HEAD>", "<HEAD><script src=\"/__beagle/bridge.js\"></script><title>t</title></HEAD>")]
    public void Inject_PicksTheEarliestPlace(string input, string expected) =>
        Assert.Equal(expected, BrowserProxy.Inject(input));

    [Fact]
    public async Task PageWithoutHead_StillGetsTheBridge()
    {
        using var res = await Get("/bare");
        Assert.StartsWith("<script src=\"/__beagle/bridge.js\"></script>", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task NonHtml_PassesThroughUntouched()
    {
        using var res = await Get("/app.js");
        Assert.Equal("console.log('x')", await res.Content.ReadAsStringAsync());
    }

    // A <video> reads its resource with Range requests and needs its size to seek and to know when it
    // has it all. The proxy used to send every non-HTML body chunked with no Content-Length (the
    // length is only unknown when the client decompressed it), so a media element got neither.

    [Fact]
    public async Task Media_FromAServerWithoutRanges_KeepsItsLength_AndIsNotChunked()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/clip.webm");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, null); // what a media element sends first
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead); // headers as sent, not as buffered

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(Clip.Length, res.Content.Headers.ContentLength);
        Assert.NotEqual(true, res.Headers.TransferEncodingChunked);
        Assert.Equal("video/webm", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Clip, await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Media_FromAServerWithRanges_PassesThe206Through_WithTheRightBytes()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/ranged.webm");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1000, 1999);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead); // headers as sent, not as buffered

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("bytes", Assert.Single(res.Headers.AcceptRanges));
        Assert.Equal($"bytes 1000-1999/{Clip.Length}", res.Content.Headers.ContentRange!.ToString());
        Assert.Equal(1000, res.Content.Headers.ContentLength);
        Assert.NotEqual(true, res.Headers.TransferEncodingChunked);
        Assert.Equal(Clip[1000..2000], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Media_OpenEndedRange_ToTheEnd_GetsTheTail()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/ranged.webm");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(Clip.Length - 4096, null); // a WebM's Cues are at the end
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead); // headers as sent, not as buffered

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal(4096, res.Content.Headers.ContentLength);
        Assert.NotEqual(true, res.Headers.TransferEncodingChunked);
        Assert.Equal(Clip[^4096..], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Media_WithoutRange_FromARangeServer_AdvertisesRanges()
    {
        using var res = await _http.GetAsync(_proxy.BaseUrl + "/ranged.webm", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("bytes", Assert.Single(res.Headers.AcceptRanges));
        Assert.Equal(Clip.Length, res.Content.Headers.ContentLength);
        Assert.NotEqual(true, res.Headers.TransferEncodingChunked);
        Assert.Equal(Clip, await res.Content.ReadAsByteArrayAsync());
    }

    // A target that fails after the response has begun cannot be turned into an error page: its status
    // and headers are already the browser's. The proxy used to try, fail, and leave the response open,
    // so the browser waited on a body that would never end, holding a connection to the proxy.
    [Fact]
    public async Task TargetDroppingMidBody_FailsTheResponse_RatherThanLeavingItOpen()
    {
        // Reached only if the response is never ended: the proxy was left holding it open.
        using var deadline = TestTimeouts.HangToken();
        var failure = await Record.ExceptionAsync(async () =>
        {
            using var res = await _http.GetAsync(_proxy.BaseUrl + "/truncated.webm", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            await res.Content.ReadAsByteArrayAsync(deadline.Token);
        });

        Assert.NotNull(failure);
        Assert.False(deadline.IsCancellationRequested, "the proxied response was left open instead of failing");
        Assert.IsNotAssignableFrom<OperationCanceledException>(failure);
    }

    [Fact]
    public async Task Post_ForwardsMethodBody_AndPresentsTheTargetAsOrigin()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _proxy.BaseUrl + "/echo") { Content = new StringContent("payload") };
        req.Headers.Add("Origin", _proxy.BaseUrl);
        using var res = await _http.SendAsync(req);
        Assert.Equal($"POST|http://127.0.0.1:{_targetPort}|payload", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UpstreamStatus_IsPreserved()
    {
        using var res = await Get("/nope");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Redirect_ToTheSameOrigin_StaysOnTheProxy()
    {
        using var res = await Get("/same");
        Assert.Equal(HttpStatusCode.Found, res.StatusCode);
        Assert.Equal(_proxy.BaseUrl + "/app.js?x=1", res.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Redirect_ToAnotherOrigin_GoesThroughThePanelHandOff()
    {
        using var res = await Get("/away");
        var loc = res.Headers.Location!.ToString();
        Assert.StartsWith(_proxy.BaseUrl + BrowserProxy.GotoPath + "?u=", loc);
        Assert.Contains(Uri.EscapeDataString("https://example.test/login"), loc);

        using var landing = await _http.GetAsync(loc);
        Assert.Contains("__bt:1,event:'navigate'", await landing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ForeignHostHeader_IsRefused()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/");
        req.Headers.Host = "evil.example";
        using var res = await _http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();

        // On Windows http.sys hands the request to the proxy, whose Host check answers 421. .NET's
        // managed HttpListener (Linux, macOS) routes by Host against the registered prefix, finds
        // none for a foreign Host and answers 404 itself, before the proxy runs. A wildcard prefix
        // would let the proxy see it, but the managed listener binds that to every interface.
        Assert.Equal(OperatingSystem.IsWindows() ? 421 : 404, (int)res.StatusCode);
        Assert.DoesNotContain("<body>hi</body>", body);
    }

    [Fact]
    public async Task UnreachableTarget_IsAGenericBadGateway_WithoutInternals()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var deadPort = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        using var dead = BrowserProxy.Start(new Uri($"http://127.0.0.1:{deadPort}/"));
        using var res = await _http.GetAsync(dead.BaseUrl + "/");
        var body = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Contains($"http://127.0.0.1:{deadPort}", body);
        Assert.DoesNotContain("Exception", body);
        Assert.DoesNotContain("   at ", body);
    }

    [Fact]
    public async Task WebSocket_IsRelayed()
    {
        using var ws = new ClientWebSocket();
        using var cts = new CancellationTokenSource(Bound);
        await ws.ConnectAsync(new Uri(_proxy.BaseUrl.Replace("http", "ws") + "/hmr"), cts.Token);
        await ws.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, cts.Token);
        var buf = new byte[64];
        var r = await ws.ReceiveAsync(buf, cts.Token);
        Assert.Equal("ping", Encoding.UTF8.GetString(buf, 0, r.Count));
    }

    [Fact]
    public void Start_RejectsNonHttpSchemes() =>
        Assert.Throws<ArgumentException>(() => BrowserProxy.Start(new Uri("file:///etc/passwd")));

    [Fact]
    public void AddressBar_MapsProxyUrlsBackToTheRealOrigin()
    {
        var shown = new Uri(_proxy.BaseUrl + "/docs/a?b=1#c");
        Assert.Equal($"http://127.0.0.1:{_targetPort}/docs/a?b=1#c", _proxy.ToTargetUrl(shown));
        Assert.Equal(_proxy.BaseUrl + "/docs/a?b=1#c", _proxy.ToProxyUrl(new Uri($"http://127.0.0.1:{_targetPort}/docs/a?b=1#c")));
    }
}
