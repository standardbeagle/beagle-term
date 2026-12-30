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
    private readonly FakeBridgeManager _bridgeManager = new();
    private readonly PtySessionManager _ptySessionManager = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ConnectionControlReplyTests()
    {
        var sender = new MessageSender(new Transport(_messages),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        new ConnectionHandler(sender, _ptySessionManager, transportResolver: new Resolver(_bridgeManager))
            .Register((type, h) => _routes[type] = h);
    }

    public void Dispose()
    {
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
                _ptySessionManager, transportResolver: new OneManager(manager))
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

    private (string Type, JsonElement Payload) SingleMessage()
    {
        using var doc = JsonDocument.Parse(Assert.Single(_messages));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    private sealed class Resolver(ISessionBridgeManager manager) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => manager;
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
