using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Telemetry;
using BeagleTerm.Telemetry;
using Xunit;

namespace BeagleTerm.Tests.TelemetryData;

/// <summary>
/// Property-style: thousands of adversarial inputs — paths, host names, commands, e-mail addresses,
/// tokens, JSON and escape injection — pushed in through every door statistics have, and the claim
/// that none of it ever appears in what is sent. Each input carries a marker; the payload must never
/// contain the marker. Seeded, so a failure reproduces.
/// </summary>
public class TelemetryScrubbingTests
{
    private const string Marker = "ZQXMARK";
    private static readonly TelemetrySchema Schema = TelemetrySchema.Current;

    private static readonly string[] Shapes =
    [
        @"C:\Users\{0}\source\repos\secret-project\notes.txt",
        "/home/{0}/.ssh/id_rsa",
        "~/{0}/work/private repo/.env",
        @"\\fileserver\share\{0}",
        "{0}-laptop.corp.example.com",
        "{0}@example.com",
        "ssh {0}@10.0.0.5 -p 2222",
        "git push origin {0}/feature",
        "rm -rf /tmp/{0}",
        "GITHUB_TOKEN=ghp_{0}abcdef0123456789",
        "https://{0}.example.com/path?q=1",
        "BeagleTerm.{0}/escape",
        "BeagleTerm.App.{0} injected",
        "System.IO.{0}:Exception",
        "\",\"installId\":\"{0}",
        "{0}\nsecond line",
        "{0}\u0000\u001b[31mred",
        "café-{0}-naïve",
        "%2Fhome%2F{0}",
        "../../{0}",
        "widget.{0} x",
        "panel.{0}/x",
        "agent.{0} -y",
        "session.{0}.wsl://Ubuntu",
    ];

    /// <summary>Every adversarial input, each with the marker in it.</summary>
    public static IEnumerable<string> Adversarial(int seed, int count)
    {
        var rng = new Random(seed);
        for (var i = 0; i < count; i++)
        {
            var name = Marker + rng.Next(1000, 9999);
            var s = string.Format(Shapes[rng.Next(Shapes.Length)], name);
            if (rng.Next(4) == 0) s += " " + string.Format(Shapes[rng.Next(Shapes.Length)], name);
            yield return s;
        }
    }

    private static string BatchJson(TelemetryTally tally) =>
        TelemetryPayload.Batch(new string('b', 32), new DateOnly(2026, 12, 11), TelemetrySchemaTests.Facts, tally.Snapshot()).ToJsonString();

    [Fact]
    public void NoFeatureOrMetricNameFromOutsideTheListIsEverCounted()
    {
        var tally = new TelemetryTally();
        foreach (var s in Adversarial(1, 2000))
        {
            Assert.False(tally.Count(s));
            Assert.False(tally.Time(s, TimeSpan.FromSeconds(1)));
        }
        var json = BatchJson(tally);
        Assert.DoesNotContain(Marker, json);
        Assert.True(tally.Snapshot().IsEmpty);
    }

    [Fact]
    public void AnExceptionsMessageAndDataNeverReachTheSignature()
    {
        var tally = new TelemetryTally();
        var i = 0;
        foreach (var s in Adversarial(2, 500))
        {
            var ex = Throw(i++ % 4, s);
            var sig = ErrorSignature.From(ex, ErrorSignature.Gui);
            Assert.DoesNotContain(Marker, sig.Key);
            tally.Error(sig);
        }
        var json = BatchJson(tally);
        Assert.DoesNotContain(Marker, json);
        Assert.Empty(Schema.ValidateBatch(JsonDocument.Parse(json).RootElement));
    }

    private static Exception Throw(int kind, string text)
    {
        try
        {
            switch (kind)
            {
                case 0: throw new IOException(text);
                case 1: throw new AggregateException(text, new InvalidOperationException(text));
                case 2:
                    var e = new ArgumentException(text, text);
                    e.Data[text] = text;
                    throw e;
                default: throw new UnknownToSchemaException(text);
            }
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private sealed class UnknownToSchemaException(string m) : Exception(m);

    [Fact]
    public void ADaemonsTallyCannotSmuggleContentThroughTheWire()
    {
        var tally = new TelemetryTally();
        foreach (var s in Adversarial(3, 300))
        {
            var wire = new JsonObject
            {
                ["features"] = new JsonObject { [s] = 5, ["app.start"] = 1 },
                ["perf"] = new JsonObject { [s] = new JsonObject { ["1-2s"] = 1 }, ["startup"] = new JsonObject { [s] = 2 } },
                ["errors"] = new JsonArray(
                    new JsonObject { ["process"] = "daemon", ["type"] = s, ["frames"] = new JsonArray(), ["count"] = 1 },
                    new JsonObject { ["process"] = "daemon", ["type"] = "System.Exception", ["frames"] = new JsonArray(JsonValue.Create(s)), ["count"] = 1 },
                    new JsonObject { ["process"] = s, ["type"] = "System.Exception", ["frames"] = new JsonArray(), ["count"] = 1 },
                    new JsonObject { ["process"] = "daemon", ["type"] = "System.Exception", ["frames"] = new JsonArray(), ["count"] = 1, ["message"] = s }),
            };
            using var doc = JsonDocument.Parse(wire.ToJsonString());
            tally.Merge(TelemetryPayload.TallyFromWire(doc.RootElement));
        }
        var json = BatchJson(tally);
        Assert.DoesNotContain(Marker, json);
        Assert.Empty(Schema.ValidateBatch(JsonDocument.Parse(json).RootElement));
        Assert.Contains("app.start", json);   // the honest part still counts
    }

    [Fact]
    public void TheFinalGateRejectsContentInEveryStringOfABatch()
    {
        // Start from a full, valid batch; put an adversarial string into each string slot in turn
        // (and each map key): the schema must refuse every one, so nothing a bug let through is sent.
        var tally = new TelemetryTally();
        tally.Count("session.wsl"); tally.Count("widget.gitStatus");
        tally.Time("startup", TimeSpan.FromSeconds(1));
        tally.Error(ErrorSignature.From(Throw(0, "x"), ErrorSignature.Gui));
        var template = TelemetryPayload.Batch(new string('c', 32), new DateOnly(2026, 12, 11), TelemetrySchemaTests.Facts, tally.Snapshot());
        Assert.Empty(Schema.ValidateBatch(JsonDocument.Parse(template.ToJsonString()).RootElement));

        var slots = 0;
        foreach (var s in Adversarial(4, 60))
            foreach (var mutated in Mutations(template, s))
            {
                slots++;
                var errors = Schema.ValidateBatch(JsonDocument.Parse(mutated.ToJsonString()).RootElement);
                Assert.True(errors.Count > 0, $"accepted: {mutated.ToJsonString()}");
            }
        Assert.True(slots > 600, $"only {slots} mutations were tried");
    }

    /// <summary>Copies of <paramref name="root"/> with one string value, or one map key, replaced by <paramref name="s"/>.</summary>
    private static IEnumerable<JsonNode> Mutations(JsonNode root, string s)
    {
        var paths = new List<Func<JsonNode, bool>>();
        Collect(root, n => n, paths, s);
        foreach (var apply in paths)
        {
            var copy = root.DeepClone();
            if (apply(copy)) yield return copy;
        }
    }

    private static void Collect(JsonNode node, Func<JsonNode, JsonNode> locate, List<Func<JsonNode, bool>> into, string s)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, child) in o.ToList())
                {
                    var k = key;
                    into.Add(r => { var target = (JsonObject)locate(r); var v = target[k]?.DeepClone(); target.Remove(k); target[s] = v; return true; });
                    if (child is null) continue;
                    if (child is JsonValue cv && cv.GetValueKind() == JsonValueKind.String)
                        into.Add(r => { ((JsonObject)locate(r))[k] = s; return true; });
                    else
                        Collect(child, r => ((JsonObject)locate(r))[k]!, into, s);
                }
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    var idx = i;
                    if (a[i] is JsonValue av && av.GetValueKind() == JsonValueKind.String)
                        into.Add(r => { ((JsonArray)locate(r))[idx] = s; return true; });
                    else if (a[i] is { } child)
                        Collect(child, r => ((JsonArray)locate(r))[idx]!, into, s);
                }
                break;
        }
    }

    [Fact]
    public void FeedbackDiagnosticsCarryNoSettingThatIsNotAPlainWord()
    {
        foreach (var s in Adversarial(5, 400))
        {
            var draft = FeedbackBuilder.Build("bug", "my words", includeDiagnostics: true, TelemetrySchemaTests.Facts,
                _ => s, "off", [], Schema);
            Assert.DoesNotContain(Marker, draft.Payload["diagnostics"]!.ToJsonString());
            Assert.Empty(draft.Problems);
        }
    }

    [Fact]
    public void FeedbackTextIsTheUsersOwnAndBounded()
    {
        var draft = FeedbackBuilder.Build("nonsense", new string('x', 10_000) + "\u0007\r\n", false, TelemetrySchemaTests.Facts,
            _ => null, "off", [], Schema);
        Assert.Equal("other", (string?)draft.Payload["kind"]);
        Assert.Equal(FeedbackBuilder.MaxTextChars, ((string?)draft.Payload["text"])!.Length);
        Assert.Null(draft.Payload["diagnostics"]);
        Assert.Empty(draft.Problems);
        Assert.True(draft.GitHubUrl.Length <= FeedbackBuilder.MaxGitHubUrlChars);
        Assert.StartsWith(FeedbackBuilder.IssuesUrl + "?", draft.GitHubUrl);
    }

    [Fact]
    public void APageCanOnlyReportTheKindsItSees()
    {
        // TelemetryMessageHandler.Note's prefix rule plus the tally's list: a page cannot claim a
        // crash, a session or app start, and cannot invent a key.
        Assert.Equal(["widget.", "panel.", "agent."], TelemetryMessageHandler.PageReportablePrefixes);
        var tally = new TelemetryTally();
        Assert.True(tally.IsKnownFeature("widget.gitStatus"));
        Assert.False(tally.IsKnownFeature("widget.MyPluginNamedAfterMyEmployer"));
    }
}
