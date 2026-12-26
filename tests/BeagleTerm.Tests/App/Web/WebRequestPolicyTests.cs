using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>The web host's Host / Origin / path / upgrade rules (WebRequestPolicy), as a matrix.</summary>
public class WebRequestPolicyTests
{
    private const int Port = 5290;
    private const string Name = "mybox.tail1234.ts.net:8443";

    private static WebRequestPolicy Policy(params string[] names) => new(() => Port, names.Length == 0 ? [Name] : names);

    [Theory]
    [InlineData("127.0.0.1:5290", true)]
    [InlineData("mybox.tail1234.ts.net:8443", true)]
    [InlineData("MYBOX.tail1234.TS.NET:8443", true)]
    [InlineData("127.0.0.1:5291", false)]          // another port on loopback is another service
    [InlineData("127.0.0.1", false)]
    [InlineData("localhost:5290", false)]           // only the literal: a rebinding page can name localhost
    [InlineData("mybox.tail1234.ts.net", false)]    // configured with its port, so it must carry it
    [InlineData("mybox.tail1234.ts.net:443", false)]
    [InlineData("evil.example:8443", false)]
    [InlineData("other.tail1234.ts.net:8443", false)]
    [InlineData("mybox.tail1234.ts.net.evil.example:8443", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Host_IsAnExactMatch(string? host, bool allowed)
        => Assert.Equal(allowed, Policy().HostAllowed(host));

    [Theory]
    [InlineData(null, true)]                                  // a same-origin navigation sends none
    [InlineData("http://127.0.0.1:5290", true)]
    [InlineData("https://mybox.tail1234.ts.net:8443", true)]
    [InlineData("http://mybox.tail1234.ts.net:8443", false)]  // the ts.net name is https only
    [InlineData("https://127.0.0.1:5290", false)]
    [InlineData("http://localhost:5290", false)]
    [InlineData("http://localhost:5273", false)]              // the dev frontend's origin is the dev server's business
    [InlineData("https://mybox.tail1234.ts.net", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    public void Origin_IsAbsentOrAnExactMatch(string? origin, bool allowed)
        => Assert.Equal(allowed, Policy().OriginAllowed(origin));

    [Theory]
    [InlineData("GET", "/", "127.0.0.1:5290", null, false, 200)]
    [InlineData("GET", "/assets/app.js", Name, "https://" + Name, false, 200)]
    [InlineData("HEAD", "/index.html", Name, null, false, 200)]
    [InlineData("GET", "/", "evil.example", null, false, 400)]
    [InlineData("GET", "/", Name, "https://evil.example", false, 403)]
    [InlineData("GET", "/ws", Name, "https://" + Name, true, 403)]    // every WebSocket, from the right origin too
    [InlineData("GET", "/", "127.0.0.1:5290", null, true, 403)]
    [InlineData("POST", "/", Name, null, false, 405)]
    [InlineData("PUT", "/index.html", Name, null, false, 405)]
    [InlineData("OPTIONS", "/", Name, "https://" + Name, false, 405)]  // no preflight: no CORS at all
    [InlineData("GET", "/session-file", Name, null, false, 404)]
    [InlineData("GET", "/SESSION-FILE", Name, null, false, 404)]
    [InlineData("GET", "/session-file/x", Name, null, false, 404)]
    [InlineData("GET", "/plugins", Name, null, false, 404)]
    [InlineData("GET", "/plugins/git/widget.js", Name, null, false, 404)]
    public void Decide(string method, string path, string? host, string? origin, bool upgrade, int status)
    {
        var d = Policy().Decide(method, path, host, origin, upgrade);
        Assert.Equal(status, d.Status);
        Assert.Equal(status == 200, d.Serves);
    }

    [Theory]
    [InlineData("GET", "/m/", false, null, null, null, true)]              // no such header: the other checks decide
    [InlineData("POST", "/api/session", false, "same-origin", "cors", "empty", true)]
    [InlineData("GET", "/ws", true, "same-origin", "websocket", "websocket", true)]
    [InlineData("GET", "/api/files/get/x", false, "none", "navigate", "document", true)]   // Resume in the browser's own list
    [InlineData("GET", "/m/", false, "none", "navigate", "document", true)]
    [InlineData("GET", "/m/", false, "same-site", "navigate", "document", true)]          // a link that opens the app
    [InlineData("GET", "/pair", false, "cross-site", "navigate", "document", true)]
    [InlineData("GET", "/m/", false, "same-site", "navigate", "iframe", false)]
    [InlineData("GET", "/m/", false, "same-site", "no-cors", "empty", false)]
    [InlineData("GET", "/m/", false, "same-site", null, null, false)]
    [InlineData("GET", "/assets/app.js", false, "same-site", "no-cors", "script", false)]
    [InlineData("GET", "/api/session", false, "same-site", "no-cors", "image", false)]
    [InlineData("GET", "/api/session", false, "same-site", "navigate", "document", false)]
    [InlineData("GET", "/API/session", false, "same-site", "navigate", "document", false)]
    [InlineData("POST", "/m/", false, "same-site", "navigate", "document", false)]
    [InlineData("GET", "/ws", true, "same-site", "websocket", "websocket", false)]
    [InlineData("GET", "/m/", true, "same-site", "navigate", "document", false)]
    [InlineData("GET", "/m/", false, "cross-site", "cors", "empty", false)]
    [InlineData("GET", "/m/", false, "same-origin,same-site", "cors", "empty", false)]     // not a word a browser sends
    public void OnlyTheAppItself_OrALinkThatOpensIt_IsAnswered(string method, string path, bool upgrade, string? site, string? mode, string? dest, bool allowed)
        => Assert.Equal(allowed, WebRequestPolicy.CallerAllowed(method, path, upgrade, site, mode, dest));

    [Theory]
    [InlineData("*.ts.net")]
    [InlineData("*")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("box ts.net")]
    [InlineData("box.ts.net:0")]
    [InlineData("box.ts.net:")]
    [InlineData("http://box.ts.net")]
    public void AConfiguredName_IsADnsNameOnly(string entry)
        => Assert.Throws<ArgumentException>(() => new WebRequestPolicy(() => Port, [entry]));

    [Fact]
    public void TheSecurityHeaders_AreTheDesignsAndNeverCors()
    {
        var headers = WebRequestPolicy.SecurityHeaders.ToDictionary(h => h.Key, h => h.Value);
        Assert.Equal("default-src 'self'; img-src 'self' data:", headers["Content-Security-Policy"]);
        Assert.Equal("no-referrer", headers["Referrer-Policy"]);
        Assert.Equal("DENY", headers["X-Frame-Options"]);
        Assert.Equal("same-origin", headers["Cross-Origin-Resource-Policy"]);
        Assert.Equal("same-origin", headers["Cross-Origin-Opener-Policy"]);
        Assert.DoesNotContain(headers.Keys, k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }
}
