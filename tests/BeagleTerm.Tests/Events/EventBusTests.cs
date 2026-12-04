using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Events;

/// <summary>
/// The daemon's event bus and <c>events.*</c> (docs/design/process-model §4): a subscriber hears what
/// its filter names, in order, catches up from an id it saw, is told of a gap it cannot catch up over,
/// and goes with its connection. Driven through the handler with in-memory clients, no daemon.
/// </summary>
public class EventBusTests
{
    private sealed class Rig
    {
        public readonly EventBus Bus = new();
        public readonly EventRpcHandler Handler;
        public readonly HashSet<string> Live = new();

        public Rig(EventBus? bus = null)
        {
            if (bus is not null) Bus = bus;
            Handler = new EventRpcHandler(Bus, Live.Contains);
        }

        public static (ServerClient Client, MemoryStream Sink) AddClient()
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            return (client, sink);
        }

        public async Task<JsonElement> Call(ServerClient c, string method, string body, MemoryStream sink, int id)
        {
            using var doc = JsonDocument.Parse(body);
            await Handler.HandleAsync(method, c, new JsonRpcRequest(id, method, doc.RootElement.Clone()), CancellationToken.None);
            return Reply(sink, id);
        }
    }

    private static IEnumerable<JsonElement> Lines(MemoryStream sink)
    {
        var text = Encoding.UTF8.GetString(sink.ToArray());
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            yield return doc.RootElement.Clone();
        }
    }

    private static JsonElement Reply(MemoryStream sink, int id) =>
        Lines(sink).Last(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id);

    private static List<JsonElement> Pushed(MemoryStream sink, string method) =>
        Lines(sink).Where(l => l.TryGetProperty("method", out var m) && m.GetString() == method)
            .Select(l => l.GetProperty("params")).ToList();

    private static async Task<List<JsonElement>> PushedEventually(MemoryStream sink, string method, int expected)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            var found = Pushed(sink, method);
            if (found.Count >= expected) return found;
            await Task.Delay(20);
        }
        return Pushed(sink, method);
    }

    private static string TypeOf(JsonElement pushed) => pushed.GetProperty("event").GetProperty("type").GetString()!;

    [Fact]
    public async Task ASubscriber_HearsWhatItsFilterNames_InOrder_AndNothingElse()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.subscribe", """{"selectors":["pane:%3"],"types":["process.*"]}""", sink, 1);
        Assert.False(reply.TryGetProperty("error", out _));

        rig.Bus.Emit(EventTypes.ProcessStarted, new EventSubject("p1", "%3"));
        rig.Bus.Emit(EventTypes.ProcessStarted, new EventSubject("p2", "%4"));       // another pane
        rig.Bus.Emit(EventTypes.MessageReceived, new EventSubject("p1", "%3"));      // another type
        rig.Bus.Emit(EventTypes.ProcessExited, new EventSubject("p1", "%3"), new { exitCode = 0 });

        var got = await PushedEventually(sink, "events.event", 2);
        await Task.Delay(100);
        got = Pushed(sink, "events.event");
        Assert.Equal(["process.started", "process.exited"], got.Select(TypeOf));
        var exited = got[1].GetProperty("event");
        Assert.Equal(1, exited.GetProperty("v").GetInt32());
        Assert.Equal("p1", exited.GetProperty("subject").GetProperty("processId").GetString());
        Assert.Equal(0, exited.GetProperty("data").GetProperty("exitCode").GetInt32());
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.InstanceId, exited.GetProperty("source").GetProperty("daemonInstanceId").GetString());
    }

    [Fact]
    public async Task ASubscriberResumingFromAnIdItSaw_GetsExactlyWhatCameAfter()
    {
        var rig = new Rig();
        var first = rig.Bus.Emit(EventTypes.Custom, EventSubject.None, new { n = 1 })!;
        rig.Bus.Emit(EventTypes.Custom, EventSubject.None, new { n = 2 });
        rig.Bus.Emit(EventTypes.Custom, EventSubject.None, new { n = 3 });

        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.subscribe", $$"""{"sinceId":"{{first.Id}}"}""", sink, 1);
        Assert.False(reply.GetProperty("result").GetProperty("gap").GetBoolean());
        rig.Bus.Emit(EventTypes.Custom, EventSubject.None, new { n = 4 });

        var got = await PushedEventually(sink, "events.event", 3);
        Assert.Equal([2, 3, 4], got.Select(g => g.GetProperty("event").GetProperty("data").GetProperty("n").GetInt32()));
        Assert.Empty(Pushed(sink, "events.gap"));
    }

    [Fact]
    public async Task AnIdTheRingNoLongerHolds_OrAnotherDaemons_IsAGap_SaidBeforeTheReplay()
    {
        var rig = new Rig(new EventBus(ringCapacity: 4));
        var evicted = rig.Bus.Emit(EventTypes.Custom, EventSubject.None)!;
        for (var i = 0; i < 6; i++) rig.Bus.Emit(EventTypes.Custom, EventSubject.None);

        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.subscribe", $$"""{"sinceId":"{{evicted.Id}}"}""", sink, 1);
        Assert.True(reply.GetProperty("result").GetProperty("gap").GetBoolean());
        var held = await PushedEventually(sink, "events.event", 4);
        Assert.Equal(4, held.Count);
        var lines = Lines(sink).Where(l => l.TryGetProperty("method", out _)).ToList();
        Assert.Equal("events.gap", lines[0].GetProperty("method").GetString());

        var (c2, sink2) = Rig.AddClient();
        var restarted = await rig.Call(c2, "events.subscribe", """{"sinceId":"e-00000000-5"}""", sink2, 1);
        Assert.True(restarted.GetProperty("result").GetProperty("gap").GetBoolean());
    }

    [Fact]
    public async Task ADisconnectedClient_TakesItsSubscriptionsWithIt()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        await rig.Call(c, "events.subscribe", "{}", sink, 1);
        await rig.Call(c, "events.subscribe", """{"types":["custom"]}""", sink, 2);
        Assert.Equal(2, rig.Bus.SubscriptionCount);

        rig.Handler.CleanupClient(c.Id);

        Assert.Equal(0, rig.Bus.SubscriptionCount);
    }

    [Fact]
    public async Task Unsubscribe_StopsDelivery()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        await rig.Call(c, "events.subscribe", """{"subscriptionId":"mine"}""", sink, 1);
        var reply = await rig.Call(c, "events.unsubscribe", """{"subscriptionId":"mine"}""", sink, 2);
        Assert.True(reply.GetProperty("result").GetProperty("unsubscribed").GetBoolean());

        rig.Bus.Emit(EventTypes.Custom, EventSubject.None);
        await Task.Delay(100);
        Assert.Empty(Pushed(sink, "events.event"));
    }

    [Fact]
    public async Task AClient_HasABoundedNumberOfSubscriptions()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        for (var i = 0; i < EventBus.MaxSubscriptionsPerClient; i++)
            await rig.Call(c, "events.subscribe", "{}", sink, i + 1);

        var over = await rig.Call(c, "events.subscribe", "{}", sink, 999);

        Assert.Equal("limit", over.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(EventBus.MaxSubscriptionsPerClient, rig.Bus.SubscriptionCount);
    }

    [Theory]
    [InlineData("""{"selectors":["role:tester"]}""")]
    [InlineData("""{"selectors":["nonsense"]}""")]
    [InlineData("""{"types":["Not A Type"]}""")]
    public async Task ABadFilter_IsRefusedWithAReason(string body)
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.subscribe", body, sink, 1);
        Assert.Equal("bad-filter", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.Equal(0, rig.Bus.SubscriptionCount);
    }

    [Fact]
    public async Task Emit_RaisesACustomEvent_WhoseSubjectIsNeverAClaim()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        await rig.Call(c, "events.subscribe", """{"types":["custom"]}""", sink, 1);

        // "processId" in the request is ignored: only a token proves who the caller is.
        var reply = await rig.Call(c, "events.emit", """{"name":"build.done","payload":{"ok":true},"processId":"p9"}""", sink, 2);
        Assert.True(reply.GetProperty("result").GetProperty("emitted").GetBoolean());

        var e = Assert.Single(await PushedEventually(sink, "events.event", 1)).GetProperty("event");
        Assert.Equal("build.done", e.GetProperty("data").GetProperty("name").GetString());
        Assert.True(e.GetProperty("data").GetProperty("payload").GetProperty("ok").GetBoolean());
        Assert.False(e.GetProperty("subject").TryGetProperty("processId", out _));
    }

    [Theory]
    [InlineData("""{"name":""}""", "bad-name")]
    [InlineData("""{"name":"has space"}""", "bad-name")]
    [InlineData("""{"name":"x","payload":[1]}""", "bad-payload")]
    public async Task Emit_RefusesABadNameOrPayload(string body, string reason)
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.emit", body, sink, 1);
        Assert.Equal(reason, reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Emit_RefusesAPayloadOverTheBound()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        var big = new string('x', EventRpcHandler.MaxCustomPayloadBytes);
        var reply = await rig.Call(c, "events.emit", "{\"name\":\"x\",\"payload\":{\"s\":\"" + big + "\"}}", sink, 1);
        Assert.Equal("too-large", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Query_AnswersTheRecentPast_Filtered_LatestWithinTheLimit()
    {
        var rig = new Rig();
        for (var i = 0; i < 5; i++) rig.Bus.Emit(EventTypes.Custom, new EventSubject("p1"), new { n = i });
        rig.Bus.Emit(EventTypes.ProcessExited, new EventSubject("p2"));

        var (c, sink) = Rig.AddClient();
        var reply = await rig.Call(c, "events.query", """{"selectors":["process:p1"],"limit":3}""", sink, 1);

        var events = reply.GetProperty("result").GetProperty("events").EnumerateArray().ToList();
        Assert.Equal([2, 3, 4], events.Select(e => e.GetProperty("data").GetProperty("n").GetInt32()));
    }

    [Fact]
    public void ADesktopSelector_FindsTheProcessesDesktop_OnlyWhenSomeoneAsksByDesktop()
    {
        var bus = new EventBus();
        var lookups = 0;
        bus.DesktopOf = pid => { lookups++; return pid == "p1" ? "d1" : null; };

        bus.Emit(EventTypes.ProcessStarted, new EventSubject("p1"));
        Assert.Equal(0, lookups);   // nobody subscribed by desktop: no layout read per event

        var (filter, _) = EventFilter.Parse(["desktop:d1"], []);
        Assert.Single(bus.Recent(filter!));
    }

    [Fact]
    public async Task ManyProducers_AreDeliveredInSequenceOrder()
    {
        var rig = new Rig();
        var (c, sink) = Rig.AddClient();
        await rig.Call(c, "events.subscribe", "{}", sink, 1);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++) rig.Bus.Emit(EventTypes.Custom, EventSubject.None);
        })));

        var got = await PushedEventually(sink, "events.event", 400);
        var seqs = got.Select(g => long.Parse(g.GetProperty("event").GetProperty("id").GetString()!.Split('-')[^1])).ToList();
        Assert.Equal(400, seqs.Count);
        Assert.Equal(seqs.Order(), seqs);
    }

    [Fact]
    public void AnEmitNeverThrows_EvenWhenTheSinkDoes()
    {
        var bus = new EventBus { Sink = _ => throw new IOException("disk") };
        Assert.NotNull(bus.Emit(EventTypes.Custom, EventSubject.None));
    }

    [Fact]
    public void AWatcher_IsWokenByWhatItMatches_UntilDisposed()
    {
        var bus = new EventBus();
        var woken = 0;
        var watch = bus.Watch(e => e.Subject.ProcessId == "p1", () => woken++);

        bus.Emit(EventTypes.ProcessExited, new EventSubject("p2"));
        bus.Emit(EventTypes.ProcessExited, new EventSubject("p1"));
        watch.Dispose();
        bus.Emit(EventTypes.ProcessExited, new EventSubject("p1"));

        Assert.Equal(1, woken);
    }

    // ---- producers --------------------------------------------------------------------------

    [Fact]
    public void AFinishedOperation_IsAnEvent()
    {
        var store = new OperationStore();
        var processes = new ProcessRpcHandler(new(), new ConcurrentDictionary<string, ServerClient>(), operations: store);
        var handler = new OperationRpcHandler(store, processes, new ConcurrentDictionary<string, ServerClient>());
        var bus = new EventBus();
        handler.Bus = bus;
        var op = store.Begin("process", "p1", "sm1", "pwsh");

        store.Complete("p1", 2, null);

        var e = Assert.Single(bus.Recent(EventFilter.Everything), x => x.Type == EventTypes.OperationFinished);
        Assert.Equal("p1", e.Subject.ProcessId);
        var data = JsonSerializer.SerializeToElement(e.Data);
        Assert.Equal(op.Id, data.GetProperty("operationId").GetString());
        Assert.Equal(2, data.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public void APane_OpensOnce_AndCloses()
    {
        var panes = new PaneRegistry();
        var seen = new List<(string Pid, int Number, bool Opened)>();
        panes.Changed = (pid, pane, opened) => seen.Add((pid, pane.Number, opened));

        panes.Bind("p1", 3, 1, "build");
        panes.Bind("p1", 3, 1, "renamed");   // a rebind of the same pane is not a new pane
        panes.Forget("p1");
        panes.Forget("p1");

        Assert.Equal([("p1", 3, true), ("p1", 3, false)], seen);
    }
}
