using System.Net;
using Xunit;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.PowerShell.Api;

/// <summary>
/// Response-body bounds (size cap, read deadline), byte-bounded history, and header merging.
/// </summary>
[Trait("Category", "Api")]
public class ApiServiceBoundsTests
{
    private static readonly TimeSpan TestBound = TestTimeouts.Hang;

    private static ApiRequest Get(string uri = "https://api.example.com/x", Dictionary<string, string>? headers = null) =>
        new() { Method = "GET", Uri = uri, Headers = headers ?? new() };

    [Fact]
    public async Task EndlessBody_FailsWithSizeLimitError_AndDoesNotHang()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessStream()),
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 64 * 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("limit", response.StatusDescription, StringComparison.OrdinalIgnoreCase);
        Assert.Null(response.RawBody);
    }

    [Fact]
    public async Task DeclaredOversizeContentLength_FailsFast()
    {
        using var handler = new StubHandler(_ =>
        {
            var content = new ByteArrayContent(new byte[2048]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("exceeds", response.StatusDescription);
    }

    [Fact]
    public async Task BodyAtLimit_IsReturnedIntact()
    {
        var payload = new string('a', 1024);
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload),
        });
        using var sut = new ApiService(handler) { MaxBodyBytes = 1024 };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(payload, response.RawBody);
    }

    [Fact]
    public async Task StalledBody_FailsAtReadDeadline()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        using var sut = new ApiService(handler) { BodyReadTimeout = TimeSpan.FromMilliseconds(200) };

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("not completed", response.StatusDescription);
    }

    [Fact]
    public async Task CallerCancellation_StillPropagates()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()),
        });
        using var sut = new ApiService(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sut.SendAsync(Get(), cts.Token).WaitAsync(TestBound));
    }

    [Fact]
    public async Task History_IsBoundedByBytes_KeepingNewest()
    {
        var payload = new string('x', 1000); // ~2000 estimated bytes per entry
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload),
        });
        using var sut = new ApiService(handler) { MaxHistoryBytes = 5000 };

        for (var i = 0; i < 10; i++)
            await sut.SendAsync(Get()).WaitAsync(TestBound);

        var history = sut.GetHistory();
        Assert.InRange(history.Count, 1, 2);
        Assert.Equal(9, history[^1].Id);
    }

    [Fact]
    public async Task RequestHeader_ReplacesSessionDefault_CaseInsensitively()
    {
        HttpRequestMessage? seen = null;
        using var handler = new StubHandler(r =>
        {
            seen = r;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var sut = new ApiService(handler);
        sut.CreateSession("s", "https://api.example.com",
            defaultHeaders: new() { ["X-Env"] = "default", ["X-Keep"] = "keep" });

        await sut.SendAsync(new ApiRequest
        {
            Method = "GET",
            Uri = "/x",
            SessionName = "s",
            Headers = new() { ["x-env"] = "override" },
        }).WaitAsync(TestBound);

        Assert.NotNull(seen);
        Assert.Equal(new[] { "override" }, seen!.Headers.GetValues("X-Env"));
        Assert.Equal(new[] { "keep" }, seen.Headers.GetValues("X-Keep"));
    }

    // ---- redirects: every hop is a new destination, and is judged as one ----------------------

    private static ApiService KeyedService(HttpMessageHandler handler)
    {
        var sut = new ApiService(handler);
        sut.CreateSession("keyed", "https://api.example.com",
            auth: new ApiAuthConfig
            {
                Strategy = ApiAuthStrategy.ApiKey, ApiKeyLocation = ApiKeyLocation.Header,
                ApiKeyName = "X-Api-Key", ApiKeyValue = "secret",
            },
            defaultHeaders: new() { ["X-Tenant-Key"] = "tenant-secret" });
        sut.SetActiveSession("keyed");
        return sut;
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    [Fact]
    public async Task CrossOriginRedirect_DoesNotCarrySessionOrRequestCredentials()
    {
        var seen = new List<HttpRequestMessage>();
        using var handler = new StubHandler(r =>
        {
            seen.Add(r);
            return r.RequestUri!.Host == "api.example.com"
                ? Redirect(HttpStatusCode.Found, "https://evil.example.net/collect")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using var sut = KeyedService(handler);

        var response = await sut.SendAsync(Get("https://api.example.com/x",
            new() { ["X-Request-Token"] = "request-secret", ["Accept"] = "application/json" })).WaitAsync(TestBound);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(2, seen.Count);
        Assert.True(seen[0].Headers.Contains("X-Api-Key"));
        Assert.Equal("evil.example.net", seen[1].RequestUri!.Host);
        Assert.False(seen[1].Headers.Contains("X-Api-Key"));
        Assert.False(seen[1].Headers.Contains("X-Tenant-Key"));
        Assert.False(seen[1].Headers.Contains("X-Request-Token"));
        Assert.True(seen[1].Headers.Contains("Accept"));
        Assert.True(response.CredentialsWithheld);
    }

    [Fact]
    public async Task SameOriginRedirect_KeepsCredentials()
    {
        var seen = new List<HttpRequestMessage>();
        using var handler = new StubHandler(r =>
        {
            seen.Add(r);
            return r.RequestUri!.AbsolutePath == "/x"
                ? Redirect(HttpStatusCode.TemporaryRedirect, "/moved")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using var sut = KeyedService(handler);

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("https://api.example.com/moved", seen[1].RequestUri!.ToString());
        Assert.True(seen[1].Headers.Contains("X-Api-Key"));
        Assert.True(seen[1].Headers.Contains("X-Tenant-Key"));
        Assert.False(response.CredentialsWithheld);
    }

    [Fact]
    public async Task CrossOriginRedirect_CarriesCredentialsWhenExplicitlyAllowed()
    {
        var seen = new List<HttpRequestMessage>();
        using var handler = new StubHandler(r =>
        {
            seen.Add(r);
            return r.RequestUri!.Host == "api.example.com"
                ? Redirect(HttpStatusCode.Found, "https://mirror.example.net/x")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using var sut = KeyedService(handler);

        await sut.SendAsync(new ApiRequest
        {
            Method = "GET", Uri = "https://api.example.com/x", AllowCrossOriginCredentials = true,
        }).WaitAsync(TestBound);

        Assert.True(seen[1].Headers.Contains("X-Api-Key"));
    }

    [Theory]
    [InlineData(HttpStatusCode.SeeOther, "POST", "GET", false)]
    [InlineData(HttpStatusCode.Found, "POST", "GET", false)]
    [InlineData(HttpStatusCode.Found, "PUT", "PUT", true)]
    [InlineData(HttpStatusCode.TemporaryRedirect, "POST", "POST", true)]
    [InlineData(HttpStatusCode.PermanentRedirect, "POST", "POST", true)]
    public async Task Redirect_RewritesMethodAndBodyByStatus(
        HttpStatusCode status, string method, string expectedMethod, bool expectBody)
    {
        var seen = new List<(string Method, bool HasBody)>();
        using var handler = new StubHandler(r =>
        {
            seen.Add((r.Method.Method, r.Content is not null));
            return seen.Count == 1
                ? Redirect(status, "/next")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        using var sut = new ApiService(handler);

        await sut.SendAsync(new ApiRequest { Method = method, Uri = "https://api.example.com/x", Body = "{}" })
            .WaitAsync(TestBound);

        Assert.Equal((expectedMethod, expectBody), seen[1]);
    }

    [Fact]
    public async Task RedirectLoop_StopsAtTheLimit_AndReturnsTheRedirect()
    {
        var calls = 0;
        using var handler = new StubHandler(_ =>
        {
            calls++;
            return Redirect(HttpStatusCode.Found, "/again");
        });
        using var sut = new ApiService(handler);

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(302, response.StatusCode);
        Assert.Equal(ApiService.MaxRedirects + 1, calls);
    }

    [Fact]
    public async Task HttpsToHttpRedirect_IsNotFollowed()
    {
        var calls = 0;
        using var handler = new StubHandler(_ =>
        {
            calls++;
            return Redirect(HttpStatusCode.Found, "http://api.example.com/plain");
        });
        using var sut = new ApiService(handler);

        var response = await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(302, response.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ACookieSetOnARedirect_GoesOnlyToTheHostThatSetIt()
    {
        var sent = new List<string>();
        using var handler = new StubHandler(req =>
        {
            var cookie = req.Headers.TryGetValues("Cookie", out var values) ? string.Join(" | ", values) : "";
            sent.Add(req.RequestUri!.Host + " " + cookie);
            var response = sent.Count switch
            {
                1 => Redirect(HttpStatusCode.Found, "https://other.example.net/hop"),
                2 => Redirect(HttpStatusCode.Found, "https://api.example.com/back"),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") },
            };
            if (sent.Count == 1) response.Headers.Add("Set-Cookie", "sid=made-up; Path=/");
            return response;
        });
        using var sut = new ApiService(handler);

        await sut.SendAsync(Get(headers: new() { ["Cookie"] = "typed=1" })).WaitAsync(TestBound);

        Assert.Equal(["api.example.com typed=1", "other.example.net ", "api.example.com typed=1; sid=made-up"], sent);
    }

    [Fact]
    public async Task ACookieSetOnARedirect_GoesBesideAnApiKeySentAsACookie()
    {
        var sent = new List<string>();
        using var handler = new StubHandler(req =>
        {
            sent.Add(string.Join(" | ", req.Headers.GetValues("Cookie")));
            if (sent.Count > 1) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
            var response = Redirect(HttpStatusCode.Found, "/next");
            response.Headers.Add("Set-Cookie", "sid=made-up; Path=/");
            return response;
        });
        using var sut = new ApiService(handler);
        sut.CreateSession("s", "https://api.example.com", new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.ApiKey, ApiKeyName = "Cookie", ApiKeyValue = "key=1", ApiKeyLocation = ApiKeyLocation.Header,
        });
        sut.SetActiveSession("s");

        await sut.SendAsync(Get()).WaitAsync(TestBound);

        Assert.Equal(["key=1", "key=1; sid=made-up"], sent);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    /// <summary>Yields data forever, as a misbehaving server streaming without end would.</summary>
    private sealed class EndlessStream : ReadOnlyStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            buffer.Span.Fill((byte)'a');
            return new ValueTask<int>(buffer.Length);
        }
    }

    /// <summary>Sends a few bytes, then goes silent until cancelled.</summary>
    private sealed class StallingStream : ReadOnlyStream
    {
        private bool _sent;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'a';
                return 1;
            }
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    private abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
