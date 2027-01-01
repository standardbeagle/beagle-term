using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Http;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary><c>{{var}}</c> and <c>{{secret:NAME}}</c> resolution: what is substituted, where, and what is not.</summary>
public sealed class HttpVariablesTests
{
    private static string? Secrets(string name) => name switch { "TOKEN" => "tok-value", "PASS" => "pw", _ => null };

    private static HttpEnvironment Env(params (string Name, string Value)[] vars) => new()
    {
        Name = "e",
        Variables = vars.Select(v => new HttpKeyValue { Name = v.Name, Value = v.Value }).ToList(),
    };

    [Fact]
    public void SubstitutesEveryField_AndReportsTheSecretValuesUsed()
    {
        var spec = new HttpRequestSpec
        {
            Method = "{{verb}}",
            Url = "{{ base }}/u/{{id}}",
            Query = [new HttpKeyValue { Name = "{{qn}}", Value = "{{id}}" }],
            Headers = [new HttpKeyValue { Name = "X", Value = "{{secret:TOKEN}}" }],
            Body = new HttpBodySpec { Mode = HttpBodyModes.Raw, Text = "id={{id}}", ContentType = "{{ct}}" },
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "{{user}}", Password = "{{secret:PASS}}" },
        };
        var env = Env(("verb", "PUT"), ("base", "https://h"), ("id", "7"), ("qn", "q"), ("ct", "text/plain"), ("user", "me"));

        var r = HttpVariables.Resolve(spec, env, Secrets);

        Assert.Empty(r.Missing);
        Assert.Equal("PUT", r.Request.Method);
        Assert.Equal("https://h/u/7", r.Request.Url);
        Assert.Equal(("q", "7"), (r.Request.Query[0].Name, r.Request.Query[0].Value));
        Assert.Equal("tok-value", r.Request.Headers[0].Value);
        Assert.Equal("id=7", r.Request.Body.Text);
        Assert.Equal("text/plain", r.Request.Body.ContentType);
        Assert.Equal(("me", "pw"), (r.Request.Auth.Username, r.Request.Auth.Password));
        Assert.Equal(["pw", "tok-value"], r.SecretValues.Order());
        // The template is untouched.
        Assert.Equal("{{ base }}/u/{{id}}", spec.Url);
    }

    [Fact]
    public void AVariableMayNameASecret_OneLevelDeep()
    {
        var env = Env(("auth", "Bearer {{secret:TOKEN}}"), ("loop", "{{loop}}"));
        var r = HttpVariables.Resolve(new HttpRequestSpec
        {
            Url = "https://h/{{loop}}",
            Headers = [new HttpKeyValue { Name = "Authorization", Value = "{{auth}}" }],
        }, env, Secrets);
        Assert.Equal("Bearer tok-value", r.Request.Headers[0].Value);
        // A self-reference does not recurse: one level, then the text as it is.
        Assert.Equal("https://h/{{loop}}", r.Request.Url);
    }

    [Fact]
    public void ATypedCredentialIsReportedForMasking_ABlankedOneByName()
    {
        var env = new HttpEnvironment
        {
            Name = "e",
            Variables =
            [
                new HttpKeyValue { Name = "base", Value = "https://me:typed-pw@h" },
                new HttpKeyValue { Name = "token", Value = "typed-{{secret:TOKEN}}" },
                new HttpKeyValue { Name = "key", Redacted = true },
                new HttpKeyValue { Name = "empty" },
            ],
        };
        HttpRequestSpec With(string value) => new() { Url = "{{base}}", Headers = [new HttpKeyValue { Name = "X", Value = value }] };

        var r = HttpVariables.Resolve(With("{{token}}{{empty}}"), env, Secrets);
        Assert.Equal(["tok-value", "typed-pw", "typed-tok-value"], r.SecretValues.Order(StringComparer.Ordinal));
        Assert.Empty(r.Blanked);

        r = HttpVariables.Resolve(With("{{key}}"), env, Secrets);
        Assert.Equal(["key"], r.Blanked);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void WithoutAnEnvironment_OnlySecretsResolve()
    {
        var r = HttpVariables.Resolve(new HttpRequestSpec { Url = "https://h/{{x}}?t={{secret:TOKEN}}" }, null, Secrets);
        Assert.Equal("https://h/{{x}}?t=tok-value", r.Request.Url);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void MissingNamesAreReported_DisabledRowsAndVariablesIgnored()
    {
        var env = new HttpEnvironment { Name = "e", Variables = [new HttpKeyValue { Name = "off", Value = "x", Enabled = false }] };
        var r = HttpVariables.Resolve(new HttpRequestSpec
        {
            Url = "https://h/{{off}}/{{nope}}",
            Headers =
            [
                new HttpKeyValue { Name = "A", Value = "{{secret:NOT_HELD}}" },
                new HttpKeyValue { Name = "B", Value = "{{secret:ALSO_NOT}}", Enabled = false },
            ],
        }, env, Secrets);
        Assert.Equal(["nope", "off", "secret:NOT_HELD"], r.Missing);
        Assert.Single(r.Request.Headers);
    }
}
