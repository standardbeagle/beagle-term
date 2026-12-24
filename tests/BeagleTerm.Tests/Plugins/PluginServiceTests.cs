using System.Reflection;
using Xunit;
using BeagleTerm.Plugins;

namespace BeagleTerm.Tests.Plugins;

public class PluginServiceTests : IDisposable
{
    private readonly TestTempDir _tempDir = TestTempDir.Create("plugin-tests");
    private readonly string _pluginsDir;
    private readonly string _configPath;
    private readonly PluginService _service;

    public PluginServiceTests()
    {
        _pluginsDir = Path.Combine(_tempDir.Path, "plugins");
        _configPath = Path.Combine(_tempDir.Path, "plugins.kdl");

        Directory.CreateDirectory(_pluginsDir);

        _service = new PluginService();
        SetPrivateField(_service, "_pluginsDir", _pluginsDir);
        SetPrivateField(_service, "_configPath", _configPath);
    }

    public void Dispose()
    {
        _tempDir.Dispose();
    }

    private static void SetPrivateField(object obj, string fieldName, string value)
    {
        var field = obj.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found");
        field.SetValue(obj, value);
    }

    private string CreatePlugin(string name, string manifestKdl, Dictionary<string, byte[]>? assets = null)
    {
        var pluginDir = Path.Combine(_pluginsDir, name);
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "manifest.kdl"), manifestKdl);

        if (assets != null)
        {
            foreach (var (path, content) in assets)
            {
                var fullPath = Path.Combine(pluginDir, path);
                var dir = Path.GetDirectoryName(fullPath)!;
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(fullPath, content);
            }
        }

        return pluginDir;
    }

    private static string MakeManifest(string name, string version = "1.0.0")
    {
        return $$"""
            plugin {
                name "{{name}}"
                version "{{version}}"
            }
            """;
    }

    // --- ScanPlugins ---

    [Fact]
    public void ScanPlugins_EmptyDirectory_ReturnsNoPlugins()
    {
        _service.ScanPlugins();

        Assert.Empty(_service.GetPlugins());
    }

    [Fact]
    public void ScanPlugins_NonExistentDirectory_ReturnsNoPlugins()
    {
        SetPrivateField(_service, "_pluginsDir", Path.Combine(_tempDir.Path, "does-not-exist"));

        _service.ScanPlugins();

        Assert.Empty(_service.GetPlugins());
    }

    [Fact]
    public void ScanPlugins_SinglePlugin_DiscoveredCorrectly()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin", "2.0.0"));

        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Single(plugins);
        Assert.Equal("my-plugin", plugins[0].Name);
        Assert.Equal("2.0.0", plugins[0].Version);
        Assert.True(plugins[0].Enabled);
    }

    [Fact]
    public void ScanPlugins_MultiplePlugins_AllDiscovered()
    {
        CreatePlugin("plugin-a", MakeManifest("plugin-a"));
        CreatePlugin("plugin-b", MakeManifest("plugin-b"));
        CreatePlugin("plugin-c", MakeManifest("plugin-c"));

        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Equal(3, plugins.Count);

        var names = plugins.Select(p => p.Name).OrderBy(n => n).ToList();
        Assert.Equal(["plugin-a", "plugin-b", "plugin-c"], names);
    }

    [Fact]
    public void ScanPlugins_DirectoryWithoutManifest_Skipped()
    {
        CreatePlugin("good-plugin", MakeManifest("good-plugin"));
        Directory.CreateDirectory(Path.Combine(_pluginsDir, "no-manifest"));

        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Single(plugins);
        Assert.Equal("good-plugin", plugins[0].Name);
    }

    [Fact]
    public void ScanPlugins_MalformedManifest_SkippedSilently()
    {
        CreatePlugin("good-plugin", MakeManifest("good-plugin"));

        var badDir = Path.Combine(_pluginsDir, "bad-plugin");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "manifest.kdl"), "this is not valid kdl {{{");

        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Single(plugins);
        Assert.Equal("good-plugin", plugins[0].Name);
    }

    [Fact]
    public void ScanPlugins_DisabledPlugins_MarkedAsDisabled()
    {
        CreatePlugin("enabled-plugin", MakeManifest("enabled-plugin"));
        CreatePlugin("disabled-plugin", MakeManifest("disabled-plugin"));

        File.WriteAllText(_configPath, "disabled \"disabled-plugin\"\n");

        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Equal(2, plugins.Count);

        var enabled = plugins.First(p => p.Name == "enabled-plugin");
        var disabled = plugins.First(p => p.Name == "disabled-plugin");
        Assert.True(enabled.Enabled);
        Assert.False(disabled.Enabled);
    }

    [Fact]
    public void ScanPlugins_Rescan_ReplacesOldResults()
    {
        CreatePlugin("first", MakeManifest("first"));
        _service.ScanPlugins();
        Assert.Single(_service.GetPlugins());

        // Remove old, add new
        Directory.Delete(Path.Combine(_pluginsDir, "first"), recursive: true);
        CreatePlugin("second", MakeManifest("second"));
        _service.ScanPlugins();

        var plugins = _service.GetPlugins();
        Assert.Single(plugins);
        Assert.Equal("second", plugins[0].Name);
    }

    // --- GetPlugin ---

    [Fact]
    public void GetPlugin_ExistingPlugin_ReturnsManifest()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"));
        _service.ScanPlugins();

        var plugin = _service.GetPlugin("my-plugin");

        Assert.NotNull(plugin);
        Assert.Equal("my-plugin", plugin.Name);
    }

    [Fact]
    public void GetPlugin_NonExistent_ReturnsNull()
    {
        _service.ScanPlugins();

        Assert.Null(_service.GetPlugin("no-such-plugin"));
    }

    // --- Enable/Disable ---

    [Fact]
    public void DisablePlugin_PersistsToConfigFile()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"));
        _service.ScanPlugins();

        _service.DisablePlugin("my-plugin");

        Assert.False(_service.GetPlugin("my-plugin")!.Enabled);
        Assert.True(File.Exists(_configPath));

        var content = File.ReadAllText(_configPath);
        Assert.Contains("disabled \"my-plugin\"", content);
    }

    [Fact]
    public void EnablePlugin_RemovesFromDisabledConfig()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"));
        _service.ScanPlugins();

        _service.DisablePlugin("my-plugin");
        Assert.False(_service.GetPlugin("my-plugin")!.Enabled);

        _service.EnablePlugin("my-plugin");
        Assert.True(_service.GetPlugin("my-plugin")!.Enabled);

        var content = File.ReadAllText(_configPath);
        Assert.DoesNotContain("my-plugin", content);
    }

    [Fact]
    public void DisablePlugin_NonExistent_NoOp()
    {
        _service.ScanPlugins();

        // Should not throw
        _service.DisablePlugin("does-not-exist");
        Assert.False(File.Exists(_configPath));
    }

    [Fact]
    public void EnablePlugin_NonExistent_NoOp()
    {
        _service.ScanPlugins();

        // Should not throw
        _service.EnablePlugin("does-not-exist");
    }

    // --- GetPluginAsset ---

    [Fact]
    public void GetPluginAsset_ExistingJsFile_ReturnsContentAndType()
    {
        var jsContent = "console.log('hello');"u8.ToArray();
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]>
        {
            ["dist/widget.js"] = jsContent
        });
        _service.ScanPlugins();

        var asset = _service.GetPluginAsset("my-plugin", "dist/widget.js");

        Assert.NotNull(asset);
        Assert.Equal(jsContent, asset.Value.content);
        Assert.Equal("application/javascript", asset.Value.contentType);
    }

    [Fact]
    public void GetPluginAsset_OfADisabledPlugin_IsNotServed()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]> { ["widget.js"] = [1] });
        _service.ScanPlugins();
        Assert.NotNull(_service.GetPluginAsset("my-plugin", "widget.js"));

        _service.DisablePlugin("my-plugin");

        Assert.Null(_service.GetPluginAsset("my-plugin", "widget.js"));
    }

    [Fact]
    public void GetPluginAsset_CssFile_ReturnsCorrectContentType()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]>
        {
            ["style.css"] = "body{}"u8.ToArray()
        });
        _service.ScanPlugins();

        var asset = _service.GetPluginAsset("my-plugin", "style.css");

        Assert.NotNull(asset);
        Assert.Equal("text/css", asset.Value.contentType);
    }

    [Fact]
    public void GetPluginAsset_UnknownExtension_ReturnsOctetStream()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]>
        {
            ["data.xyz"] = [0x01, 0x02]
        });
        _service.ScanPlugins();

        var asset = _service.GetPluginAsset("my-plugin", "data.xyz");

        Assert.NotNull(asset);
        Assert.Equal("application/octet-stream", asset.Value.contentType);
    }

    [Fact]
    public void GetPluginAsset_NonExistentFile_ReturnsNull()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"));
        _service.ScanPlugins();

        Assert.Null(_service.GetPluginAsset("my-plugin", "no-such-file.js"));
    }

    [Fact]
    public void GetPluginAsset_NonExistentPlugin_ReturnsNull()
    {
        _service.ScanPlugins();

        Assert.Null(_service.GetPluginAsset("no-plugin", "file.js"));
    }

    [Fact]
    public void GetPluginAsset_DirectoryTraversal_ReturnsNull()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]>
        {
            ["legit.js"] = "ok"u8.ToArray()
        });
        _service.ScanPlugins();

        Assert.Null(_service.GetPluginAsset("my-plugin", "../../../etc/passwd"));
        Assert.Null(_service.GetPluginAsset("my-plugin", "..\\..\\etc\\passwd"));
    }

    [Theory]
    [InlineData(".js", "application/javascript")]
    [InlineData(".mjs", "application/javascript")]
    [InlineData(".css", "text/css")]
    [InlineData(".html", "text/html")]
    [InlineData(".json", "application/json")]
    [InlineData(".svg", "image/svg+xml")]
    [InlineData(".png", "image/png")]
    [InlineData(".jpg", "image/jpeg")]
    [InlineData(".jpeg", "image/jpeg")]
    [InlineData(".woff", "font/woff")]
    [InlineData(".woff2", "font/woff2")]
    public void GetPluginAsset_ContentTypeMapping(string extension, string expectedType)
    {
        var fileName = $"file{extension}";
        CreatePlugin("my-plugin", MakeManifest("my-plugin"), new Dictionary<string, byte[]>
        {
            [fileName] = [0x00]
        });
        _service.ScanPlugins();

        var asset = _service.GetPluginAsset("my-plugin", fileName);

        Assert.NotNull(asset);
        Assert.Equal(expectedType, asset.Value.contentType);
    }

    // --- RefreshPlugins ---

    [Fact]
    public void RefreshPlugins_PicksUpNewPlugins()
    {
        _service.ScanPlugins();
        Assert.Empty(_service.GetPlugins());

        CreatePlugin("new-plugin", MakeManifest("new-plugin"));
        _service.RefreshPlugins();

        Assert.Single(_service.GetPlugins());
        Assert.Equal("new-plugin", _service.GetPlugins()[0].Name);
    }

    // --- Disabled config file parsing ---

    [Fact]
    public void ScanPlugins_MultipleDisabledEntries_AllMarked()
    {
        CreatePlugin("a", MakeManifest("a"));
        CreatePlugin("b", MakeManifest("b"));
        CreatePlugin("c", MakeManifest("c"));

        File.WriteAllText(_configPath, """
            disabled "a"
            disabled "c"
            """);

        _service.ScanPlugins();

        var plugins = _service.GetPlugins().ToDictionary(p => p.Name);
        Assert.False(plugins["a"].Enabled);
        Assert.True(plugins["b"].Enabled);
        Assert.False(plugins["c"].Enabled);
    }

    [Fact]
    public void ScanPlugins_MalformedConfigLines_IgnoredGracefully()
    {
        CreatePlugin("my-plugin", MakeManifest("my-plugin"));

        File.WriteAllText(_configPath, """
            not-a-valid-line
            disabled missing-quotes
            disabled "my-plugin"
            some other junk
            """);

        _service.ScanPlugins();

        // "missing-quotes" line doesn't have proper quoting, so only "my-plugin" should be disabled
        var plugin = _service.GetPlugin("my-plugin");
        Assert.NotNull(plugin);
        Assert.False(plugin.Enabled);
    }
}
