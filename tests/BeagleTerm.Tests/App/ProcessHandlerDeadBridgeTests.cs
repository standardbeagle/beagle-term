using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A <c>process:*</c> request that lands on a dying bridge must be answered on
/// <c>process:error</c>, the only failure channel the process callers listen on.
///
/// <para>
/// A bridge whose daemon was just killed is still handed out until the watchdog notices, and a
/// request on it THROWS rather than returning an error reply. That used to escape to the
/// dispatcher's catch-all, whose generic <c>error</c> no process caller subscribes to: an inline
/// terminal or a /claude chat waited forever for a <c>process:spawned</c> that would never come.
/// </para>
/// </summary>
public sealed class ProcessHandlerDeadBridgeTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly DeadBridge _bridge = new();
    private readonly ProcessHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public ProcessHandlerDeadBridgeTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // sm-1 is a manager this backend knows: a spawn naming an unknown one is refused before
        // any bridge is touched (ProcessHandlerInputConnectivityTests).
        var registry = new SessionTransportRegistry();
        registry.Register("sm-1", new LocalTransportConfig());
        _handler = new ProcessHandler(sender, new StubBridgeManager(_bridge), registry);
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    public void Dispose() => _handler.Dispose();

    private async Task<(string Type, JsonElement Payload)> DispatchAndReadSingle(string type, string payloadJson)
    {
        await _routes[type](JsonDocument.Parse(payloadJson).RootElement);

        var raw = Assert.Single(_transport.Snapshot());
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload").Clone());
    }

    private static void AssertAllowlisted(JsonElement payload, string rpcMethod)
    {
        var error = payload.GetProperty("error").GetString();
        Assert.StartsWith($"The session server did not answer {rpcMethod}", error);
        // Never the IOException's own message.
        Assert.DoesNotContain("stub", error);
    }

    /// <summary>The spawner matches its failure on the correlation id it minted.</summary>
    [Fact]
    public async Task Spawn_AnswersWithTheRequestsCorrelationId()
    {
        var (type, payload) = await DispatchAndReadSingle("process:spawn",
            """{ "sessionManagerId": "sm-1", "command": "htop", "cols": 80, "rows": 24, "correlationId": "c1" }""");

        Assert.Equal("process:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
        AssertAllowlisted(payload, "process.spawn");
    }

    /// <summary>
    /// The reattaching chat matches on the process id. No <c>code</c>: only "not-found" proves the
    /// process is gone, and a bridge fault must never make the frontend forget the linkage.
    /// </summary>
    [Fact]
    public async Task Attach_NamesTheProcess_AndClaimsNothingAboutItsFate()
    {
        var (type, payload) = await DispatchAndReadSingle("process:attach",
            """{ "processId": "p1", "correlationId": "c1" }""");

        Assert.Equal("process:error", type);
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.False(payload.TryGetProperty("code", out _));
        AssertAllowlisted(payload, "process.attach");
    }

    /// <summary>
    /// A dropped keystroke is not stamped with the process id: a chat treats a process:error
    /// naming its attach target as "the reattach failed".
    /// </summary>
    [Fact]
    public async Task Input_IsReportedWithoutNamingTheProcess()
    {
        var (type, payload) = await DispatchAndReadSingle("process:input",
            """{ "processId": "p1", "data": "bHM=" }""");

        Assert.Equal("process:error", type);
        Assert.False(payload.TryGetProperty("processId", out _));
        // The write went out and nobody answered: the program may have it, so it is never "not sent".
        Assert.Equal("delivery-uncertain", payload.GetProperty("code").GetString());
        AssertAllowlisted(payload, "process.input");
    }

    /// <summary>The page sends it again under its number: "delivery-uncertain" would ask the user about every key a lost link cut off.</summary>
    [Fact]
    public async Task ANumberedKeyNobodyAnswered_IsNoUncertainWrite()
    {
        var (type, payload) = await DispatchAndReadSingle("process:input",
            """{ "processId": "p1", "data": "bA==", "typist": "page-1", "typed": { "run": 1, "seq": 1 } }""");

        Assert.Equal("process:error", type);
        Assert.Equal("unreachable", payload.GetProperty("code").GetString());
    }

    /// <summary>A session server that is handing over did nothing with the key: it goes again, as after a lost link. No other refusal does.</summary>
    [Theory]
    [InlineData("""{"reason":"upgrading"}""", true)]
    [InlineData("""{"reason":"something-new"}""", false)]
    public void OnlyAnUpgradesRefusal_IsSentAgain(string data, bool again)
    {
        var error = new JsonRpcError(-32602, "no", JsonDocument.Parse(data).RootElement);
        Assert.Equal(again, BridgeRefusals.IsUpgrading(error));
    }

    // -- Stubs ----------------------------------------------------------------

    /// <summary>
    /// Fails every request as a dead bridge fails — the IOException
    /// <c>SessionBridge.SendRequestAsync</c> throws once the transport has closed under it.
    /// </summary>
    private sealed class DeadBridge : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => throw new IOException("Session bridge disconnected (stub)");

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
