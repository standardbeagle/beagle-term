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
/// <c>process:press-badge</c>: the user clicked a terminal's status badge. The GUI relays it to the daemon
/// that holds the terminal as the window (<c>window: true</c>) and passes the daemon's refusal reason on;
/// it decides nothing itself.
/// </summary>
public sealed class ProcessHandlerPressBadgeTests
{
    private static async Task<(JsonElement Reply, string Type, ConcurrentQueue<(string Method, JsonElement Params)> Sent)> PressAsync(
        JsonRpcResponse answer, string payloadJson)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var bridge = new AnsweringBridge(answer);
        using var handler = new ProcessHandler(sender, new StubBridgeManager(bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["process:press-badge"](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        return (doc.RootElement.GetProperty("payload").Clone(), doc.RootElement.GetProperty("type").GetString()!, bridge.Sent);
    }

    [Fact]
    public async Task APress_IsRelayedAsTheWindow_AndAnsweredWithItsCorrelationId()
    {
        var ok = new JsonRpcResponse(1L, JsonDocument.Parse("""{"delivered":true}""").RootElement.Clone(), null);
        var (reply, type, sent) = await PressAsync(ok, """{ "processId": "p1", "key": "proxy", "correlationId": "c-1" }""");

        var (method, args) = Assert.Single(sent);
        Assert.Equal("process.pressBadge", method);
        Assert.Equal("p1", args.GetProperty("processId").GetString());
        Assert.Equal("proxy", args.GetProperty("key").GetString());
        Assert.True(args.GetProperty("window").GetBoolean());
        Assert.Equal("process:press-badge:result", type);
        Assert.Equal("c-1", reply.GetProperty("correlationId").GetString());
        Assert.True(reply.GetProperty("delivered").GetBoolean());
    }

    [Fact]
    public async Task TheDaemonsRefusalReason_PassesThrough()
    {
        var refused = new JsonRpcResponse(1L, null, new JsonRpcError(-32602, "No such badge",
            JsonDocument.Parse("""{"reason":"no-badge"}""").RootElement.Clone()));
        var (reply, type, _) = await PressAsync(refused, """{ "processId": "p1", "key": "gone", "correlationId": "c-2" }""");

        Assert.Equal("process:press-badge:error", type);
        Assert.Equal("no-badge", reply.GetProperty("code").GetString());
        Assert.Equal("c-2", reply.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task APressNamingNoBadge_NeverReachesTheDaemon()
    {
        var ok = new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement.Clone(), null);
        var (reply, type, sent) = await PressAsync(ok, """{ "processId": "p1", "correlationId": "c-3" }""");

        Assert.Empty(sent);
        Assert.Equal("process:press-badge:error", type);
        Assert.Equal("bad-request", reply.GetProperty("code").GetString());
    }

    private sealed class AnsweringBridge(JsonRpcResponse answer) : ISessionBridge
    {
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Sent = new();
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Sent.Enqueue((method, JsonDocument.Parse(JsonSerializer.Serialize(@params)).RootElement.Clone()));
            return Task.FromResult(answer);
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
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
