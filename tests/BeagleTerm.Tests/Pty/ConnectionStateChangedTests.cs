using System.Reflection;
using Xunit;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

public class ConnectionStateChangedEventArgsTests
{
    [Fact]
    public void Constructor_SetsRequiredProperties()
    {
        var args = new ConnectionStateChangedEventArgs(
            "alice@host:22", ConnectionStateKind.Disconnected);

        Assert.Equal("alice@host:22", args.ConnectionKey);
        Assert.Equal(ConnectionStateKind.Disconnected, args.State);
        Assert.Null(args.Attempt);
        Assert.Null(args.MaxAttempts);
        Assert.Null(args.Error);
    }

    [Fact]
    public void Constructor_Reconnecting_IncludesAttemptInfo()
    {
        var args = new ConnectionStateChangedEventArgs(
            "bob@server:2222", ConnectionStateKind.Reconnecting,
            attempt: 3, maxAttempts: null);

        Assert.Equal("bob@server:2222", args.ConnectionKey);
        Assert.Equal(ConnectionStateKind.Reconnecting, args.State);
        Assert.Equal(3, args.Attempt);
        Assert.Null(args.MaxAttempts); // unlimited reconnect
        Assert.Null(args.Error);
    }

    [Fact]
    public void Constructor_Failed_IncludesError()
    {
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Failed,
            error: "Connection refused");

        Assert.Equal(ConnectionStateKind.Failed, args.State);
        Assert.Equal("Connection refused", args.Error);
    }

    [Fact]
    public void Constructor_Connected_MinimalPayload()
    {
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Connected);

        Assert.Equal(ConnectionStateKind.Connected, args.State);
        Assert.Null(args.Attempt);
        Assert.Null(args.MaxAttempts);
        Assert.Null(args.Error);
    }
}

public class ConnectionStateKindTests
{
    [Theory]
    [InlineData(ConnectionStateKind.Connected, "connected")]
    [InlineData(ConnectionStateKind.Reconnecting, "reconnecting")]
    [InlineData(ConnectionStateKind.Disconnected, "disconnected")]
    [InlineData(ConnectionStateKind.Failed, "failed")]
    public void ToString_ReturnsExpectedValue(ConnectionStateKind kind, string expected)
    {
        // The MessageRouter uses .ToString().ToLowerInvariant() for serialization
        Assert.Equal(expected, kind.ToString().ToLowerInvariant());
    }

    [Fact]
    public void Enum_HasExpectedValues()
    {
        // DESIGN-2 added Connecting for the initial-bootstrap state distinct
        // from Reconnecting (auto-reconnect loop).
        var values = Enum.GetValues<ConnectionStateKind>();
        Assert.Contains(ConnectionStateKind.Connected, values);
        Assert.Contains(ConnectionStateKind.Connecting, values);
        Assert.Contains(ConnectionStateKind.Reconnecting, values);
        Assert.Contains(ConnectionStateKind.Disconnected, values);
        Assert.Contains(ConnectionStateKind.Failed, values);
        Assert.Equal(5, values.Length);
    }
}

/// <summary>
/// Tests that WorkspaceConnectionManager fires ConnectionStateChanged at the correct points.
/// These tests use a non-singleton manager instance to avoid interference with global state.
/// </summary>
public class WorkspaceConnectionManagerStateEventTests
{
    [Fact]
    public void ConnectionStateChanged_Event_CanBeSubscribed()
    {
        // Verify the event exists and can be subscribed to
        var manager = new WorkspaceConnectionManager();
        var fired = false;

        manager.ConnectionStateChanged += (_, _) => fired = true;

        // Event hasn't fired yet (no connections)
        Assert.False(fired);

        manager.Dispose();
    }

    [Fact]
    public void EventArgs_AllStates_HaveDistinctValues()
    {
        // Verify each state produces distinct args
        var disconnected = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Disconnected);
        var reconnecting = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Reconnecting, attempt: 1, maxAttempts: null);
        var connected = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Connected);
        var failed = new ConnectionStateChangedEventArgs("k", ConnectionStateKind.Failed, error: "timeout");

        Assert.Equal(ConnectionStateKind.Disconnected, disconnected.State);
        Assert.Equal(ConnectionStateKind.Reconnecting, reconnecting.State);
        Assert.Equal(ConnectionStateKind.Connected, connected.State);
        Assert.Equal(ConnectionStateKind.Failed, failed.State);

        // Reconnecting includes attempt info
        Assert.NotNull(reconnecting.Attempt);
        Assert.Null(reconnecting.MaxAttempts); // unlimited reconnect

        // Failed includes error
        Assert.NotNull(failed.Error);

        // Others don't have extra info
        Assert.Null(disconnected.Attempt);
        Assert.Null(connected.Error);
    }

    [Fact]
    public void Reconnecting_MaxAttempts_IsNull_ForUnlimitedRetry()
    {
        // The reconnect loop no longer has a max — maxAttempts should always be null
        var args = new ConnectionStateChangedEventArgs(
            "user@host:22", ConnectionStateKind.Reconnecting,
            attempt: 100, maxAttempts: null);

        Assert.Equal(100, args.Attempt);
        Assert.Null(args.MaxAttempts);
    }

    [Fact]
    public void CancelReconnect_OnNonExistentKey_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        // Should be a no-op, not throw
        manager.CancelReconnect("nonexistent@host:22");
        manager.Dispose();
    }
}

public class WorkspaceConnectionManagerDisconnectTests
{
    [Fact]
    public void Disconnect_OnNonExistentKey_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        // Should be a no-op, not throw
        manager.Disconnect("nonexistent@host:22");
        manager.Dispose();
    }

    [Fact]
    public void Disconnect_FiresDisconnectedState()
    {
        var manager = new WorkspaceConnectionManager();
        var events = new List<ConnectionStateChangedEventArgs>();
        manager.ConnectionStateChanged += (_, e) => events.Add(e);

        manager.Disconnect("user@host:22");

        Assert.Single(events);
        Assert.Equal("user@host:22", events[0].ConnectionKey);
        Assert.Equal(ConnectionStateKind.Disconnected, events[0].State);

        manager.Dispose();
    }

    [Fact]
    public void Disconnect_AfterDispose_DoesNotThrow()
    {
        var manager = new WorkspaceConnectionManager();
        manager.Dispose();

        // Should silently return, not throw
        manager.Disconnect("user@host:22");
    }

    [Fact]
    public void Disconnect_CancelsReconnect()
    {
        var manager = new WorkspaceConnectionManager();
        var events = new List<ConnectionStateChangedEventArgs>();
        manager.ConnectionStateChanged += (_, e) => events.Add(e);

        // CancelReconnect on a key that has no reconnect is a no-op
        // Disconnect should still fire Disconnected
        manager.Disconnect("user@host:22");

        Assert.Single(events);
        Assert.Equal(ConnectionStateKind.Disconnected, events[0].State);

        manager.Dispose();
    }
}

/// <summary>
/// "Reconnect now" while a reconnect is already running. The manual trigger cancels the running
/// loop and starts another; the cancelled loop used to exit through the exhaustion block and
/// raise Failed / ReconnectFailed / BridgeReconnectFailed, which reported every terminal on the
/// host as lost while the replacement loop went on to reconnect it.
///
/// <para>Driven against a private manager with the per-key connect lock HELD, so no loop ever
/// gets as far as building a connection: nothing here dials a host or reads an SSH file.</para>
/// </summary>
public class WorkspaceConnectionManagerSupersededReconnectTests
{
    internal const string Key = "nobody@host.invalid:22";
    internal static readonly TimeSpan Bound = TestTimeouts.Hang;

    internal static void RememberConfig(WorkspaceConnectionManager manager)
    {
        var field = typeof(WorkspaceConnectionManager).GetField(
            "_lastConfigs", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var configs = (System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceTransportConfig>)
            field.GetValue(manager)!;
        configs[Key] = new WorkspaceTransportConfig { Hostname = "host.invalid", Port = 22, Username = "nobody" };
    }

    internal static Task LoopFor(WorkspaceConnectionManager manager)
    {
        var property = typeof(WorkspaceConnectionManager).BaseType!.GetProperty(
            "ReconnectTasks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tasks = (System.Collections.Concurrent.ConcurrentDictionary<string, Task>)property.GetValue(manager)!;
        Assert.True(tasks.TryGetValue(Key, out var task), "no reconnect loop is registered for the key");
        return task!;
    }

    [Fact]
    public async Task TriggerReconnect_DuringAReconnect_SupersedesItWithoutAFailure()
    {
        using var manager = new WorkspaceConnectionManager();
        RememberConfig(manager);

        var connectLock = manager.GetConnectLockForTest(Key);
        await connectLock.WaitAsync().WaitAsync(Bound);

        var bridgeFailed = 0;
        var reconnectFailed = 0;
        var failedStates = 0;
        manager.BridgeReconnectFailed += (_, _) => Interlocked.Increment(ref bridgeFailed);
        manager.ReconnectFailed += (_, _) => Interlocked.Increment(ref reconnectFailed);
        manager.ConnectionStateChanged += (_, e) =>
        {
            if (e.State == ConnectionStateKind.Failed) Interlocked.Increment(ref failedStates);
        };

        Assert.True(manager.TriggerReconnect(Key));
        var first = LoopFor(manager);

        Assert.True(manager.TriggerReconnect(Key)); // "Reconnect now" while the first is running
        var second = LoopFor(manager);
        Assert.NotSame(first, second);

        await first.WaitAsync(Bound);

        Assert.Equal(0, Volatile.Read(ref bridgeFailed));
        Assert.Equal(0, Volatile.Read(ref reconnectFailed));
        Assert.Equal(0, Volatile.Read(ref failedStates));

        // A cancel with nothing taking over is still terminal: it is the only answer the
        // consumers waiting on this key will get.
        manager.CancelReconnect(Key);
        await second.WaitAsync(Bound);

        Assert.Equal(1, Volatile.Read(ref bridgeFailed));
        Assert.Equal(1, Volatile.Read(ref reconnectFailed));
        Assert.Equal(1, Volatile.Read(ref failedStates));

        connectLock.Release();
    }

    [Fact]
    public void LoopExit_WithItsOwnCtsStillRegistered_DoesNotEvictASuccessorsTask()
    {
        // The window: a loop that has succeeded is replaceable while it raises its events, and
        // the successor publishes its TASK before it creates its CTS. The finishing loop's exit
        // therefore finds its own CTS still registered — and used to take that as licence to
        // remove the task entry by key, which by then was the successor's.
        using var manager = new WorkspaceConnectionManager();
        const BindingFlags NonPublic = BindingFlags.Instance | BindingFlags.NonPublic;

        var finishingCts = (CancellationTokenSource)typeof(WorkspaceConnectionManager)
            .GetMethod("CreateReconnectCts", NonPublic)!
            .Invoke(manager, new object[] { Key })!;

        var tasks = (System.Collections.Concurrent.ConcurrentDictionary<string, Task>)
            typeof(WorkspaceConnectionManager).BaseType!
                .GetProperty("ReconnectTasks", NonPublic)!.GetValue(manager)!;
        var successor = new TaskCompletionSource().Task;
        tasks[Key] = successor;

        typeof(WorkspaceConnectionManager)
            .GetMethod("OnReconnectLoopEnded", NonPublic)!
            .Invoke(manager, new object[] { Key, finishingCts });

        Assert.True(tasks.TryGetValue(Key, out var registered), "the successor's loop was evicted");
        Assert.Same(successor, registered);
    }
}

/// <summary>
/// Disconnecting a host while its reconnect loop is running. <c>Disconnect</c> cancels the loop,
/// and the cancelled loop used to exit through the failure block: Failed, ReconnectFailed and
/// BridgeReconnectFailed were raised around a deliberate disconnect, so the frontend showed
/// "reconnect failed" for a host the user had just chosen to leave — and, depending on which
/// thread ran the loop's exit, Failed could even be the LAST state it saw.
///
/// <para>Same harness as the superseded tests: a private manager with the per-key connect lock
/// HELD, so no loop ever builds a connection and nothing dials a host or reads an SSH file.</para>
/// </summary>
public class WorkspaceConnectionManagerDisconnectDuringReconnectTests
{
    private const string Key = WorkspaceConnectionManagerSupersededReconnectTests.Key;
    private static readonly TimeSpan Bound = WorkspaceConnectionManagerSupersededReconnectTests.Bound;

    [Fact]
    public async Task Disconnect_DuringAReconnect_ShowsDisconnectedOnly_AndStillReleasesWaiters()
    {
        using var manager = new WorkspaceConnectionManager();
        WorkspaceConnectionManagerSupersededReconnectTests.RememberConfig(manager);

        var connectLock = manager.GetConnectLockForTest(Key);
        await connectLock.WaitAsync().WaitAsync(Bound);

        Assert.True(manager.TriggerReconnect(Key));
        var loop = WorkspaceConnectionManagerSupersededReconnectTests.LoopFor(manager);

        // Subscribed AFTER the loop announced its first attempt: everything recorded from here
        // is what the disconnect itself causes.
        var states = new List<ConnectionStateKind>();
        var reconnectFailed = 0;
        var released = new List<Exception>();
        manager.ConnectionStateChanged += (_, e) => { lock (states) states.Add(e.State); };
        manager.ReconnectFailed += (_, _) => Interlocked.Increment(ref reconnectFailed);
        manager.BridgeReconnectFailed += (_, e) => { lock (released) released.Add(e.LastException); };

        manager.Disconnect(Key);
        await loop.WaitAsync(Bound);

        // The visible outcome is Disconnected, and nothing else — no Failed before or after it.
        lock (states) Assert.Equal(new[] { ConnectionStateKind.Disconnected }, states.ToArray());
        Assert.Equal(0, Volatile.Read(ref reconnectFailed));

        // ...while everything waiting on the key's reconnect got its one terminal event, marked
        // so a consumer can tell "the user left" from "the link is gone".
        lock (released) Assert.IsType<ReconnectAbandonedException>(Assert.Single(released));

        // A deliberate disconnect forgets the host: nothing can restart the loop behind it.
        Assert.False(manager.TriggerReconnect(Key));

        connectLock.Release();
    }

    [Fact]
    public async Task CancelReconnect_IsStillAFailure_NotADisconnect()
    {
        // The neighbouring control must not inherit the quiet exit: "cancel reconnect" leaves the
        // host in a failed state the user can retry from, and its waiters see a real give-up.
        using var manager = new WorkspaceConnectionManager();
        WorkspaceConnectionManagerSupersededReconnectTests.RememberConfig(manager);

        var connectLock = manager.GetConnectLockForTest(Key);
        await connectLock.WaitAsync().WaitAsync(Bound);

        Assert.True(manager.TriggerReconnect(Key));
        var loop = WorkspaceConnectionManagerSupersededReconnectTests.LoopFor(manager);

        var states = new List<ConnectionStateKind>();
        var reconnectFailed = 0;
        var released = new List<Exception>();
        manager.ConnectionStateChanged += (_, e) => { lock (states) states.Add(e.State); };
        manager.ReconnectFailed += (_, _) => Interlocked.Increment(ref reconnectFailed);
        manager.BridgeReconnectFailed += (_, e) => { lock (released) released.Add(e.LastException); };

        manager.CancelReconnect(Key);
        await loop.WaitAsync(Bound);

        lock (states) Assert.Equal(new[] { ConnectionStateKind.Failed }, states.ToArray());
        Assert.Equal(1, Volatile.Read(ref reconnectFailed));
        lock (released) Assert.IsNotType<ReconnectAbandonedException>(Assert.Single(released));

        connectLock.Release();
    }
}

/// <summary>
/// Characterization ("pinning") tests for the SSH/WSL connection managers, written before
/// <c>RemoteConnectionManagerBase</c> was extracted so the extraction can be proven
/// behaviour-preserving.
///
/// The point of this class is the ASYMMETRY: the two managers are not feature-equivalent and
/// must not be levelled to a common denominator. SSH keeps a strictly richer reconnect path
/// (BootstrapFailed, per-attempt Failed→Reconnecting remap, its own reconnect CTS registry,
/// PasswordProvider, CancelReconnect/TriggerReconnect/Disconnect); WSL is deliberately leaner.
/// Every assertion below fails if either side drifts toward the other.
/// </summary>
public class RemoteConnectionManagerAsymmetryTests
{
    // --- SSH-only: BootstrapFailed ------------------------------------------

    [Fact]
    public async Task Ssh_FiresBootstrapFailed_WhenInitialConnectFails()
    {
        using var manager = new WorkspaceConnectionManager
        {
            // Backstop: the connect below is expected to fail near-instantly (the port accepts
            // and resets), but never let this test outlive its deadline.
            ConnectTimeout = TimeSpan.FromMilliseconds(750)
        };

        var bootstrapFailures = new List<WorkspaceBootstrapFailedEventArgs>();
        var states = new List<ConnectionStateChangedEventArgs>();
        manager.BootstrapFailed += (_, e) => bootstrapFailures.Add(e);
        manager.ConnectionStateChanged += (_, e) => states.Add(e);

        using var unreachable = new BeagleTerm.Tests.Helpers.RejectingLoopbackPort();
        var config = new WorkspaceTransportConfig
        {
            Hostname = "127.0.0.1",
            Port = unreachable.Port,
            Username = "nobody"
        };

        await Assert.ThrowsAnyAsync<Exception>(() => manager.GetOrCreateAsync(config));

        var failure = Assert.Single(bootstrapFailures);
        Assert.Equal($"nobody@127.0.0.1:{unreachable.Port}", failure.Key);
        Assert.Same(config, failure.Config);
        Assert.NotNull(failure.Exception);

        Assert.Contains(states, s => s.State == ConnectionStateKind.Connecting);
        Assert.Contains(states, s => s.State == ConnectionStateKind.Failed);
    }

    [Fact]
    public void Wsl_HasNoBootstrapFailedEvent()
    {
        // WSL is the leaner manager. If someone "helpfully" bulk-adds the SSH extras to it,
        // this fails and the asymmetry decision gets re-litigated deliberately.
        Assert.Null(typeof(WslConnectionManager).GetEvent("BootstrapFailed"));
        Assert.NotNull(typeof(WorkspaceConnectionManager).GetEvent("BootstrapFailed"));
    }

    // --- SSH-only: per-attempt Failed → Reconnecting remap -------------------

    [Fact]
    public void Ssh_ReconnectAttempt_SuppressesConnected()
    {
        var mapped = WorkspaceConnectionManager.RemapReconnectAttemptState(
            new ConnectionStateChangedEventArgs("u@h:22", ConnectionStateKind.Connected),
            "u@h:22", attempt: 3);

        // The loop fires Connected itself, alongside Reconnected/BridgeReconnected.
        Assert.Null(mapped);
    }

    [Fact]
    public void Ssh_ReconnectAttempt_RemapsFailedToReconnectingWithAttemptInfo()
    {
        var mapped = WorkspaceConnectionManager.RemapReconnectAttemptState(
            new ConnectionStateChangedEventArgs(
                "u@h:22", ConnectionStateKind.Failed,
                error: "boom", failureReason: ConnectionFailureReason.HostUnreachable),
            "u@h:22", attempt: 7);

        Assert.NotNull(mapped);
        Assert.Equal(ConnectionStateKind.Reconnecting, mapped!.State);
        Assert.Equal(7, mapped.Attempt);
        Assert.Equal(30, mapped.MaxAttempts); // MaxReconnectAttempts
        Assert.Equal("boom", mapped.Error);
        Assert.Equal(ConnectionFailureReason.HostUnreachable, mapped.FailureReason);
    }

    [Fact]
    public void Ssh_ReconnectAttempt_PassesOtherStatesThrough()
    {
        var original = new ConnectionStateChangedEventArgs(
            "u@h:22", ConnectionStateKind.Connecting, stage: "bootstrap:probe");

        var mapped = WorkspaceConnectionManager.RemapReconnectAttemptState(original, "u@h:22", 1);

        Assert.Same(original, mapped);
    }

    // --- Connect-lock scope is NOT one of the asymmetries --------------------

    [Fact]
    public async Task Ssh_ReconnectAttempt_TakesTheConnectLockBeforeBootstrapping()
    {
        // SSH took this lock only to PUBLISH, so the whole bootstrap — probe, the
        // replace-a-serving-daemon question, the kill by PID, the deploy — ran beside a
        // user-initiated GetOrCreateAsync for the same host: two dialogs for one host, two kills
        // racing one deploy, and a publish that could only discover the collision afterwards. WSL
        // has always held it for the whole reconnect; the timeouts are the deliberate asymmetry,
        // this was not.
        //
        // Driven by holding the lock the manager itself would take: an attempt that reaches the
        // bootstrap without it would complete against an unreachable host in milliseconds.
        using var manager = new WorkspaceConnectionManager
        {
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        // A port that RESETS the connection rather than refusing it: Windows retries a refused
        // loopback SYN for ~2s before failing, which was most of this test's time.
        using var unreachable = new BeagleTerm.Tests.Helpers.RejectingLoopbackPort();
        var config = new WorkspaceTransportConfig
        {
            Hostname = "127.0.0.1",
            Port = unreachable.Port,
            Username = "nobody"
        };
        var key = $"nobody@127.0.0.1:{unreachable.Port}";

        var connectLock = manager.GetConnectLockForTest(key);
        await connectLock.WaitAsync();

        var attempt = manager.RunOneReconnectAttemptForTestAsync(key, config, CancellationToken.None);
        await Task.Delay(300);

        Assert.False(attempt.IsCompleted); // waiting for the lock, not bootstrapping beside it

        connectLock.Release();
        await Assert.ThrowsAnyAsync<Exception>(() => attempt);

        // ...and it gives the lock back, or the next connect for this host would hang forever.
        Assert.True(await connectLock.WaitAsync(TestTimeouts.Hang));
        connectLock.Release();
    }

    // --- Per-transport connect deadlines stay different ---------------------

    [SkippableFact]
    public void ConnectTimeoutDefaults_DifferPerTransport()
    {
        Skip.If(!string.IsNullOrEmpty(
                Environment.GetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS")),
            "BEAGLE_CONNECT_TIMEOUT_SECONDS overrides both defaults");

        using var ssh = new WorkspaceConnectionManager();

        // SSH 120s vs WSL 180s — deliberately NOT unified: a cold WSL2 distro pays a
        // full boot before its first stage can even start.
        Assert.Equal(TimeSpan.FromSeconds(120), ssh.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(180), WslConnectionManager.Default.ConnectTimeout);
    }

    // --- Public API surface must survive the extraction ----------------------

    [Theory]
    [InlineData("GetOrCreateAsync")]
    [InlineData("TriggerReconnect")]
    [InlineData("CancelReconnect")]
    [InlineData("Disconnect")]
    [InlineData("CancelConnect")]
    [InlineData("TryGetConnection")]
    [InlineData("Remove")]
    [InlineData("Dispose")]
    public void Ssh_PublicApiSurface_Unchanged(string methodName)
    {
        Assert.NotNull(typeof(WorkspaceConnectionManager).GetMethod(
            methodName, BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void Ssh_ExposesSingletonAndPasswordProvider()
    {
        Assert.NotNull(typeof(WorkspaceConnectionManager).GetProperty(
            "Default", BindingFlags.Public | BindingFlags.Static));
        Assert.NotNull(typeof(WorkspaceConnectionManager).GetProperty(
            "PasswordProviderFor", BindingFlags.Public | BindingFlags.Instance));
        // The password provider is SSH-only; WSL has no interactive auth.
        Assert.Null(typeof(WslConnectionManager).GetProperty(
            "PasswordProviderFor", BindingFlags.Public | BindingFlags.Instance));
    }

    [Theory]
    [InlineData("GetOrCreateBridgeAsync")]
    [InlineData("RemoveBridge")]
    [InlineData("CancelConnect")]
    [InlineData("Dispose")]
    public void Wsl_PublicApiSurface_Unchanged(string methodName)
    {
        Assert.NotNull(typeof(WslConnectionManager).GetMethod(
            methodName, BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void BothManagers_AreSessionBridgeManagers()
    {
        Assert.True(typeof(ISessionBridgeManager).IsAssignableFrom(typeof(WorkspaceConnectionManager)));
        Assert.True(typeof(ISessionBridgeManager).IsAssignableFrom(typeof(WslConnectionManager)));
    }
}

public class ReconnectBackoffTests
{
    [Theory]
    [InlineData(1, 1000)]
    [InlineData(2, 2000)]
    [InlineData(3, 4000)]
    [InlineData(4, 8000)]
    [InlineData(5, 16000)]
    [InlineData(6, 30000)] // capped at 30s
    [InlineData(7, 30000)]
    [InlineData(10, 30000)]
    [InlineData(100, 30000)]
    public void BackoffDelay_CapsAt30Seconds(int attempt, int expectedDelayMs)
    {
        // Calls the real shared formula rather than mirroring it, so the test cannot
        // silently agree with a stale copy.
        Assert.Equal(expectedDelayMs, WorkspaceConnectionManager.BackoffDelayMs(attempt));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(100)]
    public void BackoffDelay_IsTheSameFunctionForBothTransports(int attempt)
    {
        // Both names resolve to the single definition on RemoteConnectionManagerBase.
        Assert.Equal(
            WorkspaceConnectionManager.BackoffDelayMs(attempt),
            WslConnectionManager.BackoffDelayMs(attempt));
    }

    [Theory]
    [InlineData(typeof(WorkspaceConnectionManager))]
    [InlineData(typeof(WslConnectionManager))]
    public void BackoffConstants_AreNotRedeclaredPerTransport(Type managerType)
    {
        // Criterion: backoff/lock logic defined exactly once. A manager that re-declares
        // MaxBackoffMs / MaxReconnectAttempts has started to drift from the base.
        foreach (var name in new[] { "MaxBackoffMs", "MaxReconnectAttempts" })
        {
            Assert.Null(managerType.GetField(name,
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static
                | BindingFlags.DeclaredOnly));
        }

        Assert.Equal(typeof(RemoteConnectionManagerBase<,>),
            managerType.BaseType!.GetGenericTypeDefinition());
    }
}
