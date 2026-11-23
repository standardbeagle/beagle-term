using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration 12 and the close summary's one parser (B6a). A closed desktop keeps what was live and
/// blocked in it as it closed, by kind, so the Closed-here row can say "1 agent was working".
/// </summary>
public sealed class DesktopCloseSummaryTests
{
    [Fact]
    public void Upgrade_FromV11_AddsANullableColumn_AndKeepsExistingDesktops()
    {
        using var fixture = SessionStoreFixture.AtSchemaVersion(11);
        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at, detached_at)
                VALUES ('d-old', 'Yesterday', 0, 0, @t, @t, @t);
                """;
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        var store = fixture.OpenStore();

        Assert.True(store.GetSchemaVersion() >= 12);
        var row = fixture.GetRawRow("desktops", "id", "d-old");
        Assert.NotNull(row);
        Assert.True(row!.ContainsKey("close_summary_json"));
        Assert.Null(row["close_summary_json"]);

        // Additive: the old row is still a detached desktop, now with no summary recorded.
        var layout = new LayoutService(store).ListDesktops();
        var old = Assert.Single(layout.Desktops, d => d.Id == "d-old");
        Assert.NotNull(old.DetachedAt);
        Assert.Null(old.CloseSummary);
    }

    [Fact]
    public void AStoredValueThatNoLongerParses_ReadsAsNoSummary_AndTheLayoutStillLoads()
    {
        using var fixture = new SessionStoreFixture();
        var store = fixture.Store!;
        var svc = new LayoutService(store);
        svc.GetLayout();
        var second = svc.CreateDesktop("Second");
        svc.DetachDesktop(second);

        using (var connection = new SqliteConnection($"Data Source={fixture.DbPath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE desktops SET close_summary_json = '{not json' WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", second);
            cmd.ExecuteNonQuery();
        }

        var reloaded = new LayoutService(store).GetLayout();
        Assert.Null(Assert.Single(reloaded.Desktops, d => d.Id == second).CloseSummary);
    }

    private static DesktopCloseSummary? Parse(string json, out string? error)
    {
        using var doc = JsonDocument.Parse(json);
        return DesktopCloseSummary.Parse(doc.RootElement.Clone(), out error);
    }

    [Fact]
    public void Parse_TakesBothBuckets_AndDropsZeroCounts()
    {
        var summary = Parse("""{ "live": { "agent": 1, "task": 0, "inline-pty": 3 }, "blocked": { "agent": 1 } }""", out var error);

        Assert.Null(error);
        Assert.Equal(new Dictionary<string, int> { ["agent"] = 1, ["inline-pty"] = 3 }, summary!.Live);
        Assert.Equal(new Dictionary<string, int> { ["agent"] = 1 }, summary.Blocked);
    }

    [Fact]
    public void Parse_AMissingBucket_IsEmpty()
    {
        var summary = Parse("""{ "live": { "agent": 2 } }""", out var error);

        Assert.Null(error);
        Assert.Empty(summary!.Blocked);
    }

    [Fact]
    public void Parse_NullOrAbsent_IsNoSummary_AndNoError()
    {
        Assert.Null(DesktopCloseSummary.Parse(null, out var e1));
        Assert.Null(e1);
        Assert.Null(Parse("null", out var e2));
        Assert.Null(e2);
    }

    [Theory]
    [InlineData("""[1]""")]
    [InlineData(""" "agent" """)]
    [InlineData("""{ "live": [1] }""")]
    [InlineData("""{ "live": { "": 1 } }""")]
    [InlineData("""{ "live": { "Agent": 1 } }""")]
    [InlineData("""{ "live": { "a/b": 1 } }""")]
    [InlineData("""{ "live": { "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa": 1 } }""")]
    [InlineData("""{ "live": { "agent": "1" } }""")]
    [InlineData("""{ "live": { "agent": -1 } }""")]
    [InlineData("""{ "live": { "agent": 2.5 } }""")]
    [InlineData("""{ "blocked": { "agent": 100001 } }""")]
    [InlineData("""{ "blocked": { "agent": 99999999999 } }""")]
    public void Parse_RejectsWhatIsNotAKindToACount(string json)
    {
        Assert.Null(Parse(json, out var error));
        Assert.NotNull(error);
        // Fixed text: never echoes the offending key or value back to the client.
        Assert.StartsWith("'closeSummary", error);
        Assert.DoesNotContain("Agent", error);
    }

    [Fact]
    public void Parse_BoundsTheNumberOfKinds()
    {
        var kinds = string.Join(", ", Enumerable.Range(0, DesktopCloseSummary.MaxKinds + 1).Select(i => $"\"k{i}\": 1"));

        Assert.Null(Parse($$"""{ "live": { {{kinds}} } }""", out var error));
        Assert.Contains("too many kinds", error);
    }

    [Fact]
    public void TheStoredForm_RoundTrips()
    {
        var summary = Parse("""{ "live": { "agent": 1 }, "blocked": { "terminal": 2 } }""", out _)!;

        var back = DesktopCloseSummary.FromJson(summary.ToJson());

        Assert.Equal(summary.Live, back!.Live);
        Assert.Equal(summary.Blocked, back.Blocked);
    }
}
