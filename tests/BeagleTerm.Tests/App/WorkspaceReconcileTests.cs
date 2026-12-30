using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The workspace reconcile asks the host's <c>session.list</c> about every session registered
/// against the connection, and says of each what the answer proves: running, exited, or lost.
/// </summary>
public sealed class WorkspaceReconcileTests
{
    private static readonly WorkspaceTransportConfig Host = new() { Hostname = "devbox", Username = "dev", Port = 22 };

    private const string SessionList =
        """
        { "daemonInstanceId": "d1", "sessions": [
            { "sessionId": "sm-ended", "type": "ps", "running": false, "exitCode": 4 },
            { "sessionId": "sm-ps", "type": "ps", "running": true } ] }
        """;

    [Fact]
    public async Task EachSession_IsReportedAsTheHostListsIt()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var managers = new StubBridgeManager();
        var registry = new SessionTransportRegistry();
        using var sessions = new SessionManager();
        using var contexts = new SessionContextManager(managers, managers);
        using var handler = new WorkspaceMessageHandler(sender, contexts,
            new TransportResolver(managers, managers), registry: registry);

        var key = BridgeSessionContext.ComputeConnectionKey(Host);
        contexts.RegisterBridgeSession("sm-ps", Host);
        contexts.RegisterBridgeSession("sm-ended", Host);
        contexts.RegisterBridgeSession("sm-unlisted", Host);
        registry.Daemons.Note(key, "d1"); // the same daemon answers: an unlisted id would be an exit

        await handler.ReconcileSessionsAsync(key, new ListBridge(SessionList)).WaitAsync(TestTimeouts.Hang);

        var reconciled = Assert.Single(transport.Payloads("session:reconciled"));
        var alive = Assert.Single(reconciled.GetProperty("alive").EnumerateArray());
        Assert.Equal("sm-ps", alive.GetProperty("sessionId").GetString());
        Assert.Equal("sm-unlisted", Assert.Single(reconciled.GetProperty("lost").EnumerateArray()).GetString());
        Assert.Empty(reconciled.GetProperty("unverified").EnumerateArray());

        var exited = Assert.Single(reconciled.GetProperty("exited").EnumerateArray());
        Assert.Equal("sm-ended", exited.GetProperty("sessionId").GetString());
        Assert.Equal(4, exited.GetProperty("exitCode").GetInt32());
    }

    /// <summary>
    /// A live upgrade: the reconnect lands on the successor daemon, and the reconnect's other handler
    /// (EventBridge's health probe) records the successor's id in the daemon ledger while the reconcile's
    /// <c>session.list</c> is in flight. The successor has not finished rebuilding the PowerShell manager
    /// it was handed, so its list does not name it yet. The reconcile read the "recorded" daemon AFTER
    /// the list returned — the successor's id — took the successor for the daemon that owned the manager,
    /// and reported the manager as a proven exit: a "Session lost" toast for a tab whose terminal was
    /// adopted and running. A different daemon answering is a restart casualty, never an exit.
    /// </summary>
    [Fact]
    public async Task SuccessorRecordedWhileTheListIsInFlight_UnlistedManagerIsNotLost()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var managers = new StubBridgeManager();
        var registry = new SessionTransportRegistry();
        using var sessions = new SessionManager();
        using var contexts = new SessionContextManager(managers, managers);
        using var handler = new WorkspaceMessageHandler(sender, contexts,
            new TransportResolver(managers, managers), registry: registry);

        var key = BridgeSessionContext.ComputeConnectionKey(Host);
        contexts.RegisterBridgeSession("sm-ps", Host);
        registry.Daemons.Note(key, "d1"); // the daemon the tab's manager ran under

        const string successorList =
            """
            { "daemonInstanceId": "d2", "predecessorInstanceIds": ["d1"], "sessions": [] }
            """;
        var bridge = new ListBridge(successorList, onRequest: () => registry.Daemons.Note(key, "d2"));

        await handler.ReconcileSessionsAsync(key, bridge).WaitAsync(TestTimeouts.Hang);

        var reconciled = Assert.Single(transport.Payloads("session:reconciled"));
        Assert.Empty(reconciled.GetProperty("lost").EnumerateArray());
        Assert.Empty(reconciled.GetProperty("exited").EnumerateArray());
        var restarted = Assert.Single(reconciled.GetProperty("restarted").EnumerateArray());
        Assert.Equal("sm-ps", restarted.GetString());
    }

    private sealed class StubBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromException<ISessionBridge>(new InvalidOperationException("not used"));
        public void RemoveBridge(TransportConfig config) { }
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class ListBridge(string json, Action? onRequest = null) : ISessionBridge
    {
        public string Host => "devbox";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            onRequest?.Invoke();
            return Task.FromResult(new JsonRpcResponse(1L, JsonDocument.Parse(json).RootElement.Clone(), null));
        }
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
#pragma warning disable CS0067
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) => _messages.Enqueue(message);
        public IEnumerable<JsonElement> Payloads(string type) => _messages
            .Select(m => JsonDocument.Parse(m).RootElement)
            .Where(m => m.GetProperty("type").GetString() == type)
            .Select(m => m.GetProperty("payload").Clone())
            .ToList();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
