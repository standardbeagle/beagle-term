using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>The planning pages' questions (<c>plan:*</c>): whom they are asked of, what crosses, and what a refusal or silence says.</summary>
public sealed class ProjectPlanMessageHandlerTests
{
    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptBridge Local = new();
        public readonly ScriptBridge Remote = new();
        public readonly string RemoteKey;
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public Rig(bool remoteIsUp = true)
        {
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var registry = new SessionTransportRegistry();
            var box = new WslTransportConfig { Distro = "box" };
            RemoteKey = box.ConnectionKey!;
            registry.Register("sm-1", box);
            registry.Register("sm-2", box);
            var resolver = new SessionManagerBridgeResolver(new StubManager(Local), new StubResolver(new StubManager(remoteIsUp ? Remote : null)), registry);
            new ProjectPlanMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(Local), resolver).Register((t, h) => _routes[t] = h);
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
        {
            await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(Assert.Single(Transport.Snapshot()));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }

        public JsonElement Sent(ScriptBridge bridge) => JsonDocument.Parse(Assert.Single(bridge.Requests).Params).RootElement.Clone();
    }

    [Theory]
    [InlineData("plan:overview", "project.overview")]
    [InlineData("plan:attention", "project.attention")]
    [InlineData("plan:machines", "machines.outlook")]
    [InlineData("plan:accounts", "accounts.outlook")]
    [InlineData("plan:backlog", "backlog.plan")]
    [InlineData("plan:tasks", "backlog.graph")]
    public async Task ARead_AsksEveryConnectedHostOnce_AndCarriesItsAnswerAsItCame(string type, string method)
    {
        var rig = new Rig();
        rig.Local.On(method, """{"at":1,"later":{"added":true}}""");

        var (reply, payload) = await rig.SendAsync(type, """{"correlationId":"c1"}""");

        Assert.Equal(type + ":result", reply);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        var hosts = payload.GetProperty("hosts");
        Assert.Equal(2, hosts.GetArrayLength());
        Assert.Equal("local", hosts[0].GetProperty("hostKey").GetString());
        Assert.True(hosts[0].GetProperty("result").GetProperty("later").GetProperty("added").GetBoolean());
        // An older session server on the other host: said as that, not as a fault of the question.
        Assert.Equal(rig.RemoteKey, hosts[1].GetProperty("hostKey").GetString());
        Assert.True(hosts[1].GetProperty("unsupported").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hosts[1].GetProperty("result").ValueKind);
        Assert.Equal(method, Assert.Single(rig.Remote.Requests).Method);
    }

    [Fact]
    public async Task AHostThatIsNotConnected_IsNamed_AndOneThatFails_SaysNothingOfWhy()
    {
        var rig = new Rig(remoteIsUp: false);
        rig.Local.Throws = new InvalidOperationException("secret detail");
        var (_, payload) = await rig.SendAsync("plan:overview", "{}");
        var hosts = payload.GetProperty("hosts");
        Assert.Equal(2, hosts.GetArrayLength());
        Assert.Equal("The host could not be asked", hosts[0].GetProperty("error").GetString());
        Assert.False(hosts[0].GetProperty("unsupported").GetBoolean());
        Assert.False(hosts[0].GetProperty("away").GetBoolean());
        // Left out, its projects would vanish from the page as if they were finished.
        Assert.Equal(rig.RemoteKey, hosts[1].GetProperty("hostKey").GetString());
        Assert.Equal("The host is not connected", hosts[1].GetProperty("error").GetString());
        Assert.True(hosts[1].GetProperty("away").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hosts[1].GetProperty("result").ValueKind);
        Assert.Empty(rig.Remote.Requests);
    }

    [Fact]
    public async Task AQuestionToOneHostThatIsNotConnected_SaysThat()
    {
        var rig = new Rig(remoteIsUp: false);
        var (_, payload) = await rig.SendAsync("plan:backlog", $$"""{"hostKey":"{{rig.RemoteKey}}","move":{"id":"a","position":"top"} }""");
        var host = Assert.Single(payload.GetProperty("hosts").EnumerateArray());
        Assert.True(host.GetProperty("away").GetBoolean());
        Assert.Empty(rig.Local.Requests);
    }

    [Fact]
    public async Task Work_IsAskedOfItsHostAlone_ByThatHostsKey()
    {
        var rig = new Rig();
        rig.Remote.On("project.work", """{"at":1}""");
        var (_, payload) = await rig.SendAsync("plan:work", $$"""{"hostKey":"{{rig.RemoteKey}}","project":"repo:/w/web","refresh":true}""");
        Assert.Equal(rig.RemoteKey, Assert.Single(payload.GetProperty("hosts").EnumerateArray()).GetProperty("hostKey").GetString());
        Assert.Empty(rig.Local.Requests);
        Assert.Equal("repo:/w/web", rig.Sent(rig.Remote).GetProperty("project").GetString());
        Assert.True(rig.Sent(rig.Remote).GetProperty("refresh").GetBoolean());
    }

    [Fact]
    public async Task ATalk_IsAskedOfItsOwnHost_WithTheChoiceAsMade()
    {
        var rig = new Rig();
        rig.Remote.On("project.talk.launch", """{"kind":"claude","args":[],"cwd":"/w","name":"n"}""");
        var (reply, payload) = await rig.SendAsync("plan:talkLaunch", $$"""{"hostKey":"{{rig.RemoteKey}}","project":"p","way":"chat","agent":"claude","model":"opus"}""");
        Assert.Equal("plan:talkLaunch:result", reply);
        Assert.Equal("claude", Assert.Single(payload.GetProperty("hosts").EnumerateArray()).GetProperty("result").GetProperty("kind").GetString());
        var sent = rig.Sent(rig.Remote);
        Assert.Equal(("p", "chat", "claude", "opus"), (sent.GetProperty("project").GetString(), sent.GetProperty("way").GetString(), sent.GetProperty("agent").GetString(), sent.GetProperty("model").GetString()));
        Assert.Empty(rig.Local.Requests);
    }

    [Theory]
    [InlineData("plan:work", """{"project":"repo:/w/web"}""")]
    [InlineData("plan:work", """{"hostKey":"local"}""")]
    [InlineData("plan:talkOptions", """{"project":"p"}""")]
    [InlineData("plan:talkLaunch", """{"hostKey":"local","project":"p","way":"chat"}""")]
    [InlineData("plan:overview", """{"hostKey":7}""")]
    [InlineData("plan:backlog", """{"move":{"id":"a","position":"top"}}""")]
    [InlineData("plan:backlog", """{"hostKey":"local","move":{"id":"a","position":"middle"}}""")]
    [InlineData("plan:move", """{"id":"a","position":"top","order":"o1"}""")]
    [InlineData("plan:move", """{"hostKey":"local","id":"a","position":"top"}""")]
    [InlineData("plan:move", """{"hostKey":"local","id":"a","priority":"high","rank":2}""")]
    public async Task ARequestThatIsNotWhole_ReachesNoHost(string type, string json)
    {
        var rig = new Rig();
        var (reply, payload) = await rig.SendAsync(type, json);
        Assert.Equal(type + ":error", reply);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Local.Requests);
        Assert.Empty(rig.Remote.Requests);
    }

    [Fact]
    public async Task ALookAtAMove_CarriesTheMove_AndTheDaemonsRefusalInItsWords()
    {
        var rig = new Rig();
        rig.Local.Refuse("backlog.plan", "That item has already started", "not-queued");
        var (_, payload) = await rig.SendAsync("plan:backlog", """{"hostKey":"local","move":{"id":"a","position":"top","priority":"high","extra":1}}""");
        Assert.Equal("That item has already started", payload.GetProperty("hosts")[0].GetProperty("error").GetString());
        Assert.Equal("""{"move":{"id":"a","position":"top","priority":"high"}}""", Assert.Single(rig.Local.Requests).Params);
    }

    [Fact]
    public async Task AMove_CarriesTheOrderItWasLookedAtOn_AndItsUndoComesBackAndGoesOutAgain()
    {
        const string Undo = """{"id":"a","priority":"normal","rank":3.5,"from":{"priority":"high","rank":1}}""";
        var rig = new Rig();
        rig.Local.On("backlog.reorder", $$"""{"item":{"id":"a"},"undo":{{Undo}}}""");
        var (reply, payload) = await rig.SendAsync("plan:move", """{"correlationId":"c9","hostKey":"local","id":"a","beforeId":"b","order":"o1"}""");
        Assert.Equal("plan:move:result", reply);
        Assert.Equal("c9", payload.GetProperty("correlationId").GetString());
        Assert.Equal(Undo, payload.GetProperty("undo").GetRawText());
        Assert.Equal("""{"id":"a","beforeId":"b","order":"o1"}""", Assert.Single(rig.Local.Requests).Params);

        var back = new Rig();
        back.Local.On("backlog.reorder", """{"item":{"id":"a"}}""");
        await back.SendAsync("plan:move", """{"hostKey":"local",""" + Undo[1..]);
        Assert.Equal(Undo, Assert.Single(back.Local.Requests).Params);
    }

    [Fact]
    public async Task AMove_SaysWhetherItWasRefused_OrNobodyKnows()
    {
        const string Move = """{"hostKey":"local","id":"a","position":"top","order":"o1"}""";
        var refused = new Rig();
        refused.Local.Refuse("backlog.reorder", "The queue has changed since", "changed");
        var (type, payload) = await refused.SendAsync("plan:move", Move);
        Assert.Equal("plan:move:error", type);
        Assert.Equal("changed", payload.GetProperty("code").GetString());
        Assert.Equal("The queue has changed since", payload.GetProperty("error").GetString());

        var silent = new Rig();
        silent.Local.Throws = new IOException("pipe name");
        (_, payload) = await silent.SendAsync("plan:move", Move);
        Assert.Equal("no-word", payload.GetProperty("code").GetString());
        Assert.DoesNotContain("pipe", payload.GetProperty("error").GetString());

        var away = new Rig(remoteIsUp: false);
        (_, payload) = await away.SendAsync("plan:move", Move.Replace("\"local\"", $"\"{away.RemoteKey}\""));
        Assert.Equal("not-connected", payload.GetProperty("code").GetString());
    }

    // -- Stubs ----------------------------------------------------------------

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
