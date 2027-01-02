using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>What the Fleet panel asks about the hosts' duties (<c>container:*</c>, <c>cleanup:*</c>, <c>mergedCleanup:*</c>): of whom, what crosses, and what a refusal says.</summary>
public sealed class HostDutyMessageHandlerTests
{
    private readonly RecordingTransport _transport = new();
    private readonly ScriptBridge _local = new(), _remote = new();
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = [];
    private readonly string _remoteKey;

    public HostDutyMessageHandlerTests()
    {
        var sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var registry = new SessionTransportRegistry();
        var box = new WslTransportConfig { Distro = "box" };
        _remoteKey = box.ConnectionKey!;
        registry.Register("sm-1", box);
        var resolver = new SessionManagerBridgeResolver(new StubManager(_local), new StubResolver(new StubManager(_remote)), registry);
        new ContainerMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), resolver).Register((t, h) => _routes[t] = h);
        new CleanupMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), resolver).Register((t, h) => _routes[t] = h);
        new MergedCleanupMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), resolver).Register((t, h) => _routes[t] = h);
        new ProofMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), resolver).Register((t, h) => _routes[t] = h);
        new CommandPolicyMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(_local), resolver) { Window = WindowDeclaration.Local }.Register((t, h) => _routes[t] = h);
    }

    private async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
    {
        await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(Assert.Single(_transport.Snapshot()));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }

    [Fact]
    public async Task AList_AsksEveryConnectedHost_AndAnOlderOneIsNoFault()
    {
        _local.On("container.list", """{"mode":"report","later":1}""");
        var (type, payload) = await SendAsync("container:list", "{}");
        Assert.Equal("container:list:result", type);
        var hosts = payload.GetProperty("hosts");
        Assert.Equal(1, hosts[0].GetProperty("result").GetProperty("later").GetInt32());
        Assert.Equal(_remoteKey, hosts[1].GetProperty("hostKey").GetString());
        Assert.True(hosts[1].GetProperty("unsupported").GetBoolean());
    }

    [Fact]
    public async Task ASetting_GoesToItsHostAlone_WithNothingElseThePageSent()
    {
        _remote.On("container.setting", """{"mode":"auto","limit":3}""");
        var (_, payload) = await SendAsync("container:setting", $$"""{"hostKey":"{{_remoteKey}}","mode":"auto","limit":3,"name":"db"}""");
        Assert.Equal("auto", payload.GetProperty("result").GetProperty("mode").GetString());
        Assert.Equal("""{"mode":"auto","limit":3}""", Assert.Single(_remote.Requests).Params);
        Assert.Empty(_local.Requests);
    }

    [Fact]
    public async Task ACommandPolicyChange_SaysThatItIsTheUsersWindow_AndItsListDoesNot()
    {
        _remote.On("commandPolicy.set", """{"on":true}""");
        await SendAsync("commandPolicy:set", $$"""{"hostKey":"{{_remoteKey}}","on":true,"own":["terraform destroy"],"window":false}""");
        using var sent = JsonDocument.Parse(Assert.Single(_remote.Requests).Params!);
        Assert.Equal(["on", "own", "window"], sent.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.True(sent.RootElement.GetProperty("window").GetBoolean());
        Assert.Empty(_local.Requests);
    }

    [Theory]
    [InlineData("pinned", "The server's environment sets it", "The server's environment sets it")]
    [InlineData("internal", "/srv/secret failed", "The host could not do that")]
    public async Task ARefusal_IsSaidInTheDaemonsWords_OnlyWhenTheyAreForTheUser(string reason, string message, string shown)
    {
        _local.Refuse("container.setting", message, reason);
        var (type, payload) = await SendAsync("container:setting", """{"hostKey":"local","mode":"off"}""");
        Assert.Equal("container:setting:error", type);
        Assert.Contains(shown, payload.GetProperty("error").GetString());
        Assert.DoesNotContain("/srv/secret", payload.GetRawText());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"hostKey":"wsl:gone","name":"db"}""")]
    public async Task AStart_WithoutAConnectedHost_AsksNobody(string payload)
    {
        Assert.Equal("container:start:error", (await SendAsync("container:start", payload)).Type);
        Assert.Empty(_local.Requests);
        Assert.Empty(_remote.Requests);
    }

    [Theory]
    [InlineData("cleanup:run", "cleanup.run", "{}")]
    [InlineData("cleanup:undo", "cleanup.undo", """{"name":"r1"}""")]
    [InlineData("cleanup:setting", "cleanup.setting", """{"mode":"off","limit":7}""")]
    [InlineData("mergedCleanup:undo", "mergedCleanup.undo", """{"id":"m1"}""")]
    [InlineData("mergedCleanup:setting", "mergedCleanup.setting", """{"mode":"off","limit":7}""")]
    public async Task ACleanUp_IsAskedOfItsHost(string type, string method, string sent)
    {
        _remote.On(method, "{}");
        Assert.Equal(type + ":result", (await SendAsync(type, $$"""{"hostKey":"{{_remoteKey}}","name":"r1","id":"m1","mode":"off","limit":7}""")).Type);
        Assert.Equal((method, sent), Assert.Single(_remote.Requests));
        Assert.Empty(_local.Requests);
    }

    [Fact]
    public async Task AnUndoOfATranscriptInUse_SaysSo()
    {
        _local.Refuse("cleanup.undo", "It was not put back: its thread runs or has a panel", "in-use");
        var (_, payload) = await SendAsync("cleanup:undo", """{"hostKey":"local","name":"r1"}""");
        Assert.Contains("its thread runs", payload.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("proof:read", "proof.read", """{"id":"bl_1","kind":"report","offset":5}""")]
    [InlineData("proof:accept", "proof.accept", """{"id":"bl_1","seen":"2027-01-01T09:00:00Z"}""")]
    [InlineData("proof:write", "proof.write", """{"id":"bl_1","project":"folder:/app","from":"2027-01-01","to":"2027-01-08"}""")]
    [InlineData("proof:sendBack", "proof.sendBack", """{"id":"bl_1","seen":"2027-01-01T09:00:00Z","comment":"shorter"}""")]
    public async Task Proof_IsAskedOfItsHost_WithNothingElseThePageSent(string type, string method, string sent)
    {
        _remote.On(method, "{}");
        Assert.Equal(type + ":result", (await SendAsync(type, $$"""{"hostKey":"{{_remoteKey}}","id":"bl_1","kind":"report","offset":5,"seen":"2027-01-01T09:00:00Z","comment":"shorter","project":"folder:/app","from":"2027-01-01","to":"2027-01-08","path":"/etc/passwd"}""")).Type);
        Assert.Equal((method, sent), Assert.Single(_remote.Requests));
    }

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();
        public string Host => "stub";
        public Exception? Throws { get; set; }

        public void On(string method, string resultJson) => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public void Refuse(string method, string message, string reason) =>
            _answers[method] = new JsonRpcResponse(1L, null, new JsonRpcError(-32000, message, JsonSerializer.SerializeToElement(new { reason })));

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _log.Enqueue((method, JsonSerializer.Serialize(@params)));
            if (Throws is not null) return Task.FromException<JsonRpcResponse>(Throws);
            return Task.FromResult(_answers.TryGetValue(method, out var r) ? r : new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found")));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class StubManager(ISessionBridge? bridge) : ISessionBridgeManager
    {
        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => bridge;
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => throw new InvalidOperationException("Asking must never start a connect");
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class StubResolver(ISessionBridgeManager remote) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config) => config is WslTransportConfig ? remote : null;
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
