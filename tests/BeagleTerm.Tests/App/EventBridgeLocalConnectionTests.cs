using System.Reflection;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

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

    /// <summary>
    /// The local key's <c>connection:stateChanged</c> states so far, once <paramref name="until"/>
    /// has been seen (or the bound has passed — the caller's assertion then reports what did arrive).
    /// </summary>
    private static async Task<List<string?>> LocalStatesAsync(RecordingTransport transport, string until)
    {
        List<string?> Read() => transport.PayloadsOfType("connection:stateChanged")
            .Where(p => p.GetProperty("connectionKey").GetString() == "local")
            .Select(p => p.GetProperty("state").GetString())
            .ToList();

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (DateTime.UtcNow < deadline && !Read().Contains(until))
            await Task.Delay(20);
        return Read();
    }

    [Fact]
    public void AHostOnAnEarlyBuild_IsSentToTheWindow_WithTheBuildAndTheEnd()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var transport = new RecordingTransport();
        using var bridge = new EventBridge(new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        var (manager, field) = container.BridgeManagers
            .Select(m => (Manager: m, Field: EventField(m.GetType()))).First(x => x.Field is not null);
        var until = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        ((EventHandler<EarlyBuildAttachedEventArgs>)field!.GetValue(manager)!)
            .Invoke(manager, new EarlyBuildAttachedEventArgs("me@box:22", new BeagleTerm.Utilities.EarlyBuildMark("a1b2", until)));

        var payload = Assert.Single(transport.PayloadsOfType("connection:earlyBuildAttached"));
        Assert.Equal("me@box:22", payload.GetProperty("connectionKey").GetString());
        Assert.Equal("a1b2", payload.GetProperty("build").GetString());
        Assert.Equal(1_800_000_000_000, payload.GetProperty("until").GetInt64()); // milliseconds, as the page counts

        static FieldInfo? EventField(Type? type) => type is null ? null
            : type.GetField(nameof(ISessionBridgeManager.EarlyBuildAttached), BindingFlags.Instance | BindingFlags.NonPublic) ?? EventField(type.BaseType);
    }

    [Fact]
    public async Task LocalBridgeDeath_EmitsConnectionStateChanged_ForTheLocalKey()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        // The real manager, driven to the real verdict: the daemon is gone and every attempt to
        // get it back fails. The translation to a connection state is the manager's own now, so
        // it is exercised through the manager rather than by raising its events from outside.
        var manager = container.LocalBridgeManager;
        var first = new NullBridge();
        var built = 0;
        manager.BackoffMs = [1, 1, 1];
        manager.BridgeFactory = _ => Interlocked.Increment(ref built) == 1
            ? Task.FromResult<ISessionBridge?>(first)
            : throw new IOException("daemon died");

        try
        {
            Assert.True(await manager.TryInitializeAsync());
            first.RaiseDisconnected();

            Assert.Contains("failed", await LocalStatesAsync(transport, until: "failed"));

            var payload = transport.PayloadsOfType("connection:stateChanged")
                .Last(p => p.GetProperty("state").GetString() == "failed");
            Assert.Equal("local", payload.GetProperty("connectionKey").GetString());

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
    public async Task LocalBridgeDrop_EmitsALossState_ForTheLocalKey()
    {
        // The local reconnect tracker in the frontend only rebinds when a key is marked LOST
        // before the `connected` that follows (`createReconnectTracker`). EventBridge emitted
        // `connected` for local reconnects but nothing at the drop, so `observe('local','connected')`
        // was the key's first-ever connected and `rebindAfterReconnect('local')` never ran: after
        // the daemon respawned, processes kept dead session-manager ids until a typed command
        // recovered them through the session-manager-gone retry.
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        var manager = container.LocalBridgeManager;
        var first = new NullBridge();
        var built = 0;
        // A long backoff keeps the reconnect loop out of the window under test: the drop's own
        // state change is what must land, and it must land before any reconnect's `connected`.
        manager.BackoffMs = [60_000, 60_000, 60_000];
        manager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(
            Interlocked.Increment(ref built) == 1 ? first : new NullBridge());

        try
        {
            Assert.True(await manager.TryInitializeAsync());

            first.RaiseDisconnected();

            var localStates = transport.PayloadsOfType("connection:stateChanged")
                .Where(p => p.GetProperty("connectionKey").GetString() == "local")
                .Select(p => p.GetProperty("state").GetString())
                .ToList();

            var state = Assert.Single(localStates);
            Assert.Contains(state, new[] { "reconnecting", "disconnected" });
        }
        finally
        {
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task LocalBridgeReconnect_EmitsConnected_ForTheLocalKey()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();

        var manager = container.LocalBridgeManager;
        var first = new NullBridge();
        var built = 0;
        manager.BackoffMs = [1, 1, 1];
        manager.BridgeFactory = _ => Task.FromResult<ISessionBridge?>(
            Interlocked.Increment(ref built) == 1 ? first : new NullBridge());

        try
        {
            Assert.True(await manager.TryInitializeAsync());
            first.RaiseDisconnected();

            // Lost, THEN connected: the order the frontend's reconnect tracker needs to tell a
            // reconnect from a first connect.
            var states = await LocalStatesAsync(transport, until: "connected");
            Assert.Equal(new[] { "reconnecting", "connected" }, states);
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
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        var transport = new RecordingTransport();
        var bridge = new EventBridge(
            new MessageSender(transport, new JsonSerializerOptions()), container);
        bridge.WireAll();
        bridge.Dispose();

        // No subscribers left: raising the event must find nothing to invoke.
        var field = typeof(LocalSessionBridgeManager).GetField(
            "ConnectionStateChanged", BindingFlags.Instance | BindingFlags.NonPublic);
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

        public void RaiseDisconnected(string reason = "socket closed")
            => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs(reason));

        public void Touch()
        {
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("noop", null));
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }
    }
}
