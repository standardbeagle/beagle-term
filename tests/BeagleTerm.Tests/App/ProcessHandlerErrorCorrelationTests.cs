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
/// Every <c>process:error</c> that answers a request echoes that request's <c>correlationId</c>.
///
/// <para>
/// <c>process:error</c> is a broadcast: every inline terminal and every /claude chat hears every
/// one. Spawn stamped its failures; kill, background, foreground and attach did not, so a failure
/// to reach the host, a dead bridge and a daemon refusal were all indistinguishable from any other
/// process's failure and a caller that minted an id waited out its silence deadline.
/// </para>
///
/// <para>
/// The serializer here writes nulls (production drops them), which is what makes "absent, not
/// null" assertable: a null id on the wire matches a caller that minted none.
/// </para>
/// </summary>
public sealed class ProcessHandlerErrorCorrelationTests
{
    private static async Task<JsonElement> SingleProcessError(
        ISessionBridgeManager manager, string type, string payloadJson)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var handler = new ProcessHandler(sender, manager, new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes[type](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        Assert.Equal("process:error", doc.RootElement.GetProperty("type").GetString());
        return doc.RootElement.GetProperty("payload").Clone();
    }

    // -- The host cannot be reached at all -------------------------------------

    [Theory]
    [InlineData("process:kill")]
    [InlineData("process:background")]
    [InlineData("process:foreground")]
    public async Task UnreachableBridge_StateChange_EchoesTheCorrelationId_WithoutNamingTheProcess(string type)
    {
        var payload = await SingleProcessError(new UnreachableBridgeManager(), type,
            """{ "processId": "p1", "correlationId": "corr-1" }""");

        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
        // A chat reads a process:error naming its attach target as "the reattach failed"; a kill
        // that never reached the daemon says nothing about that process.
        Assert.False(payload.TryGetProperty("processId", out _));
        // Allowlisted text, never the exception's own message.
        Assert.DoesNotContain("10.0.0.7", payload.GetProperty("error").GetString());
    }

    /// <summary>The reattaching chat matches on the process id, and budgets silence on the correlation id.</summary>
    [Fact]
    public async Task UnreachableBridge_Attach_EchoesTheCorrelationIdAndNamesTheProcess()
    {
        var payload = await SingleProcessError(new UnreachableBridgeManager(), "process:attach",
            """{ "processId": "p1", "correlationId": "corr-2" }""");

        Assert.Equal("corr-2", payload.GetProperty("correlationId").GetString());
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
        // Could not verify is not "gone": no code, so the frontend keeps the desktop linkage.
        Assert.False(payload.TryGetProperty("code", out _));
        Assert.DoesNotContain("10.0.0.7", payload.GetProperty("error").GetString());
    }

    /// <summary>A request that minted no id gets no id back — not a null one.</summary>
    [Theory]
    [InlineData("process:kill")]
    [InlineData("process:attach")]
    public async Task UnreachableBridge_NoCorrelationIdInTheRequest_NoneInTheReply(string type)
    {
        var payload = await SingleProcessError(new UnreachableBridgeManager(), type, """{ "processId": "p1" }""");

        Assert.False(payload.TryGetProperty("correlationId", out _));
    }

    // -- The bridge dies under the request ---------------------------------------

    [Theory]
    [InlineData("process:kill", "process.kill")]
    [InlineData("process:background", "process.background")]
    [InlineData("process:foreground", "process.foreground")]
    public async Task DeadBridge_StateChange_EchoesTheCorrelationId(string type, string rpcMethod)
    {
        var payload = await SingleProcessError(new StubBridgeManager(new ThrowingBridge()), type,
            """{ "processId": "p1", "correlationId": "corr-3" }""");

        Assert.Equal("corr-3", payload.GetProperty("correlationId").GetString());
        Assert.False(payload.TryGetProperty("processId", out _));
        Assert.StartsWith($"The session server did not answer {rpcMethod}", payload.GetProperty("error").GetString());
    }

    // -- The daemon answers with an error ----------------------------------------

    [Theory]
    [InlineData("process:kill")]
    [InlineData("process:background")]
    [InlineData("process:foreground")]
    [InlineData("process:attach")]
    public async Task DaemonRefusal_EchoesTheCorrelationIdAndNamesTheProcess(string type)
    {
        var payload = await SingleProcessError(new StubBridgeManager(new RefusingBridge()), type,
            """{ "processId": "p1", "correlationId": "corr-4" }""");

        Assert.Equal("corr-4", payload.GetProperty("correlationId").GetString());
        Assert.Equal("p1", payload.GetProperty("processId").GetString());
    }

    [Fact]
    public async Task MissingProcessId_EchoesTheCorrelationId()
    {
        var payload = await SingleProcessError(new StubBridgeManager(new RefusingBridge()), "process:kill",
            """{ "correlationId": "corr-5" }""");

        Assert.Equal("corr-5", payload.GetProperty("correlationId").GetString());
        Assert.Contains("Missing required", payload.GetProperty("error").GetString());
    }

    // -- Stubs ----------------------------------------------------------------

    /// <summary>A host that will not connect: the bridge is never handed out.</summary>
    private sealed class UnreachableBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromException<ISessionBridge>(new IOException("connect to 10.0.0.7 refused (stub)"));

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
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

    private abstract class BridgeBase : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public abstract Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default);

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    /// <summary>Fails as a bridge whose transport closed under it fails: by throwing.</summary>
    private sealed class ThrowingBridge : BridgeBase
    {
        public override Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => throw new IOException("Session bridge disconnected (stub)");
    }

    /// <summary>A live daemon that answers every request with an error reply.</summary>
    private sealed class RefusingBridge : BridgeBase
    {
        public override Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
            => Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "refused")));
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
