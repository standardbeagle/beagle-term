using System.Text;
using BeagleTerm.App.ClaudeAccounts;
using Xunit;

namespace BeagleTerm.Tests.ClaudeAccounts;

/// <summary>What is read of a Chromium browser: its profiles' folders and names.</summary>
public sealed class ChromiumProfilesTests
{
    [Fact]
    public void Names_ComeFromTheInfoCache_InTheBrowsersOrder_AndNothingElseDoes()
    {
        var state = """
            {"browser":{"profile":{"info_cache":{"Default":{"name":"not this one"}}}},"profile":{"metrics":{"x":[1,{"name":"no"}]},
             "info_cache":{"Profile 10":{"name":"Ten"},"Profile 2":{"user_name":"someone@example.com","gaia_info":{"name":"Someone Real"},"name":"ai"},
              "Default":{"name":"Your Chrome"},"Profile 3":{"active_time":1},"System Profile":{"name":"System"},"../x":{"name":"out"}},"last_used":"Default"}}
            """;
        var profiles = ChromiumProfiles.ProfileNames(Encoding.UTF8.GetBytes(state));
        Assert.Equal([new("Default", "Your Chrome"), new("Profile 2", "ai"), new("Profile 3", "Profile 3"), new BrowserProfile("Profile 10", "Ten")], profiles);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"profile":{"info_cache":[]}}""")]
    public void NoProfiles_IsNone(string state) => Assert.Empty(ChromiumProfiles.ProfileNames(Encoding.UTF8.GetBytes(state)));

    [Fact]
    public void ANewProfile_IsOneNeitherTheListNorTheDiskHas()
    {
        var data = Directory.CreateTempSubdirectory("bt-chrome-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(data, "Local State"), """{"profile":{"info_cache":{"Default":{"name":"a"},"Profile 1":{"name":"b"}}}}""");
            Directory.CreateDirectory(Path.Combine(data, "Profile 2"));
            Assert.Equal("Profile 3", ChromiumProfiles.NewProfileDir(new("chrome", "Chrome", "/x", data)));
        }
        finally { Directory.Delete(data, recursive: true); }
    }

    [Theory]
    [InlineData("Profile 1\" --remote-debugging-port=1", "https://claude.ai/")]
    [InlineData("../Default", "https://claude.ai/")]
    [InlineData("Default", "file:///etc/passwd")]
    [InlineData("Default", "--headless")]
    public void OnlyAProfileAndAWebPage_AreHandedToABrowser(string profile, string url) =>
        Assert.Throws<ArgumentException>(() => ChromiumProfiles.Open(new("chrome", "Chrome", "/does/not/exist", "/x"), profile, url));
}
