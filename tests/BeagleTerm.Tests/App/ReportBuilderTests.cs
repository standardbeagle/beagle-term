using System.Text.Json;
using BeagleTerm.App.Reports;
using Xunit;

namespace BeagleTerm.Tests.App;

public class ReportBuilderTests : IDisposable
{
    private readonly string _log = Path.Combine(Path.GetTempPath(), $"report-log-{Guid.NewGuid():N}.log");

    public void Dispose() { try { File.Delete(_log); } catch { /* temp */ } }

    private ReportBuilder Builder() => new(
        new Redactor(@"C:\Users\dev", "jdoe", "ANDY-PC"),
        () => _log,
        () => new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Report_CarriesTitleDescriptionAndEnvironment()
    {
        var b = Builder().Build(new ReportRequest { Title = "Tab freezes", Description = "Click New, then it hangs.", Category = "Bug" });
        Assert.Contains("# Tab freezes", b.Markdown);
        Assert.Contains("Category: bug", b.Markdown);
        Assert.Contains("Click New, then it hangs.", b.Markdown);
        Assert.Contains("## Environment", b.Markdown);
        Assert.True(b.Redacted);
        using var doc = JsonDocument.Parse(b.StateJson);
        Assert.Equal("bug", doc.RootElement.GetProperty("category").GetString());
        Assert.True(doc.RootElement.GetProperty("redacted").GetBoolean());
    }

    [Fact]
    public void UnknownCategory_BecomesOther()
        => Assert.Contains("Category: other", Builder().Build(new ReportRequest { Category = "'; drop table" }).Markdown);

    [Fact]
    public void EverySection_IsRedacted_WhenRedactionIsOn()
    {
        File.WriteAllLines(_log, ["opened C:\\Users\\dev\\work\\x", "GITHUB_TOKEN=ghp_abcdefghijklmnopqrstuvwxyz0123456789"]);
        var b = Builder().Build(new ReportRequest
        {
            Title = "crash on ANDY-PC",
            Description = "my password: hunter2hunter2 and mail me at a@b.com",
            ClientStateJson = "{\"cwd\":\"C:\\\\Users\\\\dev\\\\src\",\"api_key\":\"abc-xyz-123\"}",
        });
        var all = b.Markdown + b.StateJson;
        foreach (var leak in new[] { "jdoe", "ANDY-PC", "hunter2hunter2", "a@b.com", "ghp_abcdefghij", "abc-xyz-123" })
            Assert.DoesNotContain(leak, all);
    }

    [Fact]
    public void ClientState_StaysValidJson_AfterRedaction()
    {
        var b = Builder().Build(new ReportRequest
        {
            ClientStateJson = "{\"api_key\":\"abc-xyz-123\",\"errors\":[\"failed at C:\\\\Users\\\\dev\\\\x\"]}",
        });
        using var doc = JsonDocument.Parse(b.StateJson);
        var client = doc.RootElement.GetProperty("client");
        Assert.Equal("<redacted>", client.GetProperty("api_key").GetString());
    }

    [Fact]
    public void RedactionOff_KeepsTheText_AndSaysSo()
    {
        var b = Builder().Build(new ReportRequest { Description = "path C:\\Users\\dev\\x", Redact = false });
        Assert.Contains("C:\\Users\\dev\\x", b.Markdown);
        Assert.Contains("Redaction: OFF", b.Markdown);
        Assert.False(b.Redacted);
    }

    [Fact]
    public void OptedOutSections_AreAbsent()
    {
        File.WriteAllText(_log, "a log line\n");
        var b = Builder().Build(new ReportRequest
        {
            IncludeEnvironment = false, IncludeLog = false, IncludeClientState = false, ClientStateJson = "{\"x\":1}",
        });
        Assert.DoesNotContain("## Environment", b.Markdown);
        Assert.DoesNotContain("## Diagnostic log", b.Markdown);
        Assert.DoesNotContain("## Client state", b.Markdown);
        Assert.DoesNotContain("a log line", b.Markdown);
    }

    [Fact]
    public void LogTail_IsBounded()
    {
        File.WriteAllLines(_log, Enumerable.Range(1, 500).Select(i => $"line {i}"));
        var md = Builder().Build(new ReportRequest()).Markdown;
        Assert.Contains("line 500", md);
        Assert.DoesNotContain("line 200\n", md.Replace("\r\n", "\n"));   // the 201st line from the end is out
        Assert.Contains($"last {ReportBuilder.LogTailLines} lines", md);
    }

    [Fact]
    public void MissingLog_IsNotAnError()
    {
        var b = new ReportBuilder(new Redactor(null, null, null), () => Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid()))
            .Build(new ReportRequest { Title = "x" });
        Assert.DoesNotContain("## Diagnostic log", b.Markdown);
    }
}
