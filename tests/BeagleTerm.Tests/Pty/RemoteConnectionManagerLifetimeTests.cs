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

        /// <summary>
        /// Models the window the manager must not hand out: the bridge's read loop has ended (its
        /// fail-fast flag set) while <see cref="Connected"/> has not yet been transitioned to
        /// false. Set directly because that ordering cannot be paused from outside a real bridge.
        /// </summary>
        public bool BridgeClosed { get; set; }

        public override string Host => _host;
        public override void Dispose() => Interlocked.Increment(ref DisposeCount);

        protected override bool IsConnected => Connected;
        internal override bool IsBridgeClosed => BridgeClosed;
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

        /// <summary>Initial-connect bootstrap; succeeds by default.</summary>
        public Func<FakeConnection, Task>? Bootstrap { get; set; }

        protected override Task BootstrapAsync(FakeConnection connection, CancellationToken ct,
            IProgress<ConnectionProgress>? progress) => Bootstrap?.Invoke(connection) ?? Task.CompletedTask;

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
    public async Task InitialConnect_ThatFails_DisposesAndUnsubscribesItsConnection()
    {
        // The initial path had no equivalent of RunReconnectAttemptAsync's guard: a failed
        // bootstrap left the connection it built undisposed and still subscribed to Disconnected.
        using var manager = new FakeManager
        {
            Bootstrap = _ => Task.FromException(new IOException("bootstrap failed"))
        };

        await Assert.ThrowsAnyAsync<Exception>(() => manager.GetOrCreateAsync(new FakeConfig("distro")));

        var built = Assert.Single(manager.Built);
        Assert.Equal(1, Volatile.Read(ref built.DisposeCount));
        Assert.Equal(0, SubscriberCount(built, "Disconnected"));
        Assert.False(manager.Holds("distro", built));
    }

    [Fact]
    public async Task IsAwaitingUser_IsTrueExactlyWhileTheBootstrapHasItsDeadlineSuspended()
    {
        // A suspended connect deadline is how a connection says "a person is being asked"; the
        // workspace handlers read it so their own silence deadline stops counting too.
        var config = new FakeConfig("distro");
        var observedWhileAsking = false;
        var observedBeforeAsking = true;
        FakeManager? manager = null;
        manager = new FakeManager
        {
            Bootstrap = connection =>
            {
                observedBeforeAsking = manager!.IsAwaitingUser(config);
                using (connection.ConnectDeadline!.Suspend())
                    observedWhileAsking = manager.IsAwaitingUser(config);
                return Task.CompletedTask;
            }
        };
        using var _ = manager;

        await manager.GetOrCreateAsync(config);

        Assert.False(observedBeforeAsking);
        Assert.True(observedWhileAsking);
        Assert.False(manager.IsAwaitingUser(config)); // the connect is over
    }

    [Fact]
    public async Task InitialConnect_EvictingAStaleConnection_UnsubscribesAndDisposesIt()
    {
        using var manager = new FakeManager();
        var stale = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        stale.Connected = false; // registered but no longer usable

        var fresh = await manager.GetOrCreateAsync(new FakeConfig("distro"));

        Assert.NotSame(stale, fresh);
        Assert.Equal(1, Volatile.Read(ref stale.DisposeCount));
        Assert.Equal(0, SubscriberCount(stale, "Disconnected"));
        Assert.True(manager.Holds("distro", fresh));
        Assert.Equal(0, Volatile.Read(ref fresh.DisposeCount));
        Assert.Equal(1, SubscriberCount(fresh, "Disconnected"));
    }

    [Fact]
    public async Task GetOrCreate_DoesNotHandOutAConnectionWhoseBridgeHasAlreadyClosed()
    {
        // The flake: a WSL sibling test's teardown kills the shared daemon. The kill's EOF reaches
        // the shared manager's bridge, whose read loop sets its fail-fast flag BEFORE the connection
        // transitions out of Connected. GetOrCreateAsync's old state-only check passed in that
        // window, the closed bridge was handed to the next test, and its first request threw
        // "Session bridge disconnected (WSL)" instead of a fresh connection being built.
        using var manager = new FakeManager();
        var stale = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        stale.BridgeClosed = true; // Connected is still true: the read loop closed first

        var fresh = await manager.GetOrCreateAsync(new FakeConfig("distro"));

        Assert.NotSame(stale, fresh);
        Assert.Equal(1, Volatile.Read(ref stale.DisposeCount));
        Assert.Equal(0, SubscriberCount(stale, "Disconnected"));
        Assert.False(manager.Holds("distro", stale));
        Assert.True(manager.Holds("distro", fresh));
        Assert.Equal(0, Volatile.Read(ref fresh.DisposeCount));
    }

    [Fact]
    public async Task TryGetConnectedBridge_RefusesAConnectionWhoseBridgeHasAlreadyClosed()
    {
        // The same window on the non-bootstrapping accessor: a caller that asks only for an
        // existing bridge must not be handed a closed one. Null sends it to GetOrCreateAsync.
        using var manager = new FakeManager();
        var stale = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        stale.BridgeClosed = true;

        Assert.Null(manager.TryGetConnectedBridge(new FakeConfig("distro")));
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
