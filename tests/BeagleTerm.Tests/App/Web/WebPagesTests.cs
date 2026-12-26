using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A dev server's page on a paired phone, over real loopback sockets with a dev server that writes down what reaches it: for the phone
/// that opened it, while it may, and without either of our cookies.
/// </summary>
public sealed class WebPagesTests : IAsyncLifetime
{
    private const string AppName = "mybox.tail1234.ts.net:8443", AppOrigin = "https://" + AppName;
    private const string Name = "mybox.tail1234.ts.net:8444", Origin = "https://" + Name;
    private static readonly string s_cookie = WebPages.CookieFor(Origin);

    /// <summary>A clock that says when it is read: a place to let something happen between two steps.</summary>
    private sealed class ReadTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public Action? OnRead;
        public override DateTimeOffset GetUtcNow()
        {
            OnRead?.Invoke();
            return base.GetUtcNow();
        }
    }

    private sealed record Seen(string Method, string Target, Dictionary<string, string> Headers, string Body);

    private readonly SessionStore _store = TempStore.Create();
    private readonly ReadTime _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, UseProxy = false });
    private readonly TestDevice _device = new();
    private readonly string _id = "d_" + new string('a', 26);
    private readonly ConcurrentQueue<Seen> _seen = new();
    private WebApplication _dev = null!;
    private int _devPort;
    private WebAuth _auth = null!;
    private WebPages _pages = null!;
    private WebPageRelay _relay = null!;

    private Func<HttpContext, Task> _answer = c => c.Response.WriteAsync("hello");
    private Action? _whileFinding;
    private bool _reachable = true;
    private int _dialled;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(WebHost.BuilderOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        _dev = builder.Build();
        _dev.UseWebSockets();
        _dev.Run(async c =>
        {
            var body = c.WebSockets.IsWebSocketRequest ? "" : await new StreamReader(c.Request.Body).ReadToEndAsync();
            _seen.Enqueue(new Seen(c.Request.Method, c.Features.Get<IHttpRequestFeature>()!.RawTarget,
                c.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body));
            await _answer(c);
        });
        await _dev.StartAsync(TestTimeouts.HangToken().Token);
        _devPort = new Uri(_dev.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

        var now = _time.GetUtcNow().UtcDateTime;
        _store.AddWebDevice(new WebDevice(_id, "Phone", _device.Key.Canonical, _device.Key.Fingerprint, ["observe", "terminal"], now, now, null, null));
        _auth = new WebAuth(_store, new FakeApprover { Fixed = "denied" }, _time);
        await ServeAsync([Name]);
    }

    private async Task ServeAsync(string[] names, PagePlaces? places = null)
    {
        _pages = new WebPages(_auth, (id, _) =>
        {
            _whileFinding?.Invoke();
            return _reachable ? new HostPort(id, "other-box", DialAsync) : null;
        }, (_, port) => port == 9222, places);
        _relay = new WebPageRelay(_pages, 0, names, _time);
        await _relay.StartAsync(TestTimeouts.HangToken().Token);
    }

    private async ValueTask<Stream> DialAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _dialled);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, _devPort, ct);
        return new NetworkStream(socket, ownsSocket: true);
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _dev.DisposeAsync();
        _http.Dispose();
        _device.Dispose();
        _auth.Dispose();
        _store.Dispose();
    }

    private (DeviceSession Session, string Token) SignIn()
    {
        var nonce = _auth.Sessions.Challenge(_id).Value!;
        var signed = _auth.Sessions.SignIn(_id, nonce, _device.Sign(nonce, AppOrigin), AppOrigin);
        return (signed.Session!, signed.Value!);
    }

    /// <summary>As the phone does it: told which page is in the way, the user says yes.</summary>
    private OpenedPage Open(DeviceSession session, string path = "/", int? port = null, string host = "ssh:other")
    {
        var opened = _pages.Open(session, host, port ?? _devPort, path);
        return opened.InTheWay is { } place ? _pages.Open(session, host, port ?? _devPort, path, place.PageId) : opened;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? cookie, params (string Name, string Value)[] headers) =>
        RequestAt(Name, method, path, cookie, headers);

    private HttpRequestMessage RequestAt(string name, HttpMethod method, string path, string? cookie, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{_relay.Port}{path}");
        request.Headers.Host = name;
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        foreach (var (header, value) in headers) request.Headers.TryAddWithoutValidation(header, value);
        return request;
    }

    private Task<HttpResponseMessage> Get(string path, string? cookie, params (string Name, string Value)[] headers) =>
        _http.SendAsync(Request(HttpMethod.Get, path, cookie, headers), HttpCompletionOption.ResponseHeadersRead, TestTimeouts.HangToken().Token);

    private async Task<string> Swap(OpenedPage opened, string? sent = null)
    {
        Assert.Null(opened.Error);
        using var response = await Get(WebPageRelay.TicketPath + opened.Ticket, sent);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var set = response.Headers.GetValues("Set-Cookie").First();
        Assert.StartsWith(s_cookie + "=", set);
        Assert.EndsWith("Path=/; Max-Age=28800; HttpOnly; Secure; SameSite=Lax", set);
        return set.Split(';')[0];
    }

    private async Task<string> OpenPage(string path = "/") => await Swap(Open(SignIn().Session, path));

    /// <summary>
    /// Before the clock moves on: a request sets its timer once more after the client has the answer. FakeTimeProvider ending that
    /// timer at the same moment leaves one without a callback, which throws at the next Advance (dotnet/extensions#8046).
    /// </summary>
    private Task RequestsAreOver() => EventWaiters.WaitForConditionAsync(() => _relay.Running == 0, TestTimeouts.Hang, "the relay's requests to be over",
        TimeSpan.FromMilliseconds(1));

    private async Task AssertClosed(string? cookie)
    {
        var before = _seen.Count;
        using var response = await Get("/", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("This page is closed", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, _seen.Count);
    }

    [Fact]
    public async Task Ticket_WorksOnce_AndLeadsToThePressedPath()
    {
        var opened = Open(SignIn().Session, "/docs/a?b=%2F&c");
        using var first = await Get(WebPageRelay.TicketPath + opened.Ticket, null);
        Assert.Equal(Origin + "/docs/a?b=%2F&c", first.Headers.NonValidated["Location"].ToString());
        using var second = await Get(WebPageRelay.TicketPath + opened.Ticket, null);
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.False(second.Headers.Contains("Set-Cookie"));
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task AFullCookieJar_IsEmptied_AndTheTicketStillWorks()
    {
        var opened = Open(SignIn().Session);
        using (var full = await Get(WebPageRelay.TicketPath + opened.Ticket, "a=" + new string('x', CookieJar.MaxCookieChars)))
        {
            Assert.Equal(431, (int)full.StatusCode);
            Assert.Equal("\"cookies\"", Assert.Single(full.Headers.GetValues("Clear-Site-Data")));
            Assert.Contains("a=; Path=/; Max-Age=0; Secure", full.Headers.GetValues("Set-Cookie"));
        }
        await Swap(opened);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task Ticket_IsDeadAfterAMinute()
    {
        var opened = Open(SignIn().Session);
        _time.Advance(WebPages.TicketFor);
        using var response = await Get(WebPageRelay.TicketPath + opened.Ticket, null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task WithoutThePagesCookie_NothingReachesTheServer()
    {
        var cookie = await OpenPage();
        await AssertClosed(null);
        await AssertClosed(s_cookie + "=" + new string('x', 43));
        await AssertClosed(DeviceSessions.CookieName + "=" + cookie.Split('=')[1]);
        // One of the two is somebody else's: neither counts.
        await AssertClosed(cookie + "; " + s_cookie + "=other");
    }

    [Fact]
    public async Task NeitherOfOurCookies_ReachesTheServer()
    {
        var (session, token) = SignIn();
        var cookie = await Swap(Open(session));
        var value = cookie.Split('=')[1];
        using var response = await Get("/", $"theme=dark; {DeviceSessions.CookieName}={token}; {cookie}; __host-BT_session={token};__HOST-bt_page_8447={value}; id=7",
            ("Tailscale-User-Login", "someone"), ("X-Forwarded-For", "100.1.1.1"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var seen = Assert.Single(_seen);
        Assert.Equal("theme=dark; id=7", seen.Headers["Cookie"]);
        Assert.DoesNotContain(seen.Headers, h => h.Value.Contains(token) || h.Value.Contains(value));
        Assert.DoesNotContain(seen.Headers.Keys, k => k.StartsWith("Tailscale-") || k.StartsWith("X-Forwarded-"));
    }

    [Fact]
    public async Task TheServer_CannotSetOurCookies_NorClearTheBrowser()
    {
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", DeviceSessions.CookieName + "=planted; Path=/; Secure");
            c.Response.Headers.Append("Set-Cookie", " __HOST-BT_PAGE =planted; Path=/; Secure");
            c.Response.Headers.Append("Set-Cookie", "id=7; Domain=localhost; Path=/");
            c.Response.Headers["Clear-Site-Data"] = "\"cookies\"";
            c.Response.Headers["Alt-Svc"] = "h3=\":8443\"";
            c.Response.Headers["Strict-Transport-Security"] = "max-age=1";
            return c.Response.WriteAsync("x");
        };
        using var response = await Get("/", await OpenPage());
        Assert.Equal("id=7; Path=/", Assert.Single(response.Headers.GetValues("Set-Cookie")));
        Assert.DoesNotContain(response.Headers, h => h.Key is "Clear-Site-Data" or "Alt-Svc" or "Strict-Transport-Security");
    }

    [Fact]
    public async Task TheServer_IsToldLocalhost()
    {
        var cookie = await OpenPage();
        using var request = Request(HttpMethod.Post, "/a%2Fb/../c?q=1&r=%20", cookie, ("Origin", Origin), ("Referer", Origin + "/form"));
        request.Content = new StringContent("body of the form", Encoding.UTF8, "text/plain");
        using var raw = await _http.SendAsync(request, TestTimeouts.HangToken().Token);
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        var seen = Assert.Single(_seen);
        Assert.Equal(("POST", "body of the form"), (seen.Method, seen.Body));
        Assert.Equal($"localhost:{_devPort}", seen.Headers["Host"]);
        Assert.Equal($"http://localhost:{_devPort}", seen.Headers["Origin"]);
        Assert.Equal($"http://localhost:{_devPort}/form", seen.Headers["Referer"]);
        Assert.Equal("text/plain; charset=utf-8", seen.Headers["Content-Type"]);
        Assert.EndsWith("?q=1&r=%20", seen.Target);
    }

    [Theory]
    [InlineData("http://localhost:{0}/login?a=b#c", Origin + "/login?a=b#c")]
    [InlineData("http://127.0.0.1:{0}", Origin + "/")]
    [InlineData("http://[::1]:{0}?x", Origin + "/?x")]
    [InlineData("/login", "/login")]
    [InlineData("http://localhost:1/other", "http://localhost:1/other")]
    [InlineData("https://accounts.example.com/?back=http://localhost:{0}/", "https://accounts.example.com/?back=http://localhost:{0}/")]
    public async Task Redirect_ToTheServerItself_StaysOnThePhonesAddress(string from, string to)
    {
        _answer = c =>
        {
            c.Response.StatusCode = 302;
            c.Response.Headers.Location = string.Format(from, _devPort);
            return Task.CompletedTask;
        };
        using var response = await Get("/", await OpenPage());
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(string.Format(to, _devPort), response.Headers.NonValidated["Location"].ToString());
    }

    [Theory]
    [InlineData("Host", "127.0.0.1:8444", 400)]
    [InlineData("Host", AppName, 400)]
    [InlineData("Origin", AppOrigin, 403)]
    [InlineData("Origin", "null", 403)]
    [InlineData("Sec-Fetch-Site", "same-site", 403)]
    [InlineData("Sec-Fetch-Site", "cross-site", 403)]
    public async Task AnotherPageOrName_IsRefused_ThoughTheCookieCameAlong(string header, string value, int status)
    {
        var cookie = await OpenPage();
        using var request = Request(HttpMethod.Get, "/", cookie);
        if (header == "Host") request.Headers.Host = value;
        else request.Headers.TryAddWithoutValidation(header, value);
        using var response = await _http.SendAsync(request, TestTimeouts.HangToken().Token);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task ReturnFromASignInElsewhere_OpensThePage()
    {
        using var response = await Get("/api/auth/callback?code=1", await OpenPage(),
            ("Sec-Fetch-Site", "cross-site"), ("Sec-Fetch-Mode", "navigate"), ("Sec-Fetch-Dest", "document"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    public enum End { SignOut, Removed, NoFullTerminal, Closed, Another }

    private void EndIt(End end, DeviceSession session, string token, string? pageId)
    {
        switch (end)
        {
            case End.SignOut:
                _auth.Sessions.End(token);
                _pages.CutSession(session.SessionId);
                break;
            case End.Removed: _auth.Revoke(_id); break;
            case End.NoFullTerminal: Assert.True(_auth.SetScope(_id, DeviceGate.Terminal, false)); break;
            case End.Closed: _pages.Close(_id, pageId); break;
            case End.Another: Open(session); break;
        }
    }

    [Theory]
    [InlineData(End.SignOut)]
    [InlineData(End.Removed)]
    [InlineData(End.NoFullTerminal)]
    [InlineData(End.Closed)]
    [InlineData(End.Another)]
    public async Task EndingThePage_BreaksWhatIsOnItsWay(End end)
    {
        _answer = async c =>
        {
            await c.Response.WriteAsync("first");
            await c.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, c.RequestAborted);
        };
        var (session, token) = SignIn();
        var opened = Open(session);
        var cookie = await Swap(opened);
        using var response = await Get("/", cookie);
        var body = await response.Content.ReadAsStreamAsync();
        Assert.Equal(5, await body.ReadAtLeastAsync(new byte[5], 5));

        EndIt(end, session, token, opened.Id);

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await body.ReadAsync(new byte[1], TestTimeouts.HangToken().Token));
        Assert.True(ex is IOException or HttpRequestException, ex.GetType().Name);
        await AssertClosed(cookie);
    }

    [Theory]
    [InlineData(End.SignOut)]
    [InlineData(End.Removed)]
    [InlineData(End.NoFullTerminal)]
    [InlineData(End.Closed)]
    [InlineData(End.Another)]
    public async Task EndingIt_WhileTheTicketWaits_KillsTheTicket(End end)
    {
        var (session, token) = SignIn();
        var opened = Open(session);
        EndIt(end, session, token, opened.Id);
        using var response = await Get(WebPageRelay.TicketPath + opened.Ticket, null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData(End.SignOut)]
    [InlineData(End.Removed)]
    [InlineData(End.NoFullTerminal)]
    public void EndingTheAccess_WhileThePageIsBeingOpened_GivesNoTicket(End end)
    {
        var (session, token) = SignIn();
        _whileFinding = () => EndIt(end, session, token, null);
        var opened = Open(session);
        Assert.Equal((null, "scope"), (opened.Ticket, opened.Error));
        Assert.Equal(0, _dialled);
    }

    /// <summary>The access ends at every read of the clock while a page is opened, in turn: before it is listed, after, and after the look at the table.</summary>
    [Theory]
    [InlineData(End.SignOut)]
    [InlineData(End.NoFullTerminal)]
    public void EndingTheAccess_AtAnyStepOfOpening_LeavesNoTicketThatWorks(End end)
    {
        var (session, token) = SignIn();
        var reads = 0;
        _time.OnRead = () => reads++;
        Assert.Null(Open(session).Error);
        _time.OnRead = null;
        Assert.True(reads >= 3, $"{reads} reads: the steps of Open are no longer told apart");
        for (var at = 1; at <= reads; at++)
        {
            Assert.True(end is not End.NoFullTerminal || _auth.SetScope(_id, DeviceGate.Terminal, true));
            (session, token) = SignIn();
            var read = 0;
            _time.OnRead = () =>
            {
                if (++read != at) return;
                _time.OnRead = null;
                EndIt(end, session, token, null);
            };
            var opened = Open(session);
            Assert.Null(_time.OnRead);
            Assert.True(opened.Ticket is null || _pages.Redeem(Origin, opened.Ticket) is null, $"ended at read {at}, and the ticket works");
        }
    }

    /// <summary>The same for a removed device, which does not come back: one step each.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RemovingTheDevice_AtAStepOfOpening_LeavesNoTicketThatWorks(int at)
    {
        var (session, _) = SignIn();
        var read = 0;
        _time.OnRead = () =>
        {
            if (++read != at) return;
            _time.OnRead = null;
            _auth.Revoke(_id);
        };
        var opened = Open(session);
        Assert.Null(_time.OnRead);
        Assert.True(opened.Ticket is null || _pages.Redeem(Origin, opened.Ticket) is null);
    }

    [Fact]
    public async Task AccessTakenAwayInTheTableAlone_IsSeenByTheNextRequest()
    {
        var cookie = await OpenPage();
        Assert.True(_store.SetWebDeviceScopes(_id, ["observe"]));
        await AssertClosed(cookie);
    }

    [Fact]
    public void WithoutFullTerminal_OrForAPortOfOurs_NothingIsReached()
    {
        var (session, _) = SignIn();
        Assert.Equal("port", Open(session, port: 9222).Error);
        Assert.Equal("bad-request", Open(session, port: 0).Error);
        Assert.Equal("bad-request", Open(session, "//elsewhere\r\nX: y").Error);
        Assert.True(_store.SetWebDeviceScopes(_id, ["observe"]));
        Assert.Equal("scope", Open(session).Error);
        Assert.Equal(0, _dialled);
    }

    [Fact]
    public async Task Unused_ItClosesAfterAQuarterOfAnHour_AndInUseAfterEightHours()
    {
        var cookie = await OpenPage();
        for (var t = TimeSpan.Zero; t < WebPages.LongestLife - TimeSpan.FromMinutes(14); t += TimeSpan.FromMinutes(14))
        {
            _time.Advance(TimeSpan.FromMinutes(14));
            using (var response = await Get("/", cookie)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await RequestsAreOver();
        }
        _time.Advance(TimeSpan.FromMinutes(14));
        await AssertClosed(cookie);

        cookie = await OpenPage();
        _time.Advance(WebPages.IdleFor);
        _auth.Sweep();
        await AssertClosed(cookie);
    }

    [Fact]
    public async Task UnreachablePort_AndSilentServer_AreSaidInWords()
    {
        _reachable = false;
        Assert.Equal("unreachable", Open(SignIn().Session).Error);
        _reachable = true;
        var cookie = await OpenPage();
        await _dev.StopAsync();
        using var response = await Get("/", cookie);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains($"localhost:{_devPort}", text);
        Assert.Contains("other-box", text);
    }

    [Fact]
    public async Task AnotherServerAtTheAddress_ClearsWhatThePageBeforeStored_ButNeverCookies()
    {
        async Task<string?> Cleared(string host, bool arrives = true)
        {
            var opened = Open(SignIn().Session, host: host);
            using var response = await Get(WebPageRelay.TicketPath + opened.Ticket, null);
            if (arrives) (await Get("/", response.Headers.GetValues("Set-Cookie").First().Split(';')[0])).Dispose();
            return response.Headers.TryGetValues("Clear-Site-Data", out var v) ? string.Join(",", v) : null;
        }
        const string All = "\"cache\", \"storage\"";
        Assert.Equal(All, await Cleared("ssh:one"));
        Assert.Null(await Cleared("ssh:one"));
        // An answer that never reached the browser cleared nothing.
        Assert.Equal(All, await Cleared("ssh:two", arrives: false));
        Assert.Equal(All, await Cleared("ssh:two"));
        Assert.Null(await Cleared("ssh:two"));
    }

    [Fact]
    public async Task AnotherServerAtTheAddress_GetsNoCookieOfTheOneBefore_AndOursStay()
    {
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", "everywhere=1; Path=/");
            c.Response.Headers.Append("Set-Cookie", "admin=1; Path=/admin");
            c.Response.Headers.Append("Set-Cookie", "deep=1");
            c.Response.Headers.Append("Set-Cookie", "wide=1; Path=/w; Domain=mybox.tail1234.ts.net");
            return Task.CompletedTask;
        };
        var (session, token) = SignIn();
        var cookie = await Swap(Open(session), "theme=dark");
        using (await Get("/shop/cart?x=/y", cookie + "; theme=dark; script=1")) { }

        async Task<string[]> Opened(string host)
        {
            var opened = Open(session, "/a/b", host: host);
            using var response = await Get(WebPageRelay.TicketPath + opened.Ticket, $"theme=dark; script=1; {DeviceSessions.CookieName}={token}; {cookie}");
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var all = response.Headers.GetValues("Set-Cookie").ToArray();
            (await Get("/", all[0].Split(';')[0])).Dispose();
            return all;
        }
        var set = await Opened("ssh:two");
        Assert.StartsWith(s_cookie + "=", set[0]);
        Assert.Contains("everywhere=; Path=/; Max-Age=0; Secure", set);
        Assert.Contains("script=; Path=/; Max-Age=0; Secure", set);
        Assert.Contains("script=; Path=/shop; Max-Age=0; Secure", set);
        // Another program's, there before the first page opened.
        Assert.DoesNotContain(set, c => c.StartsWith("theme="));
        Assert.Contains("admin=; Path=/admin; Max-Age=0; Secure", set);
        Assert.Contains("deep=; Path=/shop; Max-Age=0; Secure", set);
        Assert.Contains("wide=; Path=/w; Domain=mybox.tail1234.ts.net; Max-Age=0; Secure", set);
        Assert.DoesNotContain(set[1..], c => WebPageRelay.IsOurs(c));
        // The same server again: it keeps what it has.
        Assert.Single(await Opened("ssh:two"));
    }

    /// <summary>Cookies ignore ports: what other programs on this computer's name stored comes along, and is not the page's to have.</summary>
    [Fact]
    public async Task ACookieThatWasThereBefore_ReachesNoServer_AndTheOnesThePageSetsDo()
    {
        const string Others = "session=secret; theme=dark";
        var (session, _) = SignIn();
        var cookie = await Swap(Open(session), Others);
        async Task<string?> Told(string sent)
        {
            (await Get("/", cookie + "; " + sent)).Dispose();
            return _seen.Last().Headers.GetValueOrDefault("Cookie");
        }
        Assert.Null(await Told(Others));
        Assert.Equal("mine=1", await Told(Others + "; mine=1"));

        // The server takes the same name: the one it set goes back to it, and still not the other.
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", "session=own; Path=/x");
            return Task.CompletedTask;
        };
        Assert.Null(await Told(Others));
        Assert.Equal("session=own", await Told("session=own; " + Others));
        Assert.Null(await Told("session=refreshed"));

        // Opened again, the page has its own and no more than that.
        cookie = await Swap(Open(session), "new=1; mine=1; session=own; " + Others);
        Assert.Equal("mine=1; session=own", await Told("new=1; mine=1; session=own; " + Others));

        // The next server's page: the others' stay, by name and by value.
        using var next = await Get(WebPageRelay.TicketPath + Open(session, host: "ssh:two").Ticket, "new=1; mine=1; session=own; " + Others);
        var set = next.Headers.GetValues("Set-Cookie").ToArray();
        Assert.Contains("mine=; Path=/; Max-Age=0; Secure", set);
        Assert.Equal("session=; Path=/x; Max-Age=0; Secure", Assert.Single(set, c => c.StartsWith("session=")));
        Assert.DoesNotContain(set, c => c.StartsWith("theme=") || c.StartsWith("new="));
        cookie = set[0].Split(';')[0];
        // One that was not removed all the same is not passed on; the name is free for this page.
        Assert.Equal("mine=2", await Told("mine=1; mine=2; new=1; " + Others));
    }

    [Fact]
    public void ACookieThatCouldNotBeTakenBack_IsNotSet()
    {
        var cookies = new PageCookies(default);
        using var ended = new CancellationTokenSource();
        for (var i = 0; i < PageCookies.MaxCookies; i++) Assert.True(cookies.Sets($"c{i}=1; Path=/", "/", ended.Token));
        Assert.False(cookies.Sets("more=1; Path=/", "/", ended.Token));
        Assert.True(cookies.Sets("c1=2; Path=/", "/", ended.Token));
        Assert.False(cookies.Sets("c1=3; Path=/a b", "/", ended.Token));
        ended.Cancel();
        // The next page's answer has its list already.
        Assert.False(cookies.Sets("c1=4; Path=/", "/", ended.Token));
        for (var i = 0; i < PageCookies.MaxCookies; i++) Assert.NotNull(cookies.Own($"s{i}=1", "/"));
        Assert.Null(cookies.Own("more=1", "/"));
        Assert.Equal("c1=2", cookies.Own("c1=2; more=1", "/"));
    }

    /// <summary>Frameworks give their cookies the same names and values: what the page before had is no longer in the way.</summary>
    [Fact]
    public void ACookieLikeOneOfThePageBefore_IsThisPages_OnceThatOneIsGone()
    {
        const string Lang = "lang=en";
        var a = new PageCookies(default);
        Assert.Equal(Lang, a.Own(Lang, "/"));
        var b = new PageCookies(Lang, a);
        Assert.Null(b.Own(Lang, "/"));             // the browser did not remove it
        Assert.Equal("else=1", b.Own("else=1", "/"));
        Assert.Equal(Lang, b.Own(Lang, "/"));      // gone in between, so this one is B's
        Assert.Contains("lang=; Path=/; Max-Age=0; Secure", b.Expiries("box"));
        Assert.Equal("lang=c", new PageCookies(Lang, b).Own("lang=c", "/"));
    }

    [Fact]
    public void ANameThatScriptsSetInSeveralPlaces_IsExpiredInEach()
    {
        var cookies = new PageCookies(default);
        cookies.Own("tab=1", "/shop/cart?x");
        cookies.Own("tab=2", "/admin/users");
        cookies.Own("tab=2", "/elsewhere/page");
        var expiries = cookies.Expiries("box");
        Assert.Contains("tab=; Path=/shop; Max-Age=0; Secure", expiries);
        Assert.Contains("tab=; Path=/admin; Max-Age=0; Secure", expiries);
        Assert.DoesNotContain(expiries, e => e.Contains("/elsewhere"));
    }

    /// <summary>A session that is renewed with every answer, under a name another program has too.</summary>
    [Fact]
    public void AValueTheServerSetJustBefore_IsStillThePages()
    {
        var cookies = new PageCookies("sid=others");
        for (var i = 0; i < 20; i++) Assert.True(cookies.Sets($"sid={i}; Path=/", "/", default));
        Assert.Equal("sid=18; sid=19", cookies.Own("sid=18; sid=others; sid=19; sid=2", "/"));
    }

    [Fact]
    public void ANameOfAnotherProgram_StaysItsOwn_WhenTheCookieIsGoneAndComesBack()
    {
        var cookies = new PageCookies("sid=1");
        cookies.OpenedAgain(default);
        Assert.Null(cookies.Own("sid=2", "/"));
        Assert.Null(new PageCookies(default, cookies).Own("sid=3", "/"));
    }

    [Fact]
    public void WhenAnAnswerCannotHoldAll_EveryNameIsExpiredForTheWholeAddress()
    {
        var cookies = new PageCookies(default);
        for (var i = 0; i < PageCookies.MaxCookies; i++) cookies.Own($"c{i}=1", $"/{i}{string.Concat(Enumerable.Repeat("/part", 60))}");
        var expiries = cookies.Expiries("box.tail1234.ts.net");
        Assert.InRange(expiries.Sum(e => e.Length), 1, CookieJar.MaxAnswerChars);
        for (var i = 0; i < PageCookies.MaxCookies; i++) Assert.Contains($"c{i}=; Path=/; Max-Age=0; Secure", expiries);
    }

    [Fact]
    public void PlacesOfCookiesTheServerRemoved_AreFreeForOthers()
    {
        var cookies = new PageCookies(default);
        for (var i = 0; i < 3 * PageCookies.MaxCookies; i++)
        {
            Assert.True(cookies.Sets($"login{i}=x; Path=/", "/", default));
            Assert.True(cookies.Sets($"login{i}=; Path=/; Max-Age=0", "/", default));
        }
    }

    /// <summary>An answer the browser never followed did not expire anything, as far as is known.</summary>
    [Fact]
    public async Task CookiesOfAPage_AreStillKnown_WhenTheNextOneNeverArrived()
    {
        var (session, _) = SignIn();
        var cookie = await Swap(Open(session));
        (await Get("/", cookie + "; mine=1")).Dispose();
        await Swap(Open(session, host: "ssh:two"), "mine=1");
        using var third = await Get(WebPageRelay.TicketPath + Open(session, host: "ssh:three").Ticket, "mine=1");
        Assert.Contains("mine=; Path=/; Max-Age=0; Secure", third.Headers.GetValues("Set-Cookie"));
    }

    /// <summary>What one phone saw says nothing about what another still has stored.</summary>
    [Fact]
    public async Task AnotherPhoneInBetween_DoesNotKeepTheFirstFromBeingCleared()
    {
        const string Second = "d_" + "bbbbbbbbbbbbbbbbbbbbbbbbbb";
        using var other = new TestDevice();
        var now = _time.GetUtcNow().UtcDateTime;
        _store.AddWebDevice(new WebDevice(Second, "Tablet", other.Key.Canonical, other.Key.Fingerprint, ["observe", "terminal"], now, now, null, null));
        var nonce = _auth.Sessions.Challenge(Second).Value!;
        var second = _auth.Sessions.SignIn(Second, nonce, other.Sign(nonce, AppOrigin), AppOrigin).Session!;
        var first = SignIn().Session;
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", "p=1; Path=/of" + _seen.Count);
            return Task.CompletedTask;
        };
        async Task<HttpResponseMessage> Show(DeviceSession who, string host)
        {
            var response = await Get(WebPageRelay.TicketPath + Open(who, host: host).Ticket, null);
            (await Get("/", response.Headers.GetValues("Set-Cookie").First().Split(';')[0])).Dispose();
            return response;
        }
        (await Show(first, "ssh:a")).Dispose();
        (await Show(second, "ssh:b")).Dispose();
        // The same page as before on this phone, whatever the other one saw meanwhile: it keeps what it stored.
        using (var same = await Show(first, "ssh:a")) Assert.False(same.Headers.Contains("Clear-Site-Data"));
        using var again = await Show(first, "ssh:b");
        Assert.True(again.Headers.Contains("Clear-Site-Data"));
        Assert.Contains("p=; Path=/of1; Max-Age=0; Secure", again.Headers.GetValues("Set-Cookie"));
    }

    [Theory]
    [InlineData("a=1; Path=/", "/x/y", "a=; Path=/; Max-Age=0; Secure")]
    [InlineData("a=1", "/x", "a=; Path=/; Max-Age=0; Secure")]
    [InlineData("a=1; path=/x/; Secure", "/", "a=; Path=/x/; Max-Age=0; Secure")]
    [InlineData("a=1; Path=x", "/p/q/r?s", "a=; Path=/p/q; Max-Age=0; Secure")]
    [InlineData("a; Path=/x", "/", null)]
    [InlineData("a=1; Path=/x y", "/", null)]
    [InlineData("a=1; Path =/x", "/", "a=; Path=/x; Max-Age=0; Secure")]
    [InlineData("a=1; Path=/x; Path", "/p/q", "a=; Path=/p; Max-Age=0; Secure")]
    [InlineData("a=1; Path=/; Domain=b.c;DOMAIN = c.d ", "/", "a=; Path=/; Domain=c.d; Max-Age=0; Secure")]
    public void ACookie_IsExpiredWhereItWasSet(string cookie, string target, string? expiry) => Assert.Equal(expiry, CookieJar.ExpiryOf(cookie, target));

    [Fact]
    public async Task AnotherServersPlace_IsTakenOnlyAfterThePhoneNamedItsPage()
    {
        var (session, _) = SignIn();
        Assert.Null(_pages.Open(session, null, _devPort, "/").Error);
        // Never shown, so no tab of it can be there.
        var opened = _pages.Open(session, "ssh:two", _devPort, "/");
        var cookie = await Swap(opened);
        (await Get("/", cookie)).Dispose();
        Assert.Null(_pages.Open(session, "ssh:two", _devPort, "/").Error);

        void AssertInTheWay(string? over)
        {
            var refused = _pages.Open(session, null, _devPort, "/", over);
            Assert.Equal(("closes", null, opened.Id), (refused.Error, refused.Ticket, refused.InTheWay?.PageId));
            Assert.Single(_pages.Of(_id));
        }
        AssertInTheWay(null);
        AssertInTheWay("pg_another");
        // Closed long ago: its tab may be there all the same.
        _pages.Cut(_id);
        Assert.Equal("closes", _pages.Open(session, null, _devPort, "/").Error);
        Assert.Null(_pages.Open(session, null, _devPort, "/", opened.Id).Error);
    }

    // --- Several addresses ----------------------------------------------------------------------------------------------------------

    private static readonly string[] s_names = [.. Enumerable.Range(8444, 4).Select(p => $"mybox.tail1234.ts.net:{p}")];

    private async Task ServeFourAsync(PagePlaces? places = null)
    {
        await _relay.DisposeAsync();
        await ServeAsync(s_names, places);
    }

    private sealed record Shown(string Id, string Name, string Cookie, string[] Set, bool Cleared);

    /// <summary>Opens the page of a server and loads it once, with what else the browser has for this name.</summary>
    private async Task<Shown> ShowAsync(DeviceSession session, string host, string sent = "")
    {
        var opened = Open(session, host: host);
        Assert.Null(opened.Error);
        var name = opened.Address!["https://".Length..];
        using var swap = await _http.SendAsync(RequestAt(name, HttpMethod.Get, WebPageRelay.TicketPath + opened.Ticket, sent), TestTimeouts.HangToken().Token);
        Assert.Equal(HttpStatusCode.Redirect, swap.StatusCode);
        Assert.StartsWith(opened.Address + "/", swap.Headers.Location!.ToString());
        var set = swap.Headers.GetValues("Set-Cookie").ToArray();
        var page = new Shown(opened.Id!, name, set[0].Split(';')[0], set[1..], swap.Headers.Contains("Clear-Site-Data"));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(page.Name, page.Cookie));
        return page;
    }

    private async Task<HttpStatusCode> AskAsync(string name, string cookie, params (string Name, string Value)[] headers)
    {
        using var response = await _http.SendAsync(RequestAt(name, HttpMethod.Get, "/", cookie, headers), TestTimeouts.HangToken().Token);
        return response.StatusCode;
    }

    [Fact]
    public async Task FourPages_AreOpenAtOnce_EachAtItsAddressWithItsCookie()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        var pages = new List<Shown>();
        foreach (var host in (string[])["ssh:a", "ssh:b", "ssh:c", "ssh:d"]) pages.Add(await ShowAsync(session, host));
        Assert.Equal(s_names, pages.Select(p => p.Name));
        Assert.Equal(4, pages.Select(p => p.Cookie.Split('=')[0]).Distinct().Count());
        // As a browser does it: all four cookies go to every port.
        var all = string.Join("; ", pages.Select(p => p.Cookie));
        foreach (var page in pages) Assert.Equal(HttpStatusCode.OK, await AskAsync(page.Name, all));
        // A cookie's value counts at its own address only, also under the other one's name.
        var stolen = pages[1].Cookie.Split('=')[0] + "=" + pages[0].Cookie.Split('=')[1];
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(pages[1].Name, stolen));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(pages[1].Name, pages[0].Cookie));
        Assert.DoesNotContain(_seen, s => s.Headers.ContainsKey("Cookie"));

        _pages.Close(_id, pages[0].Id);
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(pages[0].Name, all));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(pages[1].Name, all));
    }

    [Fact]
    public async Task ATicket_WorksAtItsOwnAddressOnly()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        await ShowAsync(session, "ssh:a");
        var opened = Open(session, host: "ssh:b");
        Assert.Equal("https://" + s_names[1], opened.Address);
        foreach (var name in (string[])[s_names[0], s_names[2]])
        {
            using var wrong = await _http.SendAsync(RequestAt(name, HttpMethod.Get, WebPageRelay.TicketPath + opened.Ticket, null), TestTimeouts.HangToken().Token);
            Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        }
        using var right = await _http.SendAsync(RequestAt(s_names[1], HttpMethod.Get, WebPageRelay.TicketPath + opened.Ticket, null), TestTimeouts.HangToken().Token);
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
    }

    [Fact]
    public async Task OnePage_CannotAskTheOther()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        var a = await ShowAsync(session, "ssh:a");
        var b = await ShowAsync(session, "ssh:b");
        var both = a.Cookie + "; " + b.Cookie;
        var before = _seen.Count;
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(b.Name, both, ("Origin", "https://" + a.Name)));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(b.Name, both, ("Sec-Fetch-Site", "same-site"), ("Sec-Fetch-Mode", "navigate"), ("Sec-Fetch-Dest", "iframe")));
        Assert.Equal(before, _seen.Count);
        // The address of the page itself is told as localhost; another page's stays what it is.
        Assert.Equal(HttpStatusCode.OK, await AskAsync(b.Name, both, ("Referer", "https://" + b.Name + "/x")));
        Assert.Equal($"http://localhost:{_devPort}/x", _seen.Last().Headers["Referer"]);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(b.Name, both, ("Referer", "https://" + a.Name + "/x")));
        Assert.Equal($"https://{a.Name}/x", _seen.Last().Headers["Referer"]);
    }

    [Theory]
    [InlineData(End.SignOut)]
    [InlineData(End.Removed)]
    [InlineData(End.NoFullTerminal)]
    public async Task EndingTheAccess_ClosesEveryPageOfThePhone(End end)
    {
        await ServeFourAsync();
        var (session, token) = SignIn();
        var pages = new[] { await ShowAsync(session, "ssh:a"), await ShowAsync(session, "ssh:b"), await ShowAsync(session, "ssh:c") };
        var waiting = Open(session, host: "ssh:d");
        EndIt(end, session, token, null);
        Assert.Empty(_pages.Of(_id));
        Assert.Null(_pages.Redeem(waiting.Address!, waiting.Ticket!));
        foreach (var page in pages) Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(page.Name, page.Cookie));
    }

    [Fact]
    public async Task AServer_GetsItsAddressBack_AndAFifthTheOneUnusedLongest()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        var pages = new List<Shown>();
        foreach (var host in (string[])["ssh:a", "ssh:b", "ssh:c", "ssh:d"])
        {
            pages.Add(await ShowAsync(session, host));
            Assert.True(pages[^1].Cleared);   // nothing was known of the address
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        // Closed ones first, the one closed longest ago before the others.
        _pages.Close(_id, pages[2].Id);
        _time.Advance(TimeSpan.FromMinutes(1));
        _pages.Close(_id, pages[1].Id);
        Assert.Equal(pages[2].Id, _pages.Open(session, "ssh:e", _devPort, "/").InTheWay?.PageId);
        var again = await ShowAsync(session, "ssh:c");
        Assert.Equal((pages[2].Name, false), (again.Name, again.Cleared));
        Assert.Equal(pages[1].Id, _pages.Open(session, "ssh:e", _devPort, "/").InTheWay?.PageId);
        await ShowAsync(session, "ssh:b");
        // All open: the one unused longest, and nothing closes before the phone named it.
        Assert.Equal(HttpStatusCode.OK, await AskAsync(pages[0].Name, pages[0].Cookie));
        Assert.Equal(pages[3].Id, _pages.Open(session, "ssh:e", _devPort, "/").InTheWay?.PageId);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(pages[3].Name, pages[3].Cookie));
        var fifth = await ShowAsync(session, "ssh:e");
        Assert.True(fifth.Cleared);
        Assert.Equal(4, _pages.Of(_id).Length);
    }

    [Fact]
    public async Task AnAddressThatIsNotShared_GetsNoPage_UntilItIs()
    {
        await _relay.DisposeAsync();
        await ServeAsync(s_names);
        var shared = new HashSet<string> { "https://" + s_names[0], "https://" + s_names[2] };
        _pages.IsShared = shared.Contains;
        var (session, _) = SignIn();
        Assert.Equal("https://" + s_names[0], _pages.Open(session, "ssh:other", _devPort, "/").Address);
        Assert.Equal("https://" + s_names[2], _pages.Open(session, "ssh:other", 3000, "/").Address);
        shared.Add("https://" + s_names[1]);
        Assert.Equal("https://" + s_names[1], _pages.Open(session, "ssh:other", 3001, "/").Address);
        shared.Clear();
        Assert.Equal("closed", _pages.Open(session, "ssh:other", 3002, "/").Error);
    }

    [Fact]
    public async Task WhichAddressAServerHad_IsKnownAfterARestart_AndGoesWithThePhone()
    {
        using var dir = TestTempDir.Create("pageplaces");
        var path = Path.Combine(dir.Path, PagePlaces.FileName);
        await ServeFourAsync(new PagePlaces(path));
        var (session, _) = SignIn();
        var a = await ShowAsync(session, "ssh:a");
        var b = await ShowAsync(session, "ssh:b");
        await ServeFourAsync(new PagePlaces(path));
        // An earlier version may have shown another page at the first address since, so that one is cleared.
        var first = await ShowAsync(session, "ssh:a");
        Assert.Equal((a.Name, true), (first.Name, first.Cleared));
        first = await ShowAsync(session, "ssh:a");
        Assert.Equal((a.Name, false), (first.Name, first.Cleared));
        var again = await ShowAsync(session, "ssh:b");
        Assert.Equal((b.Name, false), (again.Name, again.Cleared));
        Assert.Equal(s_names[2], (await ShowAsync(session, "ssh:c")).Name);
        _auth.Revoke(_id);
        Assert.Equal("[]", File.ReadAllText(path));
        File.WriteAllText(path, "[{\"Port\":1},null");
        Assert.Null(new PagePlaces(path).At(_id, "https://" + s_names[0]));
        File.WriteAllText(path, "[{\"Port\":1},null]");
        Assert.Null(new PagePlaces(path).At(_id, "https://" + s_names[0]));
    }

    [Fact]
    public async Task ManyPhones_HaveSixteenPagesTogether()
    {
        await ServeFourAsync();
        var keys = new List<TestDevice>();
        try
        {
            OpenedPage last = default;
            for (var i = 0; i < WebPages.MaxPages / 4 + 1; i++)
            {
                var key = new TestDevice();
                keys.Add(key);
                var id = "d_" + new string((char)('b' + i), 26);
                var now = _time.GetUtcNow().UtcDateTime;
                _store.AddWebDevice(new WebDevice(id, "Phone", key.Key.Canonical, key.Key.Fingerprint, ["observe", "terminal"], now, now, null, null));
                var nonce = _auth.Sessions.Challenge(id).Value!;
                var session = _auth.Sessions.SignIn(id, nonce, key.Sign(nonce, AppOrigin), AppOrigin).Session!;
                for (var p = 0; p < 4 && last.Error is null; p++) last = _pages.Open(session, "ssh:" + p, _devPort, "/");
                Assert.Equal(i < WebPages.MaxPages / 4 ? null : "full", last.Error);
            }
        }
        finally { keys.ForEach(k => k.Dispose()); }
    }

    /// <summary>Cookies ignore ports: what one page has comes along with every request of the other.</summary>
    [Fact]
    public async Task CookiesOfOnePage_ReachNoOtherPagesServer_WhileBothAreOpen()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        var a = await ShowAsync(session, "ssh:a");
        var b = await ShowAsync(session, "ssh:b");
        async Task<string?> Told(Shown page, string sent)
        {
            await AskAsync(page.Name, $"{a.Cookie}; {b.Cookie}; {sent}");
            return _seen.Last().Headers.GetValueOrDefault("Cookie");
        }
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", "sid=a; Path=/");
            return Task.CompletedTask;
        };
        Assert.Null(await Told(a, ""));
        _answer = _ => Task.CompletedTask;
        Assert.Null(await Told(b, "sid=a"));
        Assert.Equal("sid=a", await Told(a, "sid=a"));
        // A script's cookie is whose request it came with first.
        Assert.Equal("cart=1", await Told(a, "cart=1"));
        Assert.Null(await Told(b, "cart=1"));
        Assert.Equal("view=2", await Told(b, "cart=1; view=2"));

        // The server of B sets the same name: a browser keeps the last, which is B's now.
        _answer = c =>
        {
            c.Response.Headers.Append("Set-Cookie", "sid=b; Path=/");
            return Task.CompletedTask;
        };
        await Told(b, "sid=a");
        _answer = _ => Task.CompletedTask;
        Assert.Equal("sid=b", await Told(b, "sid=b"));
        Assert.Null(await Told(a, "sid=b"));

        // C opens beside them, and gets none of these; the names are not lost to it for good.
        var c = await ShowAsync(session, "ssh:c", "sid=b; cart=1; view=2");
        Assert.Empty(c.Set);
        Assert.Null(await Told(c, "sid=b; cart=1; view=2"));
    }

    [Fact]
    public async Task CookiesOfAPageWhoseAddressWasTaken_ReachNoPageBeside()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        void Sets(string? cookie) => _answer = c =>
        {
            if (cookie is not null) c.Response.Headers.Append("Set-Cookie", cookie);
            return Task.CompletedTask;
        };
        async Task<string?> Told(Shown page, string sent)
        {
            await AskAsync(page.Name, $"{page.Cookie}; {sent}");
            return _seen.Last().Headers.GetValueOrDefault("Cookie");
        }
        // C, then A, set the same name, so the browser has A's; and A's script has one of its own.
        var a = await ShowAsync(session, "ssh:a");
        var c = await ShowAsync(session, "ssh:c");
        Sets("sid=c; Path=/");
        await Told(c, "");
        Sets("sid=a; Path=/");
        await Told(a, "sid=c");
        Sets(null);
        Assert.Equal("sid=a; cart=1", await Told(a, "sid=a; cart=1"));
        await ShowAsync(session, "ssh:e");
        await ShowAsync(session, "ssh:f");
        _time.Advance(TimeSpan.FromMinutes(1));
        await Told(c, "sid=a; cart=1");

        // Another server's page takes A's address. C has the name too, so it is not expired.
        var d = await ShowAsync(session, "ssh:d", "sid=a; cart=1");
        Assert.Equal(a.Name, d.Name);
        Assert.DoesNotContain(d.Set, s => s.StartsWith("sid=", StringComparison.Ordinal));
        Assert.Null(await Told(c, "sid=a; cart=1"));
        // D was asked for without it once, as with a SameSite=Strict one: it is still not D's.
        Assert.Null(await Told(d, "sid=a"));
        // C's own still reach it, and the very same value too once its server sets it.
        Assert.Equal("sid=c", await Told(c, "sid=c; cart=1"));
        Sets("sid=a; Path=/");
        await Told(c, "sid=c");
        Sets(null);
        Assert.Equal("sid=a", await Told(c, "sid=a"));
    }

    [Fact]
    public void WhatWasNotExpiredForAPageBeside_StaysFromTheNextPageToo_AndTheRestIsFree()
    {
        var (gone, beside, next) = (new PageCookies(default), new PageCookies(default), new PageCookies(default));
        Assert.True(gone.Sets("sid=a; Path=/", "/", default));
        Assert.True(gone.Sets("only=a; Path=/", "/", default));
        Assert.True(beside.Sets("sid=b; Path=/", "/", default));
        next.KeepFrom(gone, [beside]);
        beside.KeepFrom(gone);
        Assert.Equal("only=a", next.Own("sid=a; only=a", "/"));
        Assert.Null(beside.Own("sid=a; only=a", "/"));
    }

    [Fact]
    public void WhatAPageBesideHasToo_IsNotExpiredWithThisOne()
    {
        var a = new PageCookies(default);
        var b = new PageCookies(default);
        Assert.True(a.Sets("sid=a; Path=/", "/", default));
        Assert.True(a.Sets("only=a; Path=/", "/", default));
        Assert.True(b.Sets("sid=b; Path=/", "/", default));
        Assert.Equal(["only=; Path=/; Max-Age=0; Secure"], a.Expiries("box", b));
    }

    [Fact]
    public async Task OnePagesConnections_LeaveTheOthersTheirs()
    {
        await ServeFourAsync();
        var (session, _) = SignIn();
        var a = await ShowAsync(session, "ssh:a");
        var b = await ShowAsync(session, "ssh:b");
        var release = new TaskCompletionSource();
        _answer = async c =>
        {
            await c.Response.Body.FlushAsync();
            await release.Task.WaitAsync(c.RequestAborted);
        };
        var held = await Task.WhenAll(Enumerable.Range(0, WebPageRelay.MaxConnections).Select(_ =>
            _http.SendAsync(RequestAt(a.Name, HttpMethod.Get, "/", a.Cookie), HttpCompletionOption.ResponseHeadersRead, TestTimeouts.HangToken().Token)));
        Assert.All(held, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await AskAsync(a.Name, a.Cookie));
        _answer = c => c.Response.WriteAsync("x");
        Assert.Equal(HttpStatusCode.OK, await AskAsync(b.Name, b.Cookie));
        release.SetResult();
        foreach (var r in held)
        {
            await r.Content.ReadAsByteArrayAsync();
            r.Dispose();
        }
    }

    /// <summary>It would stay at this address and answer for the next dev server.</summary>
    [Fact]
    public async Task AServiceWorker_IsNotInstalled()
    {
        var cookie = await OpenPage();
        using var response = await Get("/sw.js", cookie, ("Service-Worker", "script"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_seen);
    }

    [Theory]
    [InlineData("__Host-bt_session=x")]
    [InlineData("=__Host-bt_session=x")]
    [InlineData(" = __HOST-bt_session=x")]
    [InlineData("=" + WebPages.CookieName + "_8445=x")]
    public void OurCookies_AreKnown_AlsoAsTheValueOfOneWithoutAName(string cookie) => Assert.True(WebPageRelay.IsOurs(cookie));

    [Theory]
    [InlineData("theirs=__Host-bt_session=x")]
    [InlineData("=x")]
    [InlineData("")]
    public void AnotherCookie_IsNotOurs(string cookie) => Assert.False(WebPageRelay.IsOurs(cookie));

    [Fact]
    public async Task AStreamOfEvents_IsOpenBeforeItsFirstEvent()
    {
        var release = new TaskCompletionSource();
        _answer = async c =>
        {
            c.Response.ContentType = "text/event-stream";
            await c.Response.Body.FlushAsync();
            await release.Task.WaitAsync(c.RequestAborted);
            await c.Response.WriteAsync("data: 1\n\n");
        };
        var cookie = await OpenPage();
        using var response = await Get("/events", cookie);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        release.SetResult();
        Assert.Equal("data: 1\n\n", await response.Content.ReadAsStringAsync(TestTimeouts.HangToken().Token));
    }

    [Fact]
    public async Task OneConnectionTooMany_IsToldSo()
    {
        var release = new TaskCompletionSource();
        _answer = async c =>
        {
            await c.Response.Body.FlushAsync();
            await release.Task.WaitAsync(c.RequestAborted);
        };
        var cookie = await OpenPage();
        var held = await Task.WhenAll(Enumerable.Range(0, WebPageRelay.MaxConnections).Select(_ => Get("/", cookie)));
        Assert.All(held, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        using var refused = await Get("/", cookie);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        release.SetResult();
        foreach (var r in held)
        {
            await r.Content.ReadAsByteArrayAsync();
            r.Dispose();
        }
    }

    // --- WebSockets ---------------------------------------------------------------------------------------------------------------

    private async Task<ClientWebSocket> Connect(string cookie, string? origin = Origin)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Host", Name);
        socket.Options.SetRequestHeader("Cookie", cookie);
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        socket.Options.AddSubProtocol("vite-hmr");
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{_relay.Port}/hmr?token=1"), TestTimeouts.HangToken().Token);
        return socket;
    }

    private void Echo() => _answer = async c =>
    {
        using var socket = await c.WebSockets.AcceptWebSocketAsync("vite-hmr");
        var buffer = new byte[1024];
        while (true)
        {
            var got = await socket.ReceiveAsync(buffer.AsMemory(), c.RequestAborted);
            if (got.MessageType == WebSocketMessageType.Close) break;
            await socket.SendAsync(buffer.AsMemory(0, got.Count), got.MessageType, got.EndOfMessage, c.RequestAborted);
        }
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", c.RequestAborted);
    };

    [Fact]
    public async Task WebSocket_CarriesMessagesBothWays_WithoutOurCookies_AndItsClose()
    {
        Echo();
        using var socket = await Connect("id=7; " + await OpenPage());
        Assert.Equal("vite-hmr", socket.SubProtocol);
        var ct = TestTimeouts.HangToken().Token;
        await socket.SendAsync("update"u8.ToArray(), WebSocketMessageType.Text, true, ct);
        var buffer = new byte[64];
        var got = await socket.ReceiveAsync(buffer, ct);
        Assert.Equal((WebSocketMessageType.Text, true, "update"), (got.MessageType, got.EndOfMessage, Encoding.UTF8.GetString(buffer, 0, got.Count)));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        Assert.Equal("bye", socket.CloseStatusDescription);
        var seen = Assert.Single(_seen);
        Assert.Equal(("/hmr?token=1", "id=7"), (seen.Target, seen.Headers["Cookie"]));
        Assert.Equal(($"localhost:{_devPort}", $"http://localhost:{_devPort}"), (seen.Headers["Host"], seen.Headers["Origin"]));
    }

    [Theory]
    [InlineData(AppOrigin)]
    [InlineData(null)]
    public async Task WebSocket_OfAnotherPage_IsRefused(string? origin)
    {
        Echo();
        var cookie = await OpenPage();
        await Assert.ThrowsAsync<WebSocketException>(() => Connect(cookie, origin));
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task WebSocket_IsCut_WhenAnotherPageOpens()
    {
        Echo();
        using var socket = await Connect(await OpenPage());
        Assert.Null(Open(SignIn().Session, port: 1).Error);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ReceiveAsync(new byte[8], TestTimeouts.HangToken().Token));
    }

    [Fact]
    public async Task WebSocket_IsCutWithThePage_AndDoesNotKeepItOpen()
    {
        Echo();
        using var socket = await Connect(await OpenPage());
        _time.Advance(WebPages.IdleFor);
        _auth.Sweep();
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ReceiveAsync(new byte[8], TestTimeouts.HangToken().Token));
    }
}
