using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Cli;

/// <summary>
/// CliTool — the command-line tool is bctl; beaglectl, its old name, is a shim that runs bctl, so a
/// rule about the tool holds for both names.
/// </summary>
public class CliToolTests
{
    [Theory]
    [InlineData("bctl")]
    [InlineData("BCTL.EXE")]
    [InlineData("/home/u/.beagle-term/bctl")]
    [InlineData("C:\\Program Files\\BeagleTerm\\bctl.exe")]
    [InlineData("beaglectl")]
    [InlineData("/opt/x/beaglectl")]
    [InlineData("C:\\x\\beaglectl.exe")]
    public void IsToolName_KnowsTheToolUnderEitherName(string program) => Assert.True(CliTool.IsToolName(program));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bc")]
    [InlineData("bctl2")]
    [InlineData("/usr/bin/beaglectl-helper")]
    public void IsToolName_RefusesEverythingElse(string? program) => Assert.False(CliTool.IsToolName(program));

    [Fact]
    public void FileNames_FollowTheOs()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "bctl.exe" : "bctl", CliTool.FileName);
        Assert.Equal(OperatingSystem.IsWindows() ? "beaglectl.exe" : "beaglectl", CliTool.LegacyFileName);
    }
}
