using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The loopback media endpoint: what it refuses (no token, wrong token, foreign Host, non-GET) and
/// that a holder of the token gets a ranged answer through the bridge.
/// </summary>
public sealed class MediaServerTests : IDisposable
{
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contexts;
    private readonly MediaServer _server;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false });

    public MediaServerTests()
    {
        _contexts = new SessionContextManager(_bridgeManager, _bridgeManager);
        _server = new MediaServer(new ViewFileServer(), _contexts);
    }

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
        _sessionManager.Dispose();
        _contexts.Dispose();
    }

    private string Url(string session = "media-s") =>
        _server.UrlFor("/v/clip.mp4", session) ?? throw new InvalidOperationException("server did not start");

    [Fact]
    public async Task HolderOfTheToken_GetsARangedAnswer()
    {
        _contexts.RegisterBridgeSession("media-s", new WslTransportConfig { Distro = "Ubuntu" });
        var resultJson = JsonSerializer.Serialize(new
        {
            content = Convert.ToBase64String([1, 2, 3]), mimeType = "video/mp4", size = 3, offset = 0, totalSize = 9_000_000_000L
        });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(
            new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement, null));

        using var req = new HttpRequestMessage(HttpMethod.Get, Url());
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2);
        using var res = await _http.SendAsync(req).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("bytes 0-2/9000000000", res.Content.Headers.ContentRange!.ToString());
    }

    [Fact]
    public async Task AWrongToken_IsNotFound_AndReachesNoBridge()
    {
        _contexts.RegisterBridgeSession("media-s", new WslTransportConfig { Distro = "Ubuntu" });
        var good = new Uri(Url());
        var bad = good.GetLeftPart(UriPartial.Authority) + "/m/" + new string('0', 48) + "/session-file" + good.Query;

        using var res = await _http.GetAsync(bad).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Empty(_bridgeManager.Bridge.SentRequests);
    }

    [Fact]
    public async Task NoToken_IsNotFound()
    {
        var good = new Uri(Url());
        using var res = await _http.GetAsync(good.GetLeftPart(UriPartial.Authority) + "/session-file" + good.Query)
            .WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task AForeignHostHeader_IsRefused()
    {
        _contexts.RegisterBridgeSession("media-s", new WslTransportConfig { Distro = "Ubuntu" });
        using var req = new HttpRequestMessage(HttpMethod.Get, Url());
        req.Headers.Host = "evil.example";
        using var res = await _http.SendAsync(req).WaitAsync(TestTimeouts.Hang);

        // Who refuses depends on the listener. On Windows http.sys hands the request over and
        // MediaServer's own Host check answers 421. .NET's managed HttpListener (Linux, macOS)
        // routes by Host against the registered prefix, finds none for a foreign Host and answers
        // 404 itself, before the handler runs. A wildcard prefix would let the handler see it, but
        // the managed listener binds a wildcard to every interface, which is worse than the code.
        Assert.Equal(OperatingSystem.IsWindows() ? 421 : 404, (int)res.StatusCode);
        Assert.Empty(_bridgeManager.Bridge.SentRequests);
    }

    [Fact]
    public async Task OnlyGetIsAnswered()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Url()) { Content = new StringContent("x") };
        using var res = await _http.SendAsync(req).WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
    }

    [Fact]
    public void ThePortIsLoopbackOnly_AndTheTokenIsPerServer()
    {
        var first = new Uri(Url());
        using var other = new MediaServer(new ViewFileServer(), _contexts);
        var second = new Uri(other.UrlFor("/v/clip.mp4", "media-s")!);

        Assert.Equal("127.0.0.1", first.Host);
        Assert.NotEqual(first.AbsolutePath, second.AbsolutePath);
    }

    [Fact]
    public async Task APortTakenBeforeItIsBound_IsLeftForAnother()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var taken = ((IPEndPoint)holder.LocalEndpoint).Port;
        var asked = 0;
        using var other = new MediaServer(new ViewFileServer(), _contexts)
        {
            ChoosePort = () => asked++ == 0 ? taken : LoopbackListener.FreePort()
        };

        var url = other.UrlFor("/v/clip.mp4", "media-s");

        Assert.NotNull(url);
        Assert.True(asked > 1);
        var port = new Uri(url).Port;
        Assert.NotEqual(taken, port);
        // It answers there: a request without the token is refused by the server, not by the socket.
        using var reply = await _http.GetAsync($"http://127.0.0.1:{port}/").WaitAsync(TestTimeouts.Hang);
        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
    }
}
