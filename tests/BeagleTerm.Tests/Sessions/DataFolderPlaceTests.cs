using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Whether the databases are on a network share, told from the path Windows itself gives the open file.</summary>
public class DataFolderPlaceTests
{
    [Theory]
    [InlineData(@"\\files\home\u\desktops.db", @"\\files\home")]
    [InlineData(@"\\?\UNC\files\home\u\desktops.db", @"\\files\home")]
    [InlineData(@"\\files", null)]
    [InlineData(@"C:\Users\u\desktops.db", null)]
    [InlineData(@"\\?\C:\Users\u\desktops.db", null)]
    [InlineData(@"\\.\pipe\x", null)]
    [InlineData("/home/u/desktops.db", null)]
    public void OnlyANetworkPath_IsOnAShare(string path, string? share) => Assert.Equal(share, DataFolderPlace.ShareIn(path));

    [Fact]
    public void TheStep_GoesWhereTheSettingIs()
    {
        static string How(string? variable, string? file) => DataFolderPlace.HowToSet("/new",
            PathSettings.Resolve(v => v == "BEAGLE_DATA_DIR" ? variable : null, "/u/paths.conf", file, "/home/u"));
        var share = Path.GetFullPath("/share/bt");
        Assert.Equal("set the environment variable BEAGLE_DATA_DIR to /new", How(share, null));
        Assert.Equal("put this line in /u/paths.conf:1:\n\ndata = /new", How(null, $"data = {share}"));
        Assert.EndsWith("paths.conf:\n\ndata = /new", How(null, null));
    }

    /// <summary>The computer's own administrative share, the one network path every Windows machine has.</summary>
    [SkippableFact]
    public void AnOpenFile_IsFoundOnItsShare_AndALocalOneIsNot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows' own answer about an open file");
        using var tmp = TestTempDir.Create("share");
        var local = tmp.File("desktops.db");
        File.WriteAllText(local, "x");
        Assert.Null(DataFolderPlace.ShareOf(local));
        Assert.Null(DataFolderPlace.ShareOf(tmp.File("none.db")));

        var full = Path.GetFullPath(local);
        var remote = $@"\\localhost\{full[0]}$\{full[3..]}";
        Skip.IfNot(File.Exists(remote), "this account can't use the administrative share");
        Assert.Equal($@"\\localhost\{full[0]}$", DataFolderPlace.ShareOf(remote), ignoreCase: true);
    }
}
