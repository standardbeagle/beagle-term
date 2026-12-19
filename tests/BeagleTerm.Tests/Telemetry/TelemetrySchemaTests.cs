using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Telemetry;
using Xunit;

namespace BeagleTerm.Tests.TelemetryData;

/// <summary>
/// The schema is the contract between this app and the collector: one file, read by both. These hold
/// the client to it; services/telemetry-collector/test/schema.test.ts holds the collector to the same
/// file with the same cases (shared-cases.json).
/// </summary>
public class TelemetrySchemaTests
{
    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static TelemetrySchema Schema => TelemetrySchema.Current;

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    internal static AppFacts Facts => new("1.4.2", "stable", "installer", "windows", "windows-11", "x64");

    [Fact]
    public void TheEmbeddedSchemaIsTheDocumentedFile()
    {
        var onDisk = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "privacy", "telemetry-schema.v1.json"));
        Assert.Equal(new TelemetrySchema(onDisk).Fingerprint, Schema.Fingerprint);
        Assert.Equal(1, Schema.Version);
    }

    [Fact]
    public void EveryFeatureAndMetricIsDocumentedOnThePrivacyPage()
    {
        var page = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "privacy", "telemetry.md"));
        foreach (var feature in Schema.EnumValues("feature"))
        {
            var documented = page.Contains($"`{feature}`", StringComparison.Ordinal)
                || (feature.StartsWith("widget.", StringComparison.Ordinal) && page.Contains($"`{feature["widget.".Length..]}`", StringComparison.Ordinal));
            Assert.True(documented, $"{feature} is collected but not on docs/privacy/telemetry.md");
        }
        foreach (var metric in Schema.EnumValues("perfMetric"))
            Assert.Contains($"`{metric}`", page);
    }

    [Fact]
    public void ABatchTheAppBuildsIsAllowed()
    {
        var tally = new TelemetryTally();
        foreach (var f in Schema.EnumValues("feature")) tally.Count(f, 3);
        tally.Time("startup", TimeSpan.FromSeconds(1.5));
        tally.Time("connect.ssh", TimeSpan.FromSeconds(40));
        tally.Error(ErrorSignature.From(Thrown(), ErrorSignature.Gui));
        var batch = TelemetryPayload.Batch(new string('a', 32), new DateOnly(2026, 12, 11), Facts, tally.Snapshot());
        Assert.Empty(Schema.ValidateBatch(Parse(batch.ToJsonString())));
    }

    [Fact]
    public void TheSharedCasesAgreeWithTheClient()
    {
        // The same cases the collector's tests run: one file, two validators, one verdict.
        var path = Path.Combine(RepoRoot(), "docs", "privacy", "telemetry-schema-cases.json");
        var cases = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var c in cases["batch"]!.AsArray())
        {
            var errors = Schema.ValidateBatch(Parse(c!["payload"]!.ToJsonString()));
            Assert.True(c["valid"]!.GetValue<bool>() == (errors.Count == 0), $"batch case '{c["name"]}': {string.Join("; ", errors)}");
        }
        foreach (var c in cases["feedback"]!.AsArray())
        {
            var errors = Schema.ValidateFeedback(Parse(c!["payload"]!.ToJsonString()));
            Assert.True(c["valid"]!.GetValue<bool>() == (errors.Count == 0), $"feedback case '{c["name"]}': {string.Join("; ", errors)}");
        }
    }

    [Theory]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"hostname":"box"}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64","user":"me"}}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"features":{"cmd.git push":"1"}}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"features":{"app.start":7}}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2+abc123","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"}}""")]
    [InlineData("""{"schema":1,"installId":"me@example.com","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"}}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11-22631","arch":"x64"}}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"errors":[{"process":"gui","type":"System.IO.IOException","frames":["C:\\Users\\me\\repo"],"count":"1"}]}""")]
    [InlineData("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"},"errors":[{"process":"gui","type":"System.IO.IOException","frames":["BeagleTerm.X.Y"],"count":"1","message":"Could not find /home/me/x"}]}""")]
    [InlineData("""{"schema":2,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"}}""")]
    [InlineData("""{"schema":1,"day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"}}""")]
    public void AnythingTheSchemaDoesNotNameIsRejected(string json)
    {
        Assert.NotEmpty(Schema.ValidateBatch(Parse(json)));
    }

    [Fact]
    public void AnOversizedBatchIsRejected()
    {
        var frames = new JsonArray(Enumerable.Range(0, 4).Select(_ => (JsonNode)JsonValue.Create("BeagleTerm." + new string('A', 60) + ".B")!).ToArray());
        var batch = JsonNode.Parse("""{"schema":1,"installId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","day":"2026-12-11","app":{"version":"1.4.2","channel":"stable","install":"installer","os":"windows","osVersion":"windows-11","arch":"x64"}}""")!.AsObject();
        batch["errors"] = new JsonArray(Enumerable.Range(0, 200).Select(_ => (JsonNode)new JsonObject
        {
            ["process"] = "gui", ["type"] = "System.Exception", ["frames"] = frames.DeepClone(), ["count"] = "1",
        }).ToArray());
        var errors = Schema.ValidateBatch(Parse(batch.ToJsonString()));
        Assert.Contains(errors, e => e.Contains("limit", StringComparison.Ordinal) || e.Contains("more than", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFingerprintIgnoresCommentsButNotFields()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "privacy", "telemetry-schema.v1.json"));
        var recommented = text.Replace("\"How many times something happened in the day", "\"Reworded: how many times something happened in the day", StringComparison.Ordinal);
        Assert.NotEqual(text, recommented);
        Assert.Equal(Schema.Fingerprint, new TelemetrySchema(recommented).Fingerprint);

        var widened = text.Replace("\"app.start\",", "\"app.start\",\n        \"app.newThing\",", StringComparison.Ordinal);
        Assert.NotEqual(Schema.Fingerprint, new TelemetrySchema(widened).Fingerprint);
    }

    private static Exception Thrown()
    {
        try { throw new IOException("could not open C:\\Users\\alice\\secret-repo\\notes.txt on alice-laptop"); }
        catch (Exception ex) { return ex; }
    }
}
