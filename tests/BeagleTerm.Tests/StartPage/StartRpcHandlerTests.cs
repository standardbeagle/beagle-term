using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.Start;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.StartPage;

/// <summary><c>start.found</c> on the wire. What a look goes through is tests/Statewalk/models/start-found.kdl.</summary>
public sealed class StartRpcHandlerTests
{
    private sealed class Source(string id, Func<StartReading> read) : IStartSource
    {
        public string Id => id;
        public StartReading Read() => read();
    }

    /// <summary>A source read at once, on the asking thread.</summary>
    private static SharedStartRead Now(string id, Func<StartReading> read) => new(new Source(id, read), r =>
    {
        try { return Task.FromResult(r()); }
        catch (Exception ex) { return Task.FromException<StartReading>(ex); }
    });

    private static StartReading Many(string id, int count) =>
        new([.. Enumerable.Range(0, count).Select(i => new StartEntry($"{id}:{i}", id, $"{id}{i}", Command: "x"))]);

    private static async Task<JsonElement> Ask(StartRpcHandler handler, object? args = null)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, StartCapabilityMethods.Found, args ?? new { }))!;
        await handler.HandleAsync(StartCapabilityMethods.Found, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    [Fact]
    public async Task AFailure_IsSaidAsOne_WithoutWhatWentWrong_AndTheOthersStand()
    {
        var handler = new StartRpcHandler([
            Now("a", () => throw new IOException("/secret/place")), Now("b", () => Many("b", 1)), Now("c", () => new([], "not-installed"))], new FakeTimeProvider());
        var reply = await Ask(handler);
        Assert.DoesNotContain("secret", reply.GetRawText());
        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("complete").GetBoolean());
        Assert.Equal(["failed", "found", "nothing"], result.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("state").GetString()!));
        Assert.Equal("not-installed", result.GetProperty("sources")[2].GetProperty("reason").GetString());
        Assert.Equal("b:0", Assert.Single(result.GetProperty("entries").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task ALongSource_IsCutShort_AndSaysSo()
    {
        var handler = new StartRpcHandler([Now("a", () => Many("a", StartRun.MaxEntriesPerSource + 1)), Now("b", () => Many("b", StartRun.MaxEntriesPerSource))], new FakeTimeProvider());
        var result = (await Ask(handler)).GetProperty("result");
        Assert.Equal(2 * StartRun.MaxEntriesPerSource, result.GetProperty("entries").GetArrayLength());
        Assert.Equal([true, false], result.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("truncated").GetBoolean()));
    }

    [Fact]
    public async Task ALookNoLongerKept_AndAnUnknownSource_AreRefused()
    {
        var handler = new StartRpcHandler([Now("a", () => Many("a", 1))], new FakeTimeProvider());
        var first = (await Ask(handler)).GetProperty("result").GetProperty("runId").GetString();
        Assert.Equal("unknown-source", Reason(await Ask(handler, new { runId = first, retry = "z" })));
        for (var i = 0; i < StartRpcHandler.MaxRuns; i++) await Ask(handler);
        Assert.Equal("unknown-run", Reason(await Ask(handler, new { runId = first })));

        static string? Reason(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();
    }

    [Fact]
    public async Task AReadThatHangs_IsJoinedByTheNextLook_NeverStartedAgainBesideItself()
    {
        var reads = 0;
        var hung = new TaskCompletionSource<StartReading>();
        var handler = new StartRpcHandler([new SharedStartRead(new Source("a", () => new([])), _ => { reads++; return hung.Task; })], new FakeTimeProvider());
        await Ask(handler);
        var second = (await Ask(handler)).GetProperty("result").GetProperty("runId").GetString();
        Assert.Equal(1, reads);
        hung.SetResult(Many("a", 1));
        Assert.Equal("found", (await Ask(handler, new { runId = second })).GetProperty("result").GetProperty("sources")[0].GetProperty("state").GetString());
    }
}
