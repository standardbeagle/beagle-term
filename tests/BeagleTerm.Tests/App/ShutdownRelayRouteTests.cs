using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's shutdown choices reach the daemon that holds the plan, or nobody. An id this backend does not know — or
/// retired with its replaced daemon — used to fall through to the LOCAL route like any unregistered id: "Replace now" on a
/// stale banner for a remote host became an immediate replace of this computer's daemon ("Replacing the session server on
/// TABLET now", a plan nobody carries out), and a Stop would have stopped it with every terminal on it.
/// </summary>
public sealed class ShutdownRelayRouteTests
{
    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptBridge Bridge = new();
        public readonly SessionTransportRegistry Registry = new();
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public Rig()
        {
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var pipeline = new BridgeRequestPipeline(
                new SessionManagerBridgeResolver(new StubManager(Bridge), null, Registry), (_, _) => { }, "test");
            new ShutdownRelay(sender, pipeline).Register((t, h) => _routes[t] = h);
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
        {
            await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(Assert.Single(Transport.Snapshot()));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
    }

    [Fact]
    public async Task AChoiceForAManagerRetiredWithItsDaemon_IsRefused_AndReachesNoDaemon()
    {
        var rig = new Rig();
        rig.Registry.Register("sm-buildhost3", new LocalTransportConfig(), "uri:workspace://buildhost3", "d-old");
        rig.Registry.RetireWithDaemon("sm-buildhost3");
        rig.Bridge.On("server.announceShutdown", """{"pending":false,"proceeding":true}""");

        var (type, payload) = await rig.SendAsync("shutdown:announce",
            """{"correlationId":"c1","sessionId":"sm-buildhost3","action":"replace","immediately":true}""");

        Assert.Equal("shutdown:announce:error", type);
        Assert.Equal(BridgeRefusals.DaemonRestartedCode, payload.GetProperty("code").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    [Fact]
    public async Task AChoiceForAnUnknownManager_IsRefused_NeverSentToTheLocalDaemon()
    {
        var rig = new Rig();
        rig.Bridge.On("server.cancelShutdown", """{"cancelled":true}""");

        var (type, payload) = await rig.SendAsync("shutdown:cancel", """{"correlationId":"c2","sessionId":"sm-ghost","id":"sd-1"}""");

        Assert.Equal("shutdown:cancel:error", type);
        Assert.Equal("unknown-session-manager", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    [Fact]
    public async Task AChoiceForAKnownManager_IsRelayedToItsDaemon()
    {
        var rig = new Rig();
        rig.Registry.Register("sm-local", new LocalTransportConfig());
        rig.Bridge.On("server.shutdownStatus", """{"pending":false,"proceeding":false,"instanceId":"d1"}""");

        var (type, payload) = await rig.SendAsync("shutdown:status", """{"correlationId":"c3","sessionId":"sm-local"}""");

        Assert.Equal("shutdown:status:result", type);
        Assert.Equal("d1", payload.GetProperty("instanceId").GetString());
        Assert.Equal("server.shutdownStatus", Assert.Single(rig.Bridge.Requests).Method);
    }

    [Fact]
    public async Task GoingOnWithoutText_NamesThePlanAndTheTerminalsTheUserRead()
    {
        var rig = new Rig();
        rig.Registry.Register("sm-local", new LocalTransportConfig());
        rig.Bridge.On("server.replaceWithoutText", """{"accepted":true}""");

        var (type, _) = await rig.SendAsync("shutdown:goOn", """{"correlationId":"c4","sessionId":"sm-local","id":"sd-1","processIds":["a","b"]}""");

        Assert.Equal("shutdown:goOn:result", type);
        var sent = Assert.Single(rig.Bridge.Requests).Params;
        Assert.Contains("\"id\":\"sd-1\"", sent);
        Assert.Contains("\"processIds\":[\"a\",\"b\"]", sent);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _log.Enqueue((method, JsonSerializer.Serialize(@params)));
            return Task.FromResult(_answers.TryGetValue(method, out var r)
                ? r
                : new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found")));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class StubManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
