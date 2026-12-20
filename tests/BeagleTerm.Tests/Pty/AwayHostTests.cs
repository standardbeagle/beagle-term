using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// A host that outlasts the reconnect ramp is away, not failed: it is probed, attach-only, until it is back, a person
/// is needed, the user says stop, or nothing uses it. Run on the shared manager base, so it holds for SSH and WSL.
/// </summary>
public class AwayHostTests
{
    private sealed record FakeConfig(string Key) : TransportConfig
    {
        public override string Kind => "fake";
        public override string? ConnectionKey => Key;
        public override string HostLabel => Key;
    }

    private sealed class FakeConnection(string host) : RemoteConnectionBase
    {
        public bool Connected { get; set; } = true;
        public override string Host => host;
        public override void Dispose() { }
        protected override bool IsConnected => Connected;
        internal override bool IsBridgeClosed => false;
        protected override string NotConnectedMessage => "not connected";
        protected override int BridgeVerifyTimeoutMs => 1000;
        protected override void LogBridge(string message) { }
        protected override string WatchdogDeadReason => "watchdog";
        protected override string BridgeExitedImmediatelyMessage => "exited";
        protected override Exception BridgeVerifyFailure(string message) => new IOException(message);
        protected override bool OnDisconnecting(TransportDisconnectedEventArgs e) { Connected = false; return true; }
        protected override Task<bool?> ProbeSocketAliveAsync(CancellationToken ct) => Task.FromResult<bool?>(null);
        public void Drop() => OnBridgeDisconnected(this, new TransportDisconnectedEventArgs("asleep"));
    }

    private sealed class FakeManager : RemoteConnectionManagerBase<FakeConnection, FakeConfig>
    {
        public readonly JumpingTimeProvider Clock = new();
        public readonly List<RemoteConnectPolicy> Policies = [];
        public readonly List<ConnectionStateChangedEventArgs> States = [];
        public int Reconnected, GaveUp;

        /// <summary>What the host does with a connect; throws while it is absent.</summary>
        public Func<FakeConnection, Task> Host = _ => Task.CompletedTask;

        public FakeManager()
        {
            BackoffTime = Clock;
            AwayJitter = () => 0.5;
            HostNeeded = _ => true;
            ConnectionStateChanged += (_, e) => { lock (States) States.Add(e); };
            BridgeReconnected += (_, _) => Interlocked.Increment(ref Reconnected);
            BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref GaveUp);
        }

        public override TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromMinutes(2);
        protected override string LogPrefix => "FakeManager";
        protected override string ReconnectFailedMessage => "fake reconnect failed";
        protected override string BuildKey(FakeConfig config) => config.Key;
        protected override bool IsConnected(FakeConnection connection) => connection.Connected;
        protected override FakeConfig GetConfig(FakeConnection connection) => new(connection.Host);
        protected override FakeConnection CreateConnection(string key, FakeConfig config)
        {
            var connection = new FakeConnection(key);
            connection.Disconnected += OnConnectionDisconnected;
            return connection;
        }

        protected override Task BootstrapAsync(FakeConnection connection, CancellationToken ct,
            IProgress<ConnectionProgress>? progress)
        {
            lock (Policies) Policies.Add(connection.ConnectPolicy);
            progress?.Report(new ConnectionProgress("probe", "Probing..."));
            return Host(connection);
        }

        public Task Loop(string key) => ReconnectTasks.TryGetValue(key, out var loop) ? loop : Task.CompletedTask;
        public List<ConnectionStateChangedEventArgs> StatesSoFar() { lock (States) return [.. States]; }
        public List<RemoteConnectPolicy> PoliciesSoFar() { lock (Policies) return [.. Policies]; }
    }

    private const int Ramp = 30;

    private static Exception Absent() => new ConnectionFailedException(ConnectionFailureReason.HostUnreachable, "no route");

    /// <summary>Connects, then drops the connection; <paramref name="host"/> answers every connect after that.</summary>
    private static async Task<Task> DropAsync(FakeManager manager, Func<FakeConnection, Task> host)
    {
        var connection = await manager.GetOrCreateAsync(new FakeConfig("box"));
        lock (manager.Policies) manager.Policies.Clear();
        lock (manager.States) manager.States.Clear();
        // Held until the loop is in hand, so a fast run cannot end before the test looks at it.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Host = async c => { await gate.Task.WaitAsync(TestTimeouts.Hang); await host(c); };
        connection.Drop();
        var loop = manager.Loop("box");
        gate.SetResult();
        return loop;
    }

    [Fact]
    public async Task AHostThatReturnsAfterTenHours_ComesBackByItself_AndWasOnlyEverAttachedTo()
    {
        using var manager = new FakeManager();
        var back = TimeSpan.FromHours(10);

        var loop = await DropAsync(manager, _ => manager.Clock.Elapsed >= back ? Task.CompletedTask : throw Absent());
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(1, manager.Reconnected);   // what reattaches its terminals and desktops
        Assert.Equal(0, manager.GaveUp);        // nothing waiting on it was told it is lost
        // Virtual time: the probe that found it was the first one after it returned.
        Assert.Equal(AwayHostPolicy.MaxProbe, TimeSpan.FromMinutes(5));
        Assert.Equal(1, Math.Ceiling((manager.Clock.Elapsed - back) / AwayHostPolicy.MaxProbe));

        var policies = manager.PoliciesSoFar();
        Assert.All(policies.Take(Ramp), p => Assert.Equal(RemoteConnectPolicy.Full, p));
        Assert.All(policies.Skip(Ramp), p => Assert.Equal(RemoteConnectPolicy.AttachOnly, p));
        Assert.True(policies.Count > Ramp + 100);

        var states = manager.StatesSoFar();
        Assert.Equal(ConnectionStateKind.Connected, states[^1].State);
        Assert.DoesNotContain(states, s => s.State is ConnectionStateKind.Failed or ConnectionStateKind.Disconnected);
        // One calm report per probe: when it was last there, no count, no stage, no error text.
        var away = states.Where(s => s.Away).ToList();
        Assert.Equal(policies.Count - Ramp, away.Count);
        Assert.Equal(away.Count, states.SkipWhile(s => !s.Away).Count() - 1);
        Assert.All(away, s =>
        {
            Assert.Equal(ConnectionStateKind.Reconnecting, s.State);
            Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), s.LastSeen);
            Assert.Null(s.Attempt);
            Assert.Null(s.MaxAttempts);
            Assert.Null(s.Error);
            Assert.Null(s.StageMessage);
        });
        Assert.Equal(ConnectionFailureReason.HostUnreachable, away[^1].FailureReason);
    }

    [Theory]
    [InlineData(1)]         // refused at once: no second try at somebody's account
    [InlineData(Ramp + 5)]  // refused when the host came back
    public async Task AFailureThatNeedsThePerson_StopsAndAsks(int refusedAt)
    {
        foreach (var reason in new[] { ConnectionFailureReason.AuthFailed, ConnectionFailureReason.HostKeyNotTrusted })
        {
            using var manager = new FakeManager();
            var tries = 0;
            var loop = await DropAsync(manager, _ => throw (++tries < refusedAt
                ? Absent() : new ConnectionFailedException(reason)));
            await loop.WaitAsync(TestTimeouts.Hang);

            Assert.Equal(refusedAt, tries);
            var last = manager.StatesSoFar()[^1];
            Assert.Equal(ConnectionStateKind.Failed, last.State);
            Assert.Equal(reason, last.FailureReason);
            Assert.Equal(1, manager.GaveUp);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUsersStop_EndsTheProbing(bool disconnect)
    {
        using var manager = new FakeManager();
        var tries = 0;
        var loop = await DropAsync(manager, _ =>
        {
            if (++tries == Ramp + 3)
            {
                if (disconnect) manager.Disconnect("box"); else manager.CancelReconnect("box");
            }
            throw Absent();
        });
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp + 3, tries);
        Assert.Equal(1, manager.GaveUp);
        Assert.Contains(manager.StatesSoFar(), s =>
            s.State == (disconnect ? ConnectionStateKind.Disconnected : ConnectionStateKind.Failed));
        Assert.False(manager.IsAway("box"));
    }

    [Fact]
    public async Task AHostNothingUsesAnyMore_IsLeftAlone_WithoutAFailure()
    {
        using var manager = new FakeManager();
        var tries = 0;
        manager.HostNeeded = _ => tries < Ramp + 4;
        var loop = await DropAsync(manager, _ => { tries++; throw Absent(); });
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp + 4, tries);
        Assert.Equal(ConnectionStateKind.Disconnected, manager.StatesSoFar()[^1].State);
        Assert.Equal(1, manager.GaveUp); // whoever still waits is released
    }

    [Fact]
    public async Task AManagerNobodyToldWhatIsNeeded_FailsAtTheEndOfTheRamp()
    {
        using var manager = new FakeManager { HostNeeded = null };
        var loop = await DropAsync(manager, _ => throw Absent());
        await loop.WaitAsync(TestTimeouts.Hang);

        Assert.Equal(Ramp, manager.PoliciesSoFar().Count);
        Assert.Equal(ConnectionStateKind.Failed, manager.StatesSoFar()[^1].State);
    }

    [Fact]
    public async Task AReconnectByTheUser_GetsFullAttemptsAgain_OnAHostThatIsBackWithoutItsServer()
    {
        // Rebooted overnight: the probes find it and may not start anything; the person asking may.
        using var manager = new FakeManager();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await DropAsync(manager, c =>
        {
            if (c.ConnectPolicy == RemoteConnectPolicy.Full && manager.PoliciesSoFar().Count > Ramp) return Task.CompletedTask;
            if (manager.PoliciesSoFar().Count == Ramp + 2) asked.TrySetResult();
            throw new ConnectionFailedException(ConnectionFailureReason.DaemonNotRunning);
        });
        await asked.Task.WaitAsync(TestTimeouts.Hang);

        Assert.True(manager.TriggerReconnect("box"));
        await first.WaitAsync(TestTimeouts.Hang);
        await manager.Loop("box").WaitAsync(TestTimeouts.Hang);

        Assert.Equal(RemoteConnectPolicy.Full, manager.PoliciesSoFar()[^1]);
        Assert.Equal(ConnectionStateKind.Connected, manager.StatesSoFar()[^1].State);
        Assert.Equal(1, manager.Reconnected);
        Assert.Equal(0, manager.GaveUp);
    }

    [Fact]
    public void TheProbeInterval_GrowsToFiveMinutes_AndIsSpread()
    {
        Assert.Equal([30, 60, 120, 240, 300, 300],
            new[] { 1, 2, 3, 4, 5, 5000 }.Select(p => (int)Math.Round(AwayHostPolicy.ProbeDelay(p, 0.5).TotalSeconds)));
        Assert.Equal(240, Math.Round(AwayHostPolicy.ProbeDelay(9, 0).TotalSeconds));
        Assert.InRange(AwayHostPolicy.ProbeDelay(9, 0.999).TotalSeconds, 355, 360);
    }

    [Fact]
    public void TheDefaultDistro_IsReadFromItsMark_NotFromTheTranslatedState()
    {
        const string listing = "  NAME              STATE           VERSION\n* Ubuntu 24.04      Angehalten      2\n  Ubuntu            Wird ausgeführt 2\n";
        Assert.Equal("Ubuntu 24.04", BeagleTerm.Utilities.WslCli.ParseDefaultDistro(listing, ["Ubuntu", "Ubuntu 24.04"]));
        Assert.Null(BeagleTerm.Utilities.WslCli.ParseDefaultDistro("  Ubuntu  Stopped 2\n", ["Ubuntu"]));
    }
}
