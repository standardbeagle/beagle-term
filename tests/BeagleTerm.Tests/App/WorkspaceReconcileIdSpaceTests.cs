using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The workspace reconcile asks the host's <c>session.list</c> about every session registered
/// against the connection. An attached PTY is registered under the GUI's own PTY id, which no
/// daemon list can name — so it was asked about in the wrong id-space: unverified when the
/// recording daemon was unknown, and LOST (a proven exit) when it was the same daemon, though the
/// daemon was listing it running the whole time under the id it was attached from.
/// </summary>
public sealed class WorkspaceReconcileIdSpaceTests
{
    private static readonly WorkspaceTransportConfig Host = new() { Hostname = "devbox", Username = "dev", Port = 22 };

    private const string SessionList =
        """
        { "daemonInstanceId": "d1", "sessions": [
            { "sessionId": "remote-pty-1", "type": "pty", "running": true },
            { "sessionId": "remote-pty-2", "type": "pty", "running": false, "exitCode": 4 },
            { "sessionId": "sm-ps", "type": "ps", "running": true } ] }
        """;

    [Fact]
    public async Task AttachedPty_IsReconciledUnderTheIdTheDaemonListsIt_ReportedUnderTheLocalId()
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var managers = new StubBridgeManager();
        var registry = new SessionTransportRegistry();
        using var sessions = new SessionManager();
        using var contexts = new SessionContextManager(sessions, managers, managers);
        using var handler = new WorkspaceMessageHandler(sender, null!, contexts,
            new TransportResolver(managers, managers),
            new ConcurrentDictionary<string, int?>(), new ConcurrentDictionary<string, long>(),
            new ConcurrentDictionary<string, byte>(), registry);

        var key = BridgeSessionContext.ComputeConnectionKey(Host);
        contexts.RegisterBridgeSession("sm-ps", Host);
        contexts.RegisterBridgeSession("local-pty-1", Host, daemonListedId: "remote-pty-1");
        contexts.RegisterBridgeSession("local-pty-2", Host, daemonListedId: "remote-pty-2");
        registry.Daemons.Note(key, "d1"); // the same daemon answers: an unlisted id would be an exit

        await handler.ReconcileSessionsAsync(key, new ListBridge(SessionList)).WaitAsync(TimeSpan.FromSeconds(10));

        var reconciled = Assert.Single(transport.Payloads("session:reconciled"));
        var alive = reconciled.GetProperty("alive").EnumerateArray()
            .Select(a => a.GetProperty("sessionId").GetString()).ToHashSet();
        Assert.Equal(new HashSet<string?> { "sm-ps", "local-pty-1" }, alive);
        Assert.Empty(reconciled.GetProperty("lost").EnumerateArray());
        Assert.Empty(reconciled.GetProperty("unverified").EnumerateArray());

        // The exit is reported under the id the FRONTEND knows the terminal by.
        var exited = Assert.Single(reconciled.GetProperty("exited").EnumerateArray());
        Assert.Equal("local-pty-2", exited.GetProperty("sessionId").GetString());
        Assert.Equal(4, exited.GetProperty("exitCode").GetInt32());
        var ptyExited = Assert.Single(transport.Payloads("pty:exited"));
        Assert.Equal("local-pty-2", ptyExited.GetProperty("sessionId").GetString());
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

    private sealed class ListBridge(string json) : ISessionBridge
    {
        public string Host => "devbox";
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
