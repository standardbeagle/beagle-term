using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.BrowserWatch;

/// <summary>
/// What a browser panel's telemetry may carry (<see cref="BrowserTelemetry"/>): the allowlist per event
/// type, and every redaction — a panel may be showing a sign-in page, so these are tested hard.
/// </summary>
public class BrowserTelemetryTests
{
    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonObject S(string raw, bool bodies = false) =>
        BrowserTelemetry.Sanitize(J(raw), bodies) ?? throw new Xunit.Sdk.XunitException("dropped: " + raw);

    // -- shapes -----------------------------------------------------------------------------------

    [Fact]
    public void AConsoleEvent_KeepsLevelTextSourceAndRepeat_AndNothingElse()
    {
        var o = S("""{"type":"console","at":1764400000000,"level":"warn","text":"careful","source":{"url":"http://h/a.js","line":3,"col":9},"repeat":4,"cookie":"sid=1","extra":{"x":1}}""");
        Assert.Equal("console", (string?)o["type"]);
        Assert.Equal(1764400000000, (long)o["at"]!);
        Assert.Equal("warn", (string?)o["level"]);
        Assert.Equal("careful", (string?)o["text"]);
        Assert.Equal("http://h/a.js", (string?)o["source"]!["url"]);
        Assert.Equal(3, (long)o["source"]!["line"]!);
        Assert.Equal(4, (long)o["repeat"]!);
        Assert.Equal(["at", "level", "repeat", "source", "text", "type"], o.Select(kv => kv.Key).Order().ToArray());
    }

    [Fact]
    public void AnUnknownLevelIsLog_AndAnUnknownTypeIsDropped()
    {
        Assert.Equal("log", (string?)S("""{"type":"console","level":"trace","text":"t"}""")["level"]);
        Assert.Null(BrowserTelemetry.Sanitize(J("""{"type":"cookies","value":"sid=1"}"""), bodies: true));
        Assert.Null(BrowserTelemetry.Sanitize(J("""{"level":"log"}"""), bodies: true));
        Assert.Null(BrowserTelemetry.Sanitize(J("""["console"]"""), bodies: true));
    }

    [Fact]
    public void AnError_KeepsKindMessageSourceAndStack()
    {
        var o = S("""{"type":"error","kind":"unhandledrejection","message":"boom","stack":"Error: boom\n at f","source":{"url":"http://h/x.js","line":1,"col":2}}""");
        Assert.Equal("unhandledrejection", (string?)o["kind"]);
        Assert.Equal("boom", (string?)o["message"]);
        Assert.StartsWith("Error: boom", (string?)o["stack"]);
        Assert.Equal("error", (string?)S("""{"type":"error","kind":"weird","message":"m"}""")["kind"]);
    }

    [Fact]
    public void ARequestAndResponse_KeepTheirMetadata_ButNoHeadersOrBodiesWithoutOptIn()
    {
        var req = S("""{"type":"request","id":"r1","method":"post","url":"http://h/api","initiator":"fetch","headers":{"x-a":"1"},"body":"{\"a\":1}"}""");
        Assert.Equal("POST", (string?)req["method"]);
        Assert.Equal("r1", (string?)req["id"]);
        Assert.Equal("fetch", (string?)req["initiator"]);
        Assert.False(req.ContainsKey("headers"));
        Assert.False(req.ContainsKey("body"));

        var res = S("""{"type":"response","id":"r1","method":"GET","url":"http://h/api","status":201,"durationMs":12.345,"size":512,"mimeType":"application/json; charset=utf-8","headers":{"set-cookie":"a=b"},"body":"x","bodyTruncated":true}""");
        Assert.Equal(201, (int)res["status"]!);
        Assert.Equal(12.3, (double)res["durationMs"]!);
        Assert.Equal(512, (long)res["size"]!);
        Assert.Equal("application/json", (string?)res["mimeType"]);
        Assert.False(res.ContainsKey("headers"));
        Assert.False(res.ContainsKey("body"));
        Assert.False(res.ContainsKey("bodyTruncated"));
    }

    [Fact]
    public void ABadMethodOrIdIsNotCopiedThrough()
    {
        var o = S("""{"type":"request","id":"r 1<script>","method":"GET /x HTTP/1.1","url":"http://h/"}""");
        Assert.False(o.ContainsKey("id"));
        Assert.Equal("GET", (string?)o["method"]);
    }

    [Fact]
    public void NavLoadAndClosed_KeepOnlyTheirVocabulary()
    {
        Assert.Equal("push", (string?)S("""{"type":"nav","kind":"push","url":"http://h/a","title":"A"}""")["kind"]);
        Assert.Equal("load", (string?)S("""{"type":"nav","kind":"teleport","url":"http://h/a"}""")["kind"]);
        var load = S("""{"type":"load","state":"complete","url":"http://h/","status":404}""");
        Assert.Equal("complete", (string?)load["state"]);
        Assert.Equal(404, (int)load["status"]!);
        Assert.Equal("desktop-closed", (string?)S("""{"type":"closed","reason":"desktop-closed"}""")["reason"]);
        Assert.Equal("panel-closed", (string?)S("""{"type":"closed","reason":"window-gone"}""")["reason"]);
    }

    [Fact]
    public void TextIsBounded()
    {
        var text = new string('a', 50_000);
        var o = S(JsonSerializer.Serialize(new { type = "console", text }));
        Assert.True(((string)o["text"]!).Length <= BrowserTelemetry.MaxTextChars + 1);
        var url = "http://h/?" + new string('q', 20_000);
        Assert.True(BrowserTelemetry.RedactUrl(url).Length <= BrowserTelemetry.MaxUrlChars + 1);
    }

    [Theory]
    [InlineData("console")]
    [InlineData("errors")]
    [InlineData("network")]
    [InlineData("nav")]
    public void EveryGroupAdmitsOnlyItsTypes(string group)
    {
        var groups = new HashSet<string> { group };
        var admitted = BrowserTelemetry.EventTypes.Where(t => BrowserTelemetry.Wants(groups, t)).Order().ToArray();
        string[] expected = group switch
        {
            "console" => ["console", "error"],
            "errors" => ["error"],
            "network" => ["request", "response"],
            _ => ["load", "nav"],
        };
        Assert.Equal(expected, admitted);
        Assert.False(BrowserTelemetry.Wants(groups, "closed"));
    }

    // -- URLs -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("https://user:hunter2@example.com/x", "https://example.com/x")]
    [InlineData("https://example.com/cb?code=4/0AbCdEf&state=xyz", "https://example.com/cb?code=[redacted]&state=xyz")]
    [InlineData("https://example.com/cb#access_token=ya29.abc&token_type=Bearer&expires_in=3600",
        "https://example.com/cb#access_token=[redacted]&token_type=[redacted]&expires_in=3600")]
    [InlineData("https://example.com/cb#id_token=eyJabc.def.ghi", "https://example.com/cb#id_token=[redacted]")]
    [InlineData("https://h/?client_secret=s3&client_id=app", "https://h/?client_secret=[redacted]&client_id=app")]
    [InlineData("https://h/?refresh_token=r&password=p&PASSWD=q&api_key=k&apiKey=k2&X-Amz-Signature=sig&sig=s",
        "https://h/?refresh_token=[redacted]&password=[redacted]&PASSWD=[redacted]&api_key=[redacted]&apiKey=[redacted]&X-Amz-Signature=[redacted]&sig=[redacted]")]
    [InlineData("https://h/saml?SAMLResponse=PHNhbWw%2B&RelayState=r", "https://h/saml?SAMLResponse=[redacted]&RelayState=r")]
    [InlineData("https://h/?access%5Ftoken=x", "https://h/?access%5Ftoken=[redacted]")]
    [InlineData("https://h/page?q=shoes&page=2#section", "https://h/page?q=shoes&page=2#section")]
    [InlineData("http://localhost:5173/", "http://localhost:5173/")]
    public void AUrl_LosesItsCredentials_AndKeepsTheRest(string url, string expected) =>
        Assert.Equal(expected, BrowserTelemetry.RedactUrl(url));

    [Fact]
    public void ADataUrlKeepsOnlyItsMediaType() =>
        Assert.Equal("data:image/png;base64,…", BrowserTelemetry.RedactUrl("data:image/png;base64,iVBORw0KGgo" + new string('A', 5000)));

    [Fact]
    public void EveryUrlAnEventCarries_IsRedacted()
    {
        foreach (var raw in new[]
        {
            """{"type":"request","url":"https://u:p@h/cb?code=abc"}""",
            """{"type":"response","url":"https://u:p@h/cb?code=abc","status":200}""",
            """{"type":"nav","kind":"load","url":"https://u:p@h/cb?code=abc"}""",
            """{"type":"load","state":"complete","url":"https://u:p@h/cb?code=abc"}""",
            """{"type":"error","message":"m","source":{"url":"https://u:p@h/cb?code=abc"}}""",
            """{"type":"console","text":"t","source":{"url":"https://u:p@h/cb?code=abc"}}""",
        })
        {
            var json = S(raw, bodies: true).ToJsonString();
            Assert.DoesNotContain("abc", json);
            Assert.DoesNotContain("u:p@", json);
        }
    }

    // -- free text --------------------------------------------------------------------------------

    [Theory]
    [InlineData("Authorization: Bearer ya29.a0AfH6SMBx-very-secret_token", "Authorization: Bearer [redacted]")]
    [InlineData("basic dXNlcjpwYXNzd29yZA==", "basic [redacted]")]
    [InlineData("got eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.SflKxwRJSMeKKF2QT4fwpM ok", "got [redacted] ok")]
    [InlineData("nothing to see", "nothing to see")]
    [InlineData("bearer instruments and basic authentication", "bearer instruments and basic authentication")]
    public void FreeText_LosesBearerTokensAndJwts(string text, string expected)
    {
        Assert.Equal(expected, BrowserTelemetry.RedactText(text));
        Assert.Equal(expected, (string?)S(JsonSerializer.Serialize(new { type = "console", text }))["text"]);
        Assert.Equal(expected, (string?)S(JsonSerializer.Serialize(new { type = "error", message = text, stack = text }))["stack"]);
    }

    [Fact]
    public void SanitizingTwice_ChangesNothing()
    {
        const string raw = """{"type":"response","id":"r1","method":"POST","url":"https://u:p@h/cb?code=abc&x=1","status":200,"headers":{"Authorization":"Bearer abcdefghijkl","x-ok":"1"},"body":"{\"password\":\"p\",\"user\":\"u\"}","mimeType":"application/json"}""";
        var once = S(raw, bodies: true);
        var twice = BrowserTelemetry.Sanitize(J(once.ToJsonString()), bodies: true)!;
        Assert.Equal(once.ToJsonString(), twice.ToJsonString());
    }

    // -- headers (opt-in) -------------------------------------------------------------------------

    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("X-Api-Key")]
    [InlineData("x-goog-api-key")]
    [InlineData("X-Auth-Token")]
    [InlineData("X-CSRF-Token")]
    [InlineData("X-XSRF-TOKEN")]
    [InlineData("X-Amz-Security-Token")]
    [InlineData("x-session-id")]
    [InlineData("X-Client-Secret")]
    [InlineData("X-Hub-Signature-256")]
    public void WithBodies_ACredentialHeadersValue_IsRedacted(string name)
    {
        var raw = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "request", ["url"] = "http://h/", ["headers"] = new Dictionary<string, string> { [name] = "supersecretvalue123", ["accept"] = "text/html" },
        });
        var o = S(raw, bodies: true);
        var headers = o["headers"]!.AsObject();
        Assert.Equal(BrowserTelemetry.Redacted, (string?)headers[name.ToLowerInvariant()]);
        Assert.Equal("text/html", (string?)headers["accept"]);
        Assert.DoesNotContain("supersecretvalue123", o.ToJsonString());
    }

    [Fact]
    public void WithBodies_HeadersAsPairsAreRead_AndBounded()
    {
        var pairs = Enumerable.Range(0, 200).Select(i => new[] { $"x-h{i}", "v" }).Prepend(new[] { "Cookie", "sid=topsecret" }).ToArray();
        var o = S(JsonSerializer.Serialize(new { type = "response", url = "http://h/", headers = pairs }), bodies: true);
        var headers = o["headers"]!.AsObject();
        Assert.Equal(BrowserTelemetry.MaxHeaders, headers.Count);
        Assert.Equal(BrowserTelemetry.Redacted, (string?)headers["cookie"]);
        Assert.DoesNotContain("topsecret", o.ToJsonString());
    }

    [Fact]
    public void AHeaderValueCarryingABearerToken_UnderAnInnocentName_IsStillRedacted()
    {
        var o = S("""{"type":"request","url":"http://h/","headers":{"x-forwarded-for":"10.0.0.1","x-debug":"Bearer abc123defghijklmnop"}}""", bodies: true);
        Assert.Equal("10.0.0.1", (string?)o["headers"]!["x-forwarded-for"]);
        Assert.Equal("Bearer [redacted]", (string?)o["headers"]!["x-debug"]);
    }

    // -- bodies (opt-in) --------------------------------------------------------------------------

    [Fact]
    public void WithBodies_AJsonBody_LosesTheValuesOfCredentialKeys_AtAnyDepth()
    {
        const string body = """{"user":"ann","password":"hunter2","nested":{"access_token":"tok123","list":[{"client_secret":"cs1","n":1}]},"apiKey":"k-999","note":"ok"}""";
        var o = S(JsonSerializer.Serialize(new { type = "request", url = "http://h/login", body, mimeType = "application/json" }), bodies: true);
        var json = (string)o["body"]!;
        foreach (var secret in new[] { "hunter2", "tok123", "cs1", "k-999" }) Assert.DoesNotContain(secret, json);
        var parsed = JsonNode.Parse(json)!;
        Assert.Equal("ann", (string?)parsed["user"]);
        Assert.Equal("ok", (string?)parsed["note"]);
        Assert.Equal(1, (int)parsed["nested"]!["list"]![0]!["n"]!);
        Assert.Equal(BrowserTelemetry.Redacted, (string?)parsed["password"]);
    }

    [Fact]
    public void WithBodies_AFormBody_LosesTheValuesOfCredentialFields()
    {
        var o = S("""{"type":"request","url":"http://h/login","body":"username=ann&password=hunter2&csrf_token=abc&remember=1"}""", bodies: true);
        Assert.Equal("username=ann&password=[redacted]&csrf_token=[redacted]&remember=1", (string?)o["body"]);
    }

    [Fact]
    public void WithBodies_AnOversizedJsonBody_IsCut_AndItsCredentialPairsStillRedacted()
    {
        var body = "{\"password\":\"hunter2\",\"token\":\"t0k\",\"pad\":\"" + new string('x', 20_000) + "\"}";
        var o = S(JsonSerializer.Serialize(new { type = "response", url = "http://h/", body, status = 200 }), bodies: true);
        var cut = (string)o["body"]!;
        Assert.True(cut.Length <= BrowserTelemetry.MaxBodyChars + 64);
        Assert.True((bool)o["bodyTruncated"]!);
        Assert.DoesNotContain("hunter2", cut);
        Assert.DoesNotContain("t0k", cut);
    }

    [Fact]
    public void WithBodies_ATextBody_LosesBearerTokens()
    {
        var o = S("""{"type":"response","url":"http://h/","body":"token: Bearer abcd1234efgh5678 and more","mimeType":"text/plain"}""", bodies: true);
        Assert.Equal("token: Bearer [redacted] and more", (string?)o["body"]);
    }

    [Theory]
    [InlineData("code", true)]
    [InlineData("Access-Token", true)]
    [InlineData("SESSIONID", true)]
    [InlineData("oauth_verifier", true)]
    [InlineData("q", false)]
    [InlineData("page", false)]
    [InlineData("client_id", false)]
    [InlineData("redirect_uri", false)]
    public void SecretNames(string name, bool secret) => Assert.Equal(secret, BrowserTelemetry.IsSecretName(name));
}
