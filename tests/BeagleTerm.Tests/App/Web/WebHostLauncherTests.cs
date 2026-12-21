using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>BeagleTerm --serve finds the optional add-on, and says plainly when it or its runtime is missing.</summary>
public class WebHostLauncherTests
{
    private static readonly string Base = Path.GetFullPath(Path.Combine("/work", "pkg", "src", "BeagleTerm", "bin", "Debug", "net10.0"));

    [Fact]
    public void Locate_FindsTheAddonBesideTheApp_ApphostFirst()
    {
        var exe = Path.Combine(Base, "beagle-web.exe");
        var dll = Path.Combine(Base, "beagle-web.dll");
        Assert.Equal(new WebHostLauncher.Target(exe, null),
            WebHostLauncher.Locate(Base, p => p == exe || p == dll, windows: true));
        Assert.Equal(new WebHostLauncher.Target("dotnet", dll),
            WebHostLauncher.Locate(Base, p => p == dll, windows: true));
        Assert.Equal(new WebHostLauncher.Target(Path.Combine(Base, "beagle-web"), null),
            WebHostLauncher.Locate(Base, p => p == Path.Combine(Base, "beagle-web"), windows: false));
    }

    [Fact]
    public void Locate_PrefersTheDevTreesOwnBuild()
    {
        var dev = Path.GetFullPath(Path.Combine(Base, "..", "..", "..", "..", "BeagleTerm.Web", "bin", "Debug", "net10.0", "beagle-web"));
        var beside = Path.Combine(Base, "beagle-web");
        Assert.Equal(dev, WebHostLauncher.Locate(Base, p => p == dev || p == beside, windows: false)!.Value.FileName);
    }

    [Fact]
    public void Locate_ReturnsNothing_WhenTheAddonIsNotInstalled()
        => Assert.Null(WebHostLauncher.Locate(Base, _ => false, windows: false));

    [Theory]
    [InlineData(unchecked((int)0x80008096), "ASP.NET Core runtime")]
    [InlineData(0x96, "ASP.NET Core runtime")]
    [InlineData(2, "already running")]
    [InlineData(1, "exit code 1")]
    public void Explain_SaysWhatHappened(int code, string says)
        => Assert.Contains(says, WebHostLauncher.Explain(code));

    [Fact]
    public void Explain_SaysNothingForACleanStop() => Assert.Null(WebHostLauncher.Explain(0));

    [Fact]
    public void TheMissingAddonMessage_SaysTheDesktopAppDoesNotNeedIt()
        => Assert.Contains("desktop app does not need it", WebHostLauncher.NotInstalled);

    [Fact]
    public void Arguments_ForwardTheAppsOwn_AndPointAtItsFrontend()
    {
        Assert.Equal(["--port", "6001", "--wwwroot", Path.Combine(Base, "wwwroot")],
            WebHostLauncher.Arguments(["--serve", "--port", "6001"], Base));
        Assert.Equal(["--wwwroot", "/x"], WebHostLauncher.Arguments(["--serve", "--wwwroot", "/x"], Base));
    }
}
