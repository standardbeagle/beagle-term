using System.Reflection;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The local daemon dying must reach the user.
///
/// <para><c>LocalSessionBridgeManager</c> raised <c>BridgeReconnectFailed("local", …)</c> and
/// nothing subscribed — EventBridge wired only the SSH and WSL managers. So when the local
/// SessionServer was killed (OOM, <c>tman stop-daemon</c>, a crash) the user's terminals simply
/// stopped producing output: no <c>connection:stateChanged</c>, no toast, no tombstone, no state
/// ring, every indicator still reporting the last known state — while the next RPC silently
/// spawned a FRESH daemon, so the app looked healthy with every previous local session gone.</para>
/// </summary>
public class EventBridgeLocalConnectionTests
{
    private sealed class RecordingTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public List<JsonDocument> Sent { get; } = new();

        public void Send(string message)
        {
            lock (Sent) Sent.Add(JsonDocument.Parse(message));
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public IReadOnlyList<JsonElement> PayloadsOfType(string type)
        {
            lock (Sent)
            {
                return Sent
                    .Where(d => d.RootElement.GetProperty("type").GetString() == type)
                    .Select(d => d.RootElement.GetProperty("payload"))
                    .ToList();
            }
        }
    }

    /// <summary>Raises an event the owner alone can normally fire.</summary>
    private static void RaiseEvent(object owner, string eventName, params object?[] args)
    {
        FieldInfo? field = null;
        for (var cur = owner.GetType(); cur is not null && field is null; cur = cur.BaseType)
            field = cur.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(field);
        var handler = field!.GetValue(owner) as MulticastDelegate;
        Assert.NotNull(handler);
        handler!.DynamicInvoke(args);
    }

    [Fact]
    public void LocalBridgeDeath_EmitsConnectionStateChanged_ForTheLocalKey()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        try
        {
            RaiseEvent(container.LocalBridgeManager, "BridgeReconnectFailed",
                container.LocalBridgeManager,
                new SessionBridgeReconnectFailedEventArgs("local", new IOException("daemon died")));

            var payload = Assert.Single(transport.PayloadsOfType("connection:stateChanged"));
            Assert.Equal("local", payload.GetProperty("connectionKey").GetString());
            Assert.Equal("failed", payload.GetProperty("state").GetString());

            // Allowlisted text only — the raw exception stays in the log, as for SSH/WSL.
            var error = payload.GetProperty("error").GetString();
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.DoesNotContain("daemon died", error!);
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public void LocalBridgeReconnect_EmitsConnected_ForTheLocalKey()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        try
        {
            RaiseEvent(container.LocalBridgeManager, "BridgeReconnected",
                container.LocalBridgeManager,
                new SessionBridgeReconnectedEventArgs("local", new NullBridge()));

            var payload = Assert.Single(transport.PayloadsOfType("connection:stateChanged"));
            Assert.Equal("local", payload.GetProperty("connectionKey").GetString());
            Assert.Equal("connected", payload.GetProperty("state").GetString());
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public void Dispose_ReleasesTheLocalBridgeSubscriptions()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();
        bridge.Dispose();

        // No subscribers left: raising the event must find nothing to invoke.
        var field = typeof(LocalSessionBridgeManager).GetField(
            "BridgeReconnectFailed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.Null(field!.GetValue(container.LocalBridgeManager));
    }

    private sealed class NullBridge : ISessionBridge
    {
        public string Host => "local";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<BeagleTerm.Terminal.JsonRpcResponse> SendRequestAsync(
            string method, object? @params = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task SendNotificationAsync(string method, object? @params = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public void Dispose() { }

        public void Touch()
        {
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("noop", null));
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }
    }
}
