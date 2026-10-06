using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The packaged app has no HTTP listener, so previews (/session-file) and plugin widget imports
/// (/plugins/...) ride the beagle:// custom scheme. These pin the routing and containment.
/// </summary>
public class PackagedResourceServerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beagle-pkg-" + Guid.NewGuid().ToString("N"));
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

        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        _server = new PackagedResourceServer(wwwroot, new ViewFileServer(), _contextManager, pluginService);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Root_ServesIndexHtml()
    {
        var r = await _server.ResolveAsync("beagle://app/");
        Assert.Equal(200, r.Status);
        Assert.Equal("text/html", r.ContentType);
        Assert.Contains("index", System.Text.Encoding.UTF8.GetString(r.Content));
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

    [Fact]
    public async Task ForeignScheme_IsRejected()
    {
        var r = await _server.ResolveAsync("http://app/index.html");
        Assert.Equal(400, r.Status);
    }
}
