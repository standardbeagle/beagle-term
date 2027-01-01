using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary><c>/api/pages*</c> against a real web host on loopback: who may open a dev server's page, and which.</summary>
public sealed class WebPagesApiTests : IAsyncLifetime
{
    private const string Pages = "mybox.tail1234.ts.net:8444";

    private readonly TestTempDir _dir = TestTempDir.Create("webpages");
    private readonly SessionStore _store = TempStore.Create();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly TestDevice _device = new();
    private readonly string _id = "d_" + new string('a', 26);
    private readonly List<string?> _asked = [];
    private WebAuth _auth = null!;
    private WebHost _host = null!;
    private WebPageRelay? _relay;

    private string Origin => $"http://127.0.0.1:{_host.Port}";

    public async Task InitializeAsync()
    {
        var now = DateTime.UtcNow;
        _store.AddWebDevice(new WebDevice(_id, "Phone", _device.Key.Canonical, _device.Key.Fingerprint, ["observe", "terminal"], now, now, null, null));
        _auth = new WebAuth(_store, new FakeApprover { Fixed = "denied" });
        _host = new WebHost(new WebHostOptions(0, [], _dir.Path), _auth);
        using var hang = TestTimeouts.HangToken();
        await _host.StartAsync(hang.Token);
        _http.BaseAddress = new Uri(Origin);
        _http.Timeout = TestTimeouts.Hang;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_relay is not null) await _relay.DisposeAsync();
        await _host.DisposeAsync();
        _device.Dispose();
        _store.Dispose();
        _dir.Dispose();
    }

    private async Task ServePagesAsync()
    {
        _relay = new WebPageRelay(new WebPages(_auth, (id, _) =>
        {
            _asked.Add(id);
            return id == "unknown" ? null : new HostPort(id, "other-box", _ => throw new IOException("not dialled here"));
        }, (_, port) => port == 9222), 0, [Pages]);
        using var hang = TestTimeouts.HangToken();
        await _relay.StartAsync(hang.Token);
    }

    private string SignIn()
    {
        var nonce = _auth.Sessions.Challenge(_id).Value!;
        return DeviceSessions.CookieName + "=" + _auth.Sessions.SignIn(_id, nonce, _device.Sign(nonce, Origin), Origin).Value!;
    }

    private async Task<(int Status, JsonElement Body)> SendAsync(HttpMethod method, string path, string? cookie, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("Origin", Origin);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<(int Status, JsonElement Body)> OpenAsync(string? cookie, object body) => SendAsync(HttpMethod.Post, "/api/pages/open", cookie, body);

    [Fact]
    public async Task ThePage_IsOpened_Named_AndClosedByItsDevice()
    {
        await ServePagesAsync();
        var cookie = SignIn();
        var (status, opened) = await OpenAsync(cookie, new { sessionManagerId = "host:me@box:22", port = 5173, path = "/a?b" });
        Assert.Equal(200, status);
        Assert.Equal(("other-box", 5173), (opened.GetProperty("computer").GetString(), opened.GetProperty("port").GetInt32()));
        Assert.StartsWith("https://" + Pages + WebPageRelay.TicketPath, opened.GetProperty("link").GetString());
        Assert.Equal("host:me@box:22", Assert.Single(_asked));

        var id = opened.GetProperty("id").GetString();
        var (_, now) = await SendAsync(HttpMethod.Get, "/api/pages", cookie);
        Assert.True(now.GetProperty("available").GetBoolean());
        var page = Assert.Single(now.GetProperty("pages").EnumerateArray());
        Assert.Equal((id, "other-box", 5173), (page.GetProperty("id").GetString(), page.GetProperty("computer").GetString(), page.GetProperty("port").GetInt32()));

        Assert.Equal(204, (await SendAsync(HttpMethod.Post, "/api/pages/close", cookie, new { id = "pg_other" })).Status);
        Assert.Single(_auth.Pages!.Of(_id));
        Assert.Equal(204, (await SendAsync(HttpMethod.Post, "/api/pages/close", cookie, new { id })).Status);
        (_, now) = await SendAsync(HttpMethod.Get, "/api/pages", cookie);
        Assert.Equal(0, now.GetProperty("pages").GetArrayLength());
    }

    /// <summary>The phone offers a page again whose first request was lost, before the host read the ticket or after.</summary>
    [Fact]
    public async Task APage_IsLoaded_OnlyOnceItsCookieCameBack()
    {
        await ServePagesAsync();
        var cookie = SignIn();
        async Task<bool> Loaded() => Assert.Single((await SendAsync(HttpMethod.Get, "/api/pages", cookie)).Body.GetProperty("pages").EnumerateArray()).GetProperty("loaded").GetBoolean();
        string TicketOf(JsonElement opened) => opened.GetProperty("link").GetString()!.Split('/')[^1];

        var (_, first) = await OpenAsync(cookie, new { port = 5173, path = "/" });
        Assert.False(await Loaded());
        Assert.NotNull(_auth.Pages!.Redeem("https://" + Pages, TicketOf(first)));
        Assert.False(await Loaded());

        // Opened again: a new ticket at the same address, and the lost one is good for nothing.
        var (status, again) = await OpenAsync(cookie, new { port = 5173, path = "/" });
        Assert.Equal(200, status);
        Assert.Null(_auth.Pages.Redeem("https://" + Pages, TicketOf(first)));
        _auth.Pages.Shows(_auth.Pages.Redeem("https://" + Pages, TicketOf(again))!.Value.Page);
        Assert.True(await Loaded());
    }

    [Fact]
    public async Task APageInTheWay_IsNamed_AndOpenedOverWithItsId()
    {
        await ServePagesAsync();
        var cookie = SignIn();
        var (_, first) = await OpenAsync(cookie, new { port = 5173, path = "/" });
        var ticket = first.GetProperty("link").GetString()!.Split('/')[^1];
        _auth.Pages!.Shows(_auth.Pages.Redeem("https://" + Pages, ticket)!.Value.Page);

        var (status, told) = await OpenAsync(cookie, new { port = 3000, path = "/" });
        Assert.Equal((409, "closes"), (status, told.GetProperty("error").GetString()));
        var over = told.GetProperty("over");
        Assert.Equal(("other-box", 5173), (over.GetProperty("computer").GetString(), over.GetProperty("port").GetInt32()));
        Assert.Equal(5173, Assert.Single(_auth.Pages.Of(_id)).Target.Port);

        Assert.Equal(200, (await OpenAsync(cookie, new { port = 3000, path = "/", over = over.GetProperty("id").GetString() })).Status);
        Assert.Equal(3000, Assert.Single(_auth.Pages.Of(_id)).Target.Port);
    }

    [Fact]
    public async Task SigningOut_ClosesThePage()
    {
        await ServePagesAsync();
        var cookie = SignIn();
        Assert.Equal(200, (await OpenAsync(cookie, new { port = 5173, path = "/" })).Status);
        Assert.Null(Assert.Single(_asked));
        Assert.Single(_auth.Pages!.Of(_id));
        Assert.Equal(204, (await SendAsync(HttpMethod.Post, "/api/session/end", cookie, new { })).Status);
        Assert.Empty(_auth.Pages.Of(_id));
    }

    [Fact]
    public async Task WithoutASession_OrFullTerminal_NothingIsOpened()
    {
        await ServePagesAsync();
        var body = new { port = 5173, path = "/" };
        Assert.Equal(401, (await SendAsync(HttpMethod.Get, "/api/pages", null)).Status);
        Assert.Equal(401, (await OpenAsync(null, body)).Status);
        Assert.Equal(401, (await SendAsync(HttpMethod.Post, "/api/pages/close", null, new { id = "x" })).Status);
        Assert.True(_auth.SetScope(_id, DeviceGate.Terminal, false));
        var cookie = SignIn();
        var (status, error) = await OpenAsync(cookie, body);
        Assert.Equal((403, "scope"), (status, error.GetProperty("error").GetString()));
        Assert.False((await SendAsync(HttpMethod.Get, "/api/pages", cookie)).Body.GetProperty("available").GetBoolean());
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("""{"port":"5173","path":"/"}""", 400, "bad-request")]
    [InlineData("""{"port":5173.5,"path":"/"}""", 400, "bad-request")]
    [InlineData("""{"port":5173}""", 400, "bad-request")]
    [InlineData("""{"port":5173,"path":"https://elsewhere.example/"}""", 400, "bad-request")]
    [InlineData("""{"port":5173,"path":"/","sessionManagerId":7}""", 400, "bad-request")]
    [InlineData("""{"port":5173,"path":"/","sessionManagerId":""}""", 400, "bad-request")]
    [InlineData("""{"port":5173,"path":"/","sessionManagerId":"unknown"}""", 409, "unreachable")]
    [InlineData("""{"port":9222,"path":"/"}""", 409, "port")]
    public async Task WhatIsNotAPage_IsRefused_AndNeverMeansThisComputer(string body, int status, string code)
    {
        await ServePagesAsync();
        var (got, error) = await OpenAsync(SignIn(), JsonDocument.Parse(body).RootElement);
        Assert.Equal((status, code), (got, error.GetProperty("error").GetString()));
        Assert.Empty(_auth.Pages!.Of(_id));
    }

    /// <summary>A page's script cannot replace the sign-in cookie, but can set one that differs only in capitals.</summary>
    [Theory]
    [InlineData("{0}; __host-bt_session=planted")]
    [InlineData("__HOST-BT_SESSION=planted; {0}")]
    [InlineData("__Host-bt_session=planted; {0}")]
    public async Task APlantedSignInCookie_DoesNotCount(string cookies)
    {
        Assert.Equal(200, (await SendAsync(HttpMethod.Get, "/api/session", string.Format(cookies, SignIn()))).Status);
        Assert.Equal(401, (await SendAsync(HttpMethod.Get, "/api/session", SignIn().Replace("__Host", "__host"))).Status);
    }

    /// <summary>A script can set the name for several paths and domains, and a browser sends the longer paths first.</summary>
    [Fact]
    public async Task ManyPlantedSignInCookies_DoNotHideTheLiveOne()
    {
        var planted = string.Concat(Enumerable.Range(0, 40).Select(i => $"__Host-bt_session=x{i}; "));
        Assert.Equal(200, (await SendAsync(HttpMethod.Get, "/api/session", planted + SignIn())).Status);
    }

    [Fact]
    public async Task AHostWithoutPages_SaysSo()
    {
        var cookie = SignIn();
        Assert.False((await SendAsync(HttpMethod.Get, "/api/pages", cookie)).Body.GetProperty("available").GetBoolean());
        Assert.Equal(404, (await OpenAsync(cookie, new { port = 5173, path = "/" })).Status);
    }

    [Theory]
    [InlineData("box.ts.net:8444", true)]
    [InlineData("box.ts.net", false)]
    [InlineData("https://box.ts.net:8444", false)]
    [InlineData("box.ts.net:8443", false)]
    [InlineData("BOX.ts.net:8443", false)]
    public void ThePagesAddress_IsANameAndPort_AndNotTheApps(string host, bool good)
    {
        var refused = Record.Exception(() => WebPageRelay.CheckHost(host, ["box.ts.net:8443"]));
        if (good) Assert.Null(refused);
        else Assert.IsType<ArgumentException>(refused);
    }
}
