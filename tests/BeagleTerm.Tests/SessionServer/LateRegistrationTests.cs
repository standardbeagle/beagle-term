using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A per-connection registration made by a request that outlived its connection's cleanup was
/// seen by no cleanup step and lived forever: a <c>net.watch</c> poller running <c>ss</c> every
/// tick, a desktop feed subscriber holding a slot of the 64-subscriber cap, a surface subscriber
/// written to after its socket was gone. Each now undoes itself (<see cref="LateRegistration"/>).
/// </summary>
public class LateRegistrationTests
{
    private static ServerClient NewClient() =>
        new(new StreamReader(Stream.Null), new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });

    private static JsonRpcRequest Request(string method, object args) =>
        new(1L, method, JsonSerializer.SerializeToElement(args));

    [Fact]
    public async Task NetWatch_AfterCleanup_LeavesNoPoller()
    {
        var handler = new NetRpcHandler();
        await using var client = NewClient();
        client.MarkDisconnectCleanupStarted();
        handler.CleanupClient(client.Id); // the step already walked this client

        await handler.HandleAsync("net.watch", client, Request("net.watch", new { }), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, handler.PollerCountForTest);
        handler.CleanupClient(client.Id);
    }

    [Fact]
    public async Task DesktopSubscribe_AfterCleanup_LeavesNoSubscriber()
    {
        using var store = TempStore.Create();
        var handler = new DesktopRpcHandler(new LayoutService(store));
        await using var client = NewClient();
        client.MarkDisconnectCleanupStarted();
        handler.CleanupClient(client.Id);

        await handler.HandleAsync("desktop.subscribe", client, Request("desktop.subscribe", new { }), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, handler.Feed.SubscriberCount);
    }

    [Fact]
    public async Task SurfaceListSubscribe_AfterCleanup_LeavesNoSubscriber()
    {
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var messages = new MessageRpcHandler(new ProcessRpcHandler(new(), clients));
        var handler = new SurfaceRpcHandler(messages.Resolve);
        await using var client = NewClient();
        client.MarkDisconnectCleanupStarted();
        handler.CleanupClient(client.Id);

        await handler.HandleAsync("surface.list", client, Request("surface.list", new { subscribe = true }), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, handler.SubscriberCountForTest);
    }

    /// <summary>Each one left behind counts towards the daemon's 512; at the limit nobody could watch events any more.</summary>
    [Fact]
    public async Task EventsSubscribe_AfterCleanup_LeavesNoSubscription()
    {
        var bus = new BeagleTerm.SessionServer.Events.EventBus();
        var handler = new BeagleTerm.SessionServer.Events.EventRpcHandler(bus, _ => false);
        await using var client = NewClient();
        client.MarkDisconnectCleanupStarted();
        handler.CleanupClient(client.Id);

        await handler.HandleAsync("events.subscribe", client, Request("events.subscribe", new { }), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, bus.SubscriptionCount);
    }

    [Fact]
    public async Task ALiveClient_StillRegisters()
    {
        var handler = new NetRpcHandler();
        await using var client = NewClient();
        try
        {
            await handler.HandleAsync("net.watch", client, Request("net.watch", new { }), CancellationToken.None)
                .WaitAsync(TestTimeouts.Hang);
            Assert.Equal(1, handler.PollerCountForTest);
        }
        finally { handler.CleanupClient(client.Id); }
    }
}
