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
/// The relay for a host's backlog (<c>backlog:*</c> → <c>backlog.*</c>), as a paired phone's "Start agent" uses it: a
/// request naming a remote host's route id (<c>host:&lt;connection key&gt;</c>, registered by <c>RemoteHostWatch</c>)
/// is asked of THAT host's daemon, never this computer's; one naming none goes to this computer's. A start with no task
/// is relayed with an empty prompt (the agent opens at its own prompt), and the reply carries the route it came by.
/// </summary>
public sealed class BacklogMessageHandlerTests
{
    private const string Route = "host:me@box:22";

    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptBridge Local = new("local");
        public readonly ScriptBridge Remote = new("box");
        public readonly SessionTransportRegistry Registry = new();
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public Rig()
        {
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Registry.Register(Route, new WslTransportConfig { Distro = "box" });
            var resolver = new SessionManagerBridgeResolver(new StubManager(Local), new StubResolver(new StubManager(Remote)), Registry);
            var pipeline = new BridgeRequestPipeline(resolver, (_, _) => { }, "test");
            new BacklogMessageHandler(sender, pipeline, () => null).Register((t, h) => _routes[t] = h);
            foreach (var b in new[] { Local, Remote })
            {
                b.On("backlog.add", """{"item":{"id":"bl_1","project":"repo:/w/web","state":"queued"}}""");
                b.On("backlog.list", """{"items":[],"running":0,"maxRunning":2}""");
            }
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, object payload)
        {
            await _routes[type](JsonSerializer.SerializeToElement(payload)).WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(Assert.Single(Transport.Snapshot()));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
    }

    [Fact]
    public async Task AStartNamingARemoteHost_IsAskedOfThatHostsDaemon_NeverThisComputers()
    {
        var rig = new Rig();
        var (type, payload) = await rig.SendAsync("backlog:add", new
        {
            correlationId = "c1", sessionManagerId = Route, project = "repo:/w/web", agent = "agy", model = "gemini-helium-high", effort = "low", prompt = "fix the build", priority = "urgent",
        });

        Assert.Equal("backlog:add:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal(Route, payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("bl_1", payload.GetProperty("item").GetProperty("id").GetString());
        Assert.Empty(rig.Local.Requests);
        var (method, sent) = Assert.Single(rig.Remote.Requests);
        Assert.Equal("backlog.add", method);
        using var args = JsonDocument.Parse(sent);
        Assert.Equal("repo:/w/web", args.RootElement.GetProperty("project").GetString());
        Assert.Equal("agy", args.RootElement.GetProperty("agent").GetString());
        Assert.Equal("gemini-helium-high", args.RootElement.GetProperty("model").GetString());
        Assert.Equal("low", args.RootElement.GetProperty("effort").GetString());
        Assert.Equal("urgent", args.RootElement.GetProperty("priority").GetString());
        Assert.Equal("fix the build", args.RootElement.GetProperty("prompt").GetString());
    }

    [Theory]
    [InlineData("backlog:hold", """{"id":"bl_1","held":true}""", """{"id":"bl_1","held":true}""")]
    [InlineData("backlog:planNow", """{"id":"bl_1"}""", """{"id":"bl_1"}""")]
    [InlineData("backlog:reopen", """{"id":"bl_1","cwd":"/etc"}""", """{"id":"bl_1","window":true}""")]
    [InlineData("backlog:start", """{"id":"bl_1","revision":2}""", """{"id":"bl_1","revision":2,"window":true}""")]
    [InlineData("backlog:finish", """{"id":"bl_1","landed":false}""", """{"id":"bl_1","landed":false}""")]
    [InlineData("backlog:planSettings", """{"project":"p","onItsOwn":false,"shared":[{"path":"a","merge":"b"}]}""", """{"project":"p","onItsOwn":false,"shared":[{"path":"a","merge":"b"}]}""")]
    [InlineData("backlog:updateSource", """{"id":"src_1","agent":"agy","model":null,"rules":[{"tag":"neon","agent":"agy","model":"m"}]}""",
        """{"id":"src_1","agent":"agy","model":null,"rules":[{"tag":"neon","agent":"agy","model":"m","effort":null}]}""")]
    [InlineData("backlog:updateSource", """{"id":"src_1","skipPermissions":true}""", """{"id":"src_1","skipPermissions":true,"window":true}""")]
    [InlineData("backlog:updateSource", """{"id":"src_1","rules":[{"tag":"neon"}]}""", null)]
    [InlineData("backlog:updateSource", """{"id":"src_1","skipPermissions":"yes"}""", null)]
    [InlineData("backlog:update", """{"id":"bl_1","agent":null,"model":null,"effort":null}""", """{"id":"bl_1","agent":null,"model":null,"effort":null}""")]
    [InlineData("backlog:update", """{"id":"bl_1","agent":"agy"}""", """{"id":"bl_1","agent":"agy"}""")]
    [InlineData("backlog:start", """{"id":"bl_1"}""", null)]
    [InlineData("backlog:planSettings", """{"shared":"all"}""", null)]
    [InlineData("backlog:branches", """{"project":"p"}""", """{"project":"p"}""")]
    [InlineData("backlog:branches", """{}""", null)]
    [InlineData("backlog:mergeBranch", """{"project":"p","branch":"bl/a"}""", """{"project":"p","branch":"bl/a"}""")]
    [InlineData("backlog:settleBranches", """{"project":"p","prompt":"x"}""", """{"project":"p"}""")]
    [InlineData("backlog:settleBranches", """{}""", null)]
    [InlineData("backlog:add", """{"project":"p","prompt":"x","settlesBranches":true}""", null)]
    [InlineData("backlog:add", """{"project":"p","files":{"uploadId":"u1"}}""", null)]
    [InlineData("backlog:add", """{"project":"p","files":[{"path":"/etc/passwd"}]}""", null)]
    [InlineData("backlog:reorder", """{"id":"bl_1","position":"bottom","priority":"high"}""", """{"id":"bl_1","position":"bottom","priority":"high"}""")]
    [InlineData("backlog:reorder", """{"id":"bl_1","position":"bottom","priority":7}""", null)]
    [InlineData("backlog:add", """{"project":"p","prompt":"x","planNow":"yes"}""", null)]
    [InlineData("backlog:add", """{"project":"p","prompt":"x","notifyOnPlan":1}""", null)]
    [InlineData("backlog:dropBranch", """{"project":"p","branch":"bl/a","tip":"abc","reason":"main has it"}""",
        """{"project":"p","branch":"bl/a","tip":"abc","reason":"main has it","window":true}""")]
    [InlineData("backlog:dropBranch", """{"project":"p","branch":"bl/a","tip":"abc"}""", null)]
    [InlineData("backlog:dropBranch", """{"project":"p","branch":"bl/a","reason":"main has it"}""", null)]
    public async Task WhatConcernsAPlan_CrossesAsItWasSaid_OrNotAtAll(string type, string payload, string? expected)
    {
        var rig = new Rig();
        rig.Local.On(type.Replace(':', '.'), """{"item":{"id":"bl_1"}}""");
        var (answered, _) = await rig.SendAsync(type, JsonDocument.Parse(payload).RootElement);
        Assert.Equal(type + (expected is null ? ":error" : ":result"), answered);
        if (expected is null) Assert.Empty(rig.Local.Requests);
        else Assert.Equal(expected, Assert.Single(rig.Local.Requests).Item2);
    }

    [Fact]
    public async Task AttachedFiles_CrossAsUploadIdsAlone()
    {
        var rig = new Rig();
        var (type, _) = await rig.SendAsync("backlog:add", new { project = "p", files = new[] { new { uploadId = "u1", path = "/etc/passwd" } } });
        Assert.Equal("backlog:add:result", type);
        using var sent = JsonDocument.Parse(Assert.Single(rig.Local.Requests).Params);
        Assert.Equal("""[{"uploadId":"u1"}]""", sent.RootElement.GetProperty("files").GetRawText());
    }

    [Fact]
    public async Task AStartNamingNoHost_GoesToThisComputer()
    {
        var rig = new Rig();
        var (type, _) = await rig.SendAsync("backlog:add", new { correlationId = "c2", project = "repo:/w/web", prompt = "x" });
        Assert.Equal("backlog:add:result", type);
        Assert.Equal("backlog.add", Assert.Single(rig.Local.Requests).Method);
        Assert.Empty(rig.Remote.Requests);
    }

    [Fact]
    public async Task AnAddWithoutAHost_CrossesWithItsProjectsName_AndNamesNoAgent()
    {
        var rig = new Rig();
        await rig.SendAsync("backlog:add", new { correlationId = "c2", project = "origin:x/far", projectName = "far", unassignedHost = true, prompt = "x" });
        using var args = JsonDocument.Parse(Assert.Single(rig.Local.Requests).Params);
        Assert.Equal(("far", true), (args.RootElement.GetProperty("projectName").GetString(), args.RootElement.GetProperty("unassignedHost").GetBoolean()));
        Assert.False(args.RootElement.TryGetProperty("agent", out _));
    }

    [Fact]
    public async Task AnAddToPlanAtOnceAndNotify_CrossesWithBoth()
    {
        var rig = new Rig();
        await rig.SendAsync("backlog:add", new { correlationId = "c2", project = "p", prompt = "x", planNow = true, notifyOnPlan = true });
        using var args = JsonDocument.Parse(Assert.Single(rig.Local.Requests).Params);
        Assert.True(args.RootElement.GetProperty("planNow").GetBoolean() && args.RootElement.GetProperty("notifyOnPlan").GetBoolean());
    }

    [Fact]
    public async Task AStartWithNoTask_IsRelayedWithAnEmptyPrompt()
    {
        var rig = new Rig();
        var (type, _) = await rig.SendAsync("backlog:add", new { correlationId = "c3", sessionManagerId = Route, project = "repo:/w/web", agent = "claude" });
        Assert.Equal("backlog:add:result", type);
        using var args = JsonDocument.Parse(Assert.Single(rig.Remote.Requests).Params);
        Assert.Equal("", args.RootElement.GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task TheQueueOfARemoteHost_IsListedThere_AndSubscribes()
    {
        var rig = new Rig();
        var (type, payload) = await rig.SendAsync("backlog:list", new { correlationId = "c4", sessionManagerId = Route, project = "repo:/w/web" });
        Assert.Equal("backlog:list:result", type);
        Assert.Equal(Route, payload.GetProperty("sessionManagerId").GetString());
        var (method, sent) = Assert.Single(rig.Remote.Requests);
        Assert.Equal("backlog.list", method);
        Assert.Contains("\"subscribe\":true", sent);
        Assert.Empty(rig.Local.Requests);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ScriptBridge(string host) : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public string Host => host;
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

    /// <summary>Every remote config is served by the one remote manager.</summary>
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
