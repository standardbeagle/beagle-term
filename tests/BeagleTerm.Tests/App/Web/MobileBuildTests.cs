using System.Text.Json;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The build id the web host announces is the path the page computes for its own entry script (<c>app-update.ts</c>'s
/// <c>currentEntry</c>: <c>new URL(src, location).pathname</c> under <c>&lt;base href="/"&gt;</c>), so the two compare equal
/// exactly when they are the same bundle.
/// </summary>
public sealed class MobileBuildTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-mobile-build-" + Guid.NewGuid().ToString("N"));

    public MobileBuildTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("<script type=\"module\" crossorigin src=\"./assets/mobile-Ab_1-x.js\"></script>", "/assets/mobile-Ab_1-x.js")]
    [InlineData("<script crossorigin src='assets/mobile-c.js' type='module'></script>", "/assets/mobile-c.js")]
    [InlineData("<script type=module src=/assets/mobile-d.js?v=1></script>", "/assets/mobile-d.js")]
    [InlineData("<script type=\"module\" src=\"/src/mobile/main.ts\"></script>", "/src/mobile/main.ts")]
    [InlineData("<script src=\"/legacy.js\"></script><script type=\"module\" src=\"/assets/m-e.js\"></script>", "/assets/m-e.js")]
    public void TheEntryIsTheModuleScriptsPath_AsThePageResolvesIt(string html, string expected)
    {
        Assert.Equal(expected, MobileBuild.EntryOf(html));
    }

    [Theory]
    [InlineData("<html>Sign in</html>")]
    [InlineData("<script src=\"/classic.js\"></script>")]
    [InlineData("<script type=\"module\">inline()</script>")]
    public void APageWithNoModuleEntry_NamesNoBuild(string html)
    {
        Assert.Null(MobileBuild.EntryOf(html));
    }

    [Fact]
    public void TheHello_CarriesTheBuild_AndIsAbsentWithoutABuiltPage()
    {
        var build = new MobileBuild(_dir);
        Assert.Null(build.HelloFrame());
        Assert.Null(build.Current());

        File.WriteAllText(Path.Combine(_dir, MobileBuild.Page), "<script type=\"module\" src=\"./assets/mobile-x1.js\"></script>");
        var hello = JsonDocument.Parse(build.HelloFrame()!).RootElement;
        Assert.Equal(MobileBuild.HelloType, hello.GetProperty("type").GetString());
        Assert.Equal("/assets/mobile-x1.js", hello.GetProperty("payload").GetProperty("build").GetString());
        Assert.True(DateTimeOffset.TryParse(hello.GetProperty("payload").GetProperty("builtAt").GetString(), out _));
    }
}
