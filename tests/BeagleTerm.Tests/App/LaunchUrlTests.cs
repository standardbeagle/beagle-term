using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public class LaunchUrlTests
{
    [Theory]
    [InlineData("ssh://me@build-box", "workspace://me@build-box")]
    [InlineData("  wsl://Ubuntu ", "wsl://Ubuntu")]
    [InlineData("workspace://me@host:2222", "workspace://me@host:2222")]
    [InlineData("SSH://host", "workspace://host")]
    public void ValidOpenUri_AcceptsAHostTheAppCanOpen(string input, string expected)
        => Assert.Equal(expected, LaunchUrl.ValidOpenUri(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("build-box")]
    [InlineData("ssh://")]
    [InlineData("file:///etc/passwd")]
    [InlineData("javascript://x")]
    [InlineData("docker://c1")]
    public void ValidOpenUri_RefusesAnythingElse(string? input)
        => Assert.Null(LaunchUrl.ValidOpenUri(input));

    [Fact]
    public void WithOpen_AddsTheHostAsTheAutoSessionQuery()
    {
        var url = LaunchUrl.WithOpen(new Uri("beagle://app/index.html"), "ssh://me@box:2222");
        Assert.Equal("?auto-session=workspace%3A%2F%2Fme%40box%3A2222", url.Query);
        Assert.Equal("/index.html", url.AbsolutePath);
    }

    [Fact]
    public void WithOpen_KeepsAnExistingQuery()
    {
        var url = LaunchUrl.WithOpen(new Uri("http://127.0.0.1:5273/?x=1"), "wsl://Ubuntu");
        Assert.Equal("?x=1&auto-session=wsl%3A%2F%2FUbuntu", url.Query);
    }

    [Fact]
    public void WithOpen_LeavesThePageAloneWhenThereIsNothingValidToOpen()
    {
        var page = new Uri("beagle://app/index.html");
        Assert.Equal(page, LaunchUrl.WithOpen(page, null));
        Assert.Equal(page, LaunchUrl.WithOpen(page, "file:///x"));
    }
}
