using BeagleTerm.App.Browser;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

public sealed class WebViewLeftoversTests : IDisposable
{
    private readonly TestTempDir _dir = TestTempDir.Create("webview");
    public void Dispose() => _dir.Dispose();

    private string Written(params string[] parts)
    {
        var file = _dir.File(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        return file;
    }

    [Fact]
    public async Task TheCacheGoes_Once_AndNothingElse()
    {
        string[] caches = [_dir.File("web", "Cache"), _dir.File("web", "Code Cache"), _dir.File("nowhere", "Cache")];
        var data = _dir.File("data");
        var storage = Written("web", "Local Storage", "leveldb", "000003.log");
        var cookies = Written("web", "Network", "Cookies");
        var like = Written("web", "Cache2", "index");
        Written("web", "Cache", "Cache_Data", "index");
        Written("web", "Code Cache", "js", "index");

        await WebViewLeftovers.ClearHttpCacheOnce(caches, data, _ => { });
        Assert.Equal(["Cache2", "Local Storage", "Network"], Directory.GetDirectories(_dir.File("web")).Select(Path.GetFileName).Order());
        Assert.All([storage, cookies, like], f => Assert.True(File.Exists(f), f));

        var since = Written("web", "Cache", "index");
        await WebViewLeftovers.ClearHttpCacheOnce(caches, data, _ => { });
        Assert.True(File.Exists(since));
    }

    [Fact]
    public async Task WhatAStoppedStartLeftBehind_GoesWithTheNext()
    {
        Written("web", "Cache.cleared-1", "index");
        await WebViewLeftovers.ClearHttpCacheOnce([_dir.File("web", "Cache")], _dir.File("data"), _ => { });
        Assert.Empty(Directory.GetDirectories(_dir.File("web")));
    }
}
