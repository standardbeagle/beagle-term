using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.PowerShell.Network;
using BeagleTerm.Utilities;
using Microsoft.Win32.SafeHandles;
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

    private HttpListener _target = null!;
    private readonly CancellationTokenSource _stop = new();
    private BrowserProxy _proxy = null!;
    private HttpClient _http = null!;
    private int _targetPort;

    public Task InitializeAsync()
    {
        // HttpListener cannot bind port 0, and another process can take the probed port before it is bound: then try a fresh one.
        for (var attempt = 1; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _targetPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{_targetPort}/");
            try { listener.Start(); }
            catch (HttpListenerException) when (attempt < 10) { continue; } // a listener whose Start failed holds nothing
            _target = listener;
            break;
        }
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
            case "/set":
                foreach (var cookie in c.Request.QueryString.GetValues("c")!) res.AppendHeader("Set-Cookie", cookie);
                if (c.Request.QueryString["to"] is { } to) { res.StatusCode = 302; res.RedirectLocation = to; }
                res.Close();
                break;
            case "/cookies":
                Write(res, "text/plain", c.Request.Headers["Cookie"] ?? "none");
                break;
            case "/clear":
                res.AppendHeader("Clear-Site-Data", "\"cookies\", \"storage\"");
                res.AppendHeader("Permissions-Policy", "camera=(), sync-xhr=(), geolocation=(), sync-xhr=(self)");
                res.Close();
                break;
            case "/bare":
                Write(res, "text/html", "<p>no head</p>");
                break;
            case "/app.js":
                res.Headers["Cache-Control"] = "max-age=31536000, immutable";
                res.Headers["ETag"] = "\"1\"";
                res.Headers["Last-Modified"] = "Fri, 01 Jan 2027 00:00:00 GMT";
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

    private async Task EchoSocket(HttpListenerContext c)
    {
        _handshakeCookie = c.Request.Headers["Cookie"];
        c.Response.AppendHeader("Set-Cookie", "ws=1");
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
        Assert.Contains($"<head>{Scripts}", html);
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
    public async Task BridgeScript_ObeysTheWindowItIsServedFor()
    {
        async Task<string> Bridge() => await (await Get(BrowserProxy.BridgePath)).Content.ReadAsStringAsync();

        Assert.Contains("var windowOrigin = null;", await Bridge());
        _proxy.WindowOrigin = "beagle://app";
        Assert.Contains("var windowOrigin = \"beagle://app\";", await Bridge());
        _proxy.WindowOrigin = "\"; alert(1); \"";
        Assert.DoesNotContain("alert(1); \"\"", await Bridge());
        Assert.DoesNotContain("__BEAGLE_WINDOW_ORIGIN__", await Bridge());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/app.js")]
    public async Task Responses_AreNotKeptByTheWebView(string path)
    {
        using var res = await Get(path);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Null(res.Headers.ETag);
        Assert.Null(res.Content.Headers.LastModified);
    }

    [Fact]
    public async Task ServiceWorkerScript_IsRefused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/");
        request.Headers.Add("Service-Worker", "script");
        using var res = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    private const string Scripts = "<script src=\"/__beagle/cookies.js\"></script><script src=\"/__beagle/bridge.js\"></script>";

    /// <summary>A request as the web view sends it: where from, and a cookie of its own, which is no site's.</summary>
    private async Task<HttpResponseMessage> Ask(string path, string? site = "same-origin", string? mode = "cors", HttpMethod? method = null,
        string? body = null, string? origin = null, BrowserProxy? proxy = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, (proxy ?? _proxy).BaseUrl + path);
        if (body is not null) request.Content = new StringContent(body);
        request.Headers.Add("Cookie", "webview=1");
        if (site is not null) request.Headers.Add("Sec-Fetch-Site", site);
        if (mode is not null) request.Headers.Add("Sec-Fetch-Mode", mode);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await _http.SendAsync(request);
    }

    private async Task<string> Text(Task<HttpResponseMessage> asked)
    {
        using var res = await asked;
        return await res.Content.ReadAsStringAsync();
    }

    private static string Set(params string[] cookies) => "/set?" + string.Join('&', cookies.Select(c => "c=" + Uri.EscapeDataString(c)));
    private Task<string> Script(string? write = null, string path = "/", BrowserProxy? proxy = null) =>
        Text(Ask(BrowserProxy.CookiesPath + "?path=" + Uri.EscapeDataString(path), method: HttpMethod.Post, body: write ?? "", proxy: proxy));

    [Fact]
    public async Task Cookies_StayWithTheProxy_AndGoWithTheSitesRequests()
    {
        Assert.Equal("none", await Text(Ask("/cookies")));
        using var set = await Ask(Set("sid=abc; HttpOnly", "seen=1", "name=Ann"));
        Assert.False(set.Headers.Contains("Set-Cookie"));
        Assert.Equal("sid=abc; seen=1; name=Ann", await Text(Ask("/cookies")));

        Assert.Equal("seen=1; name=Ann", await Script());
        Assert.Equal("seen=1; name=Ann; mine=2", await Script("mine=2; path=/"));
        Assert.Equal("seen=1; name=Ann; mine=2", await Script("sid=stolen"));
        Assert.Equal("seen=1; name=Ann", await Script("mine=; max-age=0; path=/"));
    }

    [Fact]
    public async Task ACookieOutsideAscii_ComesAndGoesAsUtf8()
    {
        // A socket, because HttpListener reads and writes such a header in its own way.
        using var site = new TcpListener(IPAddress.Loopback, 0);
        site.Start();
        using var proxy = BrowserProxy.Start(new Uri($"http://127.0.0.1:{((IPEndPoint)site.LocalEndpoint).Port}/"));
        var asked = new List<string>();
        var answering = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var client = await site.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var read = new MemoryStream();
                var buffer = new byte[4096];
                while (!Encoding.UTF8.GetString(read.ToArray()).Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buffer);
                    if (n == 0) break;
                    read.Write(buffer, 0, n);
                }
                asked.Add(Encoding.UTF8.GetString(read.ToArray()));
                await stream.WriteAsync(Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nSet-Cookie: name=Zoë\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            }
        });

        (await Ask("/", proxy: proxy)).Dispose();
        Assert.Equal("name=Zoë", await Script(proxy: proxy));
        (await Ask("/", proxy: proxy)).Dispose();
        await answering.WaitAsync(Bound);
        Assert.Contains("Cookie: name=Zoë\r\n", asked[1]);
    }

    [Fact]
    public async Task ACookieSetWithARedirect_IsThereForTheNextRequest()
    {
        using var set = await Ask(Set("sid=abc") + "&to=/cookies", mode: "navigate");
        Assert.Equal(HttpStatusCode.Found, set.StatusCode);
        Assert.False(set.Headers.Contains("Set-Cookie"));
        Assert.Equal("sid=abc", await Text(Ask("/cookies", mode: "navigate")));
    }

    [Theory]
    [InlineData("same-site", null, "POST")]
    [InlineData("cross-site", null, "POST")]
    [InlineData(null, "http://127.0.0.1:1", "POST")]
    [InlineData(null, null, "POST")]
    [InlineData("same-origin", null, "GET")]
    public async Task ThePagesCookies_AreForItsOwnPageAlone(string? site, string? origin, string method)
    {
        (await Ask(Set("sid=abc"))).Dispose();
        using var res = await Ask(BrowserProxy.CookiesPath + "?path=/", site, method: new HttpMethod(method),
            body: method == "POST" ? "planted=1" : null, origin: origin);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("sid=abc", await Script());
    }

    [Fact]
    public async Task AWebViewThatDoesNotSayWhereFrom_IsKnownByTheOrigin()
    {
        using var res = await Ask(BrowserProxy.CookiesPath + "?path=/", site: null, method: HttpMethod.Post, body: "a=1", origin: _proxy.BaseUrl);
        Assert.Equal("a=1", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnotherSitesRequest_GetsAndSetsOnlyWhatIsMeantForIt()
    {
        (await Ask(Set("strict=1; SameSite=Strict", "lax=1", "none=1; SameSite=None; Secure"))).Dispose();

        Assert.Equal("none=1", await Text(Ask("/cookies", "cross-site", "no-cors")));
        Assert.Equal("none=1", await Text(Ask("/cookies", "same-site")));
        Assert.Equal("none=1", await Text(Ask("/cookies", "cross-site", "navigate", HttpMethod.Post)));
        Assert.Equal("lax=1; none=1", await Text(Ask("/cookies", "cross-site", "navigate")));

        (await Ask(Set("planted=1", "allowed=1; SameSite=None; Secure"), "cross-site", "no-cors")).Dispose();
        Assert.Equal("strict=1; lax=1; none=1; allowed=1", await Script());
    }

    [Fact]
    public async Task WhoOpenedAPage_DecidesAboutItsStrictCookies_AlsoAfterARedirect()
    {
        (await Ask(Set("strict=1; SameSite=Strict"))).Dispose();

        _proxy.Open(new Uri(_proxy.Target, "/cookies"), RequestFrom.Site);
        Assert.Equal("strict=1", await Text(Ask("/cookies", "cross-site", "navigate")));
        _proxy.Open(new Uri(_proxy.Target, "/cookies"), RequestFrom.AnotherSitesLink);
        Assert.Equal("none", await Text(Ask("/cookies", "cross-site", "navigate")));

        var start = Set("seen=1") + "&to=/cookies";
        _proxy.Open(new Uri(_proxy.Target, start), RequestFrom.Site);
        (await Ask(start, "cross-site", "navigate")).Dispose();
        Assert.Equal("strict=1; seen=1", await Text(Ask("/cookies", "cross-site", "navigate")));
    }

    [Fact]
    public async Task AnOpening_IsTheLatestOfItsAddress_AndKnowsItAsTheBrowserWritesIt()
    {
        (await Ask(Set("strict=1; SameSite=Strict"))).Dispose();
        var quoted = new Uri(_proxy.Target, "/cookies?q='a'");
        _proxy.Open(quoted, RequestFrom.Site);
        for (var i = 0; i < BrowserProxy.MaxOpened - 1; i++) _proxy.Open(new Uri(_proxy.Target, "/" + i), RequestFrom.Site);
        _proxy.Open(quoted, RequestFrom.Site);
        _proxy.Open(new Uri(_proxy.Target, "/last"), RequestFrom.Site);
        Assert.Equal("strict=1", await Text(Ask("/cookies?q=%27a%27", "cross-site", "navigate")));
        Assert.Equal("none", await Text(Ask("/cookies?q=%27a%27", null, null, origin: "http://127.0.0.1:1")));
    }

    [Theory]
    [InlineData("beagle://app", true)]
    [InlineData("https://beagle.localhost", true)]
    [InlineData("http://127.0.0.1:5273", false)]
    public async Task TheAppsWindow_HoldsNoCookies_AndItsPanelsDoNotReachEachOther(string window, bool app)
    {
        _proxy.WindowOrigin = window;
        using var neighbour = await Ask("/cookies", "same-site", "navigate");
        Assert.Equal(app ? HttpStatusCode.Forbidden : HttpStatusCode.OK, neighbour.StatusCode);

        using var plain = await _http.GetAsync(_proxy.BaseUrl + "/cookies");
        Assert.False(plain.Headers.Contains("Clear-Site-Data"));
        Assert.Equal(app, plain.Headers.TryGetValues("Content-Security-Policy", out var policy) && policy.Single() == "frame-ancestors 'self' " + window);
        using var request = new HttpRequestMessage(HttpMethod.Get, _proxy.BaseUrl + "/cookies");
        request.Headers.Add("Cookie", "webview=1");
        using var held = await _http.SendAsync(request);
        Assert.Equal("none", await held.Content.ReadAsStringAsync());
        Assert.Equal(app, held.Headers.TryGetValues("Clear-Site-Data", out var clear) && clear.Single() == "\"cookies\"");
    }

    [Fact]
    public async Task AnotherSitesRequest_DoesNotPassForThePagesOwn()
    {
        using var res = await Ask("/echo", "cross-site", method: HttpMethod.Post, body: "x", origin: "https://other.test");
        Assert.Equal("POST|https://other.test|x", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ClearSiteData_ClearsTheProxysCookies_AndAPolicyLeavesThePageItsCookies()
    {
        (await Ask(Set("sid=abc"))).Dispose();
        using var res = await Ask("/clear");
        Assert.Equal("\"storage\"", Assert.Single(res.Headers.GetValues("Clear-Site-Data")));
        Assert.Equal("camera=(), geolocation=()", string.Join(',', res.Headers.GetValues("Permissions-Policy")));
        Assert.Equal("none", await Text(Ask("/cookies")));
    }

    [Fact]
    public async Task WebSocketHandshake_CarriesTheSitesCookies_AndMaySetSome()
    {
        await Script("sid=abc");
        await Script("name=Kovač"); // ClientWebSocket refuses this one
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Cookie", "webview=1");
        ws.Options.SetRequestHeader("Origin", _proxy.BaseUrl);
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{_proxy.Port}/ws"), CancellationToken.None).WaitAsync(Bound);
        Assert.StartsWith("sid=abc; name=Kova", _handshakeCookie);
        Assert.Equal("sid=abc; name=Kovač; ws=1", await Script());

        using var other = new ClientWebSocket();
        other.Options.SetRequestHeader("Origin", "http://127.0.0.1:1");
        await other.ConnectAsync(new Uri($"ws://127.0.0.1:{_proxy.Port}/ws"), CancellationToken.None).WaitAsync(Bound);
        Assert.Null(_handshakeCookie);
    }

    private string? _handshakeCookie;

    [Theory]
    [InlineData("<p>x</p>", Scripts + "<p>x</p>")]
    [InlineData("<html lang=en><body>x</body></html>", "<html lang=en>" + Scripts + "<body>x</body></html>")]
    [InlineData("<HEAD><title>t</title></HEAD>", "<HEAD>" + Scripts + "<title>t</title></HEAD>")]
    public void Inject_PicksTheEarliestPlace(string input, string expected) =>
        Assert.Equal(expected, BrowserProxy.Inject(input));

    [Fact]
    public async Task PageWithoutHead_StillGetsTheBridge()
    {
        using var res = await Get("/bare");
        Assert.StartsWith("<script src=\"/__beagle/cookies.js\"></script><script src=\"/__beagle/bridge.js\"></script>", await res.Content.ReadAsStringAsync());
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

    [Theory]
    [InlineData("GET", "/", "AnotherUsers")]
    [InlineData("GET", "/", "Unproven")]
    [InlineData("POST", "/echo", "AnotherUsers")]
    [InlineData("GET", "/", "Unreadable")]
    [InlineData("GET", BrowserProxy.BridgePath, "AnotherUsers")]
    [InlineData("GET", BrowserProxy.GotoPath, "AnotherUsers")]
    public async Task ARequestNotShownToBeThisUsers_IsRefused_AndNeverReachesTheTarget(string method, string path, string owner)
    {
        var target = new CountingHandler();
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), target, LoopbackListener.FreePort,
            (_, _) => Enum.Parse<LoopbackPeer.Owner>(owner));
        using var res = await _http.SendAsync(new HttpRequestMessage(new HttpMethod(method), proxy.BaseUrl + path));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal(0, target.Asked);
    }

    [Fact]
    public async Task EveryRequestIsChecked_NotOnlyTheFirstOfItsConnection()
    {
        var target = new CountingHandler();
        var clients = new List<int>();
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), target, LoopbackListener.FreePort, (client, _) =>
        {
            lock (clients) { clients.Add(client.Port); return clients.Count == 1 ? LoopbackPeer.Owner.Ours : LoopbackPeer.Owner.AnotherUsers; }
        });
        Assert.Equal("ok", await _http.GetStringAsync(proxy.BaseUrl + "/"));
        using var second = await _http.GetAsync(proxy.BaseUrl + "/");
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal(1, target.Asked);
        Assert.Equal(2, clients.Count);
        Assert.Equal(clients[0], clients[1]); // the same connection, or this proves nothing
    }

    [Fact]
    public async Task ARefusedWebSocket_IsNotOpened()
    {
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), new CountingHandler(), LoopbackListener.FreePort,
            (_, _) => LoopbackPeer.Owner.AnotherUsers);
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        using var bound = new CancellationTokenSource(Bound);
        await Assert.ThrowsAsync<WebSocketException>(() => ws.ConnectAsync(new Uri($"ws://127.0.0.1:{proxy.Port}/ws"), bound.Token));
        Assert.Equal(HttpStatusCode.Forbidden, ws.HttpStatusCode);
    }

    [Fact]
    public async Task ARefusedRequestWhoseBodyNeverComes_IsAnsweredAndItsConnectionEnded()
    {
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), new CountingHandler(), LoopbackListener.FreePort,
            (_, _) => LoopbackPeer.Owner.AnotherUsers);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port).WaitAsync(Bound);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST / HTTP/1.1\r\nHost: 127.0.0.1:{proxy.Port}\r\nContent-Length: 1000000\r\n\r\nx"));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var answer = await reader.ReadToEndAsync().WaitAsync(Bound); // to the end: the proxy closed it, with the body still owed
        Assert.StartsWith("HTTP/1.1 403", answer);
        Assert.Contains("Connection: close", answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WhereItIsNotChecked_ThePageIsStillShown()
    {
        var target = new CountingHandler();
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), target, LoopbackListener.FreePort,
            (_, _) => LoopbackPeer.Owner.NotChecked);
        using var res = await _http.GetAsync(proxy.BaseUrl + "/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, target.Asked);
    }

    [Fact]
    public async Task TheOwnerIsAskedAboutTheClientsEndOfTheConnection()
    {
        (IPEndPoint Client, IPEndPoint Server)? asked = null;
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"), new CountingHandler(), LoopbackListener.FreePort,
            (client, server) => { asked = (client, server); return BrowserProxy.SystemsOwnerOf(client, server); });
        using var res = await _http.GetAsync(proxy.BaseUrl + "/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode); // this very process, by the system's own word
        Assert.Equal(proxy.Port, asked!.Value.Server.Port);
        Assert.NotEqual(proxy.Port, asked.Value.Client.Port);
    }

    private const int DupFdCloExec = 1030; // F_DUPFD_CLOEXEC, on Linux
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int command, int least);

    [Fact]
    public async Task OnceTheClientClosedItsEnd_TheServersOwnIsNotTakenForIt()
    {
        if (!OperatingSystem.IsLinux()) return; // elsewhere a closed end may keep its process
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port).WaitAsync(Bound);
            using var accepted = await listener.AcceptSocketAsync().WaitAsync(Bound);
            var (theirs, ours) = ((IPEndPoint)accepted.RemoteEndPoint!, (IPEndPoint)accepted.LocalEndPoint!);
            Assert.Equal(LoopbackPeer.Owner.Ours, BrowserProxy.SystemsOwnerOf(theirs, ours));
            var clients = SockDiag.HolderOf(theirs, ours)?.Inode;
            using (var copy = new SafeFileHandle(fcntl((int)client.Client.Handle, DupFdCloExec, 0), ownsHandle: true))
            {
                Assert.False(copy.IsInvalid);
                client.Dispose();
                // Still open through the copy: this user's, by the client's own socket and not the server's.
                Assert.Equal(LoopbackPeer.Owner.Ours, BrowserProxy.SystemsOwnerOf(theirs, ours));
                Assert.Equal(clients, SockDiag.HolderOf(theirs, ours)?.Inode);
            }
            // A program another test starts at this moment has such a copy too, from its fork to its exec. Waited for is
            // only that the kernel stops naming the client's own socket; any other answer goes to the assertion.
            await EventWaiters.WaitForConditionAsync(
                () => clients is null || SockDiag.HolderOf(theirs, ours)?.Inode != clients, Bound, "the last copy of the client's end to close");
            Assert.Equal(LoopbackPeer.Owner.Unproven, BrowserProxy.SystemsOwnerOf(theirs, ours));
            Assert.Equal(LoopbackPeer.Owner.Ours, BrowserProxy.SystemsOwnerOf(ours, theirs)); // still open, and this process's
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void ByDefault_TheSystemIsAsked()
    {
        using var proxy = BrowserProxy.Start(new Uri("http://127.0.0.1:1/"));
        Assert.Equal(nameof(BrowserProxy.SystemsOwnerOf), proxy.OwnerOf.Method.Name);
        // Two ports nothing can be connected between: named by no table, and not let through as "not checked".
        var owner = proxy.OwnerOf(new IPEndPoint(IPAddress.Loopback, 1), new IPEndPoint(IPAddress.Loopback, proxy.Port));
        Assert.Equal(OperatingSystem.IsMacOS() ? LoopbackPeer.Owner.NotChecked : LoopbackPeer.Owner.Unproven, owner);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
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
    public void ToProxyUrl_KeepsPathQueryAndFragment()
    {
        Assert.Equal(_proxy.BaseUrl + "/docs/a?b=1#c", _proxy.ToProxyUrl(new Uri($"http://127.0.0.1:{_targetPort}/docs/a?b=1#c")));
    }
}
