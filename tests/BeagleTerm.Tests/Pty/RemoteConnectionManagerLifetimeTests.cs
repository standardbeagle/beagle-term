using System.Reflection;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// Connection LIFETIME rules that must hold for every transport, exercised against a fake
/// connection so neither SSH nor WSL machinery is needed to prove them.
///
/// <para>Both were SSH-only for a while and WSL silently inherited the unsafe default: a dropped
/// connection that is never disposed (its bridge is never torn down, so every in-flight request
/// hangs forever because <c>FailAllPending</c> only runs from a read loop that is still blocked on
/// a live pipe), and a reconnect attempt that leaks its half-built connection — plus its live
/// <c>Disconnected</c> subscription — once per attempt of a 30-attempt ramp.</para>
/// </summary>
[Collection(PtyTransportOverrideCollection.Name)]
public class RemoteConnectionManagerLifetimeTests
{
    private sealed record FakeConfig(string Key) : TransportConfig;

    private sealed class FakeConnection : RemoteConnectionBase
    {
        private readonly string _host;
        public FakeConnection(string host) => _host = host;

        public int DisposeCount;
        public bool Connected { get; set; } = true;

        public override string Host => _host;
        public override void Dispose() => Interlocked.Increment(ref DisposeCount);

        protected override bool IsConnected => Connected;
        protected override string NotConnectedMessage => "not connected";
        protected override int BridgeVerifyTimeoutMs => 1000;
        protected override void LogBridge(string message) { }
        protected override string WatchdogDeadReason => "watchdog";
        protected override string BridgeExitedImmediatelyMessage => "exited";
        protected override Exception BridgeVerifyFailure(string message) => new IOException(message);
        protected override bool OnDisconnecting(TransportDisconnectedEventArgs e)
        {
            Connected = false;
            return true;
        }
        protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct)
            => Task.FromResult<bool?>(null);

        /// <summary>
        /// Declares the drop the way the HEALTH WATCHDOG does — no EOF, no read-loop finally.
        /// This is the normal WSL death path (wsl.exe --attach does not EOF when the daemon
        /// inside dies), and the one where skipping Dispose costs every pending request.
        /// </summary>
        public void DeclareDeadByWatchdog()
            => OnBridgeDisconnected(this, new TransportDisconnectedEventArgs("watchdog"));
    }

    private sealed class FakeManager : RemoteConnectionManagerBase<FakeConnection, FakeConfig>
    {
        public override TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);
        protected override string LogPrefix => "FakeManager";
        protected override string ReconnectFailedMessage => "fake reconnect failed";
        protected override string BuildKey(FakeConfig config) => config.Key;

        public readonly List<FakeConnection> Built = new();

        protected override FakeConnection CreateConnection(string key, FakeConfig config)
        {
            var connection = new FakeConnection(key);
            connection.Disconnected += OnConnectionDisconnected;
            lock (Built) Built.Add(connection);
            return connection;
        }

        protected override Task BootstrapAsync(FakeConnection connection, CancellationToken ct,
            IProgress<ConnectionProgress>? progress) => Task.CompletedTask;

        protected override bool IsConnected(FakeConnection connection) => connection.Connected;
        protected override FakeConfig GetConfig(FakeConnection connection) => new(connection.Host);
        protected override void RaiseConnectionStateChanged(ConnectionStateChangedEventArgs e) { }

        /// <summary>Never succeeds, so a drop's reconnect loop just spins in the background.</summary>
        protected override Task<FakeConnection?> TryReconnectAttemptAsync(
            string key, FakeConfig config, int attempt, CancellationToken ct)
            => Task.FromResult<FakeConnection?>(null);

        /// <summary>Test seam onto the shared reconnect-attempt guard.</summary>
        public Task<FakeConnection?> RunGuardedAttemptAsync(
            string key, Func<FakeConnection, ConnectDeadline, Task<FakeConnection?>> attempt)
            => RunReconnectAttemptAsync(key, new FakeConfig(key),
                (connection, deadline, _) => attempt(connection, deadline), CancellationToken.None);

        public bool Holds(string key, FakeConnection connection)
            => Connections.TryGetValue(key, out var live) && ReferenceEquals(live, connection);

        public void Publish(string key, FakeConnection connection) => Connections[key] = connection;
    }

    private static int SubscriberCount(object owner, string eventName)
    {
        FieldInfo? field = null;
        for (var cur = owner.GetType(); cur is not null && field is null; cur = cur.BaseType)
            field = cur.GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(field);
        return (field!.GetValue(owner) as MulticastDelegate)?.GetInvocationList().Length ?? 0;
    }

    [Fact]
    public async Task DroppedConnection_IsDisposed_EvenWhenTheTransportOverridesNothing()
    {
        // The regression: OnConnectionDropped defaulted to a no-op and only SSH overrode it, so a
        // dropped WSL connection was evicted and then leaked — CleanupProcess never ran (one
        // wsl.exe per drop) and TeardownBridge never ran, so SessionBridge.CancelAllPending never
        // ran and every in-flight request with a long-lived token hung forever.
        using var manager = new FakeManager();
        var connection = await manager.GetOrCreateAsync(new FakeConfig("distro"));

        connection.DeclareDeadByWatchdog();

        Assert.Equal(1, Volatile.Read(ref connection.DisposeCount));
        Assert.False(manager.Holds("distro", connection));
    }

    [Fact]
    public async Task ReconnectAttempt_ThatFails_DisposesAndUnsubscribesItsConnection()
    {
        // A distro/host that stays down burns the whole retry ramp; without this guard each
        // attempt left a half-built connection alive with a live Disconnected subscription.
        using var manager = new FakeManager();

        await Assert.ThrowsAsync<IOException>(() =>
            manager.RunGuardedAttemptAsync("distro",
                (_, _) => throw new IOException("bootstrap failed")));

        var built = Assert.Single(manager.Built);
        Assert.Equal(1, Volatile.Read(ref built.DisposeCount));
        Assert.Equal(0, SubscriberCount(built, "Disconnected"));
        Assert.False(manager.Holds("distro", built));
    }

    [Fact]
    public async Task ReconnectAttempt_RunsUnderTheManagersConnectBudget()
    {
        // Without a deadline the attempt was bounded only by the sum of its stage budgets (~3.5
        // min on WSL) while holding the per-key connect lock, with no Failed(Timeout) to show.
        using var manager = new FakeManager { ConnectTimeout = TimeSpan.FromSeconds(7) };

        TimeSpan? budget = null;
        var result = await manager.RunGuardedAttemptAsync("distro", (connection, deadline) =>
        {
            budget = deadline.Budget;
            manager.Publish("distro", connection);
            return Task.FromResult<FakeConnection?>(connection);
        });

        Assert.Equal(TimeSpan.FromSeconds(7), budget);
        Assert.NotNull(result);
        Assert.Equal(0, Volatile.Read(ref result!.DisposeCount)); // published: kept, not released
        Assert.Equal(1, SubscriberCount(result, "Disconnected"));
    }

    [Fact]
    public async Task ReconnectAttempt_ThatLosesTheRace_ReleasesItsOwnConnection()
    {
        // Publishing under the connect lock can find a connection another caller established
        // first. The loser must be released, not merely dropped on the floor.
        using var manager = new FakeManager();
        var winner = new FakeConnection("distro");

        var result = await manager.RunGuardedAttemptAsync("distro",
            (_, _) => Task.FromResult<FakeConnection?>(winner));

        Assert.Same(winner, result);
        var loser = Assert.Single(manager.Built);
        Assert.Equal(1, Volatile.Read(ref loser.DisposeCount));
        Assert.Equal(0, SubscriberCount(loser, "Disconnected"));
    }
}
