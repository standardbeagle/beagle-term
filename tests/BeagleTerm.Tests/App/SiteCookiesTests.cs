using BeagleTerm.App.Browser;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>Which cookies a site in a browser panel gets: a browser's own rules, by the site's real address.</summary>
public sealed class SiteCookiesTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly SiteCookies _cookies;

    public SiteCookiesTests() => _cookies = new SiteCookies(_time);

    private void Set(string url, string cookie) => _cookies.Take(new Uri(url), cookie, RequestFrom.Site);
    private string? Sent(string url, RequestFrom from = RequestFrom.Site) => _cookies.HeaderFor(new Uri(url), from);

    [Theory]
    // Of the host that set it, and with Domain of those under it.
    [InlineData("https://app.example.com/", "a=1", "https://app.example.com/", true)]
    [InlineData("https://app.example.com/", "a=1", "https://example.com/", false)]
    [InlineData("https://example.com/", "a=1", "https://app.example.com/", false)]
    [InlineData("https://app.example.com/", "a=1; Domain=.Example.com", "https://www.example.com/", true)]
    [InlineData("https://app.example.com/", "a=1; Domain=example.com", "https://notexample.com/", false)]
    [InlineData("https://app.example.com/", "a=1; Domain=other.com", "https://app.example.com/", false)]
    [InlineData("https://example.com/", "a=1; Domain=app.example.com", "https://example.com/", false)]
    // Ports and schemes share a host, as in any browser; two names of this computer do not.
    [InlineData("http://localhost:3000/", "a=1", "http://localhost:4000/", true)]
    [InlineData("http://localhost:3000/", "a=1", "http://127.0.0.1:3000/", false)]
    [InlineData("http://127.0.0.1/", "a=1; Domain=0.0.1", "http://127.0.0.1/", false)]
    [InlineData("http://127.0.0.1/", "a=1; Domain=127.0.0.1", "http://127.0.0.1/", true)]
    [InlineData("http://[::1]:3000/", "a=1", "http://[::1]:4000/", true)]
    // Nobody sets a cookie for every site under a public suffix.
    [InlineData("https://shop.co.uk/", "a=1; Domain=co.uk", "https://other.co.uk/", false)]
    [InlineData("https://one.github.io/", "a=1; Domain=github.io", "https://two.github.io/", false)]
    [InlineData("https://github.io/", "a=1; Domain=github.io", "https://github.io/", true)]
    [InlineData("https://a.b.ck/", "a=1; Domain=b.ck", "https://c.b.ck/", false)]
    [InlineData("https://a.www.ck/", "a=1; Domain=www.ck", "https://b.www.ck/", true)]
    [InlineData("https://例え.jp/", "a=1; Domain=例え.jp", "https://app.例え.jp/", true)]
    // Path.
    [InlineData("https://example.com/a/b", "a=1", "https://example.com/a/c", true)]
    [InlineData("https://example.com/a/b", "a=1", "https://example.com/", false)]
    [InlineData("https://example.com/", "a=1; Path=/a", "https://example.com/a/b", true)]
    [InlineData("https://example.com/", "a=1; Path=/a", "https://example.com/ab", false)]
    [InlineData("https://example.com/a/b", "a=1; Path=nothing", "https://example.com/a/", true)]
    // Secure, where this computer is as good as encryption.
    [InlineData("https://example.com/", "a=1; Secure", "http://example.com/", false)]
    [InlineData("http://example.com/", "a=1; Secure", "https://example.com/", false)]
    [InlineData("http://localhost:3000/", "a=1; Secure", "http://localhost:3000/", true)]
    // What a name promises.
    [InlineData("https://example.com/", "__Secure-a=1", "https://example.com/", false)]
    [InlineData("https://example.com/", "__Secure-a=1; Secure", "https://example.com/", true)]
    [InlineData("https://example.com/", "__Host-a=1; Secure; Path=/", "https://example.com/", true)]
    [InlineData("https://example.com/", "__Host-a=1; Secure; Path=/; Domain=example.com", "https://example.com/", false)]
    [InlineData("https://example.com/a/", "__Host-a=1; Secure", "https://example.com/a/", false)]
    [InlineData("https://example.com/", "=__Host-a=1; Secure; Path=/", "https://example.com/", false)]
    // SameSite=None is for encrypted connections only.
    [InlineData("https://example.com/", "a=1; SameSite=None", "https://example.com/", false)]
    public void ACookie_GoesWhereItsSiteMeantItTo(string setBy, string cookie, string asked, bool sent)
    {
        Set(setBy, cookie);
        Assert.Equal(sent, Sent(asked) is not null);
    }

    [Fact]
    public void ThePathThatFitsBestComesFirst_ThenTheOldest()
    {
        Set("https://example.com/", "old=1; Path=/");
        _time.Advance(TimeSpan.FromSeconds(1));
        Set("https://example.com/", "new=1; Path=/");
        Set("https://example.com/", "deep=1; Path=/a");
        _time.Advance(TimeSpan.FromSeconds(1));
        Set("https://example.com/", "old=2; Path=/"); // a new value keeps its place
        Assert.Equal("deep=1; old=2; new=1", Sent("https://example.com/a"));
    }

    [Theory]
    [InlineData("a=1; Max-Age=60", 59, true)]
    [InlineData("a=1; Max-Age=60", 60, false)]
    [InlineData("a=1; Expires=Fri, 01 Jan 2027 12:01:00 GMT", 59, true)]
    [InlineData("a=1; Expires=Fri, 01 Jan 2027 12:01:00 GMT", 60, false)]
    [InlineData("a=1; Max-Age=60; Expires=Thu, 01 Jan 1970 00:00:00 GMT", 59, true)]
    [InlineData("a=1; Max-Age=99999999999999999999", 60, true)]
    [InlineData("a=1; Max-Age=soon; Expires=never", 60, true)]
    public void ACookie_LastsAsLongAsItSays(string cookie, int after, bool there)
    {
        Set("https://example.com/", cookie);
        _time.Advance(TimeSpan.FromSeconds(after));
        Assert.Equal(there, Sent("https://example.com/") is not null);
    }

    [Theory]
    [InlineData("a=; Max-Age=0; Path=/")]
    [InlineData("a=; Max-Age=-1; Path=/")]
    [InlineData("a=gone; Expires=Thu, 01-Jan-1970 00:00:00 GMT; Path=/")]
    public void SigningOut_RemovesTheCookie(string cookie)
    {
        Set("https://example.com/", "a=1; HttpOnly; Path=/");
        Set("https://example.com/", cookie);
        Assert.Null(Sent("https://example.com/"));
    }

    [Theory]
    [InlineData("Sun, 06 Nov 1994 08:49:37 GMT", "1994-11-06T08:49:37Z")]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT", "1994-11-06T08:49:37Z")]
    [InlineData("Sun Nov  6 08:49:37 1994", "1994-11-06T08:49:37Z")]
    [InlineData("06 nov 27 8:9:7", "2027-11-06T08:09:07Z")]
    [InlineData("30 Feb 2027 08:49:37", null)]
    [InlineData("06 Nov 2027 24:00:00", null)]
    [InlineData("06 Nov 2027", null)]
    [InlineData("", null)]
    public void ADate_IsReadAsBrowsersReadIt(string text, string? expected) =>
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), SiteCookies.ParseDate(text));

    [Fact]
    public void AScript_NeitherSeesNorMakesNorReplacesAnHttpOnlyCookie()
    {
        var page = new Uri("https://example.com/");
        Set("https://example.com/", "sid=1; HttpOnly");
        _cookies.TakeFromScript(page, "sid=2");
        _cookies.TakeFromScript(page, "sid=; Max-Age=0");
        _cookies.TakeFromScript(page, "made=1; HttpOnly");
        _cookies.TakeFromScript(page, "token=3");
        Assert.Equal("token=3", _cookies.ForScript(page));
        Assert.Equal("sid=1; token=3", Sent("https://example.com/"));
    }

    [Fact]
    public void APageWithoutEncryption_DoesNotReplaceASecureCookie()
    {
        Set("https://example.com/", "sid=1; Secure; Path=/");
        Set("http://example.com/", "sid=2; Path=/");
        Set("http://app.example.com/", "sid=3; Path=/; Domain=example.com");
        Assert.Equal("sid=1", Sent("https://example.com/"));
    }

    [Fact]
    public void SameSite_DecidesWhatAnotherSitesPageBrings()
    {
        Set("https://example.com/", "strict=1; SameSite=Strict");
        Set("https://example.com/", "lax=1; SameSite=Lax");
        Set("https://example.com/", "unsaid=1");
        Set("https://example.com/", "none=1; SameSite=None; Secure");
        Assert.Equal("strict=1; lax=1; unsaid=1; none=1", Sent("https://example.com/"));
        Assert.Equal("lax=1; unsaid=1; none=1", Sent("https://example.com/", RequestFrom.AnotherSitesLink));
        Assert.Equal("none=1", Sent("https://example.com/", RequestFrom.AnotherSite));
    }

    [Theory]
    [InlineData("https://app.example.com/", "https://example.com:8443/", true)]
    [InlineData("http://example.com/", "https://example.com/", false)]
    [InlineData("https://one.github.io/", "https://two.github.io/", false)]
    [InlineData("http://localhost:1/", "http://127.0.0.1:1/", false)]
    public void OneSite_IsOneRegisteredNameAndOneScheme(string one, string other, bool same) =>
        Assert.Equal(same, SiteCookies.SameSiteAs(new Uri(one), new Uri(other)));

    [Theory]
    [InlineData("")]
    [InlineData("=")]
    [InlineData("a=1\r\nX: y")]
    public void WhatIsNoCookie_IsIgnored(string text)
    {
        Set("https://example.com/", text);
        Assert.Null(Sent("https://example.com/"));
    }

    [Fact]
    public void ACookieTooLong_IsIgnored()
    {
        Set("https://example.com/", "a=" + new string('x', 4095));
        Set("https://example.com/", "b=" + new string('x', 4096));
        Assert.StartsWith("a=", Sent("https://example.com/"));
        Assert.DoesNotContain("b=", Sent("https://example.com/"));
    }

    [Fact]
    public void ASiteWithTooManyCookies_LosesItsLongestUnused_AndNoOthers()
    {
        Set("https://other.com/", "kept=1");
        for (var i = 0; i <= SiteCookies.MaxPerSite; i++) Set($"https://s{i % 3}.example.com/", $"c{i}=1; Domain=example.com");
        var sent = Sent("https://example.com/")!.Split("; ");
        Assert.Equal(SiteCookies.MaxPerSite, sent.Length);
        Assert.DoesNotContain("c0=1", sent);
        Assert.Equal("kept=1", Sent("https://other.com/"));
    }

    [Fact]
    public void Clear_IsForOneSite()
    {
        Set("https://app.example.com/", "a=1");
        Set("https://other.com/", "b=1");
        _cookies.Clear(new Uri("https://example.com/"));
        Assert.Null(Sent("https://app.example.com/"));
        Assert.Equal("b=1", Sent("https://other.com/"));
    }
}
