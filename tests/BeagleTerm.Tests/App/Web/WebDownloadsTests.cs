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
/// A file saved on a paired device, over a real loopback socket: any size, one slice in memory, the token's limits, and a
/// broken connection (never a short file) for every way it can fail.
/// </summary>
public sealed class WebDownloadsTests : IAsyncLifetime
{
    private const string Name = "mybox.tail1234.ts.net:8443";
    private const string Origin = "https://" + Name;
    private const int Slice = 256 * 1024;

    private readonly TestTempDir _dir = TestTempDir.Create("web-downloads");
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
    private string _version = "v1";
    private string _name = "a.bin";
    private Func<long, Task<HostFileSlice?>>? _answer;
    private long _readTo;

    public async Task InitializeAsync()
    {
        var root = _dir.File("wwwroot");
        Directory.CreateDirectory(root);
        AddDevice(_id, _device, ["observe", "files"]);
        AddDevice(_otherId, _other, ["observe", "files"]);
        _auth = new WebAuth(_store, new FakeApprover { Fixed = "denied" }, _time);
        _ = new WebDownloads(_auth, async (target, ct) =>
        {
            _asked.Add(target);
            return new OpenHostFile(_name, await HostFileStream.OpenAsync(ReadAsync, Slice, ct));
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
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((offset + i) % 251);
        Interlocked.Exchange(ref _readTo, offset + bytes.Length);
        return new HostFileSlice { Content = bytes, TotalSize = _length, Version = _version, Identity = "file-1" };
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

    private async Task<(string Id, string Token)> Begin(string cookie)
    {
        var (status, body) = await Post(WebDownloads.BeginPath, new { path = "a.bin" }, cookie);
        Assert.Equal(HttpStatusCode.OK, status);
        return (body.GetProperty("id").GetString()!, body.GetProperty("token").GetString()!);
    }

    private Task<HttpResponseMessage> Start(string token, string? cookie, string? origin = "null", Action<HttpRequestMessage>? change = null)
    {
        var request = Request(HttpMethod.Post, WebDownloads.StartPath, cookie, origin);
        request.Content = new StringContent("token=" + token, Encoding.ASCII, "application/x-www-form-urlencoded");
        change?.Invoke(request);
        return _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestTimeouts.HangToken().Token);
    }

    private async Task<(string State, string? Error)> Status(string id, string cookie)
    {
        var (status, body) = await Post(WebDownloads.StatusPath, new { id }, cookie);
        return status == HttpStatusCode.OK ? (body.GetProperty("state").GetString()!, body.GetProperty("error").GetString()) : ("none", null);
    }

    private static async Task<byte[]> ReadAll(HttpResponseMessage response) =>
        await response.Content.ReadAsByteArrayAsync(TestTimeouts.HangToken().Token);

    private async Task Ends(string id, string cookie, string state, string? error = null)
    {
        (string State, string? Error) now;
        using var hang = TestTimeouts.HangToken();
        while ((now = await Status(id, cookie)).State == "sending") await Task.Delay(10, hang.Token);
        Assert.Equal((state, error), now);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Slice)]
    [InlineData(3 * Slice + 17)]
    public async Task TheBrowserGetsEveryByte_AsAnAttachment(int length)
    {
        (_length, _name) = (length, "Größe \"1\".bin");
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        using var response = await Start(token, cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(length, response.Content.Headers.ContentLength);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.StartsWith("Größe", disposition.FileNameStar);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        var bytes = await ReadAll(response);
        Assert.Equal(Enumerable.Range(0, length).Select(i => (byte)(i % 251)), bytes);
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ThePathAndItsTerminal_AreResolvedOnce_WhenAsked()
    {
        var cookie = SignIn();
        var (_, body) = await Post(WebDownloads.BeginPath, new { path = "out/a.bin", processId = "p1", sessionManagerId = "sm1" }, cookie);
        using var response = await Start(body.GetProperty("token").GetString()!, cookie);
        await ReadAll(response);
        Assert.Equal([new DownloadTarget("out/a.bin", "p1", "sm1")], _asked);
    }

    /// <summary>10 TB: the length is told in full, and a browser that takes nothing more stops the reading.</summary>
    [Fact]
    public async Task AVeryLargeFile_IsReadOnlyAsFastAsItIsTaken_AndEndsWithTheConnection()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        var response = await Start(token, cookie);
        Assert.Equal(10L << 40, response.Content.Headers.ContentLength);
        var stream = await response.Content.ReadAsStreamAsync();
        await stream.ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        // What the sockets hold is all that is ever ahead of the receiver.
        Assert.InRange(Interlocked.Read(ref _readTo), Slice, 256L << 20);

        response.Dispose();
        await Ends(id, cookie, "failed", "disconnected");
    }

    [Fact]
    public async Task AToken_WorksOnce()
    {
        var cookie = SignIn();
        var (_, token) = await Begin(cookie);
        using (var first = await Start(token, cookie)) await ReadAll(first);
        using var again = await Start(token, cookie);
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode);
    }

    [Fact]
    public async Task AToken_IsGoneAfterAMinute()
    {
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        _time.Advance(WebDownloads.TokenLifetime);
        using var late = await Start(token, cookie);
        Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
        Assert.Equal(("expired", "expired"), await Status(id, cookie));
    }

    [Fact]
    public async Task AToken_IsItsDevicesAndItsSessionsOnly()
    {
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        using (var other = await Start(token, SignIn(_otherId))) Assert.Equal(HttpStatusCode.Gone, other.StatusCode);
        using (var session = await Start(token, SignIn())) Assert.Equal(HttpStatusCode.Gone, session.StatusCode);
        using (var none = await Start(token, null)) Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("none", (await Status(id, SignIn(_otherId))).State);
        using var mine = await Start(token, cookie);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    [Fact]
    public async Task OnlyThisHostsPage_MayStartOne()
    {
        var cookie = SignIn();
        var (_, token) = await Begin(cookie);
        using (var foreign = await Start(token, cookie, "https://evil.example")) Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        foreach (var site in new[] { "cross-site", "same-site", "none" })
            using (var r = await Start(token, cookie, change: q => q.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site)))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        // Asking for a file needs the exact Origin, as every other /api call does.
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(WebDownloads.BeginPath, new { path = "a" }, cookie, "null")).Status);
        using var mine = await Start(token, cookie, Origin, q => q.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    [Fact]
    public async Task ARetryOrAResume_IsRefused_NeverAnsweredWithPart()
    {
        var cookie = SignIn();
        var (_, token) = await Begin(cookie);
        using (var get = await _http.SendAsync(Request(HttpMethod.Get, WebDownloads.StartPath, cookie, null)))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        using var part = await Start(token, cookie, change: q => q.Headers.TryAddWithoutValidation("Range", "bytes=10-"));
        Assert.Equal(HttpStatusCode.BadRequest, part.StatusCode);
    }

    [Fact]
    public async Task WithoutTheFilesPermission_NothingIsRead()
    {
        _store.SetWebDeviceScopes(_id, ["observe", "respond", "terminal"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(WebDownloads.BeginPath, new { path = "a.bin" }, SignIn())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(WebDownloads.BeginPath, new { path = "a.bin" }, null)).Status);
        Assert.Empty(_asked);
    }

    public static TheoryData<string> WaysToLoseAccess => ["revoked", "scope", "signed-out", "sweep"];

    [Theory]
    [MemberData(nameof(WaysToLoseAccess))]
    public async Task LosingAccess_EndsADownloadThatIsSending_AndATokenNotYetUsed(string how)
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (sending, token) = await Begin(cookie);
        var (_, unused) = await Begin(cookie);
        using var response = await Start(token, cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        switch (how)
        {
            case "revoked": _auth.Revoke(_id); break;
            case "scope": Assert.True(_auth.SetScope(_id, DeviceGate.Files, false)); break;
            case "signed-out": Assert.Equal(HttpStatusCode.NoContent, (await Post("/api/session/end", new { }, cookie)).Status); break;
            // Written by the window while this host could not be told.
            default: _store.SetWebDeviceScopes(_id, ["observe"]); _auth.Sweep(); break;
        }
        await Assert.ThrowsAnyAsync<Exception>(async () => await response.Content.CopyToAsync(Stream.Null, TestTimeouts.HangToken().Token));
        Assert.Equal("cancelled", _auth.Downloads!.StatusOf(_id, sending)!.State);
        Assert.Empty(_auth.Downloads.Devices());
        _store.SetWebDeviceScopes(_id, ["observe", "files"]);
        if (how == "revoked") return;
        using var late = await Start(unused, how == "signed-out" ? SignIn() : cookie);
        Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
    }

    [Fact]
    public async Task ADownload_OutlivesTheTwelveHourSignIn()
    {
        _length = 2 * Slice;
        var gate = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        var secondAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = offset =>
        {
            if (offset != Slice) return Task.FromResult<HostFileSlice?>(null);
            secondAsked.TrySetResult();
            return gate.Task;
        };
        using var response = await Start(token, cookie);
        // The clock may jump only while the server waits for its host: a piece the browser has not taken by then has waited
        // longer than ReceiverPatience, and rightly ends the download.
        var body = await response.Content.ReadAsStreamAsync();
        await body.ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        await secondAsked.Task.WaitAsync(TestTimeouts.Hang);
        _time.Advance(DeviceSessions.SessionLifetime + TimeSpan.FromMinutes(1));
        _auth.Sweep();
        gate.SetResult(null);
        await body.ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        Assert.Equal(0, await body.ReadAsync(new byte[1], TestTimeouts.HangToken().Token));
        await Ends(id, SignIn(), "sent");
    }

    [Fact]
    public async Task ALogThatGrows_IsSentAtTheLengthItWasOffered_AndThePageIsTold()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        _answer = offset => { if (offset > 0) (_length, _version) = (_length + 10, _version + "+"); return Task.FromResult<HostFileSlice?>(null); };
        using var response = await Start(token, cookie);
        Assert.Equal(3 * Slice, (await ReadAll(response)).Length);
        await Ends(id, cookie, "sent");
        var (_, body) = await Post(WebDownloads.StatusPath, new { id }, cookie);
        Assert.Equal(JsonValueKind.String, body.GetProperty("asOf").ValueKind);
    }

    [Fact]
    public async Task AFileThatChanged_BreaksTheConnection()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        _answer = offset => { if (offset > 0) _version = "v2"; return Task.FromResult<HostFileSlice?>(null); };
        using var response = await Start(token, cookie);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAll(response));
        await Ends(id, cookie, "failed", "changed");
    }

    [Fact]
    public async Task AHostThatIsLost_BreaksTheConnection()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        _answer = offset => offset > 0 ? Task.FromException<HostFileSlice?>(new IOException("gone")) : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(token, cookie);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAll(response));
        await Ends(id, cookie, "failed", "disconnected");
    }

    [Fact]
    public async Task SigningOutWhileTheHostOpensTheFile_GivesNoToken()
    {
        var open = new TaskCompletionSource<HostFileSlice?>();
        var reached = new TaskCompletionSource();
        _answer = _ => { reached.TrySetResult(); return open.Task; };
        var cookie = SignIn();
        var beginning = Post(WebDownloads.BeginPath, new { path = "a" }, cookie);
        await reached.Task.WaitAsync(TestTimeouts.Hang);
        await Post("/api/session/end", new { }, cookie);
        open.SetResult(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await beginning.WaitAsync(TestTimeouts.Hang)).Status);
        Assert.Empty(_auth.Downloads!.Devices());
    }

    [Fact]
    public async Task Cancel_EndsIt_WhileTheHostIsStillBeingRead()
    {
        _length = 3 * Slice;
        var never = new TaskCompletionSource<HostFileSlice?>();
        var cookie = SignIn();
        var (id, token) = await Begin(cookie);
        _answer = offset => offset > 0 ? never.Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(token, cookie);
        await Post(WebDownloads.CancelPath, new { id }, SignIn(_otherId));
        Assert.Equal("sending", (await Status(id, cookie)).State);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(WebDownloads.CancelPath, new { id }, cookie)).Status);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAll(response));
        await Ends(id, cookie, "cancelled");
    }

    [Fact]
    public async Task ARefusalByTheHost_IsToldToThePage()
    {
        _answer = _ => Task.FromResult<HostFileSlice?>(HostFileSlice.Failed("Not a regular file"));
        var (status, body) = await Post(WebDownloads.BeginPath, new { path = "/dev/zero" }, SignIn());
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(("refused", "Not a regular file"), (body.GetProperty("error").GetString(), body.GetProperty("message").GetString()));
        Assert.Empty(_auth.Downloads!.Devices());
    }

    [Fact]
    public async Task OneDevice_HasOnlySoManyAtOnce()
    {
        var cookie = SignIn();
        for (var i = 0; i < WebDownloads.MaxPerDevice; i++) await Begin(cookie);
        var (status, body) = await Post(WebDownloads.BeginPath, new { path = "a.bin" }, cookie);
        Assert.Equal((HttpStatusCode.TooManyRequests, "busy"), (status, body.GetProperty("error").GetString()));
        await Begin(SignIn(_otherId));
        _time.Advance(WebDownloads.TokenLifetime);
        await Begin(cookie);
    }
}
