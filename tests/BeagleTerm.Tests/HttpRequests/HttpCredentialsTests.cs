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
