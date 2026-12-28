using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.PowerShell;
using BeagleTerm.Tests.Helpers;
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
        _contextManager = new SessionContextManager(_bridgeManager, _bridgeManager);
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
    [InlineData("connection:allowInstall")]
    [InlineData("connection:plainSsh")]
    public async Task EachControl_AnswersOnItsResultChannel_WithTheRequestsIds(string type)
    {
        await _routes[type](JsonDocument.Parse("""{ "connectionKey": "user@host:22", "correlationId": "c1" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        Assert.Equal($"{type}:result", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("user@host:22", payload.GetProperty("connectionKey").GetString());
    }

    [Fact]
    public async Task ADisconnect_IsNamedByTheWindow_ToldToOthers_AndEndedByAReconnectThatConnects()
    {
        using var manager = new FakeHostManager();
        await manager.GetOrCreateAsync(new FakeHostConfig("box"));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        new ConnectionHandler(new MessageSender(new Transport(_messages), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                _contextManager, _ptySessionManager, transportResolver: new OneManager(manager))
            .Register((type, h) => routes[type] = h);
        async Task<JsonElement> AskAsync(string type, string payload)
        {
            lock (_messages) _messages.Clear();
            await routes[type](JsonDocument.Parse(payload).RootElement);
            return SingleMessage().Payload;
        }

        await AskAsync("connection:detach", """{ "connectionKey": "box", "disconnectId": "press-1", "correlationId": "c1" }""");
        var held = Assert.Single((await AskAsync("connection:disconnects", """{ "correlationId": "c2" }""")).GetProperty("held").EnumerateArray());
        Assert.Equal("box", held.GetProperty("connectionKey").GetString());
        Assert.Equal("press-1", held.GetProperty("disconnectId").GetString());

        var reply = await AskAsync("connection:reconnect", """{ "connectionKey": "box", "correlationId": "c3" }""");
        Assert.True(reply.GetProperty("triggered").GetBoolean());
        Assert.Empty((await AskAsync("connection:disconnects", """{ "correlationId": "c4" }""")).GetProperty("held").EnumerateArray());
    }

    [Fact]
    public async Task Resolve_KeysEachUriAsItsConnectWould_WithoutConnecting_AndLeavesOutWhatHasNoServer()
    {
        await _routes["connection:resolve"](JsonDocument.Parse(
            """{ "uris": ["wsl://Ubuntu", "workspace://me@10.0.0.9:2222", "docker://c1", "nonsense", 7], "correlationId": "r1" }""").RootElement);

        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        Assert.Equal("connection:resolve:result", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("r1", payload.GetProperty("correlationId").GetString());
        var hosts = payload.GetProperty("hosts").EnumerateArray()
            .Select(h => (h.GetProperty("uri").GetString(), h.GetProperty("connectionKey").GetString())).ToList();
        Assert.Equal([("wsl://Ubuntu", "Ubuntu"), ("workspace://me@10.0.0.9:2222", "me@10.0.0.9:2222")], hosts);
        Assert.Equal(0, _bridgeManager.GetOrCreateCalls);
        var endpoints = payload.GetProperty("hosts").EnumerateArray()
            .Select(h => h.GetProperty("endpoints").EnumerateArray().Select(e => e.GetString()).ToArray()).ToList();
        Assert.Empty(endpoints[0]);
        Assert.Equal(["me@10.0.0.9:2222"], endpoints[1]);
    }

    /// <summary>
    /// An alias and the address behind it are one login with two connection keys; their endpoint is the
    /// same. Another user or port on that address is another host.
    /// </summary>
    [Fact]
    public void AnAlias_AndItsAddress_HaveTwoKeys_AndOneEndpoint()
    {
        var alias = new WorkspaceTransportConfig { Hostname = "10.0.0.9", HostAlias = "buildhost3", Username = "me", PortIsDefaulted = true };
        var address = new WorkspaceTransportConfig { Hostname = "10.0.0.9", Username = "me" };
        Assert.NotEqual(alias.ConnectionKey, address.ConnectionKey);
        Assert.Equal(alias.EndpointAt(alias.DialedHost!), address.EndpointAt(address.DialedHost!));
        Assert.NotEqual(address.EndpointAt("10.0.0.9"), (address with { Username = "other" }).EndpointAt("10.0.0.9"));
        Assert.NotEqual(address.EndpointAt("10.0.0.9"), (address with { Port = 2222 }).EndpointAt("10.0.0.9"));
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

    // --- Attaching a PowerShell session adopts THAT manager ----------------------------------
    // It used to be verified with a ps.execute and answered with the id alone; the tab then
    // connected under its own new key and the daemon built a fresh runspace.

    private (Dictionary<string, Func<JsonElement, Task>> Routes, FakeBridge Bridge, WslTransportConfig Config) PsAttachHost()
    {
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        var registry = new SessionTransportRegistry();
        registry.Register("sm-wsl", config);
        var bridge = new FakeBridge();
        return (AttachRoutes(new LiveManager(bridge), registry), bridge, config);
    }

    private static JsonElement PsAttachRequest(WslTransportConfig config, string? takeover = null)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["connectionKey"] = config.ConnectionKey, ["sessionId"] = "sm-original", ["desktopId"] = "d1",
            ["sessionType"] = "ps", ["correlationId"] = "c1",
            ["takeover"] = takeover
        });

    [Fact]
    public async Task PsAttach_AdoptsTheManagerBySmAttach_AndAnswersWithItsKey()
    {
        var (routes, bridge, config) = PsAttachHost();
        bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L, JsonDocument.Parse(
            """{ "sessionManagerId": "sm-original", "sessionKey": "original-tab", "cwd": "/home/u/work", "reattached": true }""")
            .RootElement.Clone(), null));

        await routes["connection:attach"](PsAttachRequest(config));

        var (method, sent) = Assert.Single(bridge.SentRequests);
        Assert.Equal("sm.attach", method);
        var sentJson = JsonSerializer.SerializeToElement(sent);
        Assert.Equal("sm-original", sentJson.GetProperty("sessionManagerId").GetString());
        Assert.False(sentJson.TryGetProperty("force", out var force) && force.ValueKind != JsonValueKind.Null,
            "an attach the user did not ask to take over must not force");

        var (type, payload) = SingleMessage();
        Assert.Equal("session:created", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-original", payload.GetProperty("sessionId").GetString());
        Assert.Equal("sm-original", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("original-tab", payload.GetProperty("sessionKey").GetString());
        Assert.Equal("/home/u/work", payload.GetProperty("cwd").GetString());
        Assert.Equal("ps", payload.GetProperty("type").GetString());
    }

    [Fact]
    public async Task PsAttach_HeldByAnotherLiveWindow_IsAnsweredHeldElsewhere_NamingTheHolder()
    {
        var (routes, bridge, config) = PsAttachHost();
        bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L, null,
            new BeagleTerm.Terminal.JsonRpcError(-32602, "Session manager is owned by a different client",
                JsonDocument.Parse("""{ "holderClientId": "other-gui" }""").RootElement.Clone())));

        await routes["connection:attach"](PsAttachRequest(config));

        var (type, payload) = SingleMessage();
        Assert.Equal("connection:attach:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(BridgeRefusals.HeldElsewhereCode, payload.GetProperty("code").GetString());
        Assert.Equal("other-gui", payload.GetProperty("holderClientId").GetString());
    }

    [Fact]
    public async Task PsAttach_Takeover_IsForwardedAsForceNamingTheHolder()
    {
        var (routes, bridge, config) = PsAttachHost();
        bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L, JsonDocument.Parse(
            """{ "sessionManagerId": "sm-original", "sessionKey": "original-tab" }""").RootElement.Clone(), null));

        await routes["connection:attach"](PsAttachRequest(config, takeover: "other-gui"));

        var (_, sent) = Assert.Single(bridge.SentRequests);
        Assert.Equal("other-gui", JsonSerializer.SerializeToElement(sent).GetProperty("force").GetString());
        Assert.Equal("session:created", SingleMessage().Type);
    }

    [Fact]
    public async Task PsAttach_AReplyWithoutAKey_OpensNothing()
    {
        // A tab with no key to reconnect under would get a fresh runspace: the defect itself.
        var (routes, bridge, config) = PsAttachHost();
        bridge.ResponseQueue.Enqueue(new BeagleTerm.Terminal.JsonRpcResponse(1L, JsonDocument.Parse(
            """{ "sessionManagerId": "sm-original" }""").RootElement.Clone(), null));

        await routes["connection:attach"](PsAttachRequest(config));

        var (type, payload) = SingleMessage();
        Assert.Equal("connection:attach:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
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

    private sealed class OneManager(ISessionBridgeManager manager) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => manager;
        public bool IsRemoteDaemon(TransportConfig? config) => true;
        public bool TriggerReconnect(string connectionKey) => manager.TriggerReconnect(connectionKey);
        public bool ConnectAgain(string connectionKey) => manager.ConnectAgain(connectionKey);
        public bool CancelConnect(string connectionKey) => manager.CancelConnect(connectionKey);
        public void Disconnect(string connectionKey, string? disconnectId = null) => manager.Disconnect(connectionKey, disconnectId);
        public IReadOnlyDictionary<string, string> DisconnectedByUser => manager.DisconnectedByUser;
    }

    private sealed class Transport(List<string> messages) : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { lock (messages) messages.Add(message); }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
