using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.App.Handlers;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The command round trip behind `bctl browser` and the MCP browser tools: the hub sends
/// browser:command, the window answers browser:result, and only a reply carrying the call's own
/// correlation id completes it.
/// </summary>
public sealed class BrowserHubTests : IDisposable
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;

    private readonly Transport _transport = new();
    private readonly BrowserHub _hub;
    private readonly BrowserMessageHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public BrowserHubTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _hub = new BrowserHub(sender);
        _handler = new BrowserMessageHandler(sender, _hub);
        _handler.Register((type, fn) => _routes[type] = fn);
    }

    public void Dispose() => _hub.Dispose();

    private sealed class Transport : IMessageTransport
    {
        public ConcurrentQueue<JsonElement> Sent { get; } = new();
        public event Action<string>? MessageReceived;
        public void Send(string message) => Sent.Enqueue(JsonDocument.Parse(message).RootElement.Clone());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        internal void Suppress() => MessageReceived?.Invoke("");
    }

    private async Task<JsonElement> NextSentAsync(string type)
    {
        var until = DateTime.UtcNow + Bound;
        while (DateTime.UtcNow < until)
        {
            foreach (var m in _transport.Sent)
                if (m.GetProperty("type").GetString() == type) return m.GetProperty("payload");
            await Task.Delay(10);
        }
        throw new TimeoutException($"no {type} was sent");
    }

    private Task Route(string type, string json) => _routes[type](JsonDocument.Parse(json).RootElement.Clone());

    [Fact]
    public async Task Call_CompletesOnTheReplyCarryingItsCorrelationId()
    {
        var call = _hub.CallAsync("click", "p1", JsonDocument.Parse("{\"selector\":\"#go\"}").RootElement, null, CancellationToken.None);
        var sent = await NextSentAsync("browser:command");
        Assert.Equal("click", sent.GetProperty("cmd").GetString());
        Assert.Equal("p1", sent.GetProperty("panelId").GetString());
        Assert.Equal("#go", sent.GetProperty("args").GetProperty("selector").GetString());
        var id = sent.GetProperty("correlationId").GetString();

        await Route("browser:result", $"{{\"correlationId\":\"{id}\",\"ok\":true,\"result\":{{\"clicked\":true}}}}");

        var result = await call.WaitAsync(Bound);
        Assert.True(result.GetProperty("clicked").GetBoolean());
        Assert.Equal(0, _hub.PendingCount);
    }

    [Fact]
    public async Task Reply_ForAnotherCall_DoesNotCompleteThisOne()
    {
        var call = _hub.CallAsync("text", null, null, TimeSpan.FromMilliseconds(300), CancellationToken.None);
        await NextSentAsync("browser:command");

        await Route("browser:result", "{\"correlationId\":\"someone-else\",\"ok\":true,\"result\":1}");
        await Route("browser:result", "{\"ok\":true,\"result\":1}");
        await Route("browser:result", "{\"correlationId\":\"\",\"ok\":true,\"result\":1}");

        await Assert.ThrowsAsync<ControlCommandException>(() => call);
    }

    [Fact]
    public async Task PageError_SurfacesAsACommandFailureWithItsMessage()
    {
        var call = _hub.CallAsync("click", null, null, null, CancellationToken.None);
        var id = (await NextSentAsync("browser:command")).GetProperty("correlationId").GetString();

        await Route("browser:result", $"{{\"correlationId\":\"{id}\",\"ok\":false,\"error\":\"no element matches #nope\"}}");

        var ex = await Assert.ThrowsAsync<ControlCommandException>(() => call);
        Assert.Equal("no element matches #nope", ex.Message);
    }

    [Fact]
    public async Task NoWindowAnswering_FailsWithAMessageThatSaysSo()
    {
        var ex = await Assert.ThrowsAsync<ControlCommandException>(() =>
            _hub.CallAsync("list", null, null, TimeSpan.FromMilliseconds(100), CancellationToken.None));
        Assert.Contains("No BeagleTerm window answered", ex.Message);
        Assert.Equal(0, _hub.PendingCount);
    }

    [Fact]
    public async Task Cancellation_ReleasesThePendingCall()
    {
        using var cts = new CancellationTokenSource();
        var call = _hub.CallAsync("list", null, null, null, cts.Token);
        await NextSentAsync("browser:command");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(0, _hub.PendingCount);
    }

    [Fact]
    public async Task Dispose_FailsCallsStillWaiting()
    {
        var call = _hub.CallAsync("list", null, null, null, CancellationToken.None);
        await NextSentAsync("browser:command");
        _hub.Dispose();
        await Assert.ThrowsAsync<ControlCommandException>(() => call);
    }

    [Fact]
    public async Task ProxyRequest_RepliesWithTheProxyUrl_EchoingItsIds()
    {
        await Route("browser:proxy", "{\"correlationId\":\"c1\",\"url\":\"http://127.0.0.1:9/docs?a=1\"}");
        var reply = await NextSentAsync("browser:proxy:result");
        Assert.Equal("c1", reply.GetProperty("correlationId").GetString());
        Assert.Equal("http://127.0.0.1:9", reply.GetProperty("origin").GetString());
        Assert.StartsWith("http://127.0.0.1:", reply.GetProperty("proxyUrl").GetString());
        Assert.EndsWith("/docs?a=1", reply.GetProperty("proxyUrl").GetString());
    }

    // The dispatcher runs a handler's synchronous prefix on the transport's read thread, and the first
    // address on an origin starts a proxy (1.8s logged on a Windows window). Held there, it delayed
    // every later message, the page's browser:result answers among them.
    [Fact]
    public async Task ProxyRequest_DoesNotStartTheProxyOnTheCallersThread()
    {
        using var gate = new ManualResetEventSlim();
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var hub = new BrowserHub(sender, uri =>
        {
            gate.Wait(Bound); // a slow listener start
            return BrowserProxy.Start(uri);
        });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new BrowserMessageHandler(sender, hub).Register((type, fn) => routes[type] = fn);

        var handled = routes["browser:proxy"](JsonDocument.Parse("{\"correlationId\":\"slow\",\"url\":\"http://127.0.0.1:9/\"}").RootElement.Clone());

        // Returned while the proxy is still starting: the start is not on this thread.
        Assert.False(handled.IsCompleted, "browser:proxy started the proxy on the dispatching thread");
        Assert.DoesNotContain(_transport.Sent, m => m.GetProperty("type").GetString() == "browser:proxy:result");

        gate.Set();
        await handled.WaitAsync(Bound);
        var reply = await NextSentAsync("browser:proxy:result");
        Assert.Equal("slow", reply.GetProperty("correlationId").GetString());
    }

    [Fact]
    public void Resolve_SameOriginTwice_SharesOneProxy()
    {
        var a = _hub.Resolve("http://127.0.0.1:9/a");
        var b = _hub.Resolve("http://127.0.0.1:9/b");
        Assert.Equal(new Uri(a.ProxyUrl).Port, new Uri(b.ProxyUrl).Port);
        var c = _hub.Resolve("http://127.0.0.1:10/");
        Assert.NotEqual(new Uri(a.ProxyUrl).Port, new Uri(c.ProxyUrl).Port);
    }

    [Fact]
    public void Resolve_NeverGivesASiteThePortAnotherHad()
    {
        // Past the cap the oldest proxies stop, and the system hands their ports out again.
        var ports = Enumerable.Range(1, BrowserHub.MaxProxies + 20)
            .Select(i => new Uri(_hub.Resolve($"http://127.0.0.1:{i}/").ProxyUrl).Port).ToList();
        Assert.Equal(ports.Count, ports.Distinct().Count());
    }

    /// <summary>document.cookie of a page at <paramref name="url"/>, after writing to it.</summary>
    private async Task<string> Cookies(string url, string write = "")
    {
        using var http = new HttpClient { Timeout = Bound };
        var panel = new Uri(_hub.Resolve(url).ProxyUrl).GetLeftPart(UriPartial.Authority);
        using var request = new HttpRequestMessage(HttpMethod.Post, panel + BrowserProxy.CookiesPath + "?path=/") { Content = new StringContent(write) };
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await http.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task PanelsOfOneSite_ShareItsCookies_AndAnotherSitesPanelHasItsOwn()
    {
        Assert.Equal("a=1", await Cookies("http://one.test/", "a=1"));
        Assert.Equal("", await Cookies("http://two.test/"));
        Assert.Equal("b=2", await Cookies("http://two.test/", "b=2"));
        Assert.Equal("a=1", await Cookies("http://one.test/"));
        Assert.Equal("a=1", await Cookies("http://one.test:81/")); // another port is the same host
    }

    [Fact]
    public async Task ASitesCookies_OutliveItsProxy()
    {
        await Cookies("http://one.test/", "a=1");
        for (var i = 1; i <= BrowserHub.MaxProxies; i++) _hub.Resolve($"http://127.0.0.1:{i}/");
        Assert.Equal("a=1", await Cookies("http://one.test/"));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public async Task ProxyRequest_RefusesNonHttp(string url)
    {
        await Route("browser:proxy", JsonSerializer.Serialize(new { correlationId = "c2", url }));
        var reply = await NextSentAsync("browser:proxy:error");
        Assert.Equal("c2", reply.GetProperty("correlationId").GetString());
        Assert.Contains("http", reply.GetProperty("error").GetString());
    }
}
