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
/// <c>process:open-url</c>: a link followed on a device that cannot reach the address, relayed to the session server that holds the
/// terminal it is from.
/// </summary>
public sealed class ProcessHandlerOpenUrlTests
{
    private static async Task<(JsonElement Reply, string Type, ConcurrentQueue<(string Method, JsonElement Params)> Sent)> OpenAsync(
        JsonRpcResponse answer, string payloadJson)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var bridge = new AnsweringBridge(answer);
        using var handler = new ProcessHandler(sender, new StubBridgeManager(bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["process:open-url"](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        return (doc.RootElement.GetProperty("payload").Clone(), doc.RootElement.GetProperty("type").GetString()!, bridge.Sent);
    }

    [Fact]
    public async Task TheAddress_GoesToTheTerminalsSessionServer()
    {
        var ok = new JsonRpcResponse(1L, JsonDocument.Parse("""{"delivered":1}""").RootElement.Clone(), null);
        var (reply, type, sent) = await OpenAsync(ok, """{ "processId": "p1", "url": "http://localhost:5173/", "target": "system", "correlationId": "c-1" }""");

        var (method, args) = Assert.Single(sent);
        Assert.Equal("process.followUrl", method);
        Assert.Equal(("p1", "http://localhost:5173/"), (args.GetProperty("processId").GetString(), args.GetProperty("url").GetString()));
        Assert.False(args.TryGetProperty("target", out _)); // where it opens is the window's setting
        Assert.Equal(("process:open-url:result", "c-1"), (type, reply.GetProperty("correlationId").GetString()));
    }

    [Fact]
    public async Task NoWindow_IsSaid()
    {
        var refused = new JsonRpcResponse(1L, null, new JsonRpcError(-32602, "No BeagleTerm window is attached to open the address", null));
        var (reply, type, _) = await OpenAsync(refused, """{ "processId": "p1", "url": "http://localhost:5173/", "correlationId": "c-2" }""");
        Assert.Equal("process:open-url:error", type);
        Assert.Contains("No BeagleTerm window", reply.GetRawText());
    }

    [Fact]
    public async Task ASessionServerThatDoesNotKnowTheRequest_IsSaidToBeTooOld()
    {
        var unknown = new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "Method not found", null));
        var (reply, type, sent) = await OpenAsync(unknown, """{ "processId": "p1", "url": "http://localhost:5173/", "correlationId": "c-3" }""");
        Assert.Equal("process:open-url:error", type);
        Assert.Contains("too old", reply.GetRawText());
        Assert.Single(sent); // no second try with the request that tells every window
    }

    [Theory]
    [InlineData("""{ "url": "http://localhost:5173/", "correlationId": "c" }""")]
    [InlineData("""{ "processId": "", "url": "http://localhost:5173/", "correlationId": "c" }""")]
    [InlineData("""{ "processId": "p1", "correlationId": "c" }""")]
    [InlineData("""{ "processId": "p1", "url": "no address", "correlationId": "c" }""")]
    public async Task WithoutATerminalOrAnAddress_NothingIsAsked(string payload)
    {
        var (_, type, sent) = await OpenAsync(new JsonRpcResponse(1L, JsonDocument.Parse("{}").RootElement.Clone(), null), payload);
        Assert.Empty(sent);
        Assert.Equal("process:open-url:error", type);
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
