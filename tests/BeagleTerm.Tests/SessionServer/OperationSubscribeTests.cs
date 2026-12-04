using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.OperationPush;

/// <summary>
/// operation.subscribe: a client that does not own the process hears when it ends, and only the
/// clients that asked do. Driven through the handler with in-memory clients, so no daemon is needed.
/// </summary>
public class OperationSubscribeTests
{
    private sealed class Rig
    {
        public readonly OperationStore Store = new();
        public readonly ConcurrentDictionary<string, ServerClient> Clients = new();
        public readonly OperationRpcHandler Handler;

        public Rig()
        {
            var processes = new ProcessRpcHandler(new(), Clients, operations: Store);
            Handler = new OperationRpcHandler(Store, processes, Clients);
        }

        public (ServerClient Client, MemoryStream Sink) AddClient()
        {
            var sink = new MemoryStream();
            var client = new ServerClient(new StreamReader(Stream.Null),
                new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
            Clients[client.Id] = client;
            return (client, sink);
        }

        public async Task Subscribe(ServerClient c, string? operationId)
        {
            var body = operationId is null ? "{}" : $$"""{"operationId":"{{operationId}}"}""";
            using var doc = JsonDocument.Parse(body);
            await Handler.HandleAsync("operation.subscribe", c,
                new JsonRpcRequest(1, "operation.subscribe", doc.RootElement.Clone()), CancellationToken.None);
        }
    }

    private static List<JsonElement> Pushed(MemoryStream sink, string method)
    {
        var text = Encoding.UTF8.GetString(sink.ToArray());
        var found = new List<JsonElement>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == method)
                found.Add(doc.RootElement.GetProperty("params").Clone());
        }
        return found;
    }

    private static async Task<List<JsonElement>> PushedEventually(MemoryStream sink, string method, int expected)
    {
        // Delivery is fire-and-forget onto the client's writer; poll for it, bounded.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline)
        {
            var found = Pushed(sink, method);
            if (found.Count >= expected) return found;
            await Task.Delay(20);
        }
        return Pushed(sink, method);
    }

    [Fact]
    public async Task ASubscriberToOneOperation_IsToldWhenItEnds_WithTheOutcome()
    {
        var rig = new Rig();
        var (watcher, sink) = rig.AddClient();
        var op = rig.Store.Begin("process", "p1", "sm", "pwsh");
        await rig.Subscribe(watcher, op.Id);

        rig.Store.Complete("p1", 3, "done");

        var pushed = Assert.Single(await PushedEventually(sink, "operation.finished", 1));
        Assert.Equal(op.Id, pushed.GetProperty("operationId").GetString());
        Assert.Equal(3, pushed.GetProperty("exitCode").GetInt32());
        Assert.Equal("done", pushed.GetProperty("tail").GetString());
    }

    [Fact]
    public async Task OnlyTheClientsThatAsked_AreTold()
    {
        var rig = new Rig();
        var (asked, askedSink) = rig.AddClient();
        var (_, bystanderSink) = rig.AddClient();
        var op = rig.Store.Begin("process", "p1", "sm", "pwsh");
        await rig.Subscribe(asked, op.Id);

        rig.Store.Complete("p1", 0, null);

        Assert.Single(await PushedEventually(askedSink, "operation.finished", 1));
        await Task.Delay(100);
        Assert.Empty(Pushed(bystanderSink, "operation.finished"));
    }

    [Fact]
    public async Task ASubscriptionWithNoId_HearsEveryOperation()
    {
        var rig = new Rig();
        var (watcher, sink) = rig.AddClient();
        await rig.Subscribe(watcher, null);
        rig.Store.Begin("process", "a", "sm", "x");
        rig.Store.Begin("process", "b", "sm", "y");

        rig.Store.Complete("a", 0, null);
        rig.Store.Complete("b", 1, null);

        Assert.Equal(2, (await PushedEventually(sink, "operation.finished", 2)).Count);
    }

    [Fact]
    public async Task ADisconnectedSubscriber_DoesNotBreakTheOthers()
    {
        var rig = new Rig();
        var (gone, _) = rig.AddClient();
        var (stays, staysSink) = rig.AddClient();
        var op = rig.Store.Begin("process", "p1", "sm", "pwsh");
        await rig.Subscribe(gone, op.Id);
        await rig.Subscribe(stays, op.Id);
        rig.Handler.CleanupClient(gone.Id);
        rig.Clients.TryRemove(gone.Id, out _);

        rig.Store.Complete("p1", 0, null);

        Assert.Single(await PushedEventually(staysSink, "operation.finished", 1));
    }

    [Fact]
    public async Task ASecondCompleteForTheSameOperation_PushesNothingMore()
    {
        var rig = new Rig();
        var (watcher, sink) = rig.AddClient();
        await rig.Subscribe(watcher, null);
        rig.Store.Begin("process", "p1", "sm", "pwsh");

        rig.Store.Complete("p1", 0, null);
        rig.Store.Complete("p1", 9, null);

        await PushedEventually(sink, "operation.finished", 1);
        await Task.Delay(100);
        Assert.Single(Pushed(sink, "operation.finished"));
    }
}
