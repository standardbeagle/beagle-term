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
    [InlineData("/home/u/.beagle-term/beaglectl")]
    [InlineData("/opt/beagle-term/beaglectl")]
    [InlineData("C:\\Users\\u\\AppData\\Local\\beagle-term\\beaglectl.exe")]
    [InlineData("firefox:/home/u/.beagle-term-dev/beaglectl")]
    [InlineData("/home/u/.beagle-term/beaglectl open")]
    public void LeadsBackHere_SpotsBeaglectlAsTheBrowser(string browser)
        => Assert.True(SystemBrowser.LeadsBackHere(browser));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("firefox")]
    [InlineData("wslview")]
    [InlineData("/usr/bin/google-chrome:/usr/bin/firefox")]
    public void LeadsBackHere_LeavesTheUsersOwnChoiceAlone(string? browser)
        => Assert.False(SystemBrowser.LeadsBackHere(browser));
}
