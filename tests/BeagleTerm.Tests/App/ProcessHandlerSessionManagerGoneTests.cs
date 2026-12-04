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
/// A spawn the daemon refuses because it no longer knows the session manager — it restarted while
/// the page stayed up — is answered with <c>code: "session-manager-gone"</c>, the same contract as
/// <c>sm:exec</c>'s. The frontend reads that code as "nothing was started: rebind the owning process
/// and send the spawn again"; without it an inline terminal (<c>/x htop</c>) failed with
/// "Session manager '…' not found" until the user happened to run a normal command first.
///
/// <para>
/// Only the daemon's STRUCTURED refusal earns the code (the manager it does not know, with its own
/// instance id). Text is never matched, and any other refusal stays a plain failure.
/// </para>
/// </summary>
public sealed class ProcessHandlerSessionManagerGoneTests
{
    private const string Spawn =
        """{ "sessionManagerId": "sm-1", "command": "htop", "cols": 80, "rows": 24, "correlationId": "corr-1" }""";

    private static async Task<JsonElement> SpawnAndReadError(JsonRpcError refusal)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // sm-1 is a manager this backend knows: an unknown one is refused before any bridge is
        // touched (ProcessHandlerInputConnectivityTests).
        var registry = new SessionTransportRegistry();
        registry.Register("sm-1", new LocalTransportConfig());
        using var handler = new ProcessHandler(sender, new StubBridgeManager(new RefusingBridge(refusal)), registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["process:spawn"](JsonDocument.Parse(Spawn).RootElement).WaitAsync(TestTimeouts.Hang);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        Assert.Equal("process:error", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task DaemonForgotTheManager_IsAnsweredSessionManagerGone_EchoingTheRequestsIds()
    {
        var payload = await SpawnAndReadError(new JsonRpcError(-32602, "Session manager 'sm-1' not found",
            Data("""{ "sessionManagerId": "sm-1", "daemonInstanceId": "daemon-2" }""")));

        Assert.Equal("session-manager-gone", payload.GetProperty("code").GetString());
        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("Session manager 'sm-1' not found", payload.GetProperty("error").GetString());
        // Nothing names a process: a chat reads a process:error naming its attach target as "the
        // reattach failed".
        Assert.False(payload.TryGetProperty("processId", out _));
    }

    /// <summary>The text alone proves nothing — an older daemon, or another refusal worded alike.</summary>
    [Fact]
    public async Task NotFoundText_WithoutTheStructuredData_HasNoCode()
    {
        var payload = await SpawnAndReadError(new JsonRpcError(-32602, "Session manager 'sm-1' not found"));

        Assert.False(payload.TryGetProperty("code", out _));
        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task DataWithoutTheDaemonInstanceId_HasNoCode()
    {
        var payload = await SpawnAndReadError(new JsonRpcError(-32602, "Session manager 'sm-1' not found",
            Data("""{ "sessionManagerId": "sm-1" }""")));

        Assert.False(payload.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task AnyOtherRefusal_HasNoCode()
    {
        var payload = await SpawnAndReadError(new JsonRpcError(-32603, "Internal error"));

        Assert.False(payload.TryGetProperty("code", out _));
        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>One test decides "gone" for both sm:exec and process:spawn.</summary>
    [Fact]
    public void IsSessionManagerGone_NeedsBothTheManagerAndTheInstanceId()
    {
        Assert.True(SmHandler.IsSessionManagerGone(new JsonRpcError(-32602, "x",
            Data("""{ "sessionManagerId": "sm-1", "daemonInstanceId": "d" }"""))));
        Assert.False(SmHandler.IsSessionManagerGone(new JsonRpcError(-32602, "x",
            Data("""{ "daemonInstanceId": "d" }"""))));
        Assert.False(SmHandler.IsSessionManagerGone(new JsonRpcError(-32602, "x", Data("\"text\""))));
        Assert.False(SmHandler.IsSessionManagerGone(new JsonRpcError(-32602, "x")));
        Assert.False(SmHandler.IsSessionManagerGone(null));
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>A live daemon that answers every request with the given error reply.</summary>
    private sealed class RefusingBridge(JsonRpcError refusal) : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, null, refusal));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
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
