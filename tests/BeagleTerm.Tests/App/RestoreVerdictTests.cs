using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Restore asks a host which of its recorded sessions survived, and the answer for one that is
/// not running has three meanings — it exited, the daemon that owned it restarted, or nobody can
/// tell. The frontend used to decide that itself (its own <c>daemonRestartedSince</c>) from the
/// raw list, beside the backend's <see cref="SessionReconciler"/> answering the same question for
/// reconnects. A list request that names the records it is verifying now gets the backend's typed
/// verdict for each, from the one owner of the rule.
/// </summary>
public sealed class RestoreVerdictTests
{
    private const string Verify =
        """
        [ { "id": "p-live", "daemonInstanceId": "d2" },
          { "id": "p-done", "daemonInstanceId": "d2" },
          { "id": "p-gone", "daemonInstanceId": "d2" },
          { "id": "p-casualty", "daemonInstanceId": "d1" },
          { "id": "p-unknown" } ]
        """;

    [Fact]
    public async Task ListProcesses_WithRecords_AnswersAVerdictForEach()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var registry = new SessionTransportRegistry();
        registry.Register("sm-1", new LocalTransportConfig());
        var bridge = new AnsweringBridge("""
            { "daemonInstanceId": "d2", "processes": [
                { "id": "p-live", "state": "running" },
                { "id": "p-done", "state": "exited", "exitCode": 3 } ] }
            """);
        var pipeline = new BridgeRequestPipeline(
            new SessionManagerBridgeResolver(new Manager(bridge), null, registry), (_, _) => { }, "test");
        var relay = new SmQueryRelay(sender, registry, pipeline, _ => Task.FromResult<List<string>?>(null), new StoredEnhancedRules(null));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        relay.Register((t, h) => routes[t] = h);

        await routes["sm:list-processes"](JsonDocument.Parse(
            $$"""{ "sessionManagerId": "sm-1", "correlationId": "c-v", "verify": {{Verify}} }""").RootElement)
            .WaitAsync(TestTimeouts.Hang);

        var (type, reply) = Assert.Single(transport.All());
        Assert.Equal("sm:processes", type);
        AssertVerdicts(reply);
    }

    /// <summary>The wire shape the frontend switches on, for every case it must tell apart.</summary>
    internal static void AssertVerdicts(JsonElement reply, bool listsExitCodes = true)
    {
        var verdicts = reply.GetProperty("verdicts");
        Assert.Equal("alive", verdicts.GetProperty("p-live").GetProperty("verdict").GetString());

        var done = verdicts.GetProperty("p-done");
        Assert.Equal("exited", done.GetProperty("verdict").GetString());
        if (listsExitCodes) Assert.Equal(3, done.GetProperty("exitCode").GetInt32());

        // Not listed by the SAME daemon that recorded it: it ended while the GUI was away.
        Assert.Equal("exited", verdicts.GetProperty("p-gone").GetProperty("verdict").GetString());

        // Not listed by a DIFFERENT daemon: a casualty of the restart, never an exit.
        var casualty = verdicts.GetProperty("p-casualty");
        Assert.Equal("daemon-restarted", casualty.GetProperty("verdict").GetString());
        Assert.Equal("d2", casualty.GetProperty("daemonInstanceId").GetString());

        // Nothing recorded which daemon owned it: unproven, and so it must never end anything.
        var unknown = verdicts.GetProperty("p-unknown");
        Assert.Equal("unverified", unknown.GetProperty("verdict").GetString());
        Assert.False(string.IsNullOrEmpty(unknown.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task ListProcesses_WithoutRecords_CarriesNoVerdicts()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var registry = new SessionTransportRegistry();
        registry.Register("sm-1", new LocalTransportConfig());
        var pipeline = new BridgeRequestPipeline(
            new SessionManagerBridgeResolver(new Manager(new AnsweringBridge("""{ "processes": [] }""")), null, registry),
            (_, _) => { }, "test");
        var relay = new SmQueryRelay(sender, registry, pipeline, _ => Task.FromResult<List<string>?>(null), new StoredEnhancedRules(null));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        relay.Register((t, h) => routes[t] = h);

        await routes["sm:list-processes"](JsonDocument.Parse("""{ "sessionManagerId": "sm-1" }""").RootElement)
            .WaitAsync(TestTimeouts.Hang);

        var (_, reply) = Assert.Single(transport.All());
        Assert.False(reply.TryGetProperty("verdicts", out _));
    }

    private sealed class Manager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class AnsweringBridge(string json) : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse(json).RootElement.Clone(), null));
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
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
