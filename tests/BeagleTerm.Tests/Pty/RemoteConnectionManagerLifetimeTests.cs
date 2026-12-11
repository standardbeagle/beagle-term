using System.Reflection;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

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
    private sealed record FakeConfig(string Key) : TransportConfig
    {
        public override string Kind => "fake";
        public override string? ConnectionKey => Key;
        public override string HostLabel => Key;
    }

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

        /// <summary>Every connection state the shared loop raised, in order.</summary>
        public readonly List<ConnectionStateKind> States = new();

        // Recorded through the public event, the way every real subscriber hears it. The backoff
        // runs 100x fast: these tests are about what the loop raises and in which order, and
        // the real schedule (1s, then 2s, ...) was most of their time.
        public FakeManager()
        {
            BackoffTime = new BeagleTerm.Tests.Helpers.CompressedTimeProvider(100);
            ConnectionStateChanged += (_, e) => { lock (States) States.Add(e.State); };
        }

        public bool Raised(ConnectionStateKind state)
        {
            lock (States) return States.Contains(state);
        }

        /// <summary>How often the transport-extra failure hook (SSH's ReconnectFailed) ran.</summary>
        public int TransportFailureExtras;

        protected override void OnReconnectFailed(string key, Exception lastException)
            => Interlocked.Increment(ref TransportFailureExtras);

        /// <summary>Runs the shared attempt (bootstrap + publish) instead of the scripted one.</summary>
        public bool UseSharedReconnectAttempt { get; set; }

        /// <summary>What a scripted attempt returns, by attempt number; null keeps retrying.</summary>
        public Func<int, FakeConnection?>? ReconnectAttempt { get; set; }

        /// <summary>
        /// Never succeeds unless scripted, so a drop's reconnect loop just spins in the background.
        /// </summary>
        protected override Task<FakeConnection?> TryReconnectAttemptAsync(
            string key, FakeConfig config, int attempt, CancellationToken ct)
            => UseSharedReconnectAttempt
                ? base.TryReconnectAttemptAsync(key, config, attempt, ct)
                : Task.FromResult(ReconnectAttempt?.Invoke(attempt));

        /// <summary>Test seam onto the shared reconnect-attempt guard.</summary>
        public Task<FakeConnection?> RunGuardedAttemptAsync(
            string key, Func<FakeConnection, ConnectDeadline, Task<FakeConnection?>> attempt)
            => RunReconnectAttemptAsync(key, new FakeConfig(key),
                (connection, deadline, _) => attempt(connection, deadline), CancellationToken.None);

        /// <summary>Forces <see cref="IsReconnectSuperseded"/>; null leaves the base's verdict.</summary>
        public bool? Superseded { get; set; }

        protected override bool IsReconnectSuperseded(string key, CancellationTokenSource cts)
            => Superseded ?? base.IsReconnectSuperseded(key, cts);

        /// <summary>Forces <see cref="IsReconnectAbandoned"/>; null leaves the base's verdict.</summary>
        public bool? Abandoned { get; set; }

        protected override bool IsReconnectAbandoned(string key, CancellationTokenSource cts)
            => Abandoned ?? base.IsReconnectAbandoned(key, cts);

        /// <summary>Test seam: a loop CTS exactly as StartReconnect builds one (linked to disposal).</summary>
        public CancellationTokenSource NewLoopCts(string key) => CreateReconnectCts(key);

        /// <summary>Test seam: the shared reconnect loop itself.</summary>
        public Task RunLoopAsync(string key, CancellationTokenSource cts)
            => ReconnectAsync(key, new FakeConfig(key), cts);

        /// <summary>Test seam: "Reconnect now" — a loop that replaces the running one.</summary>
        public bool Restart(string key) => StartReconnect(key, new FakeConfig(key), supersede: true);

        /// <summary>Test seam: a drop's reconnect — starts a loop unless a live one owns the key.</summary>
        public bool Start(string key) => StartReconnect(key, new FakeConfig(key));

        /// <summary>Signalled each time a reconnect loop has fully ended (its finally ran).</summary>
        public readonly SemaphoreSlim LoopsEnded = new(0);

        protected override void OnReconnectLoopEnded(string key, CancellationTokenSource cts)
        {
            base.OnReconnectLoopEnded(key, cts);
            LoopsEnded.Release();
        }

        /// <summary>Test seam: the reconnect loop currently published for the key, if any.</summary>
        public Task? LoopFor(string key) => ReconnectTasks.TryGetValue(key, out var loop) ? loop : null;

        public void ClearStates()
        {
            lock (States) States.Clear();
        }

        public ConnectionStateKind[] StatesSoFar()
        {
            lock (States) return States.ToArray();
        }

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
    public async Task ReconnectLoop_CancelledBecauseSuperseded_RaisesNoFailure()
    {
        // "Reconnect now" cancels the running loop and starts another. The cancelled one used to
        // fall through to the exhaustion block and raise BridgeReconnectFailed — which tombstoned
        // every terminal on the host while the replacement loop went on to reconnect it.
        using var manager = new FakeManager { Superseded = true };
        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        var cts = manager.NewLoopCts("host");
        var loop = manager.RunLoopAsync("host", cts);
        cts.Cancel();
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, Volatile.Read(ref failed));
    }

    [Fact]
    public async Task ReconnectLoop_CancelledWithNothingTakingOver_StillRaisesFailure()
    {
        // A user's cancel has no successor loop, so the failure is the only terminal event the
        // consumers waiting on this key (PTY transports, an owed session.close) will ever get.
        using var manager = new FakeManager();
        var failed = 0;
        Exception? cause = null;
        manager.BridgeReconnectFailed += (_, e) =>
        {
            cause = e.LastException;
            Interlocked.Increment(ref failed);
        };

        var cts = manager.NewLoopCts("host");
        var loop = manager.RunLoopAsync("host", cts);
        cts.Cancel();
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, Volatile.Read(ref failed));
        // A plain cancel IS reported as a failure, in full: state, transport extra, bridge event.
        Assert.IsNotType<ReconnectAbandonedException>(cause);
        Assert.True(manager.Raised(ConnectionStateKind.Failed));
        Assert.Equal(1, Volatile.Read(ref manager.TransportFailureExtras));
    }

    [Fact]
    public async Task ReconnectLoop_AbandonedByADeliberateDisconnect_ReleasesWaitersWithoutAFailure()
    {
        // The user disconnected the host while its loop was running. The loop used to exit through
        // the failure block, so "reconnect failed" was raised around a deliberate disconnect. The
        // waiters still need their one terminal event — but only that: no Failed state and no
        // transport extra, and the event says why so a consumer can release quietly.
        using var manager = new FakeManager { Abandoned = true };
        var released = 0;
        Exception? cause = null;
        manager.BridgeReconnectFailed += (_, e) =>
        {
            cause = e.LastException;
            Interlocked.Increment(ref released);
        };

        var cts = manager.NewLoopCts("host");
        var loop = manager.RunLoopAsync("host", cts);
        cts.Cancel();
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, Volatile.Read(ref released));
        Assert.IsType<ReconnectAbandonedException>(cause);
        Assert.False(manager.Raised(ConnectionStateKind.Failed));
        Assert.Equal(0, Volatile.Read(ref manager.TransportFailureExtras));
    }

    [Fact]
    public async Task ReconnectLoop_CutShortByDispose_RaisesNoFailure()
    {
        // Disposal outranks every other verdict: even a loop marked abandoned says nothing.
        var manager = new FakeManager { Abandoned = true };
        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        var loop = manager.RunLoopAsync("host", manager.NewLoopCts("host"));
        manager.Dispose();
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.False(manager.Raised(ConnectionStateKind.Failed));
    }

    // --- the loop registry: every published loop is cancellable, one loop per key ----------------

    [Fact]
    public async Task Disconnect_TheInstantADropStartedTheReconnectLoop_CancelsIt()
    {
        // StartReconnect published the loop's task synchronously but the loop registered its CTS
        // later, on a continuation. A Disconnect in that gap found nothing to cancel (and, owning
        // nothing, did not even say Disconnected) and the loop reconnected the host the user left.
        using var manager = new FakeManager { ReconnectAttempt = _ => new FakeConnection("distro") };
        var connection = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        var released = new List<Exception>();
        manager.BridgeReconnectFailed += (_, e) => { lock (released) released.Add(e.LastException); };
        manager.ClearStates();

        connection.DeclareDeadByWatchdog(); // evicts and starts the reconnect loop
        var loop = manager.LoopFor("distro");
        Assert.NotNull(loop);
        manager.Disconnect("distro");
        await loop!.WaitAsync(TestTimeouts.Hang);

        var states = manager.StatesSoFar();
        Assert.DoesNotContain(ConnectionStateKind.Connected, states);
        Assert.Equal(ConnectionStateKind.Disconnected, states[^1]);
        lock (released) Assert.IsType<ReconnectAbandonedException>(Assert.Single(released));
    }

    [Fact]
    public async Task Disconnect_HoldsTheKey_UntilTheUserReconnects()
    {
        // Disconnect stopped the connect and the loop and nothing else, so the next GetOrCreate —
        // a tab's rebind, an sm:connect already in flight at the click — connected the host the
        // user had just left, and with another window replacing its daemon it never stayed down.
        using var manager = new FakeManager();
        await manager.GetOrCreateAsync(new FakeConfig("distro"));

        manager.Disconnect("distro");

        Assert.True(manager.IsDetachedByUser("distro"));
        var refused = await Assert.ThrowsAsync<ConnectionFailedException>(
            () => manager.GetOrCreateAsync(new FakeConfig("distro")));
        Assert.Equal(ConnectionFailureReason.DetachedByUser, refused.Reason);
        Assert.Contains("reconnect it", refused.Message);
        Assert.Single(manager.Built); // nothing was even attempted

        manager.TriggerReconnect("distro"); // the user's Reconnect lifts it
        Assert.False(manager.IsDetachedByUser("distro"));
        await manager.GetOrCreateAsync(new FakeConfig("distro"));
        Assert.Equal(2, manager.Built.Count);
    }

    [Fact]
    public void Disconnect_OfAKeyThisManagerNeverServed_HoldsNothing()
    {
        // The resolver hands every key to every manager; a key this one never served is not its
        // to hold, or the WSL manager would refuse connects for SSH keys nobody gave it.
        using var manager = new FakeManager();

        manager.Disconnect("someone-else@host:22");

        Assert.False(manager.IsDetachedByUser("someone-else@host:22"));
    }

    [Fact]
    public async Task Restart_ReplacesADropStartedLoop_AndTheReplacementStaysCancellable()
    {
        // SSH's "Reconnect now" built its loop by hand and wrote the CTS slot by key: a drop-started
        // loop whose CTS registered late overwrote the replacement's, leaving two loops for the key
        // and one of them beyond CancelReconnect's reach.
        using var manager = new FakeManager();
        var connection = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        var failed = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref failed);

        connection.DeclareDeadByWatchdog();
        var first = manager.LoopFor("distro");
        Assert.True(manager.Restart("distro"));
        var second = manager.LoopFor("distro");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        await first!.WaitAsync(TestTimeouts.Hang); // superseded: ends, silently
        Assert.Equal(0, Volatile.Read(ref failed));

        manager.CancelReconnect("distro");
        await second!.WaitAsync(TestTimeouts.Hang);
        Assert.Equal(1, Volatile.Read(ref failed));
        Assert.Null(manager.LoopFor("distro"));
    }

    [Fact]
    public async Task Disconnect_AfterAnAttemptPublished_IsNotFollowedByConnected()
    {
        // The attempt's own checks run before and after the publish; a Disconnect landing after
        // them (cancel, then evict) was followed by the loop's Connected — the host reported as
        // connected again, after the Disconnected the user asked for.
        FakeManager? manager = null;
        manager = new FakeManager
        {
            ReconnectAttempt = _ =>
            {
                manager!.Disconnect("distro");
                return new FakeConnection("distro");
            }
        };
        using var _ = manager;
        var connection = await manager.GetOrCreateAsync(new FakeConfig("distro"));
        var released = new List<Exception>();
        manager.BridgeReconnectFailed += (_, e) => { lock (released) released.Add(e.LastException); };
        manager.ClearStates();

        connection.DeclareDeadByWatchdog();
        await manager.LoopFor("distro")!.WaitAsync(TestTimeouts.Hang);

        var states = manager.StatesSoFar();
        Assert.DoesNotContain(ConnectionStateKind.Connected, states);
        Assert.Equal(ConnectionStateKind.Disconnected, states[^1]);
        lock (released) Assert.IsType<ReconnectAbandonedException>(Assert.Single(released));
    }

    // --- a deliberate replacement (the doctor's restart / redeploy) ------------------------------

    [Fact]
    public async Task Replace_TellsWhatWasAttachedToTheOldConnection_AndAnnouncesTheNewOneAsAReconnect()
    {
        // The doctor removed the bridge and connected afresh: the removal raised nothing, and the
        // initial-connect path raises no BridgeReconnected, so every PTY pane kept a disposed
        // connection that nothing would ever re-attach.
        using var manager = new FakeManager();
        var config = new FakeConfig("distro");
        var old = await manager.GetOrCreateAsync(config);
        var told = 0;
        old.Disconnected += (_, _) => Interlocked.Increment(ref told); // a pane on the old bridge
        ISessionBridge? announced = null;
        manager.BridgeReconnected += (_, e) => announced = e.NewBridge;

        var fresh = await ((ISessionBridgeManager)manager).ReplaceBridgeAsync(config).WaitAsync(TestTimeouts.Hang);

        Assert.NotSame(old, fresh);
        Assert.Equal(1, Volatile.Read(ref told));
        Assert.Same(fresh, announced);
        Assert.Equal(1, Volatile.Read(ref old.DisposeCount));
        Assert.Equal(1, SubscriberCount(old, "Disconnected")); // the pane's; the manager's is gone
        Assert.True(manager.Holds("distro", (FakeConnection)fresh));
        // For the manager it was a replacement, not a drop: nothing started reconnecting.
        Assert.Null(manager.LoopFor("distro"));
    }

    [Fact]
    public async Task Replace_WhoseSuccessorFails_HandsTheKeyToTheReconnectLoop()
    {
        // The panes were told their connection went; they wait for a terminal answer, and the
        // reconnect loop is what gives one.
        using var manager = new FakeManager();
        var config = new FakeConfig("distro");
        await manager.GetOrCreateAsync(config);
        manager.Bootstrap = _ => Task.FromException(new IOException("daemon would not start"));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            ((ISessionBridgeManager)manager).ReplaceBridgeAsync(config).WaitAsync(TestTimeouts.Hang));

        Assert.NotNull(manager.LoopFor("distro"));
    }

    // --- publishing: a connection that dropped, or a connect that was cancelled -------------------

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(10);
        }
        return true;
    }

    [Fact]
    public async Task InitialConnect_ThatDroppedBeforeItWasPublished_IsNotHandedOut_AndIsReconnected()
    {
        // The bridge EOF'd between the bootstrap and the registry write. Its Disconnected found no
        // entry, disposed it, and started no reconnect; the dead connection was then published,
        // handed out, reported Connected — and nothing ever reconnected the host.
        using var manager = new FakeManager
        {
            Bootstrap = connection =>
            {
                connection.DeclareDeadByWatchdog();
                return Task.CompletedTask;
            }
        };

        await Assert.ThrowsAsync<IOException>(() => manager.GetOrCreateAsync(new FakeConfig("distro")));

        var built = Assert.Single(manager.Built);
        Assert.False(manager.Holds("distro", built));
        Assert.Equal(0, SubscriberCount(built, "Disconnected"));
        Assert.True(await EventuallyAsync(() => manager.Raised(ConnectionStateKind.Reconnecting)),
            "no reconnect was started for a connection that dropped as it was established");
    }

    [Fact]
    public async Task InitialConnect_CancelledAsItsBootstrapCompleted_PublishesNothing()
    {
        // workspace:cancel landing in the instant the bootstrap returned. There was no check
        // between the bootstrap and the publish, so the cancel was simply lost.
        FakeManager? manager = null;
        manager = new FakeManager
        {
            Bootstrap = _ =>
            {
                Assert.True(manager!.CancelConnect("distro"));
                return Task.CompletedTask;
            }
        };
        using var _ = manager;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.GetOrCreateAsync(new FakeConfig("distro")));

        var built = Assert.Single(manager.Built);
        Assert.False(manager.Holds("distro", built));
        Assert.True(manager.Raised(ConnectionStateKind.Failed)); // the Connected it had already said is answered
        Assert.Equal(0, SubscriberCount(built, "Disconnected"));
    }

    [Fact]
    public async Task Disconnect_DuringAnInitialConnect_CancelsIt_AndNothingIsPublished()
    {
        // A user's disconnect of a host whose connect was still running cancelled nothing: the
        // connect landed afterwards and the host came back Connected on its own.
        FakeManager? manager = null;
        var bootstrapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager = new FakeManager
        {
            Bootstrap = async _ =>
            {
                bootstrapStarted.TrySetResult();
                await release.Task.WaitAsync(TestTimeouts.Hang);
            }
        };
        using var _ = manager;

        var connect = manager.GetOrCreateAsync(new FakeConfig("distro"));
        await bootstrapStarted.Task.WaitAsync(TestTimeouts.Hang);
        manager.Disconnect("distro");
        release.TrySetResult(); // the bootstrap itself ignores the token: only the publish step can stop it

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(TestTimeouts.Hang));
        Assert.False(manager.Holds("distro", Assert.Single(manager.Built)));
    }

    [Fact]
    public async Task ReconnectAttempt_ThatDroppedAsItWasPublished_IsNotReportedAsReconnected()
    {
        using var manager = new FakeManager
        {
            UseSharedReconnectAttempt = true,
            Bootstrap = connection =>
            {
                connection.DeclareDeadByWatchdog();
                return Task.CompletedTask;
            }
        };

        var result = await manager.RunOneReconnectAttemptForTestAsync(
            "distro", new FakeConfig("distro"), CancellationToken.None).WaitAsync(TestTimeouts.Hang);

        Assert.Null(result); // the loop tries again rather than announcing a dead connection
        Assert.False(manager.Holds("distro", Assert.Single(manager.Built)));
    }

    [Fact]
    public async Task ReconnectLoop_ThatGetsBackADeadConnection_KeepsGoing_InsteadOfReportingConnected()
    {
        // A drop between the publish and the loop's success handlers found the loop live and
        // deferred to it; the loop then raised Connected for the dead connection and exited.
        using var manager = new FakeManager();
        var dead = new FakeConnection("host") { Connected = false };
        var live = new FakeConnection("host");
        manager.ReconnectAttempt = attempt => attempt == 1 ? dead : live;
        var reconnected = new List<ISessionBridge>();
        manager.BridgeReconnected += (_, e) => { lock (reconnected) reconnected.Add(e.NewBridge); };

        await manager.RunLoopAsync("host", manager.NewLoopCts("host")).WaitAsync(TestTimeouts.Hang);

        lock (reconnected) Assert.Same(live, Assert.Single(reconnected));
    }

    // --- anything that can run for minutes can be stopped by the person waiting on it ------------

    [Fact]
    public async Task CancelReconnect_StopsTheLoop_OnTheLeanTransportToo_ThroughTheInterface()
    {
        // The lean (WSL) default was a no-op: a dropped distro's loop ran its 30 attempts (~13
        // minutes) and nothing the user did could stop it. FakeManager overrides none of the
        // cancel hooks, so it IS the lean transport here.
        using var manager = new FakeManager();
        Exception? cause = null;
        manager.BridgeReconnectFailed += (_, e) => cause = e.LastException;
        var loop = manager.RunLoopAsync("distro", manager.NewLoopCts("distro"));

        ((ISessionBridgeManager)manager).CancelReconnect("distro");

        await loop.WaitAsync(TestTimeouts.Hang);
        // A user's "cancel reconnect" has no successor: the failure is reported in full.
        Assert.True(manager.Raised(ConnectionStateKind.Failed));
        Assert.NotNull(cause);
        Assert.IsNotType<ReconnectAbandonedException>(cause);
    }

    [Fact]
    public async Task Disconnect_StopsTheLoop_ReleasesItsWaitersQuietly_AndReportsDisconnected()
    {
        using var manager = new FakeManager();
        Exception? cause = null;
        manager.BridgeReconnectFailed += (_, e) => cause = e.LastException;
        var loop = manager.RunLoopAsync("distro", manager.NewLoopCts("distro"));

        ((ISessionBridgeManager)manager).Disconnect("distro");

        await loop.WaitAsync(TestTimeouts.Hang);
        Assert.IsType<ReconnectAbandonedException>(cause);
        Assert.False(manager.Raised(ConnectionStateKind.Failed));
        Assert.True(manager.Raised(ConnectionStateKind.Disconnected));
    }

    [Fact]
    public void Disconnect_OfAKeyThisManagerDoesNotOwn_SaysNothing()
    {
        // The resolver hands every key to every manager: a WSL manager must not report an SSH
        // host as disconnected.
        using var manager = new FakeManager();

        ((ISessionBridgeManager)manager).Disconnect("me@elsewhere:22");

        lock (manager.States) Assert.Empty(manager.States);
    }

    [Fact]
    public async Task CancelConnect_ReachesAConnectQueuedBehindAnother_WhileItWaits()
    {
        // A second connect to the same host waits on the per-key connect lock. CancelConnect only
        // reached the one bootstrapping, so the queued one waited it out and then started a fresh
        // bootstrap the user had just asked to stop.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new FakeManager
        {
            Bootstrap = async _ =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(TestTimeouts.Hang);
            }
        };

        var first = manager.GetOrCreateAsync(new FakeConfig("distro"));
        await started.Task.WaitAsync(TestTimeouts.Hang);
        var queued = manager.GetOrCreateAsync(new FakeConfig("distro"));

        Assert.True(manager.CancelConnect("distro"));

        // The queued one ends while the first is still holding the lock.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TestTimeouts.Hang));
        Assert.False(first.IsCompleted);

        release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TestTimeouts.Hang));
        Assert.Single(manager.Built); // the queued connect never built anything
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

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var cts = TestTimeouts.HangToken();
        while (!condition()) await Task.Delay(5, cts.Token);
    }

    [Fact]
    public async Task Connect_DuringAReconnectLoop_TakesTheLoopsConnection_InsteadOfBootstrappingBesideIt()
    {
        // Six sessions on one host each asked for a connection while its reconnect loop sat in
        // backoff; each took the free connect lock and bootstrapped the host itself. A caller now
        // joins the loop's next attempt — and wakes it, so it does not wait out the backoff.
        using var manager = new FakeManager();
        manager.BackoffTime = TimeProvider.System;   // a real 1s first backoff the joiner must cut short
        var boots = 0;
        manager.Bootstrap = _ => { Interlocked.Increment(ref boots); return Task.CompletedTask; };
        FakeConnection? published = null;
        manager.ReconnectAttempt = _ =>
        {
            published = new FakeConnection("host");
            manager.Publish("host", published);
            return published;
        };

        Assert.True(manager.Restart("host"));
        await UntilAsync(() => manager.Raised(ConnectionStateKind.Reconnecting));
        var loop = manager.LoopFor("host")!;   // the loop unpublishes itself when it ends

        var joined = await manager.GetOrCreateAsync(new FakeConfig("host")).WaitAsync(TestTimeouts.Hang);

        Assert.Same(published, joined);
        Assert.Equal(0, boots);
        await loop.WaitAsync(TestTimeouts.Hang);
        Assert.True(manager.Raised(ConnectionStateKind.Connected));
    }

    [Fact]
    public async Task Connect_DuringAReconnectLoop_GetsTheAttemptsFailure_AndTheLoopCarriesOn()
    {
        // A host that is down answers the joiner with the loop's own failure: a bootstrap of the
        // caller's would have failed the same way, and run the host's deploy beside the loop.
        using var manager = new FakeManager();
        var boots = 0;
        manager.Bootstrap = _ => { Interlocked.Increment(ref boots); return Task.CompletedTask; };
        manager.ReconnectAttempt = _ => null;

        Assert.True(manager.Restart("host"));
        await UntilAsync(() => manager.Raised(ConnectionStateKind.Reconnecting));

        var ex = await Assert.ThrowsAsync<IOException>(
            () => manager.GetOrCreateAsync(new FakeConfig("host")).WaitAsync(TestTimeouts.Hang));

        Assert.Contains("reconnecting", ex.Message);
        Assert.Equal(0, boots);
        Assert.False(manager.LoopFor("host")!.IsCompleted);
        manager.Disconnect("host");
    }

    [Fact]
    public async Task Connect_WithNoReconnectLoop_BootstrapsAsBefore()
    {
        using var manager = new FakeManager();
        var boots = 0;
        manager.Bootstrap = _ => { Interlocked.Increment(ref boots); return Task.CompletedTask; };

        await manager.GetOrCreateAsync(new FakeConfig("host")).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, boots);
    }

    /// <summary>
    /// Loop A succeeds and, while it raises its success events, a drop starts loop B; B succeeds
    /// in turn and is raising ITS success events when A's exit runs. A used to remove the
    /// finishing mark by key — B's — so a drop during B's handlers found B "live" and started
    /// nothing: the lost wakeup the mark exists to prevent.
    /// </summary>
    [Fact]
    public async Task AFinishingLoopsExit_LeavesItsSuccessorsFinishingMark()
    {
        using var manager = new FakeManager { ReconnectAttempt = _ => new FakeConnection("host") };
        using var bFinishing = new ManualResetEventSlim();
        using var releaseB = new ManualResetEventSlim();
        var calls = 0;
        var startedDuringA = false;
        manager.BridgeReconnected += (_, _) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: // loop A's success handlers: the new bridge drops
                    startedDuringA = manager.Start("host");
                    bFinishing.Wait(TestTimeouts.Hang);
                    break;
                case 2: // loop B's success handlers, held open until the test has looked
                    bFinishing.Set();
                    releaseB.Wait(TestTimeouts.Hang);
                    break;
            }
        };

        try
        {
            Assert.True(manager.Start("host"));
            Assert.True(bFinishing.Wait(TestTimeouts.Hang), "loop B never reached its success handlers");
            Assert.True(startedDuringA);
            // Loop A has now exited (its finally ran) while B is still in its handlers.
            Assert.True(await manager.LoopsEnded.WaitAsync(TestTimeouts.Hang), "loop A never ended");

            // A drop now must start a new loop, not defer to the finishing B.
            Assert.True(manager.Start("host"));
        }
        finally
        {
            releaseB.Set();
        }
    }

    /// <summary>
    /// Disposing the manager while an attempt still holds a connect lock: the holder's release in
    /// its own cleanup must not throw. The locks used to be disposed under their holders.
    /// </summary>
    [Fact]
    public async Task Dispose_UnderAHeldConnectLock_LetsTheHolderReleaseIt()
    {
        var manager = new FakeManager();
        var connectLock = manager.GetConnectLockForTest("host");
        await connectLock.WaitAsync().WaitAsync(TestTimeouts.Hang);

        manager.Dispose();

        var released = Record.Exception(() => connectLock.Release());
        Assert.Null(released);
    }
}
