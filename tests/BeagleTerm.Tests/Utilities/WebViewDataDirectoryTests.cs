using BeagleTerm.Utilities;
using Xunit;

// Not BeagleTerm.Tests.Utilities: see SocketPathBuilderTests for why.
namespace BeagleTerm.Tests.Sockets;

/// <summary>
/// The window's web view folder per instance (<see cref="BeagleTermPaths.WebViewDataDirectoryFor"/>). Every copy
/// used to share Photino's default <c>%LOCALAPPDATA%\Photino</c>: a second copy started with different WebView2
/// options crashed natively, and UI storage leaked between instances. Pure: every input is explicit.
/// </summary>
public sealed class WebViewDataDirectoryTests
{
    private const string FileName = "/home/u/.config/beagleterm/paths.conf";
    private const string LocalAppData = "/home/u/AppData/Local";

    private static string Slashes(string path) => path.Replace('\\', '/');
    private static PathSettings None() => PathSettings.Resolve(_ => null, FileName, null, "/home/u");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("default")]
    [InlineData("DEFAULT")]
    public void DefaultInstance_KeepsPhotinosHistoricalFolder_SoTheInstalledAppKeepsItsUiState(string? instance)
        => Assert.Equal(LocalAppData + "/Photino",
            Slashes(BeagleTermPaths.WebViewDataDirectoryFor(instance, None(), LocalAppData)));

    [Fact]
    public void NamedInstance_IsUnderItsOwnInstanceDirectory()
    {
        var settings = None();
        Assert.Equal(Slashes(BeagleTermPaths.DataDirectoryFor("e2e", settings)) + "/webview",
            Slashes(BeagleTermPaths.WebViewDataDirectoryFor("e2e", settings, LocalAppData)));
        Assert.EndsWith("/instances/e2e/webview", Slashes(BeagleTermPaths.WebViewDataDirectoryFor("e2e", settings, LocalAppData)));
    }

    [Fact]
    public void EveryInstance_GetsADifferentFolder()
    {
        var settings = None();
        var folders = new[] { "default", "dev", "e2e", "work" }
            .Select(i => BeagleTermPaths.WebViewDataDirectoryFor(i, settings, LocalAppData))
            .ToList();
        Assert.Equal(folders.Count, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>The name is normalised as for every other path: never path-bearing, the same folder for the same instance.</summary>
    [Fact]
    public void NamedInstance_IsNormalisedLikeEveryOtherLocation()
    {
        var settings = None();
        Assert.Equal(BeagleTermPaths.WebViewDataDirectoryFor("dev", settings, LocalAppData),
            BeagleTermPaths.WebViewDataDirectoryFor(" Dev ", settings, LocalAppData));
        Assert.DoesNotContain("..", Slashes(BeagleTermPaths.WebViewDataDirectoryFor("../../etc", settings, LocalAppData)));
    }

    /// <summary>A named instance moves with the <c>data</c> setting like the rest of the instance; the default does not.</summary>
    [Fact]
    public void DataSetting_MovesNamedInstances_NotTheDefault()
    {
        var moved = PathSettings.Resolve(_ => null, FileName, "data = /d\n", "/home/u");
        Assert.Equal("/d/instances/dev/webview", Slashes(BeagleTermPaths.WebViewDataDirectoryFor("dev", moved, LocalAppData)));
        Assert.Equal(LocalAppData + "/Photino", Slashes(BeagleTermPaths.WebViewDataDirectoryFor("default", moved, LocalAppData)));
    }
}
