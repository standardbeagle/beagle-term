using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>sm.exec { objectBatches: true }</c> sends an execution's rich rows as <c>sm.objects</c> batches
/// (<see cref="ObjectRowBatch"/>), with everything the per-row path guaranteed kept: order against the execution's
/// text and its completion, every row in the transcript <c>sm.getHistory</c> replays, a cancel mid-listing that
/// settles with nothing after it, and per-row <c>sm.object</c> for a client that did not ask. Real runspaces, at the
/// handler (Integration: <c>tman testf "FullyQualifiedName~RowBatchingTests"</c>).
/// </summary>
[Collection("IntegrationServer")]
[Trait("Category", "Integration")]
public sealed class RowBatchingTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly SmRpcHandler _handler;
    private long _nextId;

    public RowBatchingTests()
    {
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, new(), new()));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var m in _managers.Values)
        {
            try { m.Dispose(); } catch { /* best effort */ }
        }
        return Task.CompletedTask;
    }

    private async Task<JsonElement> Call(ServerClient client, WireCapture wire, string method, object payload)
    {
        var id = Interlocked.Increment(ref _nextId);
        await _handler.HandleAsync(method, client,
                new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(Bound);
        return await wire.ReplyAsync(id, Bound);
    }

    private async Task<(ServerClient, WireCapture, string)> Connect(string key)
    {
        var (client, wire) = WireCapture.NewClient();
        var connected = await Call(client, wire, "sm.connect", new { connectionKind = "local", sessionKey = key });
        return (client, wire, connected.GetProperty("result").GetProperty("sessionManagerId").GetString()!);
    }

    private async Task<string> Exec(ServerClient client, WireCapture wire, string sessionId, string command,
        bool objectBatches = true)
    {
        var reply = await Call(client, wire, "sm.exec", new { sessionId, command, bashMode = false, objectBatches });
        Assert.True(reply.TryGetProperty("result", out var result), $"sm.exec refused: {reply}");
        return result.GetProperty("executionId").GetString()!;
    }

    private static string Rows(int from, int to) =>
        $"foreach ($i in {from}..{to}) {{ [pscustomobject]@{{ N = $i }} }}";

    /// <summary>The execution's frames in wire order, as (method, params).</summary>
    private static List<(string Method, JsonElement Params)> Timeline(WireCapture wire, string executionId) =>
        wire.Frames
            .Where(f => f.TryGetProperty("method", out _) && f.TryGetProperty("params", out var p)
                && p.TryGetProperty("executionId", out var e) && e.GetString() == executionId)
            .Select(f => (f.GetProperty("method").GetString()!, f.GetProperty("params")))
            .ToList();

    private static int N(JsonElement data) => data.GetProperty("properties").GetProperty("N").GetInt32();

    [Fact]
    public async Task Rows_AreBatched_InOrder_AroundTheExecutionsText_AndBeforeItsCompletion()
    {
        // Frames are counted, so no timer: with the 16 ms one, a loaded runner that takes longer than a tick to make
        // 600 objects sends a partial frame per tick (CI on win-basebox: 12 frames). What this test proves is the
        // size cap and the ordering flushes; the timer's own guarantee is ACancelMidListing's and ObjectRowBatchTests'.
        _handler.RowBatchDelay = Timeout.InfiniteTimeSpan;
        var (client, wire, sm) = await Connect("rows-order");
        var ex = await Exec(client, wire, sm,
            $"{Rows(1, 600)}; Write-Host 'between'; {Rows(601, 610)}");
        await wire.NotificationAsync("sm.complete", ex, Bound);

        var timeline = Timeline(wire, ex);
        Assert.DoesNotContain(timeline, f => f.Method == "sm.object");
        Assert.Equal("sm.complete", timeline[^1].Method);

        // Rows in order, the text exactly between row 600 and row 601.
        var seen = new List<string>();
        foreach (var (method, p) in timeline)
        {
            if (method == "sm.objects") seen.AddRange(p.GetProperty("data").EnumerateArray().Select(d => N(d).ToString()));
            else if (method == "sm.output" && p.GetRawText().Contains("between")) seen.Add("between");
        }
        Assert.Equal(Enumerable.Range(1, 600).Select(i => i.ToString()).Append("between")
            .Concat(Enumerable.Range(601, 10).Select(i => i.ToString())), seen);

        // 610 rows in four frames, not 610: two full ones (MaxRows), the rest of the 600 flushed by the text, and the
        // last ten flushed by the completion.
        Assert.Equal(new[] { ObjectRowBatch.MaxRows, ObjectRowBatch.MaxRows, 600 - 2 * ObjectRowBatch.MaxRows, 10 },
            timeline.Where(f => f.Method == "sm.objects").Select(f => f.Params.GetProperty("data").GetArrayLength()));
    }

    [Fact]
    public async Task EveryRow_IsInTheHistory_GetHistoryReplays()
    {
        var (client, wire, sm) = await Connect("rows-history");
        var ex = await Exec(client, wire, sm, Rows(1, 300));
        await wire.NotificationAsync("sm.complete", ex, Bound);

        var history = await Call(client, wire, "sm.getHistory", new { sessionId = sm });
        var objects = history.GetProperty("result").GetProperty("entries").EnumerateArray()
            .Where(e => e.GetRawText().Contains("\"N\""))
            .ToList();
        Assert.Equal(300, objects.Count);
    }

    [Fact]
    public async Task AClientThatDidNotAsk_GetsARowPerFrame()
    {
        var (client, wire, sm) = await Connect("rows-compat");
        var ex = await Exec(client, wire, sm, Rows(1, 20), objectBatches: false);
        await wire.NotificationAsync("sm.complete", ex, Bound);

        var timeline = Timeline(wire, ex);
        Assert.DoesNotContain(timeline, f => f.Method == "sm.objects");
        Assert.Equal(Enumerable.Range(1, 20),
            timeline.Where(f => f.Method == "sm.object").Select(f => N(f.Params.GetProperty("data"))));
    }

    [Fact]
    public async Task ACancelMidListing_Settles_WithNoRowAfterTheCompletion()
    {
        var (client, wire, sm) = await Connect("rows-cancel");
        var ex = await Exec(client, wire, sm, Rows(1, 50_000_000));
        // Some rows have left before the cancel.
        await wire.NotificationAsync("sm.objects", ex, Bound);

        var reply = await Call(client, wire, "sm.cancel", new { sessionId = sm, executionId = ex });
        Assert.True(reply.GetProperty("result").GetProperty("cancelled").GetBoolean());
        var complete = await wire.NotificationAsync("sm.complete", ex, Bound);
        Assert.True(complete.GetProperty("cancelled").GetBoolean());

        // Past the batch timer: nothing about the execution follows its completion.
        await Task.Delay(ObjectRowBatch.MaxDelay * 6);
        var timeline = Timeline(wire, ex);
        Assert.Equal("sm.complete", timeline[^1].Method);
        Assert.Single(timeline, f => f.Method == "sm.complete");
    }
}
