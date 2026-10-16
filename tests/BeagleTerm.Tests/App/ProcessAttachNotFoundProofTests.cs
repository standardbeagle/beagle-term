using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>process:attach</c> may report <c>code: "not-found"</c> — the one answer the frontend reads as
/// proof and forgets a desktop attachment over — only when the daemon that said so is the one the
/// request named.
///
/// <para>
/// A session manager id this backend never registered is answered from the LOCAL bridge. For a
/// stale REMOTE id (a backend restart under an open page) the local daemon's "not found" is true
/// of itself and says nothing about the host the process runs on; passing it on as proof made the
/// frontend forget a live remote terminal or <c>/claude</c> chat.
/// </para>
/// </summary>
public sealed class ProcessAttachNotFoundProofTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly SessionTransportRegistry _registry = new();
    private readonly ProcessHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ProcessAttachNotFoundProofTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _handler = new ProcessHandler(sender, new StubBridgeManager(new NotFoundBridge()), _registry);
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    public void Dispose() => _handler.Dispose();

    private async Task<JsonElement> AttachAsync(string payloadJson)
    {
        await _routes["process:attach"](JsonDocument.Parse(payloadJson).RootElement);

        var raw = Assert.Single(_transport.Snapshot());
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("process:error", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    [Fact]
    public async Task RegisteredManager_NotFoundIsProof()
    {
        _registry.Register("sm-1", new LocalTransportConfig());

        var payload = await AttachAsync("""{ "sessionManagerId": "sm-1", "processId": "p1" }""");

        Assert.Equal("not-found", payload.GetProperty("code").GetString());
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task UnregisteredNamedManager_NotFoundProvesNothing()
    {
        var payload = await AttachAsync("""{ "sessionManagerId": "sm-stale-remote", "processId": "p1" }""");

        // Still an error naming the process — the caller must stop waiting — but no verdict.
        Assert.False(payload.TryGetProperty("code", out _));
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
    }

    // process:kill follows the same rule: a kill the owning daemon answers "not found" is already
    // done (the chat's Close settles on it), and only the named host may say so.
    private async Task<JsonElement> KillAsync(string payloadJson)
    {
        await _routes["process:kill"](JsonDocument.Parse(payloadJson).RootElement);

        var raw = Assert.Single(_transport.Snapshot());
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal("process:error", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    [Fact]
    public async Task Kill_RegisteredManager_NotFoundIsTaggedAndEchoesTheRequest()
    {
        _registry.Register("sm-1", new LocalTransportConfig());

        var payload = await KillAsync("""{ "sessionManagerId": "sm-1", "processId": "p1", "correlationId": "k-1" }""");

        Assert.Equal("not-found", payload.GetProperty("code").GetString());
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
        Assert.Equal("k-1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Kill_UnregisteredNamedManager_NotFoundProvesNothing()
    {
        var payload = await KillAsync("""{ "sessionManagerId": "sm-stale-remote", "processId": "p1", "correlationId": "k-2" }""");

        Assert.False(payload.TryGetProperty("code", out _));
        Assert.Equal("k-2", payload.GetProperty("correlationId").GetString());
    }

    // -- The proof is the daemon's structured data, never its message text --------------------

    private ProcessHandler WithRefusal(JsonRpcError refusal)
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new ProcessHandler(sender, new StubBridgeManager(new NotFoundBridge(refusal)), _registry);
        _routes.Clear();
        handler.Register((type, h) => _routes[type] = h);
        return handler;
    }

    /// <summary>An older daemon's bare text — or any refusal worded alike — proves nothing.</summary>
    [Fact]
    public async Task NotFoundText_WithoutStructuredData_ProvesNothing()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        using var handler = WithRefusal(new JsonRpcError(-32602, "Process 'p1' not found"));

        var payload = await AttachAsync("""{ "sessionManagerId": "sm-1", "processId": "p1" }""");

        Assert.False(payload.TryGetProperty("code", out _));
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task StructuredNotFound_ForAnotherProcess_ProvesNothing()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        using var handler = WithRefusal(new JsonRpcError(-32602, "Process 'p2' not found",
            JsonDocument.Parse("""{ "processId": "p2", "daemonInstanceId": "d1" }""").RootElement.Clone()));

        var payload = await KillAsync("""{ "sessionManagerId": "sm-1", "processId": "p1", "correlationId": "k-3" }""");

        Assert.False(payload.TryGetProperty("code", out _));
    }

    private sealed class NotFoundBridge(JsonRpcError? refusal = null) : ISessionBridge
    {
        private static readonly JsonRpcError StructuredNotFound = new(-32602, "Process 'p1' not found",
            JsonDocument.Parse("""{ "processId": "p1", "daemonInstanceId": "daemon-1" }""").RootElement.Clone());

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, null, refusal ?? StructuredNotFound));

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
