using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// WorkspacePtyTransport.Dispose must run to completion no matter what the bridge does with
/// the detach notification. It used to fire `_ = SendNotificationAsync(...)` unguarded; a bridge
/// that failed that call synchronously aborted Dispose before the exit TCS, the output pipe and
/// the write stream were released — the owning PtySession then stayed marked running forever.
/// </summary>
public class WorkspacePtyTransportDisposeTests
{
    // Username + Port pinned so the transport's connection key is deterministic and the fake
    // manager can raise reconnect events AT that key (the transport filters on it).
    private static readonly TransportConfig AnyConfig =
        new WorkspaceTransportConfig { Hostname = "test", Username = "u", Port = 22 };

    private const string ConnectionKey = "u@test:22";

    public enum DetachBehaviour { Succeeds, FaultedTask, ThrowsSynchronously }

    private sealed class FakeBridge : ISessionBridge
    {
        private readonly DetachBehaviour _detach;
        public FakeBridge(DetachBehaviour detach) => _detach = detach;

        public string Host => "fake";
        public int DetachAttempts;

        /// <summary>Every RPC method this bridge was asked to carry, in order.</summary>
        public List<string> Requests { get; } = new();

        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        /// <summary>Set to hold a <c>session.attach</c> open so a race can be driven by hand.</summary>
        public TaskCompletionSource<JsonRpcResponse>? AttachGate { get; set; }

        /// <summary>Set to answer <c>session.attach</c> with an error reply.</summary>
        public string? AttachError { get; set; }

        /// <summary>Notification methods this bridge was asked to carry, in order.</summary>
        public List<string> Notifications { get; } = new();

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (Requests) Requests.Add(method);

            if (method == "session.attach")
            {
                if (AttachError is { } error)
                    return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32000, error)));
                if (AttachGate is { } gate)
                    return gate.Task;
            }

            using var doc = JsonDocument.Parse("{\"sessionId\":\"s1\",\"pid\":5,\"alive\":true}");
            return Task.FromResult(new JsonRpcResponse(1L, doc.RootElement.Clone(), null));
        }

        /// <summary>Builds the successful <c>session.attach</c> reply an AttachGate is released with.</summary>
        public static JsonRpcResponse AttachOk()
        {
            using var doc = JsonDocument.Parse("{\"sessionId\":\"s1\",\"alive\":true}");
            return new JsonRpcResponse(1L, doc.RootElement.Clone(), null);
        }

        public int SubscriberCount
        {
            get
            {
                var n = NotificationReceived?.GetInvocationList().Length ?? 0;
                return n + (Disconnected?.GetInvocationList().Length ?? 0);
            }
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (Notifications) Notifications.Add(method);
            if (method != "session.detach") return Task.CompletedTask;
            Interlocked.Increment(ref DetachAttempts);
            return _detach switch
            {
                DetachBehaviour.Succeeds => Task.CompletedTask,
                DetachBehaviour.FaultedTask => Task.FromException(new InvalidOperationException("not connected")),
                _ => throw new InvalidOperationException("not connected"),
            };
        }

        public void RaiseDisconnected() =>
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("gone"));

        public void Dispose() { }

        // Silence the unused-event warning: the transport subscribes, the test never raises it.
        public void Touch() => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("noop", null));
    }

    private sealed class FakeManager : ISessionBridgeManager
    {
        private readonly ISessionBridge _bridge;
        public FakeManager(ISessionBridge bridge) => _bridge = bridge;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
            IProgress<ConnectionProgress>? progress = null) => Task.FromResult(_bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

        public void RaiseReconnected(string key, ISessionBridge bridge)
            => BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(key, bridge));

        public void RaiseReconnectFailed(string key)
            => BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, new IOException("gave up")));

        /// <summary>What the manager raises when the user disconnects the host mid-reconnect.</summary>
        public void RaiseReconnectAbandoned(string key)
            => BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, new ReconnectAbandonedException(key)));

        public int ReconnectFailedSubscribers => BridgeReconnectFailed?.GetInvocationList().Length ?? 0;
        public int ReconnectedSubscribers => BridgeReconnected?.GetInvocationList().Length ?? 0;

        public void Touch()
        {
            BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs("k", _bridge));
            BridgeReconnectFailed?.Invoke(this, new SessionBridgeReconnectFailedEventArgs("k", new Exception()));
        }
    }

    private static async Task<(WorkspacePtyTransport transport, FakeBridge bridge)> StartAsync(DetachBehaviour detach)
    {
        var bridge = new FakeBridge(detach);
        var transport = new WorkspacePtyTransport(new FakeManager(bridge), AnyConfig);
        await transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 });
        return (transport, bridge);
    }

    private static async Task<(WorkspacePtyTransport transport, FakeBridge bridge, FakeManager manager)>
        StartWithManagerAsync()
    {
        var bridge = new FakeBridge(DetachBehaviour.Succeeds);
        var manager = new FakeManager(bridge);
        var transport = new WorkspacePtyTransport(manager, AnyConfig);
        await transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 });
        return (transport, bridge, manager);
    }

    [Theory]
    [InlineData(DetachBehaviour.Succeeds)]
    [InlineData(DetachBehaviour.FaultedTask)]
    [InlineData(DetachBehaviour.ThrowsSynchronously)]
    public async Task Dispose_CompletesCleanup_WhateverTheDetachSendDoes(DetachBehaviour detach)
    {
        var (transport, bridge) = await StartAsync(detach);
        var writer = transport.WriterStream;

        var thrown = Record.Exception(transport.Dispose);

        Assert.Null(thrown);
        Assert.Equal(1, bridge.DetachAttempts);

        // The write stream is disposed on the LAST line of Dispose, so reaching it proves the
        // exit TCS and pipe completion before it ran too.
        Assert.Throws<ObjectDisposedException>(() => writer.Write(new byte[] { 1 }, 0, 1));
    }

    [Fact]
    public async Task Dispose_AfterBridgeDisconnect_SendsNothingAndStillCompletes()
    {
        // OnDisconnected nulls the connection: there is no bridge to detach from, so Dispose
        // must not try — and must still release everything.
        var (transport, bridge) = await StartAsync(DetachBehaviour.ThrowsSynchronously);
        var writer = transport.WriterStream;
        var disconnected = 0;
        transport.Disconnected += (_, _) => Interlocked.Increment(ref disconnected);

        bridge.RaiseDisconnected();
        Assert.Equal(1, disconnected);

        // Resize during the outage is remembered for reattach, not thrown.
        var resizeThrown = Record.Exception(() => transport.Resize(120, 40));
        Assert.Null(resizeThrown);

        var thrown = Record.Exception(transport.Dispose);

        Assert.Null(thrown);
        Assert.Equal(0, bridge.DetachAttempts);
        Assert.Throws<ObjectDisposedException>(() => writer.Write(new byte[] { 1 }, 0, 1));
    }

    [Fact]
    public async Task Kill_WhileTheBridgeIsDown_IsDeferred_AndReplayedOnTheNextBridge()
    {
        // Kill used to return silently when the bridge was gone, so a close issued during a VPN
        // blip was DROPPED — and the reattach (with takeover) then brought the session back
        // alive, while PtySession.Dispose spent its 1s exit wait on a session nobody had asked to
        // end. Resize already caches for exactly this reason; the close now does too.
        var (transport, bridge) = await StartAsync(DetachBehaviour.Succeeds);
        bridge.RaiseDisconnected();

        var thrown = Record.Exception(transport.Kill);

        Assert.Null(thrown);
        Assert.DoesNotContain("session.close", bridge.Requests);

        var next = new FakeBridge(DetachBehaviour.Succeeds);
        Assert.True(await transport.FlushPendingKillAsync(next));
        Assert.Contains("session.close", next.Requests);

        // Owed once, delivered once.
        Assert.False(await transport.FlushPendingKillAsync(next));
    }

    [Fact]
    public async Task Kill_WithALiveBridge_SendsImmediately_AndOwesNothing()
    {
        var (transport, bridge) = await StartAsync(DetachBehaviour.Succeeds);

        transport.Kill();

        Assert.Contains("session.close", bridge.Requests);
        Assert.False(await transport.FlushPendingKillAsync(bridge));
    }

    [Fact]
    public async Task Dispose_DuringAnOutage_StillDeliversTheDeferredClose_OnTheNextBridge()
    {
        // The deferral was defeated by the NORMAL ordering: PtySession.Dispose calls Kill() —
        // which correctly defers while the bridge is down — and then Dispose(), which
        // unsubscribed the BridgeReconnected that FlushPendingKillAsync hangs off. The close was
        // silently discarded, the daemon's PTY session survived the reconnect with no owner, and
        // it came back as a stale attachment the user could neither see nor stop.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        transport.Kill();
        transport.Dispose();

        var next = new FakeBridge(DetachBehaviour.Succeeds);
        manager.RaiseReconnected(ConnectionKey, next);

        Assert.Contains("session.close", next.Requests);

        // One-shot: a second reconnect must not re-close a session id that is long gone.
        var later = new FakeBridge(DetachBehaviour.Succeeds);
        manager.RaiseReconnected(ConnectionKey, later);
        Assert.DoesNotContain("session.close", later.Requests);
    }

    [Fact]
    public async Task Dispose_WithNothingOwed_SendsNoCloseOnALaterReconnect()
    {
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        transport.Dispose();

        var next = new FakeBridge(DetachBehaviour.Succeeds);
        manager.RaiseReconnected(ConnectionKey, next);

        Assert.DoesNotContain("session.close", next.Requests);
    }

    [Fact]
    public async Task Dispose_DuringAnInFlightReattach_LeavesNoHandlersOnTheNewBridge()
    {
        // VPN blip → BridgeReconnected → session.attach in flight → the user closes the tile.
        // Dispose saw _connection == null (OnDisconnected nulled it) so it unsubscribed nothing
        // from the NEW bridge; the reply then installed _connection with both handlers
        // permanently attached to the long-lived shared bridge — a disposed transport receiving
        // every notification for a session it no longer owns, and session.detach never sent.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        var next = new FakeBridge(DetachBehaviour.Succeeds)
        {
            AttachGate = new TaskCompletionSource<JsonRpcResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        manager.RaiseReconnected(ConnectionKey, next);
        Assert.Contains("session.attach", next.Requests);

        transport.Dispose();
        next.AttachGate.SetResult(FakeBridge.AttachOk());

        // The reattach continuation runs on the completing thread's continuation scheduler, and
        // it unsubscribes BEFORE it sends the detach — so wait for both, or this thread can wake
        // between the two statements and assert on a notification list that is one step behind.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        bool Settled()
        {
            lock (next.Notifications)
                return next.SubscriberCount == 0 && next.Notifications.Contains("session.detach");
        }
        while (!Settled() && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(0, next.SubscriberCount);
        Assert.Contains("session.detach", next.Notifications);
    }

    [Fact]
    public async Task FailedReattach_IsReportedAsUnverified_NotAsAnExitedProcess()
    {
        // "Could not VERIFY is not the same as dead." A refused takeover, a transient daemon
        // error, or an RPC an upgraded daemon does not recognise used to become
        // ProcessExited(-1) — and downstream an exit DELETES the session that is still running.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        var exits = 0;
        TransportDisconnectedEventArgs? unverified = null;
        transport.ProcessExited += (_, _) => Interlocked.Increment(ref exits);
        transport.SessionUnverified += (_, e) => unverified = e;

        var next = new FakeBridge(DetachBehaviour.Succeeds) { AttachError = "session is held elsewhere" };
        manager.RaiseReconnected(ConnectionKey, next);

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (unverified is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.NotNull(unverified);
        Assert.Equal(0, Volatile.Read(ref exits));
    }

    [Fact]
    public async Task ReattachBridgeThatDropsMidAttach_IsASecondLoss_AndTheNextReconnectStillAttaches()
    {
        // A link that flaps on its way back up: the manager hands over a bridge, session.attach
        // goes out on it, and the bridge dies before the daemon answers. That used to finalize —
        // unsubscribing from the very BridgeReconnected the manager raises seconds later.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        var unverified = 0;
        transport.SessionUnverified += (_, _) => Interlocked.Increment(ref unverified);

        var flapping = new FakeBridge(DetachBehaviour.Succeeds)
        {
            AttachGate = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        manager.RaiseReconnected(ConnectionKey, flapping);
        flapping.RaiseDisconnected();
        flapping.AttachGate.SetException(new IOException("channel closed"));

        // The failed attach has run its course once it has let go of the bridge it rode on.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (flapping.SubscriberCount != 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await Task.Delay(100);

        Assert.Equal(0, Volatile.Read(ref unverified));
        Assert.Equal(1, manager.ReconnectedSubscribers);
        Assert.Equal(1, manager.ReconnectFailedSubscribers);

        var good = new FakeBridge(DetachBehaviour.Succeeds);
        manager.RaiseReconnected(ConnectionKey, good);

        deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (good.SubscriberCount == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        lock (good.Requests) Assert.Contains("session.attach", good.Requests);
        Assert.Equal(2, good.SubscriberCount);
        Assert.Equal(0, Volatile.Read(ref unverified));
        Assert.Equal(0, manager.ReconnectFailedSubscribers);
    }

    [Fact]
    public async Task ReattachThatThrowsOnALiveBridge_IsStillReportedAsUnverified()
    {
        // No Disconnected from the bridge means nothing is reconnecting, so waiting for a next
        // reconnect would wait forever: this one keeps its verdict and its Retry.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        TransportDisconnectedEventArgs? unverified = null;
        transport.SessionUnverified += (_, e) => unverified = e;

        var next = new FakeBridge(DetachBehaviour.Succeeds)
        {
            AttachGate = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        manager.RaiseReconnected(ConnectionKey, next);
        next.AttachGate.SetException(new TimeoutException("no reply"));

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (unverified is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.NotNull(unverified);
    }

    [Fact]
    public async Task ExhaustedReconnect_IsReportedAsUnverified_NotAsAnExitedProcess()
    {
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();

        var exits = 0;
        TransportDisconnectedEventArgs? unverified = null;
        transport.ProcessExited += (_, _) => Interlocked.Increment(ref exits);
        transport.SessionUnverified += (_, e) => unverified = e;

        manager.RaiseReconnectFailed(ConnectionKey);

        Assert.NotNull(unverified);
        Assert.Equal(0, Volatile.Read(ref exits));
    }

    [Fact]
    public async Task ReconnectAbandonedByADisconnect_ReleasesTheWaiter_WithoutReportingUnverified()
    {
        // The user disconnected the host while it was reconnecting. The transport must stop
        // waiting for a verdict — but "Connection lost and reconnect gave up" on every pane of a
        // host the user chose to leave is a failure report for something that did not fail. It
        // ends where a disconnect of a CONNECTED host leaves it: no unverified, no exit, still
        // listening for a later reconnect.
        var (transport, bridge, manager) = await StartWithManagerAsync();
        bridge.RaiseDisconnected();
        Assert.Equal(1, manager.ReconnectFailedSubscribers);

        var exits = 0;
        var unverified = 0;
        transport.ProcessExited += (_, _) => Interlocked.Increment(ref exits);
        transport.SessionUnverified += (_, _) => Interlocked.Increment(ref unverified);

        manager.RaiseReconnectAbandoned(ConnectionKey);

        Assert.Equal(0, Volatile.Read(ref unverified));
        Assert.Equal(0, Volatile.Read(ref exits));
        Assert.Equal(0, manager.ReconnectFailedSubscribers); // released, not left waiting
        Assert.Equal(1, manager.ReconnectedSubscribers);     // a later reconnect still re-attaches

        transport.Dispose();
    }

    [Fact]
    public async Task SessionThatDiedWhileDisconnected_StillReportsAnExit()
    {
        // The other half of the same rule: alive:false is the daemon's own evidence, and that
        // one IS an exit. Without this pairing, "never report an exit" would be the new bug.
        var bridge = new FakeBridge(DetachBehaviour.Succeeds);
        var manager = new FakeManager(bridge);
        var transport = new WorkspacePtyTransport(manager, AnyConfig);
        await transport.StartAsync(new TransportStartOptions { Command = "sh", Cols = 80, Rows = 24 });
        bridge.RaiseDisconnected();

        var exitCode = int.MinValue;
        transport.ProcessExited += (_, code) => exitCode = code;

        var next = new DeadSessionBridge();
        manager.RaiseReconnected(ConnectionKey, next);

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (exitCode == int.MinValue && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Equal(7, exitCode);
    }

    /// <summary>Answers session.attach with the daemon's own proof that the process is gone.</summary>
    private sealed class DeadSessionBridge : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            using var doc = JsonDocument.Parse("{\"sessionId\":\"s1\",\"alive\":false,\"exitCode\":7}");
            return Task.FromResult(new JsonRpcResponse(1L, doc.RootElement.Clone(), null));
        }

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
