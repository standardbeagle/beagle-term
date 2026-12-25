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
            Now("a", () => throw new IOException("/secret/place")), Now("b", () => Many("b", 1)), Now("c", () => new([], "no-distro"))], new FakeTimeProvider());
        var reply = await Ask(handler);
        Assert.DoesNotContain("secret", reply.GetRawText());
        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("complete").GetBoolean());
        Assert.Equal(["failed", "found", "nothing"], result.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("state").GetString()!));
        Assert.Equal("no-distro", result.GetProperty("sources")[2].GetProperty("reason").GetString());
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

    /// <summary>Looks that pages wait on are kept past the usual number, and still not without end.</summary>
    [Fact]
    public async Task LooksThatAreWaitedOn_AreBoundedToo()
    {
        var hung = new TaskCompletionSource<StartReading>();
        var handler = new StartRpcHandler([new SharedStartRead(new Source("a", () => new([])), _ => hung.Task)], new FakeTimeProvider());
        var waiting = new List<(string RunId, Task<JsonElement> Held)>();
        for (var i = 0; i < StartRpcHandler.MostRuns; i++)
        {
            var look = (await Ask(handler)).GetProperty("result");
            var runId = look.GetProperty("runId").GetString()!;
            waiting.Add((runId, Ask(handler, new { runId, after = look.GetProperty("revision").GetInt64() })));
        }
        Assert.True((await Ask(handler, new { runId = waiting[0].RunId })).TryGetProperty("result", out _));
        await Ask(handler);
        Assert.True((await Ask(handler, new { runId = waiting[1].RunId })).TryGetProperty("error", out _));
        hung.SetResult(Many("a", 1));
        foreach (var (_, held) in waiting) Assert.True((await held.WaitAsync(TestTimeouts.Hang)).TryGetProperty("result", out _));
    }

    /// <summary>
    /// A read that really blocks, on the thread production gives it: every look and every retry gives up on it at its limit and
    /// leaves nothing behind, none starts a second read beside it, and once it has ended the next retry reads afresh.
    /// </summary>
    [Fact]
    public async Task ASourceThatBlocks_IsReadOnce_AndKeepsNothingOfWhoGaveUpOnIt()
    {
        using var disk = new ManualResetEventSlim();
        using var began = new SemaphoreSlim(0);
        var reads = 0;
        var read = new SharedStartRead(new Source("a", () =>
        {
            Interlocked.Increment(ref reads);
            began.Release();
            disk.Wait(TestTimeouts.Hang);
            return Many("a", 1);
        }));
        var time = new FakeTimeProvider();
        var handler = new StartRpcHandler([read, Now("b", () => Many("b", 1))], time);

        var run = (await Ask(handler)).GetProperty("result").GetProperty("runId").GetString();
        Assert.True(await began.WaitAsync(TestTimeouts.Hang));
        for (var i = 0; i < 5; i++)
        {
            await Ask(handler);
            time.Advance(StartRun.SourceLimit);
            Assert.Equal("timedOut", await State(run));
            Assert.Equal(0, read.Waiting);
            await Ask(handler, new { runId = run, retry = "a" });
            Assert.Equal("pending", await State(run));
        }
        time.Advance(StartRun.SourceLimit);
        Assert.Equal(1, Volatile.Read(ref reads));

        disk.Set();
        await Until(() => Task.FromResult(read.Waiting is null));
        Assert.Equal("timedOut", await State(run));
        await Ask(handler, new { runId = run, retry = "a" });
        await Until(async () => await State(run) == "found");
        Assert.Equal(2, Volatile.Read(ref reads));

        static async Task Until(Func<Task<bool>> so)
        {
            for (var deadline = DateTime.UtcNow + TestTimeouts.Hang; !await so(); await Task.Delay(10)) Assert.True(DateTime.UtcNow < deadline);
        }
        async Task<string?> State(string? runId) =>
            (await Ask(handler, new { runId })).GetProperty("result").GetProperty("sources")[0].GetProperty("state").GetString();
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
