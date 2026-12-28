using BeagleTerm.App.Browser;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// SystemBrowser — "Open in system browser" must reach the user's real browser: on Linux xdg-open
/// without a $BROWSER that sends the page back into BeagleTerm (Windows asks the shell).
/// </summary>
public class SystemBrowserTests
{
    [Theory]
    [InlineData("/home/u/.beagle-term/bctl")]
    [InlineData("/opt/beagle-term/bctl")]
    [InlineData("C:\\Users\\u\\AppData\\Local\\beagle-term\\bctl.exe")]
    [InlineData("firefox:/home/u/.beagle-term-dev/bctl")]
    [InlineData("/home/u/.beagle-term/bctl open")]
    // The shim for bctl's old name, which a terminal started before the rename still has as $BROWSER.
    [InlineData("/home/u/.beagle-term/beaglectl")]
    [InlineData("C:\\Users\\u\\AppData\\Local\\beagle-term\\beaglectl.exe")]
    public void LeadsBackHere_SpotsBctlAsTheBrowser(string browser)
        => Assert.True(SystemBrowser.LeadsBackHere(browser));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("firefox")]
    [InlineData("wslview")]
    [InlineData("/usr/bin/google-chrome:/usr/bin/firefox")]
    public void LeadsBackHere_LeavesTheUsersOwnChoiceAlone(string? browser)
        => Assert.False(SystemBrowser.LeadsBackHere(browser));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("curl.exe")]
    [InlineData(@"C:curl.exe")]
    [InlineData(@"\tools\curl.exe")]
    [InlineData("/usr/bin/curl.exe")]
    [InlineData(@"\\server\share\open.exe")]
    [InlineData("//server/share/open.exe")]
    [InlineData(@"\\?\C:\tools\open.exe")]
    [InlineData(@"\\.\C:\tools\open.exe")]
    [InlineData(@"\??\C:\tools\open.exe")]
    [InlineData(@"C:\tools\note.txt:open.exe")]
    [InlineData(@"C:\tools\open.cmd")] // cmd.exe would read what is in the address as commands
    public void NamedOpener_RefusesWhatIsNotAnExecutableOnALocalDrive(string? value)
        => Assert.Null(SystemBrowser.NamedOpener(value, _ => false));

    [Fact]
    public void NamedOpener_TakesAnExecutableOnALocalDrive_NotOnAMappedOne()
    {
        const string opener = @"C:\Windows\System32\curl.exe";
        Assert.Equal(opener, SystemBrowser.NamedOpener(opener, _ => false));
        Assert.Null(SystemBrowser.NamedOpener(opener, drive => drive == 'C'));
    }
}
