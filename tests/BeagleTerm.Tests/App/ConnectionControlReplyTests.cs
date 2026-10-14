using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The by-key connection controls are how a user gets out of a connect that will not finish, and
/// each one answers. They used to return silently on success, so a cancel could not be told from
/// a cancel that never arrived.
/// </summary>
public sealed class ConnectionControlReplyTests : IDisposable
{
    private readonly List<string> _messages = new();
    private readonly SessionManager _sessionManager = new();
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly SessionContextManager _contextManager;
    private readonly PtySessionManager _ptySessionManager = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ConnectionControlReplyTests()
    {
        _contextManager = new SessionContextManager(_sessionManager, _bridgeManager, _bridgeManager);
        var sender = new MessageSender(new Transport(_messages),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        new ConnectionHandler(sender, _contextManager, _ptySessionManager, transportResolver: new Resolver())
            .Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
        _contextManager.Dispose();
        _sessionManager.Dispose();
        _ptySessionManager.Dispose();
    }

    [Theory]
    [InlineData("workspace:cancel")]
    [InlineData("connection:cancelReconnect")]
    [InlineData("connection:reconnect")]
    [InlineData("connection:detach")]
    public async Task EachControl_AnswersOnItsResultChannel_WithTheRequestsIds(string type)
    {
        await _routes[type](JsonDocument.Parse("""{ "connectionKey": "user@host:22", "correlationId": "c1" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        Assert.Equal($"{type}:result", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("user@host:22", payload.GetProperty("connectionKey").GetString());
    }

    // --- The attach dialog, by connection key, for every transport --------------------------
    // connection:listSessions / connection:attach looked the key up in the SSH manager alone, so
    // a WSL entry always answered "Not connected".

    private Dictionary<string, Func<JsonElement, Task>> AttachRoutes(LiveManager wsl, SessionTransportRegistry registry)
    {
        var sender = new MessageSender(new Transport(_messages),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var resolver = new Resolver(wsl);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ConnectionHandler(sender, _contextManager, _ptySessionManager, transportResolver: resolver,
                registry: registry, routes: new SessionManagerBridgeResolver(_bridgeManager, resolver, registry))
            .Register((type, h) => routes[type] = h);
        return routes;
    }

    private (string Type, JsonElement Payload) SingleMessage()
    {
        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    [Fact]
    public async Task ListSessions_OnAConnectedWslKey_AsksThatHost()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", config);
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L,
            JsonDocument.Parse("""{ "sessions": [] }""").RootElement.Clone(), null));
        var routes = AttachRoutes(new LiveManager(bridge), registry);

        await routes["connection:listSessions"](JsonDocument.Parse(
            $$"""{ "connectionKey": "{{config.ConnectionKey}}", "correlationId": "c1" }""").RootElement);

        var (type, payload) = SingleMessage();
        Assert.Equal("connection:sessions", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(config.ConnectionKey, payload.GetProperty("connectionKey").GetString());
    }

    [Theory]
    [InlineData("connection:listSessions", "connection:sessions:error")]
    [InlineData("connection:attach", "connection:attach:error")]
    public async Task AWslKeyThatIsNotConnected_IsAnsweredWithItsIds(string type, string errorType)
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", config);
        var routes = AttachRoutes(new LiveManager(live: null), registry);

        await routes[type](JsonDocument.Parse(
            $$"""{ "connectionKey": "{{config.ConnectionKey}}", "sessionId": "remote-1", "correlationId": "c1" }""").RootElement);

        var (replyType, payload) = SingleMessage();
        Assert.Equal(errorType, replyType);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("Not connected", payload.GetProperty("error").GetString());
    }

    /// <summary>A manager that reports its live bridge and never connects.</summary>
    private sealed class LiveManager(ISessionBridge? live) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null)
            => Task.FromException<ISessionBridge>(new InvalidOperationException("must not connect"));
        public void RemoveBridge(TransportConfig config) { }
        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => live;
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class Resolver(ISessionBridgeManager? wsl = null) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WslTransportConfig ? wsl : null;
        public bool IsRemoteDaemon(TransportConfig? config) => false;
        public bool TriggerReconnect(string connectionKey) => true;
        public bool CancelConnect(string connectionKey) => true;
    }

    private sealed class Transport(List<string> messages) : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { lock (messages) messages.Add(message); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
