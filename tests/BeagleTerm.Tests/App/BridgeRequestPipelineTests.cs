using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The one request pipeline SmHandler and ProcessHandler share, and the reply scope every failure
/// goes out on. The two handlers each had a copy of this, differing in which ids their failures
/// echoed; these pin the single contract.
/// </summary>
public sealed class BridgeRequestPipelineTests
{
    private readonly RecordingTransport _transport = new();
    private readonly MessageSender _sender;

    public BridgeRequestPipelineTests()
        => _sender = new MessageSender(_transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    private static RequestIds Ids(string json) => RequestIds.From(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void ScopeError_CarriesCode_Context_Data_AndTheRequestsIds()
    {
        ReplyScope.On(_sender, "sm:exec:error", Ids("""{ "correlationId": "c1", "executionId": "e1" }"""))
            .WithErrorContext("sessionId", "sm-1")
            .Error("boom", "session-manager-gone", new Dictionary<string, object?> { ["extra"] = 1 });

        var (type, p) = _transport.Single();
        Assert.Equal("sm:exec:error", type);
        Assert.Equal("boom", p.GetProperty("error").GetString());
        Assert.Equal("session-manager-gone", p.GetProperty("code").GetString());
        Assert.Equal("sm-1", p.GetProperty("sessionId").GetString());
        Assert.Equal("c1", p.GetProperty("correlationId").GetString());
        Assert.Equal("e1", p.GetProperty("executionId").GetString());
        Assert.Equal(1, p.GetProperty("extra").GetInt32());
    }

    [Fact]
    public void ScopeForMethod_AnswersOnResultAndErrorTypes_AndNeverWritesANullContext()
    {
        var scope = ReplyScope.ForMethod(_sender, "sm:cancel", Ids("""{ "correlationId": "c2" }"""))
            .WithErrorContext("sessionManagerId", null);
        scope.Result(new Dictionary<string, object?> { ["cancelled"] = true });
        scope.Error("nope");

        var sent = _transport.All();
        Assert.Equal("sm:cancel:result", sent[0].Type);
        Assert.Equal("c2", sent[0].Payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm:cancel:error", sent[1].Type);
        Assert.False(sent[1].Payload.TryGetProperty("sessionManagerId", out _));
    }

    // A PTY tile's manager is registered by sm:connect with no PowerShell session context; an http
    // panel bound to it must reach that host. An id nobody registered is never sent locally instead.
    [Fact]
    public async Task TryKnownBridge_RoutesARegisteredManager_AndRefusesAnUnknownOne()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-tile", new LocalTransportConfig());
        var bridge = new ThrowingBridge();
        var routes = new SessionManagerBridgeResolver(new Manager(bridge), null, registry);

        Assert.Same(bridge, await routes.TryKnownBridgeAsync("sm-tile"));
        Assert.Null(await routes.TryKnownBridgeAsync("sm-nobody"));
        Assert.Null(await routes.TryKnownBridgeAsync(""));
    }

    [Fact]
    public async Task BridgeThatThrows_IsAnsweredOnTheRequestsChannel_NotLeftToTheCatchAll()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-1", new LocalTransportConfig());
        var pipeline = new BridgeRequestPipeline(
            new SessionManagerBridgeResolver(new Manager(new ThrowingBridge()), null, registry), (_, _) => { }, "test");
        var scope = ReplyScope.On(_sender, "process:error", Ids("""{ "correlationId": "c3" }"""))
            .WithErrorContext("sessionManagerId", "sm-1");

        var reply = await pipeline.SendAsync("sm-1", "process.kill", new { processId = "p" }, scope);

        Assert.True(reply.Answered);
        var (type, p) = _transport.Single();
        Assert.Equal("process:error", type);
        Assert.Equal("c3", p.GetProperty("correlationId").GetString());
        Assert.StartsWith("The session server did not answer process.kill", p.GetProperty("error").GetString());
    }

    [Fact]
    public async Task LocalBridgeUnavailable_SpeaksForNoSessionManager()
    {
        var pipeline = new BridgeRequestPipeline(
            new SessionManagerBridgeResolver(new Manager(null), null, new SessionTransportRegistry()), (_, _) => { }, "test");
        var scope = ReplyScope.On(_sender, "sm:error", Ids("""{ "correlationId": "c4" }"""))
            .WithErrorContext("sessionManagerId", "sm-unregistered");

        Assert.Null(await pipeline.AcquireAsync("sm-unregistered", scope));

        var (_, p) = _transport.Single();
        Assert.StartsWith("Session bridge not available", p.GetProperty("error").GetString());
        Assert.False(p.TryGetProperty("sessionManagerId", out _));
        Assert.Equal("c4", p.GetProperty("correlationId").GetString());
    }

    [Fact]
    public void Refusals_AreReadFromStructuredData_NeverFromText()
    {
        static JsonRpcError E(string message, string? data = null)
            => new(-32602, message, data is null ? null : JsonDocument.Parse(data).RootElement.Clone());

        Assert.True(BridgeRefusals.IsProcessNotFound(E("x", """{ "processId": "p1", "daemonInstanceId": "d" }"""), "p1"));
        Assert.False(BridgeRefusals.IsProcessNotFound(E("Process 'p1' not found"), "p1"));
        Assert.False(BridgeRefusals.IsProcessNotFound(E("x", """{ "processId": "p1" }"""), "p1"));
        Assert.False(BridgeRefusals.IsProcessNotFound(E("x", """{ "processId": "p2", "daemonInstanceId": "d" }"""), "p1"));
        Assert.Equal("client-9", BridgeRefusals.HolderClientId(E("held", """{ "holderClientId": "client-9" }""")));
        Assert.Null(BridgeRefusals.HolderClientId(E("held")));
    }

    private sealed class Manager(ISessionBridge? bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => bridge is null ? throw new InvalidOperationException("no daemon") : Task.FromResult(bridge);
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class ThrowingBridge : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.FromException<JsonRpcResponse>(new IOException("Session bridge disconnected"));
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) => _messages.Enqueue(message);
        public List<(string Type, JsonElement Payload)> All() => _messages.Select(m =>
        {
            using var doc = JsonDocument.Parse(m);
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }).ToList();
        public (string Type, JsonElement Payload) Single() => Assert.Single(All());
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
