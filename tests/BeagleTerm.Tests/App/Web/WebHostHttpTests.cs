using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Store;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host over a real loopback socket: the forwarded ts.net Host is served (the reason it is Kestrel),
/// every response carries the security headers and no CORS header, and a WebSocket without a session is refused
/// (401; 403 for a foreign Origin).
/// </summary>
public sealed class WebHostHttpTests : IAsyncLifetime
{
    private const string Name = "mybox.tail1234.ts.net:8443";
    private readonly TestTempDir _dirTmp = TestTempDir.Create("webhost");
    private string _dir => _dirTmp.Path;
    private readonly SessionStore _store = TempStore.Create();
    private WebHost? _host;

    public async Task InitializeAsync()
    {
        var root = Path.Combine(_dir, "wwwroot");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.html"), "<html>hello</html>");
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "secret");
        _host = new WebHost(new WebHostOptions(0, [Name], root), new WebAuth(_store, new FakeApprover { Fixed = "denied" }));
        using var cts = TestTimeouts.HangToken();
        await _host.StartAsync(cts.Token);
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _store.Dispose();
        _dirTmp.Dispose();
    }

    /// <summary>One raw HTTP/1.1 exchange, the connection closed by the server; bounded.</summary>
    private async Task<(int Status, string Head, string Body)> SendAsync(string method, string path, string host, params string[] headers)
    {
        using var cts = TestTimeouts.HangToken();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _host!.Port, cts.Token);
        var stream = client.GetStream();
        var request = new StringBuilder($"{method} {path} HTTP/1.1\r\nHost: {host}\r\n");
        foreach (var h in headers) request.Append(h).Append("\r\n");
        if (!headers.Any(h => h.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)))
            request.Append("Connection: close\r\n");
        request.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), cts.Token);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cts.Token);
        var text = Encoding.UTF8.GetString(buffer.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split < 0 ? text : text[..split];
        var body = split < 0 ? "" : text[(split + 4)..];
        var status = int.Parse(head.Split(' ', 3)[1]);
        return (status, head, body);
    }

    [Fact]
    public async Task TheForwardedTsNetHost_IsServed_AsIsTheLoopbackLiteral()
    {
        var forwarded = await SendAsync("GET", "/index.html", Name);
        Assert.Equal(200, forwarded.Status);
        Assert.Equal("<html>hello</html>", forwarded.Body);

        var loopback = await SendAsync("GET", "/index.html", $"127.0.0.1:{_host!.Port}");
        Assert.Equal(200, loopback.Status);
    }

    [Fact]
    public async Task AnyOtherHost_IsRefused()
    {
        Assert.Equal(400, (await SendAsync("GET", "/", "evil.example")).Status);
        Assert.Equal(400, (await SendAsync("GET", "/", $"localhost:{_host!.Port}")).Status);
    }

    [Fact]
    public async Task AForeignOrigin_IsRefused_AndNoResponseEverCarriesCors()
    {
        var foreign = await SendAsync("GET", "/", Name, "Origin: https://evil.example");
        Assert.Equal(403, foreign.Status);
        var good = await SendAsync("GET", "/index.html", Name, "Origin: https://" + Name);
        Assert.Equal(200, good.Status);
        var preflight = await SendAsync("OPTIONS", "/", Name, "Origin: https://evil.example", "Access-Control-Request-Method: POST");
        Assert.NotEqual(200, preflight.Status);
        foreach (var r in new[] { foreign, good, preflight })
            Assert.DoesNotContain("access-control-", r.Head, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A page on another port of the same name is the same site: its GET brings the cookie and names no Origin.
    /// Every kind of address is asked, so one that goes around the rule shows here.
    /// </summary>
    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/index.html")]
    [InlineData("GET", WebHost.VersionPath)]
    [InlineData("GET", "/missing")]
    [InlineData("GET", "/api/session")]
    [InlineData("POST", "/api/session")]
    [InlineData("GET", WebDownloads.FilePath + "x")]
    [InlineData("GET", "/ws")]
    public async Task APageOfAnotherOrigin_IsRefusedOnEveryAddress(string method, string path)
    {
        string[] upgrade = path == "/ws"
            ? ["Origin: https://" + Name, "Connection: Upgrade", "Upgrade: websocket", "Sec-WebSocket-Version: 13", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ=="]
            : [];
        string[] body = method == "POST" ? ["Origin: https://" + Name, "Content-Type: application/json", "Content-Length: 0"] : [];
        foreach (var site in new[] { "same-site", "cross-site" })
        {
            var refused = await SendAsync(method, path, Name, ["Sec-Fetch-Site: " + site, "Sec-Fetch-Mode: no-cors", "Sec-Fetch-Dest: empty", .. upgrade, .. body]);
            Assert.Equal(403, refused.Status);
            Assert.Contains("Cross-Origin-Resource-Policy: same-origin", refused.Head);
        }
        // The same request from the app itself gets past the rule, so it is the rule that refused.
        var own = await SendAsync(method, path, Name, ["Sec-Fetch-Site: same-origin", .. upgrade, .. body]);
        Assert.NotEqual(403, own.Status);
    }

    [Fact]
    public async Task ALinkFromAnotherPage_StillOpensTheApp()
    {
        string[] link = ["Sec-Fetch-Site: same-site", "Sec-Fetch-Mode: navigate", "Sec-Fetch-Dest: document"];
        Assert.Equal(302, (await SendAsync("GET", "/", Name, link)).Status);
        Assert.Equal(200, (await SendAsync("GET", "/index.html", Name, link)).Status);
    }

    [Fact]
    public async Task EveryResponse_CarriesTheSecurityHeaders_RefusalsIncluded()
    {
        foreach (var r in new[] { await SendAsync("GET", "/", Name), await SendAsync("GET", "/", "evil.example"), await SendAsync("GET", "/missing", Name) })
        {
            Assert.Contains("Content-Security-Policy: default-src 'self'; img-src 'self' data:\r\n", r.Head);
            Assert.Contains("Referrer-Policy: no-referrer", r.Head);
            Assert.Contains("X-Frame-Options: DENY", r.Head);
            Assert.DoesNotContain("Server:", r.Head);
        }
    }

    /// <summary>A page on another port of this name fills the jar: whatever is asked for, the answer empties it, and never a bare refusal.</summary>
    [Theory]
    [InlineData("GET", "/m/")]
    [InlineData("GET", "/api/session")]
    [InlineData("GET", "/ws")]
    public async Task AFullCookieJar_IsEmptied_AndThePageLoadsAgain(string method, string path)
    {
        // As many and as large as a browser keeps for one site.
        var cookies = string.Join("; ", Enumerable.Range(0, 180).Select(i => $"c{i}=" + new string('x', 4090)));
        string[] upgrade = path == "/ws"
            ? ["Origin: https://" + Name, "Connection: Upgrade", "Upgrade: websocket", "Sec-WebSocket-Version: 13", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ=="]
            : [];
        var r = await SendAsync(method, path, Name, ["Cookie: " + cookies + "; __Host-bt_session=t", .. upgrade]);
        Assert.Equal(431, r.Status);
        // The phone's key is in its storage, which stays.
        Assert.Contains("Clear-Site-Data: \"cookies\"\r\n", r.Head + "\r\n");
        foreach (var name in new[] { "c0", "c179", "__Host-bt_session" })
            Assert.Contains($"Set-Cookie: {name}=; Path=/; Max-Age=0; Secure\r\n", r.Head + "\r\n");
        Assert.True(r.Head.Length < 200 * 1024, $"{r.Head.Length}");
        Assert.Contains("http-equiv=\"refresh\"", r.Body);

        // Nobody else gets the cookies removed by asking from elsewhere.
        var foreign = await SendAsync(method, path, Name, ["Cookie: " + cookies, "Sec-Fetch-Site: same-site", "Sec-Fetch-Mode: no-cors", "Sec-Fetch-Dest: empty", .. upgrade]);
        Assert.Equal(403, foreign.Status);
        Assert.DoesNotContain("Clear-Site-Data", foreign.Head);
    }

    [Fact]
    public async Task CookiesThatFit_AreLeftAlone_WhateverBytesTheyHave()
    {
        var some = await SendAsync("GET", "/index.html", Name, "Cookie: a=" + new string('x', CookieJar.MaxCookieChars - 2));
        Assert.Equal(200, some.Status);
        Assert.DoesNotContain("Set-Cookie", some.Head);

        using var cts = TestTimeouts.HangToken();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _host!.Port, cts.Token);
        await client.GetStream().WriteAsync(Encoding.Latin1.GetBytes($"GET /index.html HTTP/1.1\r\nHost: {Name}\r\nCookie: a=\u00ff\u00fe\r\nConnection: close\r\n\r\n"), cts.Token);
        Assert.StartsWith("HTTP/1.1 200", await new StreamReader(client.GetStream()).ReadToEndAsync(cts.Token));
    }

    [Fact]
    public void ACookie_IsExpiredForEveryPathAndDomainThatReachesTheAddress()
    {
        var all = CookieJar.Expired(["a", "__Host-b", "a", ""], "box.tail.ts.net", "/m/x;y/z?q=/r").ToArray();
        string[] domains = ["", "; Domain=box.tail.ts.net", "; Domain=tail.ts.net", "; Domain=ts.net"];
        var expected = new[] { "/", "/m", "/m/" }
            .SelectMany(p => domains.SelectMany(d => new[] { "a=", "=x" }.Select(n => $"{n}; Path={p}{d}; Max-Age=0; Secure")))
            .Append("__Host-b=; Path=/; Max-Age=0; Secure");
        Assert.Equal(expected.Order(StringComparer.Ordinal), all.Order(StringComparer.Ordinal));
        // An answer has a size, and what is likeliest to help comes first.
        var many = CookieJar.Fitting(CookieJar.Expired(Enumerable.Range(0, 180).Select(i => new string('n', 3000) + i), "box.tail.ts.net", "/a/b")).ToArray();
        Assert.InRange(many.Sum(l => l.Length), 1, CookieJar.MaxAnswerChars);
        Assert.All(many, l => Assert.Contains("; Path=/; Max-Age", l));
        // Whoever reaches the port chooses the path and the names, before any sign-in: neither makes the work grow without end.
        var deep = string.Concat(Enumerable.Repeat("/a", 4000));
        Assert.Equal(CookieJar.MaxPaths * domains.Length, CookieJar.Expired(["a"], "box.tail.ts.net", deep).Count());
        Assert.Equal(2000, CookieJar.Fitting(CookieJar.Expired(Enumerable.Range(0, 2000).Select(i => $"__Host-{i}"), "box.tail.ts.net", deep)).Count());
    }

    [Fact]
    public async Task TheEmptyPageOfAProgramsPage_HasAPolicyOfItsOwn_AndNothingElseHas()
    {
        const string App = "Content-Security-Policy: default-src 'self'; img-src 'self' data:\r\n", Own = "Content-Security-Policy: sandbox allow-scripts; default-src 'none';";
        Assert.Contains(App, (await SendAsync("GET", "/frame.html", Name)).Head + "\r\n"); // not in this package
        File.WriteAllText(Path.Combine(_dir, "wwwroot", "frame.html"), "<html>empty</html>");

        var page = await SendAsync("GET", "/frame.html", Name);
        Assert.Equal(200, page.Status);
        Assert.Contains(Own, page.Head);
        Assert.Contains("frame-ancestors 'self'", page.Head);
        Assert.Contains("X-Frame-Options: SAMEORIGIN", page.Head);
        Assert.DoesNotContain("allow-same-origin", page.Head);
        Assert.DoesNotContain("Set-Cookie", page.Head);
        Assert.Single(page.Head.Split("\r\n"), l => l.StartsWith("Content-Security-Policy:", StringComparison.OrdinalIgnoreCase));

        foreach (var (path, host) in new[] { ("/index.html", Name), ("/frame.html/", Name), ("/frame.html", "evil.example"), ("/FRAME.html", Name) })
        {
            var other = await SendAsync("GET", path, host);
            Assert.DoesNotContain("allow-scripts", other.Head);
            Assert.Contains("X-Frame-Options: DENY", other.Head);
        }

        foreach (var spelling in new[] { "//frame.html", "/x/..%2fframe.html", "/%2fframe.html", "/FRAME.html" })
        {
            var other = await SendAsync("GET", spelling, Name);
            Assert.NotEqual(200, other.Status);
            Assert.DoesNotContain("empty", other.Body);
        }
    }

    [Fact]
    public async Task AWebSocketWithoutASession_GetsA401_AndAForeignOrigin_A403()
    {
        string[] upgrade = ["Connection: Upgrade", "Upgrade: websocket", "Sec-WebSocket-Version: 13", "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ=="];
        var noSession = await SendAsync("GET", "/ws", Name, ["Origin: https://" + Name, .. upgrade]);
        Assert.Equal(401, noSession.Status);
        var forgedCookie = await SendAsync("GET", "/ws", Name, ["Origin: https://" + Name, "Cookie: __Host-bt_session=forged", .. upgrade]);
        Assert.Equal(401, forgedCookie.Status);
        var foreign = await SendAsync("GET", "/ws", Name, ["Origin: https://evil.example", .. upgrade]);
        Assert.Equal(403, foreign.Status);
        var noOrigin = await SendAsync("GET", "/ws", Name, upgrade);
        Assert.Equal(403, noOrigin.Status);
        foreach (var r in new[] { noSession, forgedCookie, foreign, noOrigin })
            Assert.DoesNotContain("101", r.Head.Split("\r\n")[0]);
    }

    [Fact]
    public async Task TheRoot_RedirectsToTheMobileShell_AndThePairPageIsServed()
    {
        File.WriteAllText(Path.Combine(_dir, "wwwroot", "pair.html"), "<html>pair</html>");
        var root = await SendAsync("GET", "/", Name);
        Assert.Equal(302, root.Status);
        Assert.Contains("Location: /m/", root.Head);
        var pair = await SendAsync("GET", "/pair", Name);
        Assert.Equal(200, pair.Status);
        Assert.Equal("<html>pair</html>", pair.Body);
    }

    [Fact]
    public async Task VersionNamesTheEntryScriptTheShellLoads_UncachedAndUpdatedWhenTheFilesAreSwapped()
    {
        var page = Path.Combine(_dir, "wwwroot", "mobile.html");
        var none = await SendAsync("GET", "/m/version", Name);
        Assert.Equal(200, none.Status);
        Assert.Contains("\"build\":null", none.Body);

        File.WriteAllText(page, "<html><script type=\"module\" crossorigin src=\"./assets/mobile-AAAA1111.js\"></script></html>");
        var a = await SendAsync("GET", "/m/version", Name, "Origin: https://" + Name);
        Assert.Equal(200, a.Status);
        Assert.Contains("Content-Type: application/json", a.Head);
        Assert.Contains("Cache-Control: no-store", a.Head);
        Assert.Contains("\"build\":\"/assets/mobile-AAAA1111.js\"", a.Body);

        // A deploy swaps the files under the running host: the next ask sees it.
        File.WriteAllText(page, "<html><script type=\"module\" crossorigin src=\"./assets/mobile-BBBB2222-longer.js\"></script></html>");
        File.SetLastWriteTimeUtc(page, DateTime.UtcNow.AddMinutes(1));
        var b = await SendAsync("GET", "/m/version", Name);
        Assert.Contains("\"build\":\"/assets/mobile-BBBB2222-longer.js\"", b.Body);

        Assert.Equal(403, (await SendAsync("GET", "/m/version", Name, "Origin: https://evil.example")).Status);
    }

    [Theory]
    [InlineData("/session-file?path=/etc/passwd")]
    [InlineData("/plugins/git/widget.js")]
    [InlineData("/../secret.txt")]
    [InlineData("/%2e%2e/secret.txt")]
    [InlineData("/%2e%2e%2fsecret.txt")]
    public async Task TheWindowsBackendRoutes_AndAnythingOutsideWwwroot_AreNotServed(string path)
    {
        var r = await SendAsync("GET", path, Name);
        Assert.NotEqual(200, r.Status);
        Assert.DoesNotContain("secret", r.Body);
    }

    [Fact]
    public async Task OnlyGetAndHead_AreServed()
    {
        Assert.Equal(405, (await SendAsync("POST", "/", Name, "Content-Length: 0")).Status);
        var head = await SendAsync("HEAD", "/index.html", Name);
        Assert.Equal(200, head.Status);
        Assert.Equal("", head.Body);
    }

    [Fact]
    public async Task ItListensOnLoopbackOnly()
    {
        // Every address this machine answers on, other than loopback, must refuse a connection.
        var others = (await Dns.GetHostAddressesAsync(Dns.GetHostName()))
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).ToList();
        foreach (var address in others)
        {
            using var client = new TcpClient();
            // Proves a connection did NOT happen: a refusal is immediate, a drop is waited out briefly.
            var connect = client.ConnectAsync(address, _host!.Port);
            var finished = await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(3)));
            var connected = finished == connect && connect.IsCompletedSuccessfully;
            _ = connect.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            Assert.False(connected, $"the web host answered on {address}");
        }
    }
}
