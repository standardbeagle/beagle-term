using BeagleTerm.Utilities;
using Xunit;

// Not BeagleTerm.Tests.Utilities: see SocketPathBuilderTests for why.
namespace BeagleTerm.Tests.ServerImages;

/// <summary>Where this computer's copies of the program go (<see cref="BeagleTermPaths.ProgramCopiesDirectoryFor(string?, PathSettings)"/>). Pure.</summary>
public sealed class ProgramCopiesDirectoryTests
{
    private const string FileName = "/home/u/.config/beagleterm/paths.conf";
    private const string LocalAppData = "/home/u/AppData/Local";

    private static PathSettings Settings(string? data = null) =>
        PathSettings.Resolve(v => v == "BEAGLE_DATA_DIR" ? data : null, FileName, null, "/home/u");
    private static string At(string? instance, PathSettings settings, bool windows, string localAppData = LocalAppData) =>
        BeagleTermPaths.ProgramCopiesDirectoryFor(instance, settings, windows, localAppData).Replace('\\', '/');
    private static string Data(string? instance, PathSettings settings) =>
        BeagleTermPaths.DataDirectoryFor(instance, settings).Replace('\\', '/');

    [Fact]
    public void OnWindows_TheyLeaveTheRoamingPartOfTheProfile_PerInstance()
    {
        Assert.Equal(LocalAppData + "/beagle-term/programs", At(null, Settings(), windows: true));
        Assert.Equal(LocalAppData + "/beagle-term/programs/instances/dev", At("dev", Settings(), windows: true));
    }

    /// <summary>The installer owns %LOCALAPPDATA%\BeagleTerm and an uninstall deletes all of it.</summary>
    [Fact]
    public void TheyAreNeverInTheInstallersFolder() =>
        Assert.DoesNotContain("/BeagleTerm/", At(null, Settings(), windows: true) + "/", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void WithTheDataSetting_OrNoLocalFolder_OrAnotherSystem_TheyStayInTheDataDirectory()
    {
        var moved = Settings(Path.GetFullPath("/d/bt"));
        Assert.Equal(Data(null, moved), At(null, moved, windows: true));
        Assert.Equal(Data("dev", Settings()), At("dev", Settings(), windows: true, localAppData: ""));
        Assert.Equal(Data("dev", Settings()), At("dev", Settings(), windows: false));
    }
}
