using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The packaged app has no HTTP listener, so previews (/session-file) and plugin widget imports
/// (/plugins/...) ride the beagle:// custom scheme. These pin the routing and containment.
/// </summary>
public class PackagedResourceServerTests : IDisposable
{
    private readonly TestTempDir _tmp = TestTempDir.Create("pkg");
    private string _root => _tmp.Path;
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contextManager;
    private readonly PackagedResourceServer _server;

    public PackagedResourceServerTests()
    {
        var wwwroot = Path.Combine(_root, "wwwroot");
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(Path.Combine(wwwroot, "assets"));
        Directory.CreateDirectory(Path.Combine(plugins, "demo", "dist"));
        File.WriteAllText(Path.Combine(wwwroot, "index.html"), "<html>index</html>");
        File.WriteAllText(Path.Combine(wwwroot, "assets", "app.js"), "export {}");
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(plugins, "demo", "manifest.kdl"),
            "plugin {\n    name \"demo\"\n    version \"1.0.0\"\n}\n");
        File.WriteAllText(Path.Combine(plugins, "demo", "dist", "w.js"), "export default {}");
        File.WriteAllText(Path.Combine(plugins, "secret.txt"), "outside plugin");

        var pluginService = new PluginService(plugins, Path.Combine(_root, "plugins.kdl"));
        pluginService.ScanPlugins();

        _contextManager = new SessionContextManager(_bridgeManager, _bridgeManager);
        _server = new PackagedResourceServer(wwwroot, new ViewFileServer(), _contextManager, pluginService);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _tmp.Dispose();
    }

    [Fact]
    public async Task Root_ServesIndexHtml()
    {
        var r = await _server.ResolveAsync("beagle://app/");
        Assert.Equal(200, r.Status);
        Assert.Equal("text/html", r.ContentType);
        Assert.Contains("index", System.Text.Encoding.UTF8.GetString(r.Content));
    }

    // WebView2 refuses a top-level navigation to an unregistered custom scheme, so on Windows the
    // page comes from https://beagle.localhost and the handler sees EVERY https request: it must
    // answer exactly its own origin and leave the rest to the network.
    [Fact]
    public async Task WindowsOrigin_ServesTheSamePages_AndOwnsOnlyItsOwnHost()
    {
        var server = new PackagedResourceServer(Path.Combine(_root, "wwwroot"), new ViewFileServer(), _contextManager,
            new PluginService(Path.Combine(_root, "plugins"), Path.Combine(_root, "plugins.kdl")),
            PackagedResourceServer.WindowsOrigin);

        Assert.Equal("https", server.Scheme);
        Assert.Equal("https://beagle.localhost/index.html", server.IndexUrl.ToString());
        Assert.Equal(200, (await server.ResolveAsync("https://beagle.localhost/assets/app.js")).Status);

        Assert.True(server.Owns("https://BEAGLE.localhost/index.html"));
        Assert.False(server.Owns("https://example.com/index.html"));
        Assert.False(server.Owns("https://beagle.localhost.example.com/"));
        Assert.False(server.Owns("https://beagle.localhost:8443/"));
        Assert.False(server.Owns("http://beagle.localhost/"));
        Assert.False(server.Owns("beagle://app/"));
        Assert.Equal(400, (await server.ResolveAsync("https://example.com/assets/app.js")).Status);
    }

    [Fact]
    public void TheDefaultOrigin_IsTheCustomScheme_AndThePlatformPicksHttpsOnWindows()
    {
        Assert.Equal("beagle", _server.Scheme);
        Assert.Equal("beagle://app/index.html", _server.IndexUrl.ToString());
        Assert.Equal(OperatingSystem.IsWindows()
            ? PackagedResourceServer.WindowsOrigin
            : PackagedResourceServer.CustomSchemeOrigin, PackagedResourceServer.OriginForPlatform);
    }

    [Fact]
    public async Task StaticAsset_IsServed()
    {
        var r = await _server.ResolveAsync("beagle://app/assets/app.js");
        Assert.Equal(200, r.Status);
    }

    [Theory]
    [InlineData("beagle://app/assets/missing.js")]
    [InlineData("beagle://app/..%2Fsecret.txt")]
    [InlineData("beagle://app/assets/..%2F..%2Fsecret.txt")]
    public async Task StaticFile_MissingOrEscaping_Is404(string url)
    {
        var r = await _server.ResolveAsync(url);
        Assert.Equal(404, r.Status);
    }

    [Fact]
    public async Task PluginAsset_IsServedWithJavaScriptType()
    {
        var r = await _server.ResolveAsync("beagle://app/plugins/demo/dist/w.js");
        Assert.Equal(200, r.Status);
        Assert.Equal("application/javascript", r.ContentType);
        Assert.Equal("export default {}", System.Text.Encoding.UTF8.GetString(r.Content));
    }

    [Theory]
    [InlineData("beagle://app/plugins/demo/nope.js", 404)]
    [InlineData("beagle://app/plugins/unknown/dist/w.js", 404)]
    [InlineData("beagle://app/plugins/demo", 400)]
    [InlineData("beagle://app/plugins/demo/", 400)]
    [InlineData("beagle://app/plugins/demo/..%2Fsecret.txt", 404)]
    public async Task PluginAsset_BadRequests(string url, int status)
    {
        var r = await _server.ResolveAsync(url);
        Assert.Equal(status, r.Status);
    }

    [Fact]
    public async Task SessionFile_UnknownSession_FailsClosed()
    {
        // An unregistered session id must never fall back to the GUI machine's disk (F030).
        var file = Path.Combine(_root, "note.txt");
        File.WriteAllText(file, "hello");

        var r = await _server.ResolveAsync(
            $"beagle://app/session-file?path={Uri.EscapeDataString(file)}&session=unregistered");

        Assert.Equal(404, r.Status);
        Assert.DoesNotContain("hello", System.Text.Encoding.UTF8.GetString(r.Content));
    }

    [Theory]
    [InlineData("beagle://app/session-file?session=abc", 400)]
    [InlineData("beagle://app/session-file?path=/tmp/x.txt", 400)]
    [InlineData("beagle://app/session-file?path=../../etc/passwd&session=abc", 400)]
    public async Task SessionFile_InvalidParams(string url, int status)
    {
        var r = await _server.ResolveAsync(url);
        Assert.Equal(status, r.Status);
    }

    // The page's own origin has no header to carry a policy, so a file on it may not be a document that runs script.
    [Theory]
    [InlineData("text/html")]
    [InlineData("TEXT/HTML; charset=utf-8")]
    [InlineData("application/xhtml+xml")]
    [InlineData("image/svg+xml")]
    [InlineData("text/xml")]
    [InlineData("application/xml")]
    [InlineData("application/javascript")]
    [InlineData("multipart/related")]
    [InlineData("image/svg+xml;charset=utf-8")]
    [InlineData("image/x-anything")]
    [InlineData("application/pdfx")]
    public void SessionFile_ThatCouldRunScript_IsPlainText(string type)
    {
        var served = PackagedResourceServer.Inert(ServedContent.Ok("<p>x</p>"u8.ToArray(), type));
        Assert.Equal("text/plain; charset=utf-8", served.HeaderContentType);
        Assert.Equal("<p>x</p>", System.Text.Encoding.UTF8.GetString(served.Content));
    }

    [Theory]
    [InlineData("image/png")]
    [InlineData("video/mp4")]
    [InlineData("audio/mpeg")]
    [InlineData("application/pdf")]
    [InlineData("application/octet-stream")]
    public void SessionFile_ThatCannot_KeepsItsType(string type) =>
        Assert.Equal(type, PackagedResourceServer.Inert(ServedContent.Ok([1], type)).ContentType);

    // Not one type at all: an unknown file, which no engine shows or runs. Never the first of what it lists.
    [Theory]
    [InlineData("")]
    [InlineData("image/png, text/html")]
    [InlineData("image/png,text/html")]
    [InlineData("text/plain; x, text/html")]
    [InlineData("image/svg+xml,x")]
    [InlineData("image/png; charset=utf-8, text/html")]
    [InlineData("image/png\r\nContent-Type: text/html")]
    [InlineData("image/png\n")]
    [InlineData("image/png;\r\nX-A: b")]
    [InlineData("image/png text/html")]
    [InlineData("font/")]
    [InlineData("/png")]
    [InlineData("image/png/html")]
    public void SessionFile_OfAMalformedType_IsUnknown(string type) =>
        Assert.Equal(HostMediaType.Unknown, PackagedResourceServer.Inert(ServedContent.Ok("x"u8.ToArray(), type)).HeaderContentType);

    [Theory]
    [InlineData("IMAGE/PNG", "image/png")]
    [InlineData("image/png; charset=binary", "image/png")]
    public void SessionFile_IsSentTheListsOwnString(string named, string sent) =>
        Assert.Equal(sent, PackagedResourceServer.Inert(ServedContent.Ok([1], named)).HeaderContentType);

    // For the page alone: the answer has no CORS header, so a document of another origin cannot read it.
    [Fact]
    public async Task ThePagesHalfOfTheKey_IsServedOnItsOwnOrigin_AsNothingAScriptTagCouldRead()
    {
        var key = new WindowPageKey(_ => { });
        var server = new PackagedResourceServer(Path.Combine(_root, "wwwroot"), new ViewFileServer(), _contextManager,
            new PluginService(Path.Combine(_root, "plugins"), Path.Combine(_root, "p.kdl")), pageKeyHalf: key.OriginHalf);
        var r = await server.ResolveAsync("beagle://app" + WindowPageKey.Route);
        Assert.Equal(200, r.Status);
        Assert.Equal("application/json", r.ContentType);
        Assert.Equal(key.OriginHalf, System.Text.Encoding.UTF8.GetString(r.Content));
        Assert.StartsWith("{\"half\":", key.OriginHalf); // a syntax error as a script

        Assert.NotEqual(200, (await server.ResolveAsync("beagle://other" + WindowPageKey.Route)).Status);
        Assert.NotEqual(key.OriginHalf, System.Text.Encoding.UTF8.GetString(
            (await _server.ResolveAsync("beagle://app" + WindowPageKey.Route)).Content)); // a server that was given none
    }

    [Fact]
    public async Task SessionFile_FromASession_GoesThroughTheRule()
    {
        _contextManager.RegisterBridgeSession("s1", new WslTransportConfig { Distro = "Ubuntu" });
        var answer = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            content = Convert.ToBase64String("<script>1</script>"u8), mimeType = "text/html"
        });
        _bridgeManager.Bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L, answer, null));
        var r = await _server.ResolveAsync("beagle://app/session-file?path=/work/page.html&session=s1");
        Assert.Equal(200, r.Status);
        Assert.Equal("text/plain", r.ContentType);
    }

    [Fact]
    public async Task ForeignScheme_IsRejected()
    {
        var r = await _server.ResolveAsync("http://app/index.html");
        Assert.Equal(400, r.Status);
    }
}
