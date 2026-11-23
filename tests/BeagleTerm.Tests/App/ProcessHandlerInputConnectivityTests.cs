using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Keystrokes and resizes must never START a connect. They used to go through
/// <c>GetOrCreateBridgeAsync(config)</c> with no token, so while a host was down every queued
/// keystroke ran a full bootstrap (up to 180s on WSL), one after another. Now they take the live
/// bridge if there is one and otherwise report "not connected" and drop.
/// </summary>
public sealed class ProcessHandlerInputConnectivityTests
{
    private readonly RecordingTransport _transport = new();
    private readonly SessionTransportRegistry _registry = new();

    private Dictionary<string, Func<JsonElement, Task>> Routes(ISessionBridgeManager local, ISessionBridgeManager wsl)
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new ProcessHandler(sender, local, _registry, new Resolver(wsl));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        return routes;
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    private List<(string Type, JsonElement Payload)> Messages() => _transport.Snapshot().Select(raw =>
    {
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }).ToList();

    [Theory]
    [InlineData("process:input", """{ "sessionManagerId": "sm-w", "processId": "p1", "data": "x" }""")]
    [InlineData("process:resize", """{ "sessionManagerId": "sm-w", "processId": "p1", "cols": 80, "rows": 24 }""")]
    public async Task RemoteHostDown_InputAndResize_DoNotConnect_AndReportNotConnected(string route, string payload)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var wsl = new ProbeManager(live: null);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes[route](Json(payload)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, wsl.ConnectCalls);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("not-connected", error.Payload.GetProperty("code").GetString());
        // Never stamped with the processId: ClaudeChat reads a process:error naming its attach
        // target as a failed reattach and forgets the linkage.
        Assert.False(error.Payload.TryGetProperty("processId", out _));
    }

    [Fact]
    public async Task RemoteHostUp_Input_UsesTheLiveBridge_WithoutConnecting()
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var wsl = new ProbeManager(live: bridge);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "x" }"""));

        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Equal(new[] { "process.input" }, bridge.Sent);
    }

    [Theory]
    [InlineData("process:input", """{ "sessionManagerId": "sm-unknown", "processId": "p1", "data": "x" }""")]
    [InlineData("process:resize", """{ "sessionManagerId": "sm-unknown", "processId": "p1", "cols": 80, "rows": 24 }""")]
    public async Task UnknownSessionManager_InputAndResize_AreRefused_NotRoutedToTheLocalDefault(string route, string payload)
    {
        var local = new ProbeManager(live: new RecordingBridge());
        var routes = Routes(local, new ProbeManager(live: null));

        await routes[route](Json(payload)).WaitAsync(TimeSpan.FromSeconds(5));

        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("unknown-session-manager", error.Payload.GetProperty("code").GetString());
        Assert.Equal(0, local.ConnectCalls);
    }

    /// <summary>
    /// Flow-control acks ride the live bridge as notifications and never answer the page: an ack
    /// sent by a closing terminal after the host went away is nobody's error.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "bytes": 65536 }""", """{"processId":"p1","bytes":65536}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "stop": true }""", """{"processId":"p1","stop":true}""")]
    public async Task OutputAcks_AreNotificationsOnTheLiveBridge(string payload, string forwarded)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var wsl = new ProbeManager(live: bridge);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes["process:ack-output"](Json(payload)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "process.ackOutput" }, bridge.Notified);
        Assert.Equal(new[] { forwarded }, bridge.NotifiedParams);
        Assert.Empty(bridge.Sent);
        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Empty(Messages());
    }

    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1" }""")]       // host down
    [InlineData("""{ "sessionManagerId": "sm-unknown", "processId": "p1" }""")] // never registered
    public async Task OutputAcks_WithNowhereToGo_AreDroppedSilently(string payload)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var localBridge = new RecordingBridge();
        var local = new ProbeManager(live: localBridge);
        var wsl = new ProbeManager(live: null);
        var routes = Routes(local, wsl);

        await routes["process:ack-output"](Json(payload)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Equal(0, local.ConnectCalls);
        Assert.Empty(localBridge.Notified); // an unknown manager is never defaulted to the local daemon
        Assert.Empty(Messages());
    }

    /// <summary>
    /// A spawn naming a manager this backend does not know used to fall through to the LOCAL
    /// daemon, the same hole input and resize had already closed: a stale remote id after a
    /// backend restart started its program on the wrong machine, or was refused there with a
    /// "not found" that said nothing about the host it named.
    /// </summary>
    [Fact]
    public async Task UnknownSessionManager_Spawn_IsRefused_WithTheRequestsCorrelationId()
    {
        var local = new ConnectingManager(new RecordingBridge());
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:spawn"](Json("""{ "sessionManagerId": "sm-unknown", "command": "htop", "correlationId": "c1" }"""))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, local.ConnectCalls);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("unknown-session-manager", error.Payload.GetProperty("code").GetString());
        Assert.Equal("c1", error.Payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-unknown", error.Payload.GetProperty("sessionManagerId").GetString());
    }

    /// <summary>
    /// <c>"sessionManagerId": null</c> is "none named", exactly as an absent field is. It used to
    /// read as a null id that skipped the default, so the spawn reached the daemon naming no
    /// manager and was refused for a missing parameter.
    /// </summary>
    [Fact]
    public async Task ExplicitNullSessionManagerId_Spawn_UsesTheDefault()
    {
        _registry.Register("sm-local", new LocalTransportConfig());
        var bridge = new RecordingBridge();
        var routes = Routes(new ConnectingManager(bridge), new ProbeManager(live: null));

        await routes["process:spawn"](Json("""{ "sessionManagerId": null, "command": "htop", "correlationId": "c1" }"""))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "process.spawn" }, bridge.Sent);
        Assert.Contains("\"sessionManagerId\":\"sm-local\"", bridge.Params[0]);
        var spawned = Assert.Single(Messages(), m => m.Type == "process:spawned");
        Assert.Equal("c1", spawned.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task LocalDaemonDown_Input_DoesNotRespawnIt()
    {
        var local = new ProbeManager(live: null);
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:input"](Json("""{ "processId": "p1", "data": "x" }"""));

        Assert.Equal(0, local.ConnectCalls);
        Assert.Contains(Messages(), m => m.Type == "process:error");
    }

    /// <summary>
    /// B11: the chat marks the write that starts a /claude turn, and that mark survives the GUI
    /// hop; input without it is forwarded exactly as before.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": true }""", """{"processId":"p1","data":"eA==","turnStart":true}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==" }""", """{"processId":"p1","data":"eA=="}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": false }""", """{"processId":"p1","data":"eA=="}""")]
    public async Task TurnStart_IsForwardedToTheDaemon(string payload, string forwarded)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: bridge));

        await routes["process:input"](Json(payload)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { forwarded }, bridge.Params);
    }

    /// <summary>
    /// A refused input reaches the chat with the daemon's reason: who holds the process, that it
    /// is gone, or that the write may have reached it part-way. The holder used to be dropped here.
    /// </summary>
    [Theory]
    [InlineData("""{"processId":"p1","code":"delivery-uncertain"}""", "delivery-uncertain", null)]
    [InlineData("""{"processId":"p1","code":"process-exited"}""", "process-exited", null)]
    [InlineData("""{"holderClientId":"client-7"}""", "held-elsewhere", "client-7")]
    [InlineData("""{"processId":"p1","code":"something-new"}""", null, null)]
    public async Task ARefusedInput_CarriesTheDaemonsCode_AndHolder(string data, string? code, string? holder)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge
        {
            Refusal = new JsonRpcError(JsonRpcProtocol.InternalError, "refused", Json(data)),
        };
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: bridge));

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": true }"""))
            .WaitAsync(TimeSpan.FromSeconds(5));

        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("p1", error.Payload.GetProperty("processId").GetString());
        Assert.Equal(code, error.Payload.TryGetProperty("code", out var c) ? c.GetString() : null);
        Assert.Equal(holder, error.Payload.TryGetProperty("holderClientId", out var h) ? h.GetString() : null);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ProbeManager(ISessionBridge? live) : ISessionBridgeManager
    {
        public int ConnectCalls;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromException<ISessionBridge>(new InvalidOperationException("must not connect"));
        }

        public void RemoveBridge(TransportConfig config) { }
        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => live;

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>A manager whose connect succeeds with <paramref name="bridge"/>.</summary>
    private sealed class ConnectingManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public int ConnectCalls;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromResult(bridge);
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class RecordingBridge : ISessionBridge
    {
        public List<string> Sent { get; } = [];
        /// <summary>Each request's params, serialized, in the order they were sent.</summary>
        public List<string> Params { get; } = [];
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Sent.Add(method);
            Params.Add(JsonSerializer.Serialize(@params));
            return Task.FromResult(Refusal is { } refusal
                ? new JsonRpcResponse(1L, null, refusal)
                : new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement.Clone(), null));
        }

        /// <summary>When set, every request is answered with this error.</summary>
        public JsonRpcError? Refusal { get; set; }

        public List<string> Notified { get; } = [];
        public List<string> NotifiedParams { get; } = [];

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Notified.Add(method);
            NotifiedParams.Add(JsonSerializer.Serialize(@params));
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class Resolver(ISessionBridgeManager wsl) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WslTransportConfig ? wsl : null;
        public bool IsRemoteDaemon(TransportConfig? config) => config is WslTransportConfig;
        public bool TriggerReconnect(string connectionKey) => false;
        public bool CancelConnect(string connectionKey) => false;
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
