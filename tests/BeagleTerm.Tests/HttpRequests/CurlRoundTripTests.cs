using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Http;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// "Copy as curl" reads back as the same request: parse(format(r)) == r for every request in the
/// parser's canonical form. Property-tested over seeded random requests, so a failure names its seed.
/// </summary>
public sealed class CurlRoundTripTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Characters a value may hold, quotes, spaces, shell metacharacters and newlines included: the
    // quoting is what is under test.
    private const string ValueChars = "abcXYZ019 -_.:/'\"$`\\!*?[]{}()|&;<>#~%+=,@\n\t";
    private const string NameChars = "abcdefXYZ-_";
    private const string PathChars = "abcxyz019-_./";

    private static string Pick(Random rng, string alphabet, int min, int max)
    {
        var n = rng.Next(min, max + 1);
        return new string(Enumerable.Range(0, n).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
    }

    /// <summary>Values that survive the shapes they sit in (a header value is trimmed; a query value cannot hold '&amp;').</summary>
    private static string HeaderValue(Random rng) => Pick(rng, ValueChars.Replace("\n", "").Replace("\t", "").Replace(" ", ""), 1, 12);
    private static string QueryValue(Random rng) => Pick(rng, "abc019-_.%~", 0, 8);

    internal static HttpRequestSpec Generate(Random rng)
    {
        var bodyMode = new[] { HttpBodyModes.None, HttpBodyModes.Raw, HttpBodyModes.Json, HttpBodyModes.Form, HttpBodyModes.Multipart }[rng.Next(5)];
        var body = bodyMode switch
        {
            HttpBodyModes.Raw => new HttpBodySpec
            {
                Mode = bodyMode,
                Text = Pick(rng, ValueChars, 0, 30),
                ContentType = rng.Next(2) == 0 ? null : "text/plain",
            },
            HttpBodyModes.Json => new HttpBodySpec { Mode = bodyMode, Text = "{\"k\": \"" + Pick(rng, "abc' $", 0, 10) + "\"}" },
            HttpBodyModes.Form or HttpBodyModes.Multipart => new HttpBodySpec
            {
                Mode = bodyMode,
                Fields = Enumerable.Range(0, rng.Next(1, 4))
                    .Select(_ => new HttpKeyValue { Name = Pick(rng, NameChars, 1, 6), Value = Pick(rng, ValueChars, 0, 10) }).ToList(),
            },
            _ => new HttpBodySpec(),
        };
        var implied = bodyMode == HttpBodyModes.None ? "GET" : "POST";
        var methods = bodyMode == HttpBodyModes.None ? new[] { "GET", "HEAD", "DELETE", "OPTIONS" } : new[] { "POST", "PUT", "PATCH", "GET" };
        var auth = rng.Next(3) switch
        {
            0 => new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = Pick(rng, NameChars, 1, 6), Password = Pick(rng, ValueChars, 0, 8) },
            1 => new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = Pick(rng, ValueChars, 0, 10) },
            _ => new HttpAuthSpec(),
        };
        return new HttpRequestSpec
        {
            Method = rng.Next(3) == 0 ? implied : methods[rng.Next(methods.Length)],
            Url = (rng.Next(2) == 0 ? "https://" : "http://") + Pick(rng, "abcxyz", 1, 6) + ".test" + "/" + Pick(rng, PathChars, 0, 10),
            Query = Enumerable.Range(0, rng.Next(0, 3)).Select(_ => new HttpKeyValue { Name = Pick(rng, NameChars, 1, 5), Value = QueryValue(rng) }).ToList(),
            Headers = Enumerable.Range(0, rng.Next(0, 3))
                .Select(_ => new HttpKeyValue { Name = "X-" + Pick(rng, NameChars, 1, 5), Value = rng.Next(5) == 0 ? "" : HeaderValue(rng) }).ToList(),
            Body = body,
            Auth = auth,
            Insecure = rng.Next(2) == 0,
            FollowRedirects = rng.Next(2) == 0,
            Compressed = rng.Next(2) == 0,
            FailOnError = rng.Next(2) == 0,
            TimeoutSeconds = rng.Next(3) == 0 ? rng.Next(1, 60) + (rng.Next(2) == 0 ? 0.5 : 0) : null,
        };
    }

    [Fact]
    public void FormatThenParse_IsTheIdentity()
    {
        for (var seed = 0; seed < 2000; seed++)
        {
            var rng = new Random(seed);
            var request = Generate(rng);
            var line = CurlFormatter.Format(request, includeCredentials: true);
            var decision = HttpCommandLine.Decide(line);
            Assert.True(decision.IsWidget, $"seed {seed}: refused ({decision.NativeReason}): {line}");
            Assert.Equal(JsonSerializer.Serialize(request, Json), JsonSerializer.Serialize(decision.Request, Json));
        }
    }

    [Fact]
    public void Format_RedactsCredentialsUnlessAsked_AndKeepsSecretReferences()
    {
        var request = new HttpRequestSpec
        {
            Url = "https://x.test",
            Headers =
            [
                new HttpKeyValue { Name = "Authorization", Value = "Bearer live-token" },
                new HttpKeyValue { Name = "Cookie", Value = "sid=abc" },
                new HttpKeyValue { Name = "X-Api-Key", Value = "{{secret:API_KEY}}" },
                new HttpKeyValue { Name = "Accept", Value = "text/plain" },
            ],
            Auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = "me", Password = "hunter2" },
        };

        var redacted = CurlFormatter.Format(request, includeCredentials: false);
        Assert.DoesNotContain("live-token", redacted);
        Assert.DoesNotContain("sid=abc", redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.Contains("{{secret:API_KEY}}", redacted);
        Assert.Contains("Accept: text/plain", redacted);
        Assert.Contains(CurlFormatter.Redacted, redacted);

        var full = CurlFormatter.Format(request, includeCredentials: true);
        Assert.Contains("live-token", full);
        Assert.Contains("me:hunter2", full);
    }

    [Fact]
    public void DisabledRows_AreLeftOut()
    {
        var request = new HttpRequestSpec
        {
            Url = "https://x.test",
            Headers = [new HttpKeyValue { Name = "X-Off", Value = "1", Enabled = false }],
            Query = [new HttpKeyValue { Name = "off", Value = "1", Enabled = false }],
        };
        var line = CurlFormatter.Format(request, includeCredentials: true);
        Assert.DoesNotContain("X-Off", line);
        Assert.DoesNotContain("off=1", line);
    }

    [Fact]
    public void InsecureIsVisibleInTheCopiedCommand()
    {
        Assert.Contains(" -k ", CurlFormatter.Format(new HttpRequestSpec { Url = "https://x.test", Insecure = true }, false) + " ");
    }
}
