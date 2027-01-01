using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.SessionServer.Capabilities.Http;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// Sending a request definition: what reaches the wire, variable and secret resolution, and that a
/// secret's value never comes back out — not in the reply, the echoed request, or the history.
/// </summary>
public sealed class HttpRequestRunnerTests : IDisposable
{
    private const string SecretValue = "s3cr3t-value-123";
    private readonly RecordingHandler _handler = new();
    private readonly HttpRequestRunner _runner;

    public HttpRequestRunnerTests()
    {
        _runner = new HttpRequestRunner(
            new ApiService(_handler),
            name => name == "API_TOKEN" ? SecretValue : null,
            redactHeld: text => text.Replace(SecretValue, "[held]", StringComparison.Ordinal));
    }

    public void Dispose() => _runner.Dispose();

    private static string AllText(object o) => JsonSerializer.Serialize(o, HttpRequestRunner.Json);

    [Fact]
    public async Task Send_BuildsTheWireRequest()
    {
        var spec = new HttpRequestSpec
        {
            Method = "PUT",
            Url = "example.test/items",
            Query = [new HttpKeyValue { Name = "a", Value = "1" }, new HttpKeyValue { Name = "off", Value = "x", Enabled = false }],
            Headers = [new HttpKeyValue { Name = "X-One", Value = "1" }, new HttpKeyValue { Name = "Content-Type", Value = "application/xml" }],
            Body = new HttpBodySpec { Mode = HttpBodyModes.Raw, Text = "<a/>" },
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "u", Password = "p" },
        };

        var result = await _runner.SendAsync(spec, null, CancellationToken.None);

        Assert.Equal(200, result.Response.Status);
        var sent = _handler.Last!;
        Assert.Equal(HttpMethod.Put, sent.Method);
        // curl's default scheme for a bare host.
        Assert.Equal("http://example.test/items?a=1", sent.RequestUri!.AbsoluteUri);
        Assert.Equal("1", sent.Headers.GetValues("X-One").Single());
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p")), sent.Headers.Authorization!.ToString());
        Assert.Equal("application/xml", sent.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("<a/>", _handler.LastBody);
    }

    [Fact]
    public async Task Send_FormAndMultipartAndJson()
    {
        await _runner.SendAsync(new HttpRequestSpec
        {
            Method = "POST", Url = "https://x.test",
            Body = new HttpBodySpec { Mode = HttpBodyModes.Form, Fields = [new HttpKeyValue { Name = "q", Value = "a b&c" }] },
        }, null, CancellationToken.None);
        Assert.Equal("q=a%20b%26c", _handler.LastBody);
        Assert.Equal("application/x-www-form-urlencoded", _handler.Last!.Content!.Headers.ContentType!.MediaType);

        await _runner.SendAsync(new HttpRequestSpec
        {
            Method = "POST", Url = "https://x.test",
            Body = new HttpBodySpec { Mode = HttpBodyModes.Multipart, Fields = [new HttpKeyValue { Name = "n", Value = "v" }] },
        }, null, CancellationToken.None);
        Assert.Equal("multipart/form-data", _handler.Last!.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("name=\"n\"\r\n\r\nv\r\n", _handler.LastBody);

        await _runner.SendAsync(new HttpRequestSpec
        {
            Method = "POST", Url = "https://x.test",
            Body = new HttpBodySpec { Mode = HttpBodyModes.Json, Text = "{}" },
        }, null, CancellationToken.None);
        Assert.Equal("application/json", _handler.Last!.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("application/json", _handler.Last.Headers.Accept.Single().MediaType);
    }

    [Fact]
    public async Task Variables_ComeFromTheEnvironment_SecretsFromTheHost()
    {
        var env = new HttpEnvironment
        {
            Name = "dev",
            Variables =
            [
                new HttpKeyValue { Name = "base", Value = "https://api.test" },
                new HttpKeyValue { Name = "token", Value = "{{secret:API_TOKEN}}" },
            ],
        };
        var spec = new HttpRequestSpec
        {
            Url = "{{base}}/me",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = "{{token}}" },
        };

        var result = await _runner.SendAsync(spec, env, CancellationToken.None);

        Assert.Equal("https://api.test/me", _handler.Last!.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer " + SecretValue, _handler.Last.Headers.Authorization!.ToString());
        // What comes back is the template.
        Assert.Equal("{{token}}", result.Request.Auth.Token);
        Assert.DoesNotContain(SecretValue, AllText(result));
    }

    [Fact]
    public async Task WithoutAnEnvironment_PlainVariablesAreLiteral_SecretsStillResolve()
    {
        var spec = new HttpRequestSpec
        {
            Url = "https://x.test/{{notavar}}",
            Headers = [new HttpKeyValue { Name = "Authorization", Value = "Bearer {{secret:API_TOKEN}}" }],
        };
        await _runner.SendAsync(spec, null, CancellationToken.None);
        Assert.Contains("notavar", _handler.Last!.RequestUri!.OriginalString);
        Assert.Equal("Bearer " + SecretValue, _handler.Last.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public async Task ATypedValueAroundASecret_IsMaskedWhole()
    {
        _handler.Respond = req => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(req.Headers.GetValues("X").Single()) };
        var env = new HttpEnvironment { Name = "e", Variables = [new HttpKeyValue { Name = "token", Value = "typed-{{secret:API_TOKEN}}" }] };

        var result = await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://echo.test",
            Headers = [new HttpKeyValue { Name = "X", Value = "{{secret:API_TOKEN}} {{token}}" }],
        }, env, CancellationToken.None);

        Assert.Equal("[secret] [secret]", result.Response.Body);
    }

    [Fact]
    public async Task MissingVariablesAndSecrets_FailByName_AndSendNothing()
    {
        var env = new HttpEnvironment { Name = "e" };
        var result = await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://x.test/{{nope}}",
            Headers = [new HttpKeyValue { Name = "X", Value = "{{secret:NOT_HELD}}" }],
        }, env, CancellationToken.None);

        Assert.Null(_handler.Last);
        Assert.Equal(0, result.Response.Status);
        Assert.Contains("nope", result.Response.Error);
        Assert.Contains("secret:NOT_HELD", result.Response.Error);
    }

    [Fact]
    public async Task AnEchoedSecret_IsRedactedFromTheResponse_AndHistoryHoldsTheTemplate()
    {
        _handler.Respond = req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"auth\":\"" + req.Headers.Authorization + "\"}", Encoding.UTF8, "application/json"),
            Headers = { { "X-Echo", req.Headers.Authorization!.ToString() } },
        };

        var result = await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://echo.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = "{{secret:API_TOKEN}}" },
        }, null, CancellationToken.None);

        Assert.DoesNotContain(SecretValue, AllText(result));
        Assert.Contains("[secret]", result.Response.Body);

        var history = _runner.History(10);
        Assert.Single(history);
        Assert.Null(history[0].Request);
        var entry = _runner.HistoryEntry(history[0].Id, includeCredentials: true)!;
        Assert.Equal("{{secret:API_TOKEN}}", entry.Request!.Auth.Token);
        Assert.DoesNotContain(SecretValue, AllText(entry));
    }

    [Theory]
    [InlineData("u", "{{secret:API_TOKEN}}")]
    [InlineData("{{secret:API_TOKEN}}", "")]
    [InlineData("~~~???", "{{secret:API_TOKEN}}")] // has a + and a /
    public async Task AnEchoedBasicSignIn_MadeFromASecret_IsRedacted(string username, string password)
    {
        string V(string s) => s.Replace("{{secret:API_TOKEN}}", SecretValue);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(V(username) + ":" + V(password)));
        _handler.Respond = req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{req.Headers.Authorization} {encoded.TrimEnd('=')} {Uri.EscapeDataString(encoded)} {JsonSerializer.Serialize(encoded)}"),
            Headers = { { "X-Echo", req.Headers.Authorization!.ToString() } },
        };

        var result = await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://echo.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = username, Password = password },
        }, null, CancellationToken.None);

        Assert.Equal("Basic " + encoded, _handler.Last!.Headers.Authorization!.ToString());
        Assert.StartsWith("Basic [secret]", result.Response.Body);
        Assert.DoesNotContain(encoded.TrimEnd('='), result.Response.Body);
        Assert.DoesNotContain(Uri.EscapeDataString(encoded.TrimEnd('=')), result.Response.Body);
        Assert.DoesNotContain(JsonSerializer.Serialize(encoded.TrimEnd('=')).Trim('"'), result.Response.Body);
        Assert.StartsWith("Basic [secret]", result.Response.Headers.Single(h => h.Name == "X-Echo").Value);
    }

    [Fact]
    public async Task AnEchoedBasicSignIn_TypedByTheUser_IsShown()
    {
        _handler.Respond = req => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(req.Headers.Authorization!.ToString()) };
        var result = await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://echo.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "u", Password = "p" },
        }, null, CancellationToken.None);
        Assert.Equal("Basic dTpw", result.Response.Body);
    }

    [Fact]
    public async Task TheHistoryList_ShowsAUrlWithoutTheCredentialsInItsQuery()
    {
        await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://x.test/a?token=made-up-1",
            Query = [new HttpKeyValue { Name = "api_key", Value = "made-up-2" }, new HttpKeyValue { Name = "page", Value = "2" }],
        }, null, CancellationToken.None);
        var listed = _runner.History(1)[0];
        Assert.DoesNotContain("made-up", listed.Url);
        Assert.Contains("page=2", listed.Url);
        Assert.Contains("made-up-2", AllText(_runner.HistoryEntry(listed.Id, includeCredentials: true)!));
    }

    [Fact]
    public async Task History_RedactsCredentialsUnlessAsked_AndIsBounded()
    {
        await _runner.SendAsync(new HttpRequestSpec
        {
            Url = "https://x.test",
            Headers = [new HttpKeyValue { Name = "Authorization", Value = "Bearer typed-token" }, new HttpKeyValue { Name = "Cookie", Value = "sid=1" }],
        }, null, CancellationToken.None);
        var id = _runner.History(1)[0].Id;

        var shown = _runner.HistoryEntry(id, includeCredentials: false)!;
        Assert.DoesNotContain("typed-token", AllText(shown));
        Assert.DoesNotContain("sid=1", AllText(shown));
        Assert.Contains("typed-token", AllText(_runner.HistoryEntry(id, includeCredentials: true)!));

        for (var i = 0; i < HttpRequestRunner.MaxHistory + 5; i++)
            await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test/" + i }, null, CancellationToken.None);
        Assert.Equal(HttpRequestRunner.MaxHistory, _runner.History(int.MaxValue).Count);
        Assert.EndsWith("/" + (HttpRequestRunner.MaxHistory + 4), _runner.History(1)[0].Url);
    }

    [Theory]
    [InlineData("https://user:typed-pw@x.test/a")]
    [InlineData("user:typed-pw@x.test/a")]
    public async Task History_ShowsAUrlWithoutItsPassword_AndKeepsItForOpening(string url)
    {
        await _runner.SendAsync(new HttpRequestSpec { Url = url }, null, CancellationToken.None);

        var listed = _runner.History(1)[0];
        Assert.Equal(url.Replace(":typed-pw", ""), listed.Url);
        Assert.DoesNotContain("typed-pw", AllText(_runner.HistoryEntry(listed.Id, includeCredentials: false)!));
        Assert.Equal(url, _runner.HistoryEntry(listed.Id, includeCredentials: true)!.Request!.Url);
    }

    // ---- cookies: one runner serves every caller, so each test uses the real handler ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACookieSetForOneRequest_IsNotSentWithTheNext(bool insecure)
    {
        using var site = new CookieSite();
        using var runner = new HttpRequestRunner(new ApiService(), _ => null, text => text);

        var first = await runner.SendAsync(new HttpRequestSpec { Url = site.Url("/set"), Insecure = insecure }, null, CancellationToken.None);
        var second = await runner.SendAsync(new HttpRequestSpec { Url = site.Url("/page"), Insecure = insecure }, null, CancellationToken.None);

        Assert.Equal((200, 200), (first.Response.Status, second.Response.Status));
        Assert.Contains(first.Response.Headers, h => h.Name == "Set-Cookie" && h.Value.StartsWith("sid=made-up", StringComparison.Ordinal));
        Assert.Equal([("/set", ""), ("/page", "")], site.Requests);
    }

    [Fact]
    public async Task ACookieSetOnARedirect_ReachesTheNextHop_BesideATypedOne_AndEndsWithTheRequest()
    {
        using var site = new CookieSite();
        using var runner = new HttpRequestRunner(new ApiService(), _ => null, text => text);
        HttpRequestSpec To(string path) => new()
        {
            Url = site.Url(path),
            FollowRedirects = true,
            Headers = [new HttpKeyValue { Name = "Cookie", Value = "typed=1" }],
        };

        await runner.SendAsync(To("/redirect"), null, CancellationToken.None);
        await runner.SendAsync(To("/page"), null, CancellationToken.None);

        Assert.Equal([("/redirect", "typed=1"), ("/page", "typed=1; sid=made-up"), ("/page", "typed=1")], site.Requests);
    }

    [Fact]
    public async Task TransportFailure_IsAnAllowlistedMessage()
    {
        _handler.Throw = new HttpRequestException("Connection refused (internal.host:9 /secret/path)");
        var result = await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test" }, null, CancellationToken.None);
        Assert.Equal(0, result.Response.Status);
        Assert.Equal("Connection refused", result.Response.Error);
        Assert.Equal(7, result.ExitCode);
    }

    [Fact]
    public async Task FailOnError_Exits22()
    {
        _handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        Assert.Equal(22, (await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test", FailOnError = true }, null, default)).ExitCode);
        Assert.Equal(0, (await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test" }, null, default)).ExitCode);
    }

    [Fact]
    public async Task Timeout_IsReportedAsATimeout()
    {
        _handler.Delay = TimeSpan.FromSeconds(30);
        var result = await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test", TimeoutSeconds = 0.2 }, null, default);
        Assert.Equal("Request timed out", result.Response.Error);
        Assert.Equal(28, result.ExitCode);
    }

    [Fact]
    public async Task Redirects_AreFollowedOnlyWhenAsked()
    {
        _handler.Respond = req => req.RequestUri!.AbsolutePath == "/start"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://x.test/end") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("end") };

        Assert.Equal(302, (await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test/start" }, null, default)).Response.Status);
        var followed = await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test/start", FollowRedirects = true }, null, default);
        Assert.Equal(200, followed.Response.Status);
        Assert.Equal("end", followed.Response.Body);
    }

    [Fact]
    public async Task InsecureIsEchoedOnTheResponse()
    {
        var result = await _runner.SendAsync(new HttpRequestSpec { Url = "https://x.test", Insecure = true }, null, default);
        Assert.True(result.Response.Insecure);
    }

    /// <summary>
    /// A loopback site that records each request's path and Cookie header. <c>/set</c> and <c>/redirect</c>
    /// answer with a cookie, the latter on a redirect to <c>/page</c>.
    /// </summary>
    private sealed class CookieSite : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = TestTimeouts.HangToken();

        public ConcurrentQueue<(string Path, string Cookie)> Requests { get; } = new();

        public CookieSite()
        {
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{path}";

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var socket = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var path = (await reader.ReadLineAsync(_stop.Token))!.Split(' ')[1];
                    var cookies = new List<string>();
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                        if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) cookies.Add(line["Cookie:".Length..].Trim());
                    Requests.Enqueue((path, string.Join(" | ", cookies)));

                    var status = path == "/redirect" ? "302 Found\r\nLocation: /page" : "200 OK";
                    var set = path is "/set" or "/redirect" ? "Set-Cookie: sid=made-up; Path=/; HttpOnly\r\n" : "";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\n{set}Content-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }
        public Exception? Throw { get; set; }
        public TimeSpan Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Throw is not null) throw Throw;
            return Respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }
}
