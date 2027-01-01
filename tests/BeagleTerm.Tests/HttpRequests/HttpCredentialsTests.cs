using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// What a persisted request definition may hold (<see cref="HttpCredentials"/>): typed credentials are
/// blanked and marked, references are kept, and the request says which fields to re-enter. One case
/// per field the rule names, plus the panel attachment payload both layouts store through it.
/// </summary>
public sealed class HttpCredentialsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static HttpRequestSpec WithHeader(string name, string value) =>
        new() { Url = "https://x.test", Headers = [new HttpKeyValue { Name = name, Value = value }] };

    [Theory]
    [InlineData("Authorization", "Bearer typed")]
    [InlineData("authorization", "Basic dXNlcjpwYXNz")]
    [InlineData("Proxy-Authorization", "Basic abc")]
    [InlineData("Cookie", "sid=abc; theme=dark")]
    [InlineData("X-Api-Key", "k-123")]
    public void TypedCredentialHeader_IsBlankedAndMarked(string name, string value)
    {
        var safe = HttpCredentials.ForPersistence(WithHeader(name, value));
        Assert.Equal("", safe.Headers[0].Value);
        Assert.True(safe.Headers[0].Redacted);
        Assert.Equal([$"{name} header"], safe.RedactedFields!);
    }

    [Theory]
    [InlineData("Authorization", "Bearer {{secret:GH_TOKEN}}")]
    [InlineData("Authorization", "{{secret:RAW}}")]
    [InlineData("Authorization", "Bearer {{token}}")]
    [InlineData("Cookie", "sid={{secret:SID}}; csrf={{csrf}}")]
    [InlineData("Accept", "application/json")]
    [InlineData("Authorization", "")]
    public void References_AndOrdinaryHeaders_AreKeptVerbatim(string name, string value)
    {
        var safe = HttpCredentials.ForPersistence(WithHeader(name, value));
        Assert.Equal(value, safe.Headers[0].Value);
        Assert.False(safe.Headers[0].Redacted);
        Assert.Null(safe.RedactedFields);
    }

    [Theory]
    [InlineData("token", "typed", "typed")]
    [InlineData("auth", "Bearer typed", "Bearer typed|typed")]
    [InlineData("cookie", "sid=typed-sid; csrf={{csrf}}; x=1", "sid=typed-sid; csrf={{csrf}}; x=1|typed-sid")]
    [InlineData("base", "me:typed@x.test", "typed")]
    [InlineData("contact", "mailto:bob@x.test", "")]
    [InlineData("note", "12:30 call bob@x.test", "")]
    [InlineData("payload", "{\"email\":\"a@x.test\"}", "")]
    [InlineData("base", "https://me:p%40ss@x.test/a", "p%40ss|p@ss")]
    [InlineData("base", "https://x.test/a?sig=typed&page=2", "typed")]
    [InlineData("token", "{{secret:T}}", "")]
    [InlineData("auth", "Bearer {{secret:T}}", "")]
    [InlineData("cookie", "sid={{secret:S}}", "")]
    [InlineData("base", "https://me:{{secret:PW}}@x.test", "")]
    [InlineData("base", "http://localhost:3000", "")]
    [InlineData("max_tokens", "100", "")]
    [InlineData("token", "", "")]
    public void EnvironmentVariable_HoldsATypedCredential(string name, string value, string typed)
    {
        Assert.Equal(typed.Split('|', StringSplitOptions.RemoveEmptyEntries), HttpCredentials.TypedCredentials(name, value));

        var safe = HttpCredentials.ForPersistence(new HttpEnvironment { Name = "e", Variables = [new HttpKeyValue { Name = name, Value = value }] }).Variables[0];
        Assert.Equal((typed.Length == 0 ? value : "", typed.Length > 0), (safe.Value, safe.Redacted));
    }

    [Fact]
    public void Environment_WrittenByHand_MayHoldNulls()
    {
        var environment = JsonSerializer.Deserialize<HttpEnvironment>("""{"name":"e","variables":[null,{"name":"a","value":null},{"name":null,"value":"b"}]}""", Json)!;
        Assert.Equal([("a", ""), ("", "b")], HttpCredentials.ForPersistence(environment).Variables.Select(v => (v.Name, v.Value)));
        Assert.Empty(HttpCredentials.NamesOnly(JsonSerializer.Deserialize<HttpEnvironment>("""{"name":"e","variables":null}""", Json)!).Variables);
    }

    [Fact]
    public void Cookie_WithOneTypedValueAmongReferences_IsBlanked()
    {
        var safe = HttpCredentials.ForPersistence(WithHeader("Cookie", "sid={{secret:SID}}; other=typed"));
        Assert.Equal("", safe.Headers[0].Value);
    }

    [Fact]
    public void ApiKeyHeader_NamedByTheAuth_IsACredentialToo()
    {
        var request = WithHeader("X-Custom-Key", "typed") with
        {
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.ApiKey, KeyName = "X-Custom-Key", KeyValue = "typed-key" },
        };
        var safe = HttpCredentials.ForPersistence(request);
        Assert.Equal("", safe.Headers[0].Value);
        Assert.Equal("", safe.Auth.KeyValue);
        Assert.True(safe.Auth.Redacted);
        Assert.Equal(["X-Custom-Key header", "API key value"], safe.RedactedFields!);
        Assert.Equal("X-Custom-Key", safe.Auth.KeyName);
    }

    [Fact]
    public void BasicPassword_IsBlanked_UsernameKept()
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "me", Password = "hunter2" },
        });
        Assert.Equal(("me", ""), (safe.Auth.Username, safe.Auth.Password));
        Assert.True(safe.Auth.Redacted);
        Assert.Equal(["Basic password"], safe.RedactedFields!);
    }

    [Fact]
    public void BearerToken_IsBlanked_ASecretReferenceIsNot()
    {
        var typed = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test", Auth = new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = "eyJ.typed" },
        });
        Assert.Equal("", typed.Auth.Token);
        Assert.Equal(["Bearer token"], typed.RedactedFields!);

        var reference = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test", Auth = new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = "{{secret:TOKEN}}" },
        });
        Assert.Equal("{{secret:TOKEN}}", reference.Auth.Token);
        Assert.False(reference.Auth.Redacted);
        Assert.Null(reference.RedactedFields);
    }

    [Fact]
    public void ApiKeyValue_InTheQuery_IsBlanked()
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.ApiKey, KeyName = "api_key", KeyValue = "typed", KeyIn = "query" },
        });
        Assert.Equal("", safe.Auth.KeyValue);
        Assert.Equal(["API key value"], safe.RedactedFields!);
    }

    [Fact]
    public void AnUnselectedAuthField_HoldsNothingTyped()
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test",
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.None, Token = "left-over", Password = "left-over" },
        });
        Assert.Null(safe.Auth.Token);
        Assert.Null(safe.Auth.Password);
    }

    [Theory]
    [InlineData("https://me:pw@x.test/a?b=1", "https://me@x.test/a?b=1", true)]
    [InlineData("http://me:pw@x.test", "http://me@x.test", true)]
    [InlineData("https://me@x.test/a", "https://me@x.test/a", false)]
    [InlineData("https://me:{{secret:PW}}@x.test/a", "https://me:{{secret:PW}}@x.test/a", false)]
    [InlineData("https://x.test/a@b:c", "https://x.test/a@b:c", false)]
    [InlineData("https://x.test:8443/a@b", "https://x.test:8443/a@b", false)]
    [InlineData("https://[::1]:8443/a@b", "https://[::1]:8443/a@b", false)]
    [InlineData("https://{{host}}:{{port}}/a@b", "https://{{host}}:{{port}}/a@b", false)]
    [InlineData("https://{{secret:USER}}@x.test/a", "https://{{secret:USER}}@x.test/a", false)]
    [InlineData("https://me:p/w@x.test/a", "https://me@x.test/a", true)]
    [InlineData("https://me:p?w@x.test/a", "https://me@x.test/a", true)]
    [InlineData("https://me:p#w@x.test/a", "https://me@x.test/a", true)]
    [InlineData("me:pw@x.test/a?next=https://y.test", "me@x.test/a?next=https://y.test", true)]
    [InlineData("", "", false)]
    [InlineData("https://", "https://", false)]
    public void UrlUserinfoPassword_IsBlanked(string url, string expected, bool redacted)
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec { Url = url });
        Assert.Equal(expected, safe.Url);
        Assert.Equal(redacted, safe.RedactedFields?.Contains("URL password") == true);
    }

    [Fact]
    public void ReRedactingABlankedDefinition_KeepsTheListOfWhatToReEnter()
    {
        var once = HttpCredentials.ForPersistence(WithHeader("Authorization", "Bearer typed"));
        var twice = HttpCredentials.ForPersistence(JsonSerializer.Deserialize<HttpRequestSpec>(JsonSerializer.Serialize(once, Json), Json)!);
        Assert.Equal(["Authorization header"], twice.RedactedFields!);
        Assert.True(twice.Headers[0].Redacted);
    }

    [Fact]
    public void Markers_AreOmittedFromJsonWhenNothingWasBlanked()
    {
        var json = JsonSerializer.Serialize(HttpCredentials.ForPersistence(WithHeader("Accept", "x")), Json);
        Assert.DoesNotContain("redacted", json, StringComparison.OrdinalIgnoreCase);
    }

    // ---- names that say a value is a credential -------------------------------------------------

    [Theory]
    [InlineData("X-Demo-Token", true)]
    [InlineData("DemoApiKey", true)]
    [InlineData("X-Client-Secret", true)]
    [InlineData("X-Hub-Signature-256", true)]
    [InlineData("X-Demo-Auth", true)]
    [InlineData("X-Session-Id", true)]
    [InlineData("dbpass", true)]
    [InlineData("X-Author", false)]
    [InlineData("X-Keyword", false)]
    [InlineData("X-Request-Id", false)]
    public void AHeader_IsACredentialByItsName(string name, bool blanked)
    {
        var safe = HttpCredentials.ForPersistence(WithHeader(name, "made-up"));
        Assert.Equal(blanked ? "" : "made-up", safe.Headers[0].Value);
        Assert.Equal(blanked ? $"{name} header" : null, safe.RedactedFields?.Single());
    }

    [Theory]
    [InlineData("https://x.test/a?page=2&access_token=made-up&q=x#top", "https://x.test/a?page=2&access_token=&q=x#top", "access_token query parameter")]
    [InlineData("https://x.test/a?api%5Fkey=made-up", "https://x.test/a?api%5Fkey=", "api_key query parameter")]
    [InlineData("https://x.test/a#id_token=made-up&state=1", "https://x.test/a#id_token=&state=1", "id_token query parameter")]
    [InlineData("https://x.test/a?sig={{secret:S}}&page=2", "https://x.test/a?sig={{secret:S}}&page=2", null)]
    [InlineData("https://x.test/a?auth=Bearer%20{{secret:S}}&{{secret:P}}=2", "https://x.test/a?auth=Bearer%20{{secret:S}}&{{secret:P}}=2", null)]
    [InlineData("https://x.test/a?max_tokens=100&author=me", "https://x.test/a?max_tokens=100&author=me", null)]
    public void AUrlsQuery_KeepsWhatIsNoCredential(string url, string expected, string? field)
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec { Url = url });
        Assert.Equal(expected, safe.Url);
        Assert.Equal(field, safe.RedactedFields?.Single());
    }

    [Fact]
    public void QueryRowsAndFormFields_AreBlankedByName_AndMarked()
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test",
            Query = [new HttpKeyValue { Name = "page", Value = "2" }, new HttpKeyValue { Name = "token", Value = "made-up", Enabled = false }],
            Body = new HttpBodySpec
            {
                Mode = HttpBodyModes.Form,
                Fields = [new HttpKeyValue { Name = "user", Value = "me" }, new HttpKeyValue { Name = "password", Value = "made-up" }, new HttpKeyValue { Name = "client_secret", Value = "{{secret:C}}" }],
            },
        });
        Assert.Equal([("2", false), ("", true)], safe.Query.Select(q => (q.Value, q.Redacted)));
        Assert.Equal([("me", false), ("", true), ("{{secret:C}}", false)], safe.Body.Fields.Select(f => (f.Value, f.Redacted)));
        Assert.Equal(["token query parameter", "password body field"], safe.RedactedFields!);
    }

    [Theory]
    // JSON keeps its layout, and references without quotes, which are no JSON.
    [InlineData("json", null, "{ \"user\": \"me\",\n  \"password\": \"made\\\"-up\", \"n\": {{count}} }", "{ \"user\": \"me\",\n  \"password\": \"\", \"n\": {{count}} }")]
    [InlineData("json", null, "{\"auth\":{\"a\":\"made-up\",\"b\":[\"made-up\",7,true]},\"c\":\"d\"}", "{\"auth\":{\"a\":\"\",\"b\":[\"\",\"\",true]},\"c\":\"d\"}")]
    [InlineData("json", null, "{\"apiKey\":\"{{secret:K}}\",\"max_tokens\":100,\"pin_token\":1234}", "{\"apiKey\":\"{{secret:K}}\",\"max_tokens\":100,\"pin_token\":\"\"}")]
    [InlineData("json", null, "{\"secret\":\"made-up", "{\"secret\":\"\"")]
    // curl -d sends JSON under the form type unless told otherwise.
    [InlineData("raw", null, "{\"token\":\"made-up\"}", "{\"token\":\"\"}")]
    [InlineData("raw", "application/problem+json", "\n[{\"token\":\"made-up\"}]", "\n[{\"token\":\"\"}]")]
    [InlineData("raw", null, "user=me&password=made%2Dup", "user=me&password=")]
    [InlineData("raw", null, "{{first}}&password=made-up", "{{first}}&password=")]
    [InlineData("raw", null, "[user]=me&password=made-up", "[user]=me&password=")]
    [InlineData("raw", null, "<a token=\"word\">b</a>", "<a token=\"word\">b</a>")]
    [InlineData("raw", "text/plain", "the token=word stays", "the token=word stays")]
    public void ABodysCredentials_AreBlankedWhereTheyStand(string mode, string? contentType, string text, string expected)
    {
        var request = new HttpRequestSpec { Url = "https://x.test", Body = new HttpBodySpec { Mode = mode, ContentType = contentType, Text = text } };
        var safe = HttpCredentials.ForPersistence(request);
        Assert.Equal(expected, safe.Body.Text);
        Assert.Equal(text != expected, safe.RedactedFields is not null);
        Assert.Equal(expected, HttpCredentials.ForPersistence(safe).Body.Text);
    }

    /// <summary>A URL is split at '?' and '&amp;' only, by the importer and the URL box alike.</summary>
    [Fact]
    public void AQueryRow_CanHoldMorePairsAndTheFragment()
    {
        var request = new HttpRequestSpec
        {
            Url = "https://x.test/a",
            Query = [new HttpKeyValue { Name = "page", Value = "2#access_token=made-up&state=1" }, new HttpKeyValue { Name = "q", Value = "a&sig=made-up" }],
        };
        Assert.Equal(["2#access_token=&state=1", "a&sig="], HttpCredentials.ForPersistence(request).Query.Select(q => q.Value));
    }

    [Fact]
    public void TheApiKeysOwnName_CountsInTheQueryToo()
    {
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec
        {
            Url = "https://x.test/a?appid=made-up",
            Query = [new HttpKeyValue { Name = "appid", Value = "made-up" }],
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.ApiKey, KeyName = "appid", KeyIn = "query", KeyValue = "{{secret:A}}" },
        });
        Assert.Equal(("https://x.test/a?appid=", ""), (safe.Url, safe.Query[0].Value));
    }

    [Fact]
    public void RowsThatAreNull_AreLeftOut()
    {
        var request = JsonSerializer.Deserialize<HttpRequestSpec>("""{"url":"https://x.test","query":[null,{"name":null,"value":null}],"headers":[null],"body":{"fields":[null]}}""", Json)!;
        var safe = HttpCredentials.ForPersistence(request);
        Assert.Equal(("", ""), (safe.Query.Single().Name, safe.Query.Single().Value));
        Assert.Empty(safe.Headers);
        Assert.Empty(safe.Body.Fields);
    }

    /// <summary>The work grows with the text: a long name is read once, not for each value under it.</summary>
    [Fact]
    public void ALongNameOverManyValues_IsNamedShort()
    {
        var text = "{\"" + new string('a', 400_000) + "token\":[" + string.Join(',', Enumerable.Repeat("1", 200_000)) + "]}";
        var safe = HttpCredentials.ForPersistence(new HttpRequestSpec { Url = "https://x.test", Body = new HttpBodySpec { Mode = HttpBodyModes.Json, Text = text } });
        Assert.DoesNotContain('1', safe.Body.Text!);
        Assert.True(Assert.Single(safe.RedactedFields!).Length < 150);
    }

    [Fact]
    public void AContentTypeHeader_SaysWhatARawBodyIs()
    {
        var request = WithHeader("content-type", "text/plain") with { Body = new HttpBodySpec { Mode = HttpBodyModes.Raw, Text = "token=word" } };
        Assert.Equal("token=word", HttpCredentials.ForPersistence(request).Body.Text);
    }

    // ---- the httpRequest panel's attachment payload ---------------------------------------------

    private static string Payload(HttpRequestSpec request) => new JsonObject
    {
        ["widgetKind"] = "httpRequest",
        ["repoPath"] = "http:1",
        ["connected"] = true,
        ["args"] = new JsonObject { ["request"] = JsonSerializer.Serialize(request, Json) },
    }.ToJsonString();

    [Fact]
    public void PanelPayload_DefinitionIsStoredBlanked()
    {
        var payload = Payload(new HttpRequestSpec
        {
            Url = "https://me:pw@x.test",
            Headers = [new HttpKeyValue { Name = "Authorization", Value = "Bearer typed" }, new HttpKeyValue { Name = "X-Ref", Value = "{{secret:A}}" }],
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "me", Password = "pw2" },
        });
        var stored = HttpCredentials.ForPersistedPanelPayload(payload)!;
        Assert.DoesNotContain("typed", stored);
        Assert.DoesNotContain("pw2", stored);
        Assert.DoesNotContain(":pw@", stored);
        Assert.Contains("{{secret:A}}", stored);

        var request = JsonSerializer.Deserialize<HttpRequestSpec>(JsonNode.Parse(stored)!["args"]!["request"]!.GetValue<string>(), Json)!;
        Assert.Equal(["Authorization header", "Basic password", "URL password"], request.RedactedFields!);
        Assert.Equal("http:1", JsonNode.Parse(stored)!["repoPath"]!.GetValue<string>());
    }

    [Fact]
    public void OtherPayloads_AreUntouched()
    {
        const string git = "{\"widgetKind\":\"gitStatus\",\"repoPath\":\"/r\",\"connected\":true,\"args\":{\"request\":\"Bearer typed\"}}";
        Assert.Same(git, HttpCredentials.ForPersistedPanelPayload(git));
        Assert.Null(HttpCredentials.ForPersistedPanelPayload(null));
    }

    [Fact]
    public void PanelPayload_WithAnUnreadableDefinition_DropsIt()
    {
        const string bad = "{\"widgetKind\":\"httpRequest\",\"repoPath\":\"http:1\",\"args\":{\"request\":\"not json Bearer typed\"}}";
        var stored = HttpCredentials.ForPersistedPanelPayload(bad)!;
        Assert.DoesNotContain("typed", stored);
        Assert.Contains("http:1", stored);
    }
}
