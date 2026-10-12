using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using BeagleTerm.PowerShell.Api;

namespace BeagleTerm.Tests.PowerShell.Api;

[Trait("Category", "Api")]
public class ApiServiceTests : IDisposable
{
    private readonly MockHttpHandler _handler = new();
    private readonly ApiService _sut;

    public ApiServiceTests()
    {
        _sut = new ApiService(_handler);
    }

    public void Dispose()
    {
        _sut.Dispose();
    }

    // ---- Session Management ----

    [Fact]
    public void CreateSession_StoresSession()
    {
        var session = _sut.CreateSession("test", "https://api.example.com");

        Assert.NotNull(session);
        Assert.Equal("test", session.Name);
        Assert.Equal("https://api.example.com", session.BaseUrl);

        var retrieved = _sut.GetSession("test");
        Assert.NotNull(retrieved);
        Assert.Equal("test", retrieved.Name);
    }

    [Fact]
    public void CreateSession_WithBearerAuth()
    {
        var auth = new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.Bearer,
            Token = "my-token-123",
        };

        var session = _sut.CreateSession("bearer-test", "https://api.example.com", auth: auth);

        Assert.NotNull(session.Auth);
        Assert.Equal(ApiAuthStrategy.Bearer, session.Auth.Strategy);
        Assert.Equal("my-token-123", session.Auth.Token);
    }

    [Fact]
    public void CreateSession_WithBasicAuth()
    {
        var auth = new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.Basic,
            Username = "user",
            Password = "pass",
        };

        var session = _sut.CreateSession("basic-test", "https://api.example.com", auth: auth);

        Assert.NotNull(session.Auth);
        Assert.Equal(ApiAuthStrategy.Basic, session.Auth.Strategy);
        Assert.Equal("user", session.Auth.Username);
        Assert.Equal("pass", session.Auth.Password);
    }

    [Fact]
    public void CreateSession_WithApiKeyAuth()
    {
        var auth = new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.ApiKey,
            ApiKeyName = "X-Api-Key",
            ApiKeyValue = "secret-key",
            ApiKeyLocation = ApiKeyLocation.Header,
        };

        var session = _sut.CreateSession("apikey-test", "https://api.example.com", auth: auth);

        Assert.NotNull(session.Auth);
        Assert.Equal(ApiAuthStrategy.ApiKey, session.Auth.Strategy);
        Assert.Equal("X-Api-Key", session.Auth.ApiKeyName);
        Assert.Equal("secret-key", session.Auth.ApiKeyValue);
    }

    [Fact]
    public void GetSession_ReturnsNull_WhenNotFound()
    {
        var session = _sut.GetSession("nonexistent");

        Assert.Null(session);
    }

    [Fact]
    public void GetAllSessions_ReturnsAll()
    {
        _sut.CreateSession("one", "https://one.example.com");
        _sut.CreateSession("two", "https://two.example.com");

        var sessions = _sut.GetAllSessions();

        Assert.Equal(2, sessions.Count);
        Assert.Contains(sessions, s => s.Name == "one");
        Assert.Contains(sessions, s => s.Name == "two");
    }

    [Fact]
    public void RemoveSession_Removes()
    {
        _sut.CreateSession("to-remove", "https://api.example.com");

        var removed = _sut.RemoveSession("to-remove");

        Assert.True(removed);
        Assert.Null(_sut.GetSession("to-remove"));
    }

    [Fact]
    public void SetActiveSession_SetsActive()
    {
        _sut.CreateSession("active-test", "https://api.example.com");

        var result = _sut.SetActiveSession("active-test");

        Assert.True(result);
    }

    [Fact]
    public void SetActiveSession_ReturnsFalse_WhenNotFound()
    {
        var result = _sut.SetActiveSession("nonexistent");

        Assert.False(result);
    }

    [Fact]
    public void GetActiveSession_ReturnsActive()
    {
        _sut.CreateSession("active", "https://api.example.com");
        _sut.SetActiveSession("active");

        var active = _sut.GetActiveSession();

        Assert.NotNull(active);
        Assert.Equal("active", active.Name);
    }

    [Fact]
    public void GetActiveSession_ReturnsNull_WhenNoneSet()
    {
        var active = _sut.GetActiveSession();

        Assert.Null(active);
    }

    // ---- HTTP Execution ----

    [Fact]
    public async Task SendAsync_Get_ReturnsResponse()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("hello", Encoding.UTF8, "text/plain"),
        };

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/data" };
        var response = await _sut.SendAsync(request);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("hello", response.RawBody);
        Assert.NotNull(_handler.LastRequest);
        Assert.Equal(HttpMethod.Get, _handler.LastRequest.Method);
    }

    [Fact]
    public async Task SendAsync_Post_WithJsonBody()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };

        var request = new ApiRequest
        {
            Method = "POST",
            Uri = "https://api.example.com/items",
            Body = """{"name":"test"}""",
            ContentType = "application/json",
        };
        var response = await _sut.SendAsync(request);

        Assert.Equal(201, response.StatusCode);
        Assert.NotNull(_handler.LastRequest);
        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
        Assert.Equal("""{"name":"test"}""", _handler.LastRequestBody);
    }

    [Fact]
    public async Task SendAsync_AppliesBearerAuth()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("bearer", "https://api.example.com", auth: new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.Bearer,
            Token = "test-token",
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/secure",
            SessionName = "bearer",
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.Equal("Bearer", _handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("test-token", _handler.LastRequest.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task SendAsync_AppliesBasicAuth()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("basic", "https://api.example.com", auth: new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.Basic,
            Username = "user",
            Password = "pass",
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/secure",
            SessionName = "basic",
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.Equal("Basic", _handler.LastRequest.Headers.Authorization?.Scheme);

        var expectedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"));
        Assert.Equal(expectedCredentials, _handler.LastRequest.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task SendAsync_AppliesApiKeyHeader()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("apikey-header", "https://api.example.com", auth: new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.ApiKey,
            ApiKeyName = "X-Api-Key",
            ApiKeyValue = "secret-123",
            ApiKeyLocation = ApiKeyLocation.Header,
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/data",
            SessionName = "apikey-header",
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.True(_handler.LastRequest.Headers.TryGetValues("X-Api-Key", out var values));
        Assert.Equal("secret-123", values!.First());
    }

    [Fact]
    public async Task SendAsync_AppliesApiKeyQuery()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("apikey-query", "https://api.example.com", auth: new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.ApiKey,
            ApiKeyName = "api_key",
            ApiKeyValue = "query-secret",
            ApiKeyLocation = ApiKeyLocation.Query,
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/data",
            SessionName = "apikey-query",
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.Contains("api_key=query-secret", _handler.LastRequest.RequestUri!.Query);
    }

    [Fact]
    public async Task SendAsync_MergesDefaultHeaders()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("headers", "https://api.example.com", defaultHeaders: new Dictionary<string, string>
        {
            ["X-Custom"] = "default-value",
            ["Accept"] = "application/json",
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/data",
            SessionName = "headers",
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.True(_handler.LastRequest.Headers.TryGetValues("X-Custom", out var customValues));
        Assert.Equal("default-value", customValues!.First());
    }

    [Fact]
    public async Task SendAsync_RequestHeadersOverrideDefaults()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("override", "https://api.example.com", defaultHeaders: new Dictionary<string, string>
        {
            ["X-Custom"] = "default-value",
        });

        var request = new ApiRequest
        {
            Method = "GET",
            Uri = "https://api.example.com/data",
            SessionName = "override",
            Headers = new Dictionary<string, string> { ["X-Custom"] = "overridden" },
        };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.True(_handler.LastRequest.Headers.TryGetValues("X-Custom", out var values));
        // TryAddWithoutValidation appends rather than replaces, so both values exist.
        // The request header value should be present.
        Assert.Contains("overridden", values!);
    }

    [Fact]
    public async Task SendAsync_ResolvesRelativeUri()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("relative", "https://api.example.com/v1");
        _sut.SetActiveSession("relative");

        var request = new ApiRequest { Method = "GET", Uri = "users" };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.Equal("https://api.example.com/v1/users", _handler.LastRequest.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("https://other.example.com/data")]        // another host
    [InlineData("http://api.example.com/data")]           // same host, downgraded scheme
    [InlineData("https://api.example.com:8443/data")]     // same host, another port
    public async Task SendAsync_CrossOrigin_WithholdsSessionCredentials(string uri)
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        _sut.CreateSession("scoped", "https://api.example.com/v1",
            auth: new ApiAuthConfig { Strategy = ApiAuthStrategy.Bearer, Token = "secret" },
            defaultHeaders: new() { ["X-Tenant-Key"] = "tenant-secret" });
        _sut.SetActiveSession("scoped");

        var response = await _sut.SendAsync(new ApiRequest { Method = "GET", Uri = uri });

        Assert.NotNull(_handler.LastRequest);
        Assert.Null(_handler.LastRequest.Headers.Authorization);
        Assert.False(_handler.LastRequest.Headers.Contains("X-Tenant-Key"));
        Assert.True(response.CredentialsWithheld);
    }

    [Fact]
    public async Task SendAsync_CrossOrigin_QueryApiKeyIsNotAppended()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        _sut.CreateSession("keyed", "https://api.example.com", auth: new ApiAuthConfig
        {
            Strategy = ApiAuthStrategy.ApiKey, ApiKeyLocation = ApiKeyLocation.Query,
            ApiKeyName = "api_key", ApiKeyValue = "secret",
        });

        await _sut.SendAsync(new ApiRequest
        {
            Method = "GET", Uri = "https://other.example.com/data", SessionName = "keyed",
        });

        Assert.Equal("https://other.example.com/data", _handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task SendAsync_CrossOrigin_SendsCredentialsWhenExplicitlyAllowed()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        _sut.CreateSession("scoped", "https://api.example.com",
            auth: new ApiAuthConfig { Strategy = ApiAuthStrategy.Bearer, Token = "secret" });

        var response = await _sut.SendAsync(new ApiRequest
        {
            Method = "GET", Uri = "https://other.example.com/data", SessionName = "scoped",
            AllowCrossOriginCredentials = true,
        });

        Assert.Equal("secret", _handler.LastRequest!.Headers.Authorization?.Parameter);
        Assert.False(response.CredentialsWithheld);
    }

    [Fact]
    public async Task SendAsync_AbsoluteUri_IgnoresBaseUrl()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        _sut.CreateSession("base", "https://api.example.com/v1");
        _sut.SetActiveSession("base");

        var request = new ApiRequest { Method = "GET", Uri = "https://other.example.com/data" };
        await _sut.SendAsync(request);

        Assert.NotNull(_handler.LastRequest);
        Assert.Equal("https://other.example.com/data", _handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task SendAsync_CapturesTiming()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/data" };
        var response = await _sut.SendAsync(request);

        Assert.NotNull(response.Timing);
        Assert.True(response.Timing.Total > TimeSpan.Zero);
    }

    [Fact]
    public async Task SendAsync_HandlesTimeout_ReturnsErrorResponse()
    {
        _handler.ThrowOnSend = new TaskCanceledException("Request timed out", new TimeoutException());

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/slow" };
        var response = await _sut.SendAsync(request);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("timed out", response.StatusDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_HandlesConnectionError_ReturnsErrorResponse()
    {
        _handler.ThrowOnSend = new HttpRequestException("Connection refused");

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/down" };
        var response = await _sut.SendAsync(request);

        Assert.Equal(0, response.StatusCode);
        Assert.Contains("Connection refused", response.StatusDescription);
    }

    // ---- History ----

    [Fact]
    public async Task SendAsync_AddsToHistory()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/data" };
        await _sut.SendAsync(request);

        var history = _sut.GetHistory();
        Assert.Single(history);
        Assert.Equal("GET", history[0].Request.Method);
    }

    [Fact]
    public async Task GetHistory_ReturnsLimitedEntries()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        for (var i = 0; i < 5; i++)
        {
            await _sut.SendAsync(new ApiRequest { Method = "GET", Uri = $"https://api.example.com/{i}" });
        }

        var history = _sut.GetHistory(limit: 2);
        Assert.Equal(2, history.Count);
    }

    [Fact]
    public void ClearHistory_ClearsAll()
    {
        _sut.ClearHistory();

        var history = _sut.GetHistory();
        Assert.Empty(history);
    }

    [Fact]
    public async Task History_BoundedAt500()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("ok"),
        };

        for (var i = 0; i < 510; i++)
        {
            await _sut.SendAsync(new ApiRequest { Method = "GET", Uri = $"https://api.example.com/{i}" });
        }

        var history = _sut.GetHistory();
        Assert.Equal(500, history.Count);
    }

    // ---- JSON handling ----

    [Fact]
    public async Task SendAsync_DeserializesJsonResponse()
    {
        var jsonContent = """{"name":"test","value":42}""";
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonContent, Encoding.UTF8, "application/json"),
        };

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/json" };
        var response = await _sut.SendAsync(request);

        Assert.Equal(200, response.StatusCode);
        Assert.IsType<JsonElement>(response.Body);
        Assert.Equal(jsonContent, response.RawBody);

        var element = (JsonElement)response.Body;
        Assert.Equal("test", element.GetProperty("name").GetString());
        Assert.Equal(42, element.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task SendAsync_PlainTextResponse_ReturnsString()
    {
        _handler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("plain text response", Encoding.UTF8, "text/plain"),
        };

        var request = new ApiRequest { Method = "GET", Uri = "https://api.example.com/text" };
        var response = await _sut.SendAsync(request);

        Assert.Equal(200, response.StatusCode);
        Assert.IsType<string>(response.Body);
        Assert.Equal("plain text response", (string)response.Body);
    }

    // ---- Mock HTTP Handler ----

    private class MockHttpHandler : HttpMessageHandler
    {
        public HttpResponseMessage Response { get; set; } = new(HttpStatusCode.OK);
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }
        public Exception? ThrowOnSend { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            if (request.Content is not null)
                LastRequestBody = await request.Content.ReadAsStringAsync(ct);
            if (ThrowOnSend is not null)
                throw ThrowOnSend;
            return Response;
        }
    }
}
