using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Checks;

/// <summary>check.list / check.get / check.report over the wire, and the check.changed broadcast.</summary>
public class CheckRpcTests
{
    private static (ServerClient Client, MemoryStream Sink) Client()
    {
        var sink = new MemoryStream();
        return (new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink) { AutoFlush = true }), sink);
    }

    private static async Task Call(CheckRpcHandler h, ServerClient c, string method, string json)
    {
        using var doc = JsonDocument.Parse(json);
        await h.HandleAsync(method, c, new JsonRpcRequest(1, method, doc.RootElement.Clone()), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
    }

    private static string Text(MemoryStream s) => Encoding.UTF8.GetString(s.ToArray());

    [Fact]
    public async Task ASubscriber_HearsEveryChange_AndListAnswersWhatIsKept()
    {
        var h = new CheckRpcHandler(new CheckTracker(new CheckStore()), _ => "/repo");
        var (c, sink) = Client();
        await Call(h, c, "check.list", """{"subscribe":true}""");
        Assert.Contains("\"runs\":[]", Text(sink));

        await Call(h, c, "check.report", """{"kind":"lint","tool":"mylint","state":"failed","cwd":"/repo/web","diagnostics":[{"file":"a.js","line":2,"severity":"warning","message":"m"}]}""");
        var text = Text(sink);
        Assert.Contains("check.changed", text);
        Assert.Contains("\"phase\":\"finished\"", text);

        var run = Assert.Single(h.Store.List("/repo"));
        Assert.Equal((CheckStates.Failed, CheckSources.Reported, 1), (run.State, run.Source, run.Counts.Warnings));

        h.CleanupClient(c.Id);
        Assert.Equal(0, h.SubscriberCountForTest);
    }

    [Fact]
    public async Task AReportFile_IsParsedByTheDaemon_AndARelativeOneIsRefused()
    {
        var dir = Directory.CreateTempSubdirectory("beagle-check-rpc-");
        try
        {
            var h = new CheckRpcHandler(new CheckTracker(new CheckStore()));
            var (c, sink) = Client();
            var file = Path.Combine(dir.FullName, "junit.xml");
            File.WriteAllText(file, "<testsuite><testcase name=\"a\"/><testcase name=\"b\"><failure/></testcase></testsuite>");
            await Call(h, c, "check.report", $$"""{"kind":"test","tool":"x","state":"failed","file":{{JsonSerializer.Serialize(file)}}}""");
            var run = Assert.Single(h.Store.List(null));
            Assert.Equal((1, 1, CheckSources.Report), (run.Counts.Passed, run.Counts.Failed, run.Source));

            await Call(h, c, "check.report", """{"kind":"test","tool":"x","file":"relative.xml"}""");
            Assert.Contains("bad-file", Text(sink));
            await Call(h, c, "check.report", """{"kind":"deploy","tool":"x"}""");
            Assert.Contains("bad-request", Text(sink));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task ARunningReport_IsFinishedByItsId_AndAnUnknownIdIsNotFound()
    {
        var h = new CheckRpcHandler(new CheckTracker(new CheckStore()));
        var (c, sink) = Client();
        await Call(h, c, "check.report", """{"kind":"build","tool":"ci","state":"running"}""");
        var id = Assert.Single(h.Store.List(null)).Id;
        await Call(h, c, "check.report", $$"""{"id":"{{id}}","state":"passed","exitCode":0}""");
        Assert.Equal(CheckStates.Passed, h.Store.Get(id)!.State);

        await Call(h, c, "check.get", """{"id":"chk-nope"}""");
        Assert.Contains("not-found", Text(sink));
    }

    [Theory]
    [InlineData("""{"kind":"lint","tool":"kw","passed":-1}""", "passed", "bad-count")]
    [InlineData("""{"kind":"lint","tool":"kw","errors":1.5}""", "errors", "bad-count")]
    [InlineData("""{"kind":"lint","tool":"kw","warnings":"3"}""", "warnings", "bad-count")]
    [InlineData("""{"kind":"lint","tool":"kw","diagnostics":[{"message":"m","severity":"critical"}]}""", "diagnostics[0].severity", "bad-severity")]
    [InlineData("""{"kind":"lint","tool":"kw","diagnostics":[{"message":"m"},{"severity":"error"}]}""", "diagnostics[1].message", "bad-field")]
    [InlineData("""{"kind":"lint","tool":"kw","diagnostics":[{"message":"m","line":-2}]}""", "diagnostics[0].line", "bad-field")]
    [InlineData("""{"kind":"lint","tool":"kw","diagnostics":{"message":"m"}}""", "diagnostics", "bad-field")]
    [InlineData("""{"kind":"test","tool":"kw","failedTests":[{"message":"no name"}]}""", "failedTests[0].name", "bad-field")]
    [InlineData("""{"kind":"test","tool":"kw","failed_tests":"A.b"}""", "failed_tests", "bad-field")]
    [InlineData("""{"kind":7,"tool":"kw"}""", "kind", "bad-field")]
    public async Task AReport_ThatIsWrongInItself_IsRefusedNamingTheField(string json, string field, string reason)
    {
        var h = new CheckRpcHandler(new CheckTracker(new CheckStore()));
        var (c, sink) = Client();
        await Call(h, c, "check.report", json);
        var reply = Text(sink);
        Assert.Contains($"\"field\":{JsonSerializer.Serialize(field)}", reply);
        Assert.Contains($"\"reason\":\"{reason}\"", reply);
        Assert.Empty(h.Store.List(null));
    }

    [Fact]
    public async Task AReport_TakesEverySeveritySpellingItKnows_AndTheFailedTestsAlias()
    {
        var h = new CheckRpcHandler(new CheckTracker(new CheckStore()));
        var (c, sink) = Client();
        await Call(h, c, "check.report", """
            {"kind":"lint","tool":"kw","state":"failed","cwd":"/repo",
             "diagnostics":[{"message":"a","severity":"error"},{"message":"b","severity":"WARN"},{"message":"c","severity":"info"},{"message":"d"}],
             "failed_tests":["A.b",{"name":"C.d","message":"boom"}]}
            """);
        var run = Assert.Single(h.Store.List(null));
        Assert.Equal(["error", "warning", "info", "error"], run.Diagnostics.Select(d => d.Severity));
        Assert.Equal(["A.b", "C.d"], run.FailedTests.Select(t => t.Name));
        Assert.Equal((2, 1), (run.Counts.Errors, run.Counts.Warnings));
        // The reply carries the id at the top, so a reporter can finish a running report without digging.
        Assert.Contains($"\"id\":\"{run.Id}\"", Text(sink));
    }

    [Fact]
    public async Task AReport_KeepsTheFirstDiagnostics_MarksTheRunTruncated_AndRefusesPastTheInputCap()
    {
        var h = new CheckRpcHandler(new CheckTracker(new CheckStore()));
        var (c, sink) = Client();
        string Diags(int n) => "[" + string.Join(",", Enumerable.Range(0, n).Select(i => $$"""{"message":"m{{i}}","severity":"warning"}""")) + "]";

        await Call(h, c, "check.report", $$"""{"kind":"lint","tool":"kw","state":"failed","diagnostics":{{Diags(CheckLimits.MaxDiagnostics + 5)}}}""");
        var run = Assert.Single(h.Store.List(null));
        Assert.Equal(CheckLimits.MaxDiagnostics, run.Diagnostics.Count);
        Assert.True(run.Truncated);
        Assert.Equal(CheckLimits.MaxDiagnostics + 5, run.Counts.Warnings);

        await Call(h, c, "check.report", $$"""{"kind":"lint","tool":"kw","diagnostics":{{Diags(CheckLimits.MaxReportedItems + 1)}}}""");
        Assert.Contains("\"reason\":\"too-many\"", Text(sink));
        Assert.Contains($"the limit is {CheckLimits.MaxReportedItems}", Text(sink));

        var big = new string('x', CheckLimits.MaxReportParamsBytes);
        await Call(h, c, "check.report", $$"""{"kind":"lint","tool":"kw","command":"{{big}}"}""");
        Assert.Contains("\"reason\":\"too-large\"", Text(sink));
        Assert.Contains("1 MB", Text(sink));
        Assert.Single(h.Store.List(null));
    }
}
