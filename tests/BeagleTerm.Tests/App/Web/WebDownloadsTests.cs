using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.App.Transfers;
using BeagleTerm.PowerShell;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A file saved on a paired device, over a real loopback socket: any size, one slice in memory, the link's limits, and a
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
    private string? _version = "v1", _identity = "file-1";
    private string _name = "a.bin";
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
        _ = new WebDownloads(_auth, async (target, ct) =>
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
        return new HostFileSlice { Content = bytes, TotalSize = _length, Version = _version, Identity = _identity };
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
        var (status, body) = await Post(WebDownloads.BeginPath, new { path = "a.bin" }, cookie);
        Assert.Equal(HttpStatusCode.OK, status);
        return (body.GetProperty("id").GetString()!, body.GetProperty("link").GetString()!);
    }

    private Task<HttpResponseMessage> Start(string link, string? cookie, string? origin = null, Action<HttpRequestMessage>? change = null)
    {
        var request = Request(HttpMethod.Get, WebDownloads.FilePath + link, cookie, origin);
        change?.Invoke(request);
        return _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestTimeouts.HangToken().Token);
    }

    /// <summary>As a browser asks for what it still lacks.</summary>
    private Task<HttpResponseMessage> Resume(string link, string? cookie, string? etag, string range, string header = "If-Range") =>
        Start(link, cookie, change: q =>
        {
            q.Headers.TryAddWithoutValidation("Range", range);
            if (etag is not null) q.Headers.TryAddWithoutValidation(header, etag);
        });

    /// <summary>A download whose connection was lost after its first bytes.</summary>
    private async Task<(string Id, string Link, string ETag)> Interrupted(string cookie)
    {
        var (id, link) = await Begin(cookie);
        // The rest waits on the host, so that the sockets cannot have taken it all.
        var before = _answer;
        _answer = offset => offset >= 4 * Slice ? new TaskCompletionSource<HostFileSlice?>().Task : Task.FromResult<HostFileSlice?>(null);
        var response = await Start(link, cookie);
        var etag = response.Headers.ETag!.ToString();
        await (await response.Content.ReadAsStreamAsync()).ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        response.Dispose();
        await Ends(id, cookie, "interrupted", "disconnected");
        _answer = before;
        return (id, link, etag);
    }

    /// <summary>Until this much was handed over: the clock may then be moved without a write waiting on it.</summary>
    /// <summary>
    /// The browser takes the first bytes, and the server knows. Taken, not only handed over: how much a connection holds that nobody
    /// reads differs per system.
    /// </summary>
    private async Task Handed(string id, HttpResponseMessage response, int bytes)
    {
        using var hang = TestTimeouts.HangToken();
        await (await response.Content.ReadAsStreamAsync(hang.Token)).ReadExactlyAsync(new byte[bytes], hang.Token);
        while (_auth.Downloads!.StatusOf(_id, id)!.Sent < bytes) await Task.Delay(10, hang.Token);
    }

    private static async Task<byte[]> Rest(HttpResponseMessage response)
    {
        using var hang = TestTimeouts.HangToken();
        using var rest = new MemoryStream();
        await (await response.Content.ReadAsStreamAsync(hang.Token)).CopyToAsync(rest, hang.Token);
        return rest.ToArray();
    }

    private static byte[] Bytes(long from, long to, int salt = 0) =>
        Enumerable.Range(0, (int)(to - from)).Select(i => (byte)((from + i + salt) % 251)).ToArray();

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
        var (id, link) = await Begin(cookie);
        using var response = await Start(link, cookie);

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
        using var response = await Start(body.GetProperty("link").GetString()!, cookie);
        await ReadAll(response);
        Assert.Equal([new DownloadTarget("out/a.bin", "p1", "sm1")], _asked);
    }

    /// <summary>10 TB: the length is told in full, and a browser that takes nothing more stops the reading.</summary>
    [Fact]
    public async Task AVeryLargeFile_IsReadOnlyAsFastAsItIsTaken_AndEndsWithTheConnection()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var response = await Start(link, cookie);
        Assert.Equal(10L << 40, response.Content.Headers.ContentLength);
        var stream = await response.Content.ReadAsStreamAsync();
        await stream.ReadExactlyAsync(new byte[Slice], TestTimeouts.HangToken().Token);
        // What the sockets hold is all that is ever ahead of the receiver.
        Assert.InRange(Interlocked.Read(ref _readTo), Slice, 256L << 20);

        response.Dispose();
        await Ends(id, cookie, "interrupted", "disconnected");
    }

    [Fact]
    public async Task ALinkNobodyOpened_IsGoneAfterAMinute()
    {
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _time.Advance(WebDownloads.LinkLifetime);
        using var late = await Start(link, cookie);
        Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
        Assert.Equal(("expired", "expired"), await Status(id, cookie));
    }

    [Fact]
    public async Task ALink_IsItsDevicesOnly_AndUntilItIsOpenedItsSessionsToo()
    {
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using (var other = await Start(link, SignIn(_otherId))) Assert.Equal(HttpStatusCode.Gone, other.StatusCode);
        using (var session = await Start(link, SignIn())) Assert.Equal(HttpStatusCode.Gone, session.StatusCode);
        using (var none = await Start(link, null)) Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("none", (await Status(id, SignIn(_otherId))).State);
        using var mine = await Start(link, cookie);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    [Fact]
    public async Task OnlyThisHostsPage_MayStartOne()
    {
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using (var foreign = await Start(link, cookie, "https://evil.example")) Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        foreach (var site in new[] { "cross-site", "same-site" })
            using (var r = await Start(link, cookie, change: q => q.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site)))
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Post, HttpMethod.Options })
            using (var r = await _http.SendAsync(Request(method, WebDownloads.FilePath + link, cookie, method == HttpMethod.Head ? null : Origin)))
            {
                Assert.Equal(HttpStatusCode.MethodNotAllowed, r.StatusCode);
                Assert.Null(r.Content.Headers.ContentDisposition);
            }
        using (var query = await Start(link + "?x=1", cookie)) Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
        // Asking for a file needs the exact Origin, as every other /api call does.
        Assert.Equal(HttpStatusCode.Forbidden, (await Post(WebDownloads.BeginPath, new { path = "a" }, cookie, "null")).Status);
        using var mine = await Start(link, cookie, Origin, q => q.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.DoesNotContain(mine.Headers, h => h.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ALostConnection_GoesOnWhereItWas_WithTheSameFile()
    {
        _length = 40 * Slice + 5;
        var cookie = SignIn();
        var (id, link, etag) = await Interrupted(cookie);
        // The phone was off for hours, and has signed in again.
        _time.Advance(DeviceSessions.SessionLifetime + TimeSpan.FromHours(1));
        cookie = SignIn();

        using var rest = await Resume(link, cookie, etag, $"bytes={Slice}-");

        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        Assert.Equal($"bytes {Slice}-{_length - 1}/{_length}", rest.Content.Headers.ContentRange!.ToString());
        Assert.Equal(etag, rest.Headers.ETag!.ToString());
        Assert.Equal("attachment", rest.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(Bytes(Slice, _length), await ReadAll(rest));
        await Ends(id, cookie, "sent");
    }

    /// <summary>Without the version, with another one, or with ranges this host does not give: the whole file, as HTTP says.</summary>
    [Theory]
    [InlineData(null, "bytes=100-")]
    [InlineData("\"other\"", "bytes=100-")]
    [InlineData("weak", "bytes=100-")]
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT", "bytes=100-")]
    [InlineData("same", "bytes=100-200,300-")]
    [InlineData("same", "bytes=-100")]
    [InlineData("same", "bytes=999999999-")]
    [InlineData("same", "lines=1-")]
    public async Task ARangeThatNamesNoVersionOrAnother_GetsTheWholeFileAgain(string? version, string range)
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link, etag) = await Interrupted(cookie);
        using var whole = await Resume(link, cookie, version switch { "same" => etag, "weak" => "W/" + etag, _ => version }, range);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Null(whole.Content.Headers.ContentRange);
        // Another copy, though of the same file.
        Assert.NotEqual(etag, whole.Headers.ETag!.ToString());
        Assert.Equal(Bytes(0, _length), await ReadAll(whole));
        await Ends(id, cookie, "sent");
        // And what a browser has of the first one stays good.
        using var old = await Resume(link, cookie, etag, "bytes=100-");
        Assert.Equal(HttpStatusCode.PartialContent, old.StatusCode);
    }

    [Theory]
    [InlineData("rewritten")]
    [InlineData("shrunk")]
    [InlineData("replaced")]
    [InlineData("rewritten and longer")]
    [InlineData("a copy that looks the same")]
    public async Task AFileThatChangedMeanwhile_IsSentWhole_NeverMixed(string how)
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (_, link, etag) = await Interrupted(cookie);
        (_version, _length, _identity) = how switch
        {
            "rewritten" => ("v2", _length, _identity),
            "shrunk" => ("v2", _length - 10, _identity),
            // As a log that grew: nothing the host says tells the two apart.
            "rewritten and longer" => ("v2", _length + 10, _identity),
            "a copy that looks the same" => (_version, _length, "file-2"),
            _ => ("v2", _length + 10, "file-2"),
        };
        _salt = 7;
        using var whole = await Resume(link, cookie, etag, $"bytes={Slice}-");
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(_length, whole.Content.Headers.ContentLength);
        Assert.NotEqual(etag, whole.Headers.ETag!.ToString());
        Assert.Equal(Bytes(0, _length, _salt), await ReadAll(whole));
    }

    /// <summary>The connection the phone had lost still saw the longer file, which a running download takes for growth.</summary>
    [Fact]
    public async Task AFileSeenLongerByTheLostConnection_IsSentWholeToo()
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset =>
        {
            if (offset >= 2 * Slice) (_version, _length, _salt) = ("v2", 40 * Slice + 10, 7);
            return offset >= 4 * Slice ? new TaskCompletionSource<HostFileSlice?>().Task : Task.FromResult<HostFileSlice?>(null);
        };
        var response = await Start(link, cookie);
        var etag = response.Headers.ETag!.ToString();
        await Handed(id, response, 4 * Slice);
        response.Dispose();
        await Ends(id, cookie, "interrupted", "disconnected");
        _answer = null;
        using var whole = await Resume(link, cookie, etag, $"bytes={Slice}-");
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(Bytes(0, _length, _salt), await ReadAll(whole));
    }

    /// <summary>The browser asks again for what it lost, though all was handed over; until it has that, nothing is "sent".</summary>
    [Fact]
    public async Task ASentFile_IsNotSentWhileTheBrowserLacksSome()
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        string etag;
        using (var first = await Start(link, cookie))
        {
            etag = first.Headers.ETag!.ToString();
            await ReadAll(first);
        }
        await Ends(id, cookie, "sent");
        _answer = offset => offset >= 24 * Slice ? new TaskCompletionSource<HostFileSlice?>().Task : Task.FromResult<HostFileSlice?>(null);
        var rest = await Resume(link, cookie, etag, $"bytes={20 * Slice}-");
        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        rest.Dispose();
        await Ends(id, cookie, "interrupted", "disconnected");
        _answer = null;
        using var again = await Resume(link, cookie, etag, $"bytes={20 * Slice}-");
        Assert.Equal(Bytes(20 * Slice, _length), await ReadAll(again));
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task AFileThatGrowsAfterItWentOn_KeepsTheLengthItWasOfferedWith()
    {
        var length = _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link, etag) = await Interrupted(cookie);
        _answer = offset =>
        {
            if (offset >= 3 * Slice) (_version, _length) = ("v2", length + 1000);
            return Task.FromResult<HostFileSlice?>(null);
        };
        using var rest = await Resume(link, cookie, etag, $"bytes={Slice}-");
        Assert.Equal(HttpStatusCode.PartialContent, rest.StatusCode);
        Assert.Equal(length, rest.Content.Headers.ContentRange!.Length);
        Assert.Equal(Bytes(Slice, length), await ReadAll(rest));
        await Ends(id, cookie, "sent");
        Assert.NotNull(_auth.Downloads!.StatusOf(_id, id)!.AsOf);
    }

    [Fact]
    public async Task ABrowserThatLeavesWithTheLastByte_BeforeTheServerIsDone_HasTheFile()
    {
        _length = 2 * Slice + 17;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var browser = new Browser();
        browser.Completing = async ct =>
        {
            browser.Leave();
            await Task.Delay(Timeout.Infinite, ct);
        };
        await Send(browser, cookie, link);
        Assert.Equal(_length, browser.Taken);
        await Ends(id, cookie, "sent");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APieceTakenJustBeforeTheConnectionBroke_IsNotMissingOnceTheRestIsSent(bool theWriteFails)
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var lost = new Browser();
        lost.Took = _ =>
        {
            if (lost.Taken < Slice) return Task.CompletedTask;
            lost.Leave();
            return theWriteFails ? Task.FromException(new IOException("the connection is gone")) : Task.CompletedTask;
        };
        await Send(lost, cookie, link);
        Assert.Equal(Slice, lost.Taken);
        await Ends(id, cookie, "interrupted", "disconnected");

        var rest = new Browser();
        await Send(rest, cookie, link, lost.ETag, $"bytes={Slice}-");
        Assert.Equal(_length - Slice, rest.Taken);
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task APieceTakenByAConnectionThatStillHangs_IsNotMissingOnceTheRestIsSent()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource taken = new(), go = new();
        var hangs = new Browser();
        hangs.Took = _ =>
        {
            if (hangs.Taken < Slice) return Task.CompletedTask;
            taken.TrySetResult();
            return go.Task;
        };
        var sending = Send(hangs, cookie, link);
        await taken.Task.WaitAsync(TestTimeouts.Hang);
        await Send(new Browser(), cookie, link, hangs.ETag, $"bytes={Slice}-");
        go.SetException(new IOException("the connection is gone"));
        await sending;
        await Ends(id, cookie, "sent");
    }

    /// <summary>
    /// Had the piece arrived, the server would have seen the same: one of several connections (If-Match) says nothing about the bytes
    /// before its own. So a parallel download that did get such a piece ends interrupted too, and the browser can go on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APieceThatNeverArrived_IsMissing_ThoughAnotherConnectionSentTheRest(bool restFirst)
    {
        const int piece = 64 * 1024;
        _length = 2 * piece;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var lost = new Browser { Took = _ => { writing.TrySetResult(); return go.Task; } };
        var sending = Send(lost, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        var broken = new IOException("the connection is gone");
        if (!restFirst)
        {
            go.SetException(broken);
            await sending;
        }
        await Send(new Browser(), cookie, link, lost.ETag, $"bytes={piece}-", "If-Match");
        if (restFirst)
        {
            go.SetException(broken);
            await sending;
        }
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, lost.ETag, $"bytes=0-{piece - 1}", "If-Match");
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ALostLastPiece_ThatAnotherConnectionBroughtSince_IsNotMissing()
    {
        _length = 2 * Slice;
        const int piece = 64 * 1024;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var lost = new Browser();
        lost.Took = _ =>
        {
            if (lost.Taken < _length) return Task.CompletedTask;
            writing.TrySetResult();
            return go.Task;
        };
        var sending = Send(lost, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        await Send(new Browser(), cookie, link, lost.ETag, $"bytes={_length - piece}-");
        go.SetException(new IOException("the connection is gone"));
        await sending;
        await Ends(id, cookie, "sent");
    }

    /// <summary>
    /// A connection that wrote everything and never ends has only its last byte in doubt, and only until another brings that byte.
    /// It ends because it takes nothing for too long, or to make room.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionThatHangsAtItsEnd_DoesNotUndoTheLastByteAnotherBrought(bool makesRoom)
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var (hangs, sending) = await HangsAtItsEnd(cookie, link);
        await Send(new Browser(), cookie, link, hangs.ETag, $"bytes={Slice}-");
        if (makesRoom)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            var go = new TaskCompletionSource();
            var others = new List<Task>();
            for (var i = 0; i < WebDownloads.MaxConnections; i++)
                others.Add((await HangsAtItsEnd(cookie, link, hangs.ETag, "bytes=0-0", go.Task)).Sending);
            await sending;
            go.SetResult();
            await Task.WhenAll(others);
        }
        else
        {
            _time.Advance(TimeSpan.FromMinutes(6));
            await sending;
        }
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task AConnectionThatHangsAtItsEnd_DoesNotUndoTheLastByteAnotherHadBroughtBefore()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new(), atTheEnd = new();
        var slow = new Browser { Completing = ct => { atTheEnd.TrySetResult(); return Task.Delay(Timeout.Infinite, ct); } };
        slow.Took = _ =>
        {
            if (slow.Taken < _length) return Task.CompletedTask;
            writing.TrySetResult();
            return go.Task;
        };
        var sending = Send(slow, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        await Send(new Browser(), cookie, link, slow.ETag, $"bytes={Slice}-", "If-Match");
        go.SetResult();
        await atTheEnd.Task.WaitAsync(TestTimeouts.Hang);
        _time.Advance(TimeSpan.FromMinutes(6));
        await sending;
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ALastByteBroughtAgain_IsMissing_WhenThatConnectionHangsToo()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var (first, sending) = await HangsAtItsEnd(cookie, link);
        _time.Advance(TimeSpan.FromMinutes(2));
        var (_, again) = await HangsAtItsEnd(cookie, link, first.ETag, $"bytes={Slice}-");
        _time.Advance(TimeSpan.FromMinutes(4));
        await sending;
        Assert.Equal("sending", (await Status(id, cookie)).State);
        _time.Advance(TimeSpan.FromMinutes(2));
        await again;
        await Ends(id, cookie, "interrupted", "disconnected");
    }

    /// <summary>The browser asked for the byte again, so that it was handed over before says nothing.</summary>
    [Fact]
    public async Task ALastByteAskedForAgain_AndLost_IsMissing_ThoughTheFirstConnectionStillHangs()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var (first, sending) = await HangsAtItsEnd(cookie, link);
        var lost = new Browser();
        lost.Took = _ =>
        {
            if (lost.Taken == Slice) lost.Leave();
            return Task.CompletedTask;
        };
        await Send(lost, cookie, link, first.ETag, $"bytes={Slice}-");
        _time.Advance(TimeSpan.FromMinutes(6));
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
    }

    /// <summary>The whole file asked for beside other connections may be anybody's second look: a part of it brings the others nothing.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondLookThatLeaves_BringsNothingAnotherConnectionLacks(bool lastByteOnly)
    {
        _length = 2 * Slice;
        const int piece = 64 * 1024;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(piece);
        await Send(first, cookie, link);
        var done = new TaskCompletionSource();
        var (_, end) = await HangsAtItsEnd(cookie, link, first.ETag, $"bytes={Slice}-", done.Task);
        // The start of the file: all but surely its last byte, or one piece.
        Task? start = null;
        if (lastByteOnly) start = (await HangsAtItsEnd(cookie, link, first.ETag, $"bytes=0-{Slice - 1}")).Sending;
        else await Send(LeavesAfter(piece), cookie, link, first.ETag, $"bytes=0-{Slice - 1}", "If-Match");

        await Send(LeavesAfter(Slice + 2 * piece), cookie, link);
        done.SetResult();
        await end;
        if (start is not null)
        {
            _time.Advance(TimeSpan.FromMinutes(6));
            await start;
        }
        await Ends(id, cookie, "interrupted", "disconnected");
    }

    [Fact]
    public async Task ASecondLookThatGetsTheWholeFile_HasIt_ThoughTheFirstConnectionHangs()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var (_, sending) = await HangsAtItsEnd(cookie, link);
        await Send(new Browser(), cookie, link);
        _time.Advance(TimeSpan.FromMinutes(6));
        await sending;
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ASecondLookThatHangs_UndoesNothingTheFirstConnectionBrought()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var done = new TaskCompletionSource();
        var (_, first) = await HangsAtItsEnd(cookie, link, done: done.Task);
        var (_, look) = await HangsAtItsEnd(cookie, link);
        done.SetResult();
        await first;
        _time.Advance(TimeSpan.FromMinutes(6));
        await look;
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ASecondLookThatGetsTheWholeFile_BringsTheByteTheFirstConnectionLostMeanwhile()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var (_, first) = await HangsAtItsEnd(cookie, link);
        _time.Advance(TimeSpan.FromMinutes(3));
        var (look, looking) = await HangsAtItsEnd(cookie, link);
        _time.Advance(TimeSpan.FromMinutes(3));
        await first;
        look.Leave();
        await looking;
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ASecondLookThatGetsTheWholeFile_BringsNothingAskedForAgainSince()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var stuck = new Browser { Took = _ => { writing.TrySetResult(); return go.Task; } };
        var sending = Send(stuck, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        var (look, looking) = await HangsAtItsEnd(cookie, link);
        await Send(LeavesAfter(64 * 1024), cookie, link, stuck.ETag, $"bytes={Slice}-");
        look.Leave();
        await looking;
        go.SetException(new IOException("the connection is gone"));
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
    }

    [Fact]
    public async Task ASecondLookThatBroke_AndGoesOn_CountsUpToThere()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var stuck = new Browser { Took = _ => { writing.TrySetResult(); return go.Task; } };
        var sending = Send(stuck, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        var look = LeavesAfter(Slice);
        await Send(look, cookie, link);
        await Send(new Browser(), cookie, link, look.ETag, $"bytes={Slice}-");
        go.SetException(new IOException("the connection is gone"));
        await sending;
        await Ends(id, cookie, "sent");
    }

    /// <summary>Both were asked for the last byte before either had it, so that neither says the other's was lost.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALastByteTwoConnectionsBrought_IsMissing_OnlyWhenBothHang(bool bothHang)
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource done = new(), goFirst = new(), goSecond = new();
        var (first, firstWrote, firstAtEnd) = Held(_length, goFirst.Task, bothHang ? null : done.Task);
        var firstSending = Send(first, cookie, link);
        await firstWrote.WaitAsync(TestTimeouts.Hang);
        var (second, secondWrote, secondAtEnd) = Held(Slice, goSecond.Task, null);
        var secondSending = Send(second, cookie, link, first.ETag, $"bytes={Slice}-", "If-Match");
        await secondWrote.WaitAsync(TestTimeouts.Hang);
        goFirst.SetResult();
        await firstAtEnd.WaitAsync(TestTimeouts.Hang);
        goSecond.SetResult();
        await secondAtEnd.WaitAsync(TestTimeouts.Hang);
        if (!bothHang)
        {
            done.SetResult();
            await firstSending;
        }
        _time.Advance(TimeSpan.FromMinutes(6));
        await Task.WhenAll(firstSending, secondSending);
        if (bothHang) await Ends(id, cookie, "interrupted", "disconnected");
        else await Ends(id, cookie, "sent");
    }

    /// <summary>A browser that goes on (If-Range) right after a part has that part, its last byte too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALastByteInDoubt_IsWithTheBrowser_OnceItGoesOnFromThere(bool brokeBefore)
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(64 * 1024);
        await Send(first, cookie, link);
        var (_, part) = await HangsAtItsEnd(cookie, link, first.ETag, $"bytes=0-{Slice - 1}");
        async Task Breaks()
        {
            _time.Advance(TimeSpan.FromMinutes(6));
            await part;
        }
        if (brokeBefore) await Breaks();
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice}-");
        if (!brokeBefore) await Breaks();
        await Ends(id, cookie, "sent");
    }

    /// <summary>Whoever asks for the whole file starts another copy: its bytes are not in the one that is gone on with.</summary>
    [Fact]
    public async Task AnInterruptedCopy_IsNotSent_WithBytesOfAnotherCopyStartedSince()
    {
        _length = 3 * Slice;
        const int piece = 64 * 1024;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(Slice);
        await Send(first, cookie, link);
        await Send(LeavesAfter(2 * Slice + 2 * piece), cookie, link);
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={2 * Slice}-", "If-Match");
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice - piece}-{2 * Slice - 1}", "If-Match");
        await Ends(id, cookie, "sent");
    }

    /// <summary>A phone that lost its network without a word starts over, and the server still writes into the connection it left.</summary>
    [Fact]
    public async Task ACopyStartedOver_IsNotSent_WithBytesOfAConnectionTheBrowserLeft()
    {
        _length = 2 * Slice;
        const int piece = 64 * 1024;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var stale = new Browser();
        stale.Took = _ =>
        {
            if (stale.Taken >= Slice + 2 * piece) stale.Leave();
            writing.TrySetResult();
            return go.Task;
        };
        var sending = Send(stale, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        var again = LeavesAfter(2 * piece);
        await Send(again, cookie, link);
        await Send(new Browser(), cookie, link, again.ETag, $"bytes={Slice}-", "If-Match");
        go.SetResult();
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, again.ETag, $"bytes={piece}-{Slice - 1}", "If-Match");
        await Ends(id, cookie, "sent");
    }

    /// <summary>The browser that has the file asks for all of it again, alone: something of what it had was no good.</summary>
    [Fact]
    public async Task ASentFile_AskedForAsAWholeAgain_IsNotSentUntilThatIs()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        await Send(new Browser(), cookie, link);
        await Ends(id, cookie, "sent");
        var again = LeavesAfter(Slice);
        await Send(again, cookie, link);
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, again.ETag, $"bytes={Slice}-");
        await Ends(id, cookie, "sent");
    }

    /// <summary>A browser that goes on with the copy that was sent has all of it but what it asks for.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASentCopy_GoneOnWithAfterAnotherLook_IsSentAgain(bool theLookHasItAll)
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = new Browser();
        await Send(first, cookie, link);
        await Send(theLookHasItAll ? new Browser() : LeavesAfter(2 * Slice), cookie, link);
        await Ends(id, cookie, theLookHasItAll ? "sent" : "interrupted", theLookHasItAll ? null : "disconnected");
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice}-");
        await Ends(id, cookie, "sent");
    }

    /// <summary>The browser went on from a byte this connection was to bring, so what the server still writes into it reaches nobody.</summary>
    [Fact]
    public async Task ABrokenResume_IsNotSent_WithBytesOfTheConnectionItReplaced()
    {
        _length = 3 * Slice;
        const int piece = 64 * 1024;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        TaskCompletionSource writing = new(), go = new();
        var stale = new Browser();
        stale.Took = _ =>
        {
            if (stale.Taken < Slice + piece) return Task.CompletedTask;
            writing.TrySetResult();
            return go.Task;
        };
        var sending = Send(stale, cookie, link);
        await writing.Task.WaitAsync(TestTimeouts.Hang);
        await Send(LeavesAfter(Slice), cookie, link, stale.ETag, $"bytes={Slice}-");
        go.SetResult();
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, stale.ETag, $"bytes={2 * Slice}-");
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ABrokenResume_IsNotSent_WithBytesOfALaterPartTheBrowserLeft()
    {
        _length = 4 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(2 * Slice);
        await Send(first, cookie, link);
        var go = new TaskCompletionSource();
        var (left, writing, _) = Held(64 * 1024, go.Task, Task.CompletedTask);
        var sending = Send(left, cookie, link, first.ETag, $"bytes={2 * Slice}-");
        await writing.WaitAsync(TestTimeouts.Hang);
        await Send(LeavesAfter(2 * Slice), cookie, link, first.ETag, $"bytes={Slice}-");
        go.SetResult();
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={3 * Slice}-");
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task ABrokenResume_IsNotSent_WithBytesOfOneThatStillWaitedForItsHost()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(Slice);
        await Send(first, cookie, link);
        TaskCompletionSource asked = new();
        TaskCompletionSource<HostFileSlice?> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = _ => { asked.TrySetResult(); return answer.Task; };
        var sending = Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice}-");
        await asked.Task.WaitAsync(TestTimeouts.Hang);
        _answer = null;
        await Send(LeavesAfter(Slice), cookie, link, first.ETag, $"bytes={Slice}-");
        answer.SetResult(null);
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={2 * Slice}-");
        await Ends(id, cookie, "sent");
    }

    /// <summary>It says what it has before the part, and nothing of what comes after.</summary>
    [Fact]
    public async Task ASentCopy_GoneOnWithInParts_IsNotSentBeforeTheLast()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = new Browser();
        await Send(first, cookie, link);
        await Send(LeavesAfter(Slice), cookie, link);
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice}-{2 * Slice - 1}");
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={2 * Slice}-");
        await Ends(id, cookie, "sent");
    }

    /// <summary>What the first connection brings up to the part counts, also inside one of its pieces.</summary>
    [Fact]
    public async Task ARestBesideTheWholeFile_MakesItSentWithWhatCameBefore()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var go = new TaskCompletionSource();
        var (first, writing, _) = Held(64 * 1024, go.Task, Task.CompletedTask);
        var sending = Send(first, cookie, link);
        await writing.WaitAsync(TestTimeouts.Hang);
        await Send(new Browser(), cookie, link, first.ETag, "bytes=100000-");
        go.SetResult();
        await sending;
        await Ends(id, cookie, "sent");
    }

    /// <summary>The part ends before the file does, and the connection the browser left could bring the rest.</summary>
    [Fact]
    public async Task ABrokenPart_IsNotSent_WithBytesOfTheConnectionTheBrowserLeft()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var go = new TaskCompletionSource();
        var (left, writing, _) = Held(Slice + 64 * 1024, go.Task, Task.CompletedTask);
        var sending = Send(left, cookie, link);
        await writing.WaitAsync(TestTimeouts.Hang);
        await Send(LeavesAfter(64 * 1024), cookie, link, left.ETag, $"bytes={Slice}-{2 * Slice - 1}");
        go.SetResult();
        await sending;
        await Ends(id, cookie, "interrupted", "disconnected");
        await Send(new Browser(), cookie, link, left.ETag, $"bytes={Slice}-");
        await Ends(id, cookie, "sent");
    }

    /// <summary>However often the link is looked at, the copy that has most can still be gone on with.</summary>
    [Fact]
    public async Task ManyLooks_LeaveTheCopyThatHasMost()
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var first = LeavesAfter(Slice);
        await Send(first, cookie, link);
        var looks = new List<Browser>();
        for (var i = 0; i < 2 * WebDownloads.MaxCopies; i++)
        {
            looks.Add(LeavesAfter(2 * 64 * 1024));
            await Send(looks[^1], cookie, link);
        }
        // One that was forgotten is refused, or given the whole file.
        using (var forgotten = await Resume(link, cookie, looks[0].ETag, $"bytes={Slice}-", "If-Match"))
            Assert.Equal(HttpStatusCode.PreconditionFailed, forgotten.StatusCode);
        await Send(new Browser(), cookie, link, first.ETag, $"bytes={Slice}-");
        await Ends(id, cookie, "sent");
    }

    private static Browser LeavesAfter(long bytes)
    {
        var browser = new Browser();
        browser.Took = _ =>
        {
            if (browser.Taken >= bytes) browser.Leave();
            return Task.CompletedTask;
        };
        return browser;
    }

    /// <summary>Its write of the last piece returns with <paramref name="go"/>, and its answer is done with <paramref name="done"/>, or never.</summary>
    private static (Browser Browser, Task Writing, Task AtTheEnd) Held(long length, Task go, Task? done)
    {
        TaskCompletionSource writing = new(), atTheEnd = new();
        var browser = new Browser();
        browser.Took = _ =>
        {
            if (browser.Taken < length) return Task.CompletedTask;
            writing.TrySetResult();
            return go;
        };
        browser.Completing = ct =>
        {
            atTheEnd.TrySetResult();
            return done ?? Task.Delay(Timeout.Infinite, ct);
        };
        return (browser, writing.Task, atTheEnd.Task);
    }

    /// <summary>Every byte is written, and the answer is not done until <paramref name="done"/>, or ever.</summary>
    private async Task<(Browser Browser, Task Sending)> HangsAtItsEnd(string cookie, string link, string? etag = null, string? range = null, Task? done = null)
    {
        var atTheEnd = new TaskCompletionSource();
        var browser = new Browser();
        browser.Completing = ct =>
        {
            atTheEnd.TrySetResult();
            return done ?? Task.Delay(Timeout.Infinite, ct);
        };
        var sending = Send(browser, cookie, link, etag, range, "If-Match");
        await atTheEnd.Task.WaitAsync(TestTimeouts.Hang);
        return (browser, sending);
    }

    /// <summary>Whether the last piece went out before the break is not known, or it is known that the browser stopped taking.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALastPieceThatMayBeLost_IsNotSent(bool breaks)
    {
        _length = 2 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var browser = new Browser();
        if (breaks)
            browser.Took = _ =>
            {
                if (browser.Taken == _length) browser.Leave();
                return Task.CompletedTask;
            };
        else
            browser.Completing = async ct =>
            {
                _time.Advance(TimeSpan.FromMinutes(6));
                await Task.Delay(Timeout.Infinite, ct);
            };
        await Send(browser, cookie, link);
        await Ends(id, cookie, "interrupted", "disconnected");

        var last = new Browser();
        await Send(last, cookie, link, browser.ETag, $"bytes={Slice}-");
        await Ends(id, cookie, "sent");
    }

    private async Task Send(Browser browser, string cookie, string link, string? etag = null, string? range = null, string header = "If-Range")
    {
        var context = browser.Context;
        if (range is not null) (context.Request.Headers[header], context.Request.Headers.Range) = (etag, range);
        var session = _auth.Sessions.Validate(cookie[(cookie.IndexOf('=') + 1)..])!;
        Assert.Null(await _auth.Downloads!.SendAsync(context, session, link).WaitAsync(TestTimeouts.Hang));
    }

    /// <summary>A browser without a socket, so that a test decides what comes first: a byte taken, the connection gone, the answer done.</summary>
    private sealed class Browser : MemoryStream, IHttpResponseBodyFeature
    {
        private sealed class Response : HttpResponseFeature
        {
            public bool Started;
            public override bool HasStarted => Started;
        }

        private readonly CancellationTokenSource _gone = new();
        private readonly Response _response = new();

        public Browser()
        {
            Context.Features.Set<IHttpResponseFeature>(_response);
            Context.Features.Set<IHttpResponseBodyFeature>(this);
            Context.RequestAborted = _gone.Token;
        }

        public DefaultHttpContext Context { get; } = new();
        public long Taken { get; private set; }
        public string ETag => Context.Response.Headers.ETag.ToString();
        public Func<CancellationToken, Task>? Took, Completing;

        public void Leave() => _gone.Cancel();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Taken += buffer.Length;
            if (Took is { } took) await took(cancellationToken);
        }

        public Stream Stream => this;
        public PipeWriter Writer => throw new NotSupportedException();
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) { _response.Started = true; return Task.CompletedTask; }
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        // As the server's own: without a token, so the caller bounds it.
        public Task CompleteAsync() => Completing?.Invoke(_gone.Token) ?? Task.CompletedTask;
    }

    [Fact]
    public async Task AHostWithoutVersions_OffersNoResume()
    {
        (_length, _version, _identity) = (Slice, null, null);
        var cookie = SignIn();
        var (_, link) = await Begin(cookie);
        using (var first = await Start(link, cookie))
        {
            Assert.Null(first.Headers.ETag);
            Assert.Equal("none", Assert.Single(first.Headers.AcceptRanges));
            await ReadAll(first);
        }
        using var again = await Resume(link, cookie, null, "bytes=100-");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(Bytes(0, Slice), await ReadAll(again));
    }

    /// <summary>An extra connection that finds another file is refused, and the ones that are sending go on.</summary>
    [Theory]
    [InlineData("bytes=2000000-")]
    [InlineData("bytes=999999999999-")]
    public async Task AnExtraConnection_NeverStartsTheFileOver(string range)
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var gate = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = offset =>
        {
            if (offset < 4 * Slice) return Task.FromResult<HostFileSlice?>(null);
            asked.TrySetResult();
            return gate.Task;
        };
        using var first = await Start(link, cookie);
        await Handed(id, first, 4 * Slice);
        // The first connection waits at the gate: one that asks only after the file is another one is rightly ended.
        await asked.Task.WaitAsync(TestTimeouts.HangToken().Token);
        _answer = null;
        (_version, _identity) = ("v2", "file-2");
        using var second = await Resume(link, cookie, first.Headers.ETag!.ToString(), range, "If-Match");
        Assert.Equal(HttpStatusCode.PreconditionFailed, second.StatusCode);
        (_version, _identity) = ("v1", "file-1");
        gate.SetResult(null);
        Assert.Equal(Bytes(4 * Slice, 40 * Slice), await Rest(first));
        await Ends(id, cookie, "sent");
    }

    /// <summary>A second look at the link (a preview, a proxy, a tab opened twice) costs the running download nothing.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("bytes=100-", null)]
    [InlineData("bytes=100-", "\"other\"")]
    [InlineData("bytes=-100", "same")]
    public async Task ASecondLookAtTheWholeFile_LeavesTheRunningDownloadAlone(string? range, string? version)
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var gate = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = offset => offset >= 4 * Slice ? gate.Task : Task.FromResult<HostFileSlice?>(null);
        using var first = await Start(link, cookie);
        await Handed(id, first, 4 * Slice);
        var etag = first.Headers.ETag!.ToString();
        using (var second = range is null ? await Start(link, cookie) : await Resume(link, cookie, version == "same" ? etag : version, range))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.NotEqual(etag, second.Headers.ETag!.ToString());
        }
        gate.SetResult(null);
        Assert.Equal(Bytes(4 * Slice, 40 * Slice), await Rest(first));
        await Ends(id, cookie, "sent");
    }

    /// <summary>One connection too many ends another only once the host has said that it will be sent something.</summary>
    [Fact]
    public async Task AConnectionTooMany_ThatIsRefused_EndsNoOther()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        var rest = new List<HttpResponseMessage> { await Start(link, cookie) };
        var etag = rest[0].Headers.ETag!.ToString();
        for (var i = 1; i < WebDownloads.MaxConnections; i++) rest.Add(await Resume(link, cookie, etag, $"bytes={i}-"));
        var question = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = offset => offset == 5L << 40 ? question.Task : Task.FromResult<HostFileSlice?>(null);
        var asking = Resume(link, cookie, etag, $"bytes={5L << 40}-", "If-Match");
        using (var hang = TestTimeouts.HangToken())
            while (_auth.Downloads!.ConnectionsOf(id) <= WebDownloads.MaxConnections) await Task.Delay(10, hang.Token);
        // And no more than one may ask.
        using (var more = await Resume(link, cookie, etag, "bytes=9-", "If-Match")) Assert.Equal(HttpStatusCode.ServiceUnavailable, more.StatusCode);
        question.SetResult(new HostFileSlice { Content = new byte[1], TotalSize = _length, Version = "v2", Identity = "file-2" });
        using (var refused = await asking) Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal(WebDownloads.MaxConnections, _auth.Downloads!.ConnectionsOf(id));
        foreach (var r in rest) r.Dispose();
    }

    /// <summary>The browser asked again for the end of what it was sent, so it lacks that also when the host cannot give it.</summary>
    [Fact]
    public async Task ASentFile_WhoseEndIsAskedForAgainInVain_IsNotSent()
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        string etag;
        using (var first = await Start(link, cookie))
        {
            etag = first.Headers.ETag!.ToString();
            await ReadAll(first);
        }
        await Ends(id, cookie, "sent");
        _answer = _ => throw new IOException("the host is gone");
        using (var again = await Resume(link, cookie, etag, $"bytes={20 * Slice}-")) Assert.Equal(HttpStatusCode.ServiceUnavailable, again.StatusCode);
        Assert.Equal("interrupted", (await Status(id, cookie)).State);
    }

    /// <summary>Anybody's second look at a finished download says nothing about the copy the browser has.</summary>
    [Fact]
    public async Task ASentFile_LookedAtAgainInVain_StaysSent()
    {
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using (var first = await Start(link, cookie)) await ReadAll(first);
        await Ends(id, cookie, "sent");
        _answer = _ => throw new IOException("the host is gone");
        using (var again = await Start(link, cookie)) Assert.Equal(HttpStatusCode.ServiceUnavailable, again.StatusCode);
        Assert.Equal("sent", (await Status(id, cookie)).State);
    }

    /// <summary>A log that grows while it is sent can still be sent as it was offered; a second look at it must not end that.</summary>
    [Fact]
    public async Task ASecondLookAtAFileThatGrew_LeavesTheRunningDownloadAlone()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using var first = await Start(link, cookie);
        (_length, _version) = (_length + 10, "v2");
        using (var second = await Start(link, cookie)) Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        await using var body = await first.Content.ReadAsStreamAsync();
        await body.ReadExactlyAsync(new byte[20 * Slice], TestTimeouts.HangToken().Token);
        Assert.Equal("sending", (await Status(id, cookie)).State);
    }

    /// <summary>A phone that lost its network without a word leaves a connection that looks alive for minutes.</summary>
    [Fact]
    public async Task ALookAtAChangedFile_ReplacesAConnectionThatStandsStill()
    {
        _length = 40 * Slice;
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = offset =>
        {
            if (offset < 2 * Slice) return Task.FromResult<HostFileSlice?>(null);
            stuck.TrySetResult();
            return new TaskCompletionSource<HostFileSlice?>().Task;
        };
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using var first = await Start(link, cookie);
        await using var body = await first.Content.ReadAsStreamAsync();
        await body.ReadExactlyAsync(new byte[2 * Slice], TestTimeouts.HangToken().Token);
        await stuck.Task.WaitAsync(TestTimeouts.Hang);
        (_length, _version, _answer) = (_length + 10, "v2", null);
        using (var early = await Start(link, cookie)) Assert.Equal(HttpStatusCode.ServiceUnavailable, early.StatusCode);
        _time.Advance(WebDownloads.Lively);
        using (var second = await Start(link, cookie))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(_length, (await ReadAll(second)).Length);
        }
        await Ends(id, cookie, "sent");
    }

    [Fact]
    public async Task MoreConnectionsThanAllowed_EndTheOnesThatStoodStillLongest()
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using var first = await Start(link, cookie);
        var etag = first.Headers.ETag!.ToString();
        // One after the other: a connection may be ended before its answer has begun, and its request then fails.
        var rest = new List<HttpResponseMessage>();
        for (var i = 1; i <= 3 * WebDownloads.MaxConnections; i++) rest.Add(await Resume(link, cookie, etag, $"bytes={i}-"));
        Assert.Equal(WebDownloads.MaxConnections, _auth.Downloads!.ConnectionsOf(id));
        using (var stale = await Resume(link, cookie, "\"other\"", "bytes=1-", "If-Match"))
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(WebDownloads.MaxConnections, _auth.Downloads.ConnectionsOf(id));
        // Before the browser lets go: the first connection may be one of those that were ended.
        Assert.Equal("sending", (await Status(id, cookie)).State);
        foreach (var r in rest) r.Dispose();
    }

    /// <summary>Chrome on Android fetches one file over several connections, and names the version with If-Match.</summary>
    [Fact]
    public async Task SeveralConnections_ShareOneDownload()
    {
        _length = 40 * Slice;
        long half = 20 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        using var first = await Start(link, cookie);
        var etag = first.Headers.ETag!.ToString();
        using (var second = await Resume(link, cookie, etag, $"bytes={half}-{_length - 1}", "If-Match"))
        {
            Assert.Equal(HttpStatusCode.PartialContent, second.StatusCode);
            Assert.Equal(Bytes(half, _length), await ReadAll(second));
        }
        Assert.Equal("sending", (await Status(id, cookie)).State);
        Assert.Equal(Bytes(0, _length), await ReadAll(first));
        await Ends(id, cookie, "sent");
        using var other = await Resume(link, cookie, "\"other\"", "bytes=1-", "If-Match");
        Assert.Equal(HttpStatusCode.PreconditionFailed, other.StatusCode);
    }

    [Fact]
    public async Task EveryLinkThatIsNotTheirs_IsAnsweredAlike()
    {
        _length = 40 * Slice;
        var cookie = SignIn();
        var other = SignIn(_otherId);
        var (cancelledId, cancelled, _) = await Interrupted(cookie);
        var (_, link, etag) = await Interrupted(cookie);
        Assert.Equal(HttpStatusCode.NoContent, (await Post(WebDownloads.CancelPath, new { id = cancelledId }, cookie)).Status);

        var answers = new List<string>
        {
            await Answer(new string('A', 43), cookie), await Answer(link, other), await Answer(cancelled, cookie), await Answer("short", cookie),
        };
        _time.Advance(WebDownloads.ResumeFor);
        answers.Add(await Answer(link, SignIn()));
        Assert.Single(answers.Distinct());
        Assert.StartsWith("Gone", answers[0]);

        async Task<string> Answer(string asked, string who)
        {
            using var r = await Resume(asked, who, etag, "bytes=1-");
            return $"{r.StatusCode} {await r.Content.ReadAsStringAsync()}";
        }
    }

    [Fact]
    public async Task ADayAfterItsStart_OnlyWhatIsBeingSentGoesOn()
    {
        _length = 2 * Slice;
        var gate = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => offset == Slice ? gate.Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(link, cookie);
        await Handed(id, response, Slice);
        _time.Advance(WebDownloads.ResumeFor);
        _auth.Sweep();
        cookie = SignIn();
        Assert.Equal("sending", (await Status(id, cookie)).State);
        gate.SetResult(null);
        Assert.Equal(_length - Slice, (await Rest(response)).Length);
        using var again = await Resume(link, cookie, response.Headers.ETag!.ToString(), "bytes=1-");
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode);
    }

    [Fact]
    public async Task OnlySoManyWait_AndTheOldestGoes_NeverOneBeingSent()
    {
        // One host, so one file: too long for any of these to finish.
        _length = 10L << 40;
        var cookie = SignIn();
        var (ready, _) = await Begin(cookie);
        var (running, runningLink) = await Begin(cookie);
        using var response = await Start(runningLink, cookie);
        List<string> ids = [];
        for (var i = 0; i <= WebDownloads.MaxIdlePerDevice; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            ids.Add((await Interrupted(cookie)).Id);
        }
        Assert.Equal("expired", (await Status(ids[0], cookie)).State);
        foreach (var id in ids.Skip(1)) Assert.Equal("interrupted", (await Status(id, cookie)).State);
        Assert.Equal("sending", (await Status(running, cookie)).State);
        Assert.Equal("ready", (await Status(ready, cookie)).State);
    }

    /// <summary>One that was sent goes first, stays "sent" for the page, and only its link stops working.</summary>
    [Fact]
    public async Task WhatWasSent_MakesRoomBeforeWhatWasInterrupted()
    {
        var cookie = SignIn();
        var (sent, sentLink) = await Begin(cookie);
        using (var response = await Start(sentLink, cookie)) await ReadAll(response);
        await Ends(sent, cookie, "sent");
        _length = 40 * Slice;
        List<string> ids = [];
        for (var i = 0; i < WebDownloads.MaxIdlePerDevice; i++) ids.Add((await Interrupted(cookie)).Id);
        Assert.Equal("sent", (await Status(sent, cookie)).State);
        foreach (var id in ids) Assert.Equal("interrupted", (await Status(id, cookie)).State);
        using var again = await Start(sentLink, cookie);
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode);
    }

    /// <summary>The download goes on after its sign-in ran out; signing out afterwards still ends it.</summary>
    [Fact]
    public async Task SigningOutOfASignInThatRanOut_EndsItsDownload()
    {
        _length = 10L << 40;
        var gate = new TaskCompletionSource<HostFileSlice?>();
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => offset >= 2 * Slice ? gate.Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(link, cookie);
        await Handed(id, response, 2 * Slice);
        _time.Advance(DeviceSessions.SessionLifetime + TimeSpan.FromMinutes(1));
        await Post("/api/session/end", new { }, cookie);
        await Assert.ThrowsAnyAsync<Exception>(() => Rest(response));
        Assert.Equal("cancelled", _auth.Downloads!.StatusOf(_id, id)!.State);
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
    public async Task LosingAccess_EndsADownloadThatIsSending_OneThatWasInterrupted_AndALinkNotYetOpened(string how)
    {
        _length = 10L << 40;
        var cookie = SignIn();
        var (sending, link) = await Begin(cookie);
        var (_, unused) = await Begin(cookie);
        var (interrupted, lost, etag) = await Interrupted(cookie);
        using var response = await Start(link, cookie);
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
        Assert.Equal("cancelled", _auth.Downloads.StatusOf(_id, interrupted)!.State);
        Assert.Empty(_auth.Downloads.Devices());
        _store.SetWebDeviceScopes(_id, ["observe", "files"]);
        if (how == "revoked") return;
        if (how == "signed-out") cookie = SignIn();
        using var late = await Start(unused, cookie);
        Assert.Equal(HttpStatusCode.Gone, late.StatusCode);
        using var resumed = await Resume(lost, cookie, etag, "bytes=1-");
        Assert.Equal(HttpStatusCode.Gone, resumed.StatusCode);
    }

    [Fact]
    public async Task ADownload_OutlivesTheTwelveHourSignIn()
    {
        _length = 2 * Slice;
        var gate = new TaskCompletionSource<HostFileSlice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => offset == Slice ? gate.Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(link, cookie);
        // The clock may jump only while the server waits for its host: a piece the browser has not taken by then has waited
        // longer than ReceiverPatience, and rightly breaks the connection.
        await Handed(id, response, Slice);
        _time.Advance(DeviceSessions.SessionLifetime + TimeSpan.FromMinutes(1));
        _auth.Sweep();
        gate.SetResult(null);
        Assert.Equal(_length - Slice, (await Rest(response)).Length);
        await Ends(id, SignIn(), "sent");
    }

    [Fact]
    public async Task ALogThatGrows_IsSentAtTheLengthItWasOffered_AndThePageIsTold()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => { if (offset > 0) (_length, _version) = (_length + 10, _version + "+"); return Task.FromResult<HostFileSlice?>(null); };
        using var response = await Start(link, cookie);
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
        var (id, link) = await Begin(cookie);
        _answer = offset => { if (offset > 0) _version = "v2"; return Task.FromResult<HostFileSlice?>(null); };
        using var response = await Start(link, cookie);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAll(response));
        await Ends(id, cookie, "failed", "changed");
    }

    [Fact]
    public async Task AHostThatIsLost_BreaksTheConnection()
    {
        _length = 3 * Slice;
        var cookie = SignIn();
        var (id, link) = await Begin(cookie);
        _answer = offset => offset > 0 ? Task.FromException<HostFileSlice?>(new IOException("gone")) : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(link, cookie);
        await Assert.ThrowsAnyAsync<Exception>(() => ReadAll(response));
        await Ends(id, cookie, "interrupted", "disconnected");
        // Still away: the browser may ask again later.
        _answer = _ => Task.FromException<HostFileSlice?>(new IOException("gone"));
        using (var away = await Resume(link, cookie, response.Headers.ETag!.ToString(), "bytes=1-"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, away.StatusCode);
        await Ends(id, cookie, "interrupted", "disconnected");
        _answer = null;
        using var back = await Resume(link, cookie, response.Headers.ETag!.ToString(), "bytes=1-");
        Assert.Equal(HttpStatusCode.PartialContent, back.StatusCode);
    }

    [Fact]
    public async Task SigningOutWhileTheHostOpensTheFile_GivesNoLink()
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
        var (id, link) = await Begin(cookie);
        _answer = offset => offset > 0 ? never.Task : Task.FromResult<HostFileSlice?>(null);
        using var response = await Start(link, cookie);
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
        _time.Advance(WebDownloads.LinkLifetime);
        await Begin(cookie);
    }
}
