using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// After the link to a host comes back, the window tells that host its PREVIOUS connection is dead
/// (<c>client.supersede</c>), and tells the page which connection was released
/// (<c>connection:holderReleased</c>) so it can reattach the panes it was refused. The tablet's SSH
/// link dropped and came back in a minute while the hub kept the old connection as live holder of
/// every terminal for six more, refusing the tablet's own keys as "held by another window".
/// </summary>
public class EventBridgeSupersedeTests : IDisposable
{
    private readonly List<IDisposable> _owned = new();
    public void Dispose() { foreach (var d in Enumerable.Reverse(_owned)) d.Dispose(); }

    [Fact]
    public async Task AfterAReconnect_ThePreviousConnectionIsSuperseded_AndThePageToldWhichWasReleased()
    {
        var (bridge, events, transport, registry) = Rig("""{ "superseded": ["old-client"] }""");

        await bridge.SupersedePreviousConnectionAsync("user@hub:22", events, "old-client", "new-client", CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        var (method, args) = Assert.Single(events.Requests);
        Assert.Equal("client.supersede", method);
        Assert.Equal(["old-client"], args.GetProperty("clientIds").EnumerateArray().Select(e => e.GetString()));
        Assert.True(args.GetProperty("window").GetBoolean());

        var released = Assert.Single(transport.OfType("connection:holderReleased"));
        Assert.Equal("user@hub:22", released.GetProperty("connectionKey").GetString());
        Assert.Equal(["old-client"], released.GetProperty("clientIds").EnumerateArray().Select(e => e.GetString()));
        // The new connection is now the one a later reconnect names.
        Assert.Equal("new-client", registry.BridgeClients.For("user@hub:22"));
    }

    /// <summary>
    /// The link dropped, the user pressed Disconnect, and later opened the host again: an ordinary connect, with no
    /// reconnect to announce. The host still held the old connection, so each terminal was "held by another window".
    /// </summary>
    [Fact]
    public async Task AFreshConnect_AfterTheUserLeftADroppedHost_EndsThePreviousConnectionToo()
    {
        var (bridge, host, transport, registry) = Rig("""{ "superseded": ["old-client"] }""", out var container);
        registry.BridgeClients.Note("local", "old-client");
        container.LocalBridgeManager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(host);
        bridge.WireAll();

        Assert.True(await container.LocalBridgeManager.TryInitializeAsync().WaitAsync(TestTimeouts.Hang));

        await EventWaiters.WaitForConditionAsync(
            () => transport.OfType("connection:holderReleased").Count > 0, TestTimeouts.Hang, description: "the hold to be released");
        var args = Assert.Single(host.Requests, r => r.Method == "client.supersede").Params;
        Assert.Equal(["old-client"], args.GetProperty("clientIds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("new-client", registry.BridgeClients.For("local"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("new-client")]
    public async Task NoPreviousConnection_OrTheSameOne_AsksNothing(string? previous)
    {
        var (bridge, events, transport, _) = Rig("""{ "superseded": [] }""");

        await bridge.SupersedePreviousConnectionAsync("user@hub:22", events, previous, "new-client", CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Empty(events.Requests);
        Assert.Empty(transport.OfType("connection:holderReleased"));
    }

    /// <summary>An older daemon has no such method: nothing is announced, and a takeover still works.</summary>
    [Fact]
    public async Task AnOlderDaemon_ThatDoesNotKnowTheMethod_AnnouncesNothing()
    {
        var (bridge, events, transport, _) = Rig(null);

        await bridge.SupersedePreviousConnectionAsync("user@hub:22", events, "old-client", "new-client", CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Single(events.Requests);
        Assert.Empty(transport.OfType("connection:holderReleased"));
    }

    private (EventBridge, RecordingBridge, RecordingTransport, SessionTransportRegistry) Rig(string? reply) => Rig(reply, out _);

    private (EventBridge, RecordingBridge, RecordingTransport, SessionTransportRegistry) Rig(string? reply, out ServiceContainer container)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var registry = new SessionTransportRegistry();
        var sm = new SessionManager();
        container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var bridge = new EventBridge(sender, container, registry);
        _owned.Add(sm); _owned.Add(container); _owned.Add(bridge);
        return (bridge, new RecordingBridge(reply), transport, registry);
    }

    private sealed class RecordingBridge(string? reply) : ISessionBridge
    {
        public ConcurrentQueue<(string Method, JsonElement Params)> Requests { get; } = new();
        public string Host => "stub";
        public string? ClientId => "new-client";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Requests.Enqueue((method, JsonSerializer.SerializeToElement(@params)));
            return Task.FromResult(reply is null
                ? new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found"))
                : new JsonRpcResponse(1L, JsonDocument.Parse(reply).RootElement.Clone(), null));
        }
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public List<JsonElement> OfType(string type) => _messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(r => r.GetProperty("type").GetString() == type)
            .Select(r => r.GetProperty("payload").Clone())
            .ToList();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
