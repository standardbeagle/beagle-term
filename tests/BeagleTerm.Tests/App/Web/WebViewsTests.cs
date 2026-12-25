using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A file a paired device looks at without saving it, over a real loopback socket: in parts and of any size, for that device only
/// and only while it may, and never as a page that could act as the app.
/// </summary>
public sealed class WebViewsTests : IAsyncLifetime
{
    private const string Name = "mybox.tail1234.ts.net:8443";
    private const string Origin = "https://" + Name;
    private const int Slice = 256 * 1024;

    private readonly TestTempDir _dir = TestTempDir.Create("web-views");
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly TestDevice _device = new(), _other = new();
    private readonly string _id = "d_" + new string('a', 26), _otherId = "d_" + new string('b', 26);
    private readonly List<DownloadTarget> _asked = [];
    private WebAuth _auth = null!;
    private WebHost _host = null!;

    // The pretend host's file.
    private long _length = 1000;
    private string? _version = "v1", _identity = "file-1";
    private string _name = "clip.mp4", _type = "video/mp4";
    /// <summary>Other content under the same length and name.</summary>
    private int _salt;
    private Func<long, Task<HostFileSlice?>>? _answer;
    private long _readTo;

    public async Task InitializeAsync()
    {
        var root = _dir.File("wwwroot");
        Directory.CreateDirectory(root);
        AddDevice(_id, _device, ["observe", "files"]);
        AddDevice(_otherId, _other, ["observe", "files"]);
        _auth = new WebAuth(_store, new FakeApprover { Fixed = "denied" }, _time);
        _ = new WebViews(_auth, async (target, ct) =>
        {
            _asked.Add(target);
            return await Open(ct);
            async Task<OpenHostFile> Open(CancellationToken token) =>
                new(_name, await HostFileStream.OpenAsync(ReadAsync, Slice, token), Open);
        });
        _host = new WebHost(new WebHostOptions(0, [Name], root), _auth);
        await _host.StartAsync(TestTimeouts.HangToken().Token);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _http.Dispose();
        _device.Dispose();
        _other.Dispose();
        _store.Dispose();
        _dir.Dispose();
    }

    private async Task<HostFileSlice> ReadAsync(long offset, long wanted, CancellationToken ct)
    {
        if (_answer is not null && await _answer(offset).WaitAsync(ct) is { } answer) return answer;
        var bytes = new byte[Math.Min(wanted, _length - offset)];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((offset + i + _salt) % 251);
        Interlocked.Exchange(ref _readTo, offset + bytes.Length);
        return new HostFileSlice { Content = bytes, TotalSize = _length, Version = _version, Identity = _identity, MimeType = _type };
    }

    private void AddDevice(string id, TestDevice device, string[] scopes)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        _store.AddWebDevice(new WebDevice(id, "Phone", device.Key.Canonical, device.Key.Fingerprint, scopes, now, now, null, null));
    }

    private string SignIn(string? id = null)
    {
        id ??= _id;
        var nonce = _auth.Sessions.Challenge(id).Value!;
        var signed = _auth.Sessions.SignIn(id, nonce, (id == _id ? _device : _other).Sign(nonce, Origin), Origin);
        return DeviceSessions.CookieName + "=" + signed.Value;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? cookie, string? origin)
    {
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{_host.Port}{path}");
        request.Headers.Host = Name;
        if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return request;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object body, string? cookie, string origin = Origin)
    {
        using var request = Request(HttpMethod.Post, path, cookie, origin);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, TestTimeouts.HangToken().Token);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }

    private async Task<(string Id, string Link)> Begin(string cookie)
    {
        var (status, body) = await Post(WebViews.BeginPath, new { path = "clip.mp4" }, cookie);
        Assert.Equal(HttpStatusCode.OK, status);
        return (body.GetProperty("id").GetString()!, body.GetProperty("link").GetString()!);
    }

    private Task<HttpResponseMessage> Get(string link, string? cookie, string? range = null, string? ifRange = null, string? site = null, string? origin = null)
    {
        var request = Request(HttpMethod.Get, WebViews.FilePath + link, cookie, origin);
        if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
        if (ifRange is not null) request.Headers.TryAddWithoutValidation("If-Range", ifRange);
        if (site is not null) request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
        return _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestTimeouts.HangToken().Token);
    }

    private static async Task<byte[]> Read(HttpResponseMessage response) =>
        await response.Content.ReadAsByteArrayAsync(TestTimeouts.HangToken().Token);

    /// <summary>The host breaks the connection. This side giving up at the hang bound is not that.</summary>
    private static async Task AssertBroken(HttpResponseMessage response)
    {
        // The one stream there is, also where a test has read from it: asking the content to copy itself again would throw by itself.
        var rest = await response.Content.ReadAsStreamAsync();
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => rest.CopyToAsync(Stream.Null, TestTimeouts.HangToken().Token));
        Assert.True(ex is IOException or HttpRequestException, $"The connection was not broken: {ex.GetType().Name}");
    }

    private static byte[] Bytes(long from, long to, int salt = 0) =>
        Enumerable.Range(0, (int)(to - from)).Select(i => (byte)((from + i + salt) % 251)).ToArray();

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var v) || response.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3 * Slice + 17)]
    public async Task TheWholeFile_IsSentAsWhatItIs(int length)
    {
        _length = length;
        var cookie = SignIn();
        var (status, begun) = await Post(WebViews.BeginPath, new { path = "out/clip.mp4", processId = "p1", sessionManagerId = "sm1" }, cookie);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("clip.mp4", length, "video/mp4"),
            (begun.GetProperty("name").GetString(), begun.GetProperty("size").GetInt32(), begun.GetProperty("type").GetString()));
        using var response = await Get(begun.GetProperty("link").GetString()!, cookie);
        Assert.Equal((HttpStatusCode.OK, "video/mp4", (long?)length), (response.StatusCode, Header(response, "Content-Type"), response.Content.Headers.ContentLength));
        Assert.Equal(Bytes(0, length), await Read(response));
        Assert.Equal([new DownloadTarget("out/clip.mp4", "p1", "sm1")], _asked);
    }

    /// <summary>What players ask: Safari two bytes first, then parts of its choosing; each may come again.</summary>
    [Theory]
    [InlineData("bytes=0-1", 0, 2)]
    [InlineData("bytes=300000-", 300000, 3 * Slice)]
    [InlineData("bytes=300000-300099", 300000, 300100)]
    [InlineData("bytes=300000-99999999", 300000, 3 * Slice)]
    [InlineData("bytes=-100", 3 * Slice - 100, 3 * Slice)]
    public async Task APart_IsSentAsThatPart(string range, int from, int end)
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        for (var i = 0; i < 2; i++)
        {
            using var response = await Get(link, cookie, range);
            Assert.Equal((HttpStatusCode.PartialContent, $"bytes {from}-{end - 1}/{_length}", "bytes"),
                (response.StatusCode, Header(response, "Content-Range"), Header(response, "Accept-Ranges")));
            Assert.Equal(Bytes(from, end), await Read(response));
        }
    }

    [Fact]
    public async Task ARangePastTheEnd_IsRefused_AndOneThatIsNoRangeGetsTheWholeFile()
    {
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using var past = await Get(link, cookie, "bytes=1000-");
        Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, "bytes */1000"), (past.StatusCode, Header(past, "Content-Range")));
        foreach (var range in new[] { "bytes=0-1,5-6", "lines=1-2" })
        {
            using var whole = await Get(link, cookie, range);
            Assert.Equal((HttpStatusCode.OK, 1000), (whole.StatusCode, (await Read(whole)).Length));
        }
    }

    /// <summary>A film of any size is not read ahead of the phone.</summary>
    [Fact]
    public async Task ABrowserThatTakesNothingMore_StopsTheReading()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using var response = await Get(link, cookie, $"bytes={5L << 40}-");
        Assert.Equal((5L << 40), response.Content.Headers.ContentLength);
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        Assert.InRange(Interlocked.Read(ref _readTo) - (5L << 40), Slice, 64L << 20);
    }

    [Fact]
    public async Task AFileThatChanged_IsAnotherVersion_NeverMixed()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        string first;
        using (var response = await Get(link, cookie, "bytes=0-1")) first = Header(response, "ETag")!;
        (_version, _salt, _length) = ("v2", 7, 2 * Slice + 5);
        // The rest of what the browser has does not exist any more.
        using var rest = await Get(link, cookie, "bytes=100-", first);
        Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
        Assert.Equal(Bytes(0, _length, 7), await Read(rest));
        var second = Header(rest, "ETag");
        Assert.NotEqual(first, second);
        using var part = await Get(link, cookie, "bytes=100-199", second);
        Assert.Equal((HttpStatusCode.PartialContent, $"bytes 100-199/{_length}"), (part.StatusCode, Header(part, "Content-Range")));
        Assert.Equal(Bytes(100, 200, 7), await Read(part));
    }

    /// <summary>A player that names no version does not get a part of the new file for its parts of the old one.</summary>
    [Fact]
    public async Task APartOfAFileThatChanged_IsTheWholeNewFile()
    {
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using (var first = await Get(link, cookie, "bytes=0-1")) await Read(first);
        (_version, _salt) = ("v2", 7);
        using var rest = await Get(link, cookie, "bytes=100-");
        Assert.Equal((HttpStatusCode.OK, null), (rest.StatusCode, Header(rest, "Content-Range")));
        Assert.Equal(Bytes(0, 1000, 7), await Read(rest));
    }

    [Fact]
    public async Task AFileThatChangesWhileItIsSent_BreaksTheConnection()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        _answer = offset =>
        {
            if (offset >= Slice) _version = "v2";
            return Task.FromResult<HostFileSlice?>(null);
        };
        using var response = await Get(link, cookie);
        await AssertBroken(response);
    }

    [Fact]
    public async Task AHostWithoutVersions_SendsTheWholeFileOnly()
    {
        (_version, _identity) = (null, null);
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using var response = await Get(link, cookie, "bytes=5-6");
        Assert.Equal((HttpStatusCode.OK, "none", null), (response.StatusCode, Header(response, "Accept-Ranges"), Header(response, "ETag")));
        Assert.Equal(Bytes(0, 1000), await Read(response));
    }

    [Theory]
    [InlineData("text/html", "text/html; charset=utf-8")]
    [InlineData("image/svg+xml", "image/svg+xml; charset=utf-8")]
    [InlineData("image/png", "image/png")]
    public async Task WhateverIsInTheFile_IsASandboxThatOnlyTheAppFrames(string type, string sent)
    {
        _type = type;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        foreach (var range in new[] { null, "bytes=0-9" })
        {
            using var response = await Get(link, cookie, range);
            Assert.Equal(sent, Header(response, "Content-Type"));
            var policy = Header(response, "Content-Security-Policy")!.Split(';', StringSplitOptions.TrimEntries);
            Assert.Equal("sandbox", policy[0]);
            Assert.Contains("default-src 'none'", policy);
            Assert.Contains("frame-ancestors 'self'", policy);
            Assert.DoesNotContain(policy, p => p.StartsWith("script-src", StringComparison.Ordinal) || p.Contains("allow-", StringComparison.Ordinal));
            Assert.Equal(("SAMEORIGIN", "nosniff"), (Header(response, "X-Frame-Options"), Header(response, "X-Content-Type-Options")));
            Assert.Contains("no-store", Header(response, "Cache-Control"));
            Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        }
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("text/javascript")]
    [InlineData("text/html, text/plain")]
    [InlineData("application/octet-stream")]
    public async Task WhatNoElementShows_IsNotOpened(string type)
    {
        _type = type;
        var (status, body) = await Post(WebViews.BeginPath, new { path = "a" }, SignIn());
        Assert.Equal((HttpStatusCode.Conflict, "unsupported"), (status, body.GetProperty("error").GetString()));
        Assert.Empty(_auth.Views!.Devices());
    }

    [Fact]
    public async Task ALink_IsItsDevicesOnly_AndDeadOnceItIsClosed()
    {
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        foreach (var (l, c, status) in new[]
                 {
                     (link, null, HttpStatusCode.Unauthorized), (link, SignIn(_otherId), HttpStatusCode.Gone),
                     (new string('a', 43), cookie, HttpStatusCode.Gone), ("x", cookie, HttpStatusCode.Gone), (link, SignIn(), HttpStatusCode.OK),
                 })
        {
            using var response = await Get(l, c);
            Assert.Equal(status, response.StatusCode);
        }
        await Post(WebViews.ClosePath, new { id }, SignIn(_otherId));
        using (var open = await Get(link, cookie)) Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(WebViews.ClosePath, new { id }, cookie)).Status);
        using var closed = await Get(link, cookie);
        Assert.Equal((HttpStatusCode.Gone, "DENY"), (closed.StatusCode, Header(closed, "X-Frame-Options")));
    }

    [Fact]
    public async Task OnlyThisHostsPage_MayAsk()
    {
        var cookie = SignIn();
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(WebViews.BeginPath, new { path = "a" }, cookie, "https://evil.example")).Status);
        var (_, link) = await Begin(cookie);
        foreach (var (site, origin) in new[] { ("cross-site", null), ("same-site", null), ("same-origin", "https://evil.example"), ("same-origin", "null") })
        {
            using var refused = await Get(link, cookie, site: site, origin: origin);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        using var ours = await Get(link, cookie, site: "same-origin");
        Assert.Equal(HttpStatusCode.OK, ours.StatusCode);
    }

    [Fact]
    public async Task WithoutTheFilesPermission_NothingIsRead()
    {
        _store.SetWebDeviceScopes(_id, ["observe", "respond", "terminal"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(WebViews.BeginPath, new { path = "a" }, SignIn())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(WebViews.BeginPath, new { path = "a" }, null)).Status);
        Assert.Empty(_asked);
    }

    public static TheoryData<string> WaysToLoseAccess => ["revoked", "scope", "signed-out", "signed-out-late", "sweep"];

    private async Task LoseAccess(string how, string cookie)
    {
        switch (how)
        {
            case "revoked": _auth.Revoke(_id); break;
            case "scope": Assert.True(_auth.SetScope(_id, DeviceGate.Files, false)); break;
            // Of a sign-in that had run out by then.
            case "signed-out-late": _time.Advance(DeviceSessions.SessionLifetime + TimeSpan.FromMinutes(1)); goto case "signed-out";
            case "signed-out": Assert.Equal(HttpStatusCode.NoContent, (await Post("/api/session/end", new { }, cookie)).Status); break;
            // Written by the window while this host could not be told.
            default: _store.SetWebDeviceScopes(_id, ["observe"]); _auth.Sweep(); break;
        }
    }

    [Theory]
    [MemberData(nameof(WaysToLoseAccess))]
    public async Task LosingAccess_StopsWhatIsBeingSent_AndEveryLink(string how)
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        var (_, unread) = await Begin(cookie);
        // Waits on its host, so that no clock moved here ends it.
        _answer = offset => offset > 0 ? new TaskCompletionSource<HostFileSlice?>().Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Get(link, cookie);
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        await LoseAccess(how, cookie);
        await AssertBroken(response);
        Assert.Empty(_auth.Views!.Devices());
        if (how == "revoked") return;
        _store.SetWebDeviceScopes(_id, ["observe", "files"]);
        _answer = null;
        cookie = SignIn();
        foreach (var l in new[] { link, unread })
        {
            using var late = await Get(l, cookie);
            Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
        }
    }

    [Fact]
    public async Task ClosingAFile_StopsWhatIsBeingSent()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => offset > 0 ? new TaskCompletionSource<HostFileSlice?>().Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Get(link, cookie);
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        await Post(WebViews.ClosePath, new { id }, cookie);
        await AssertBroken(response);
    }

    [Fact]
    public async Task APhoneThatTakesNothingForLong_IsLetGo()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using var response = await Get(link, cookie);
        using var hang = TestTimeouts.HangToken();
        // The clock moves once the host has stopped filling the socket, and by an hour at most: later the sign-in would end it.
        var (read, moves) = (-1L, 0);
        while (_auth.Views!.ConnectionsOf(_id) > 0)
        {
            await Task.Delay(50, hang.Token);
            var now = Interlocked.Read(ref _readTo);
            if (now == read)
            {
                Assert.True(++moves <= 30, "The connection was never let go.");
                _time.Advance(WebViews.ReceiverPatience);
            }
            read = now;
        }
        await AssertBroken(response);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("scope")]
    [InlineData("signed-out")]
    public async Task LosingAccessWhileTheHostOpensTheFile_GivesNoLink(string how)
    {
        var open = new TaskCompletionSource<HostFileSlice?>();
        var reached = new TaskCompletionSource();
        _answer = _ => { reached.TrySetResult(); return open.Task; };
        var cookie = SignIn();
        var beginning = Post(WebViews.BeginPath, new { path = "a" }, cookie);
        await reached.Task.WaitAsync(TestTimeouts.Hang);
        await LoseAccess(how, cookie);
        open.SetResult(null);
        var (status, body) = await beginning.WaitAsync(TestTimeouts.Hang);
        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.False(body.TryGetProperty("link", out _));
        Assert.Empty(_auth.Views!.Devices());
    }

    [Fact]
    public async Task OnlySoManyStayOpen_TheOneNobodyReadForLongestGoes()
    {
        var cookie = SignIn();
        var links = new List<string>();
        for (var i = 0; i < WebViews.MaxPerDevice; i++)
        {
            links.Add((await Begin(cookie)).Link);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        using (var read = await Get(links[0], cookie)) await Read(read);
        _time.Advance(TimeSpan.FromSeconds(1));
        links.Add((await Begin(cookie)).Link);
        var states = new List<HttpStatusCode>();
        foreach (var l in links)
        {
            using var response = await Get(l, cookie);
            states.Add(response.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Gone, states[1]);
        Assert.Equal(WebViews.MaxPerDevice, states.Count(s => s == HttpStatusCode.OK));
    }

    [Fact]
    public async Task MoreConnectionsThanAllowed_EndTheOneThatStoodStillLongest()
    {
        _length = 10L << 40;
        _answer = offset => offset <= 1 ? Task.FromResult<HostFileSlice?>(null) : new TaskCompletionSource<HostFileSlice?>().Task;
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i <= WebViews.MaxConnections; i++)
        {
            responses.Add(await Get(link, cookie, "bytes=1-"));
            Assert.Equal(HttpStatusCode.PartialContent, responses[i].StatusCode);
            await (await responses[i].Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        await AssertBroken(responses[0]);
        Assert.Equal(WebViews.MaxConnections, _auth.Views!.ConnectionsOf(_id));
        foreach (var r in responses) r.Dispose();
    }

    [Fact]
    public async Task AFileNobodyReadsForLong_IsClosed()
    {
        var cookie = SignIn();
        await Begin(cookie);
        _time.Advance(WebViews.IdleFor - TimeSpan.FromMinutes(1));
        _auth.Sweep();
        Assert.Single(_auth.Views!.Devices());
        _time.Advance(TimeSpan.FromMinutes(1));
        _auth.Sweep();
        Assert.Empty(_auth.Views.Devices());
    }

    [Fact]
    public async Task ARefusalByTheHost_IsToldToThePage()
    {
        _answer = _ => Task.FromResult<HostFileSlice?>(HostFileSlice.Failed("Not a regular file"));
        var (status, body) = await Post(WebViews.BeginPath, new { path = "/dev/zero" }, SignIn());
        Assert.Equal((HttpStatusCode.Conflict, "refused", "Not a regular file"),
            (status, body.GetProperty("error").GetString(), body.GetProperty("message").GetString()));
        Assert.Empty(_auth.Views!.Devices());
    }
}
