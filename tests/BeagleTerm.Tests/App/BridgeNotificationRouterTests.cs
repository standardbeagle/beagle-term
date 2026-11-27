using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Unit tests for <see cref="BridgeNotificationRouter"/>.
/// Focuses on the thread-safety contract of <see cref="BridgeNotificationRouter.WireIfNeeded"/>:
/// concurrent calls for the same bridge must result in exactly one subscription to
/// <see cref="ISessionBridge.NotificationReceived"/>. Double-subscription was the root cause
/// of duplicate sm.output/sm.complete events (papered over by frontend band-aid in dc1a953).
/// </summary>
public class BridgeNotificationRouterTests
{
    private static BridgeNotificationRouter CreateRouter(RecordingTransport transport)
    {
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var sender = new MessageSender(transport, jsonOptions);
        var map = new Dictionary<string, string> { ["sm.output"] = "sm:output" };
        return new BridgeNotificationRouter(sender, map);
    }

    [Fact]
    public void WireIfNeeded_ConcurrentCalls_SubscribesExactlyOnce()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        // Dedicated threads, NOT Task.Run: the Barrier requires all callerCount workers to
        // reach SignalAndWait at once. On the thread pool (capped near core count) the barrier
        // would block on the pool's ~1-2 threads/sec injection rate — ~50s before the actual
        // race even runs. Dedicated threads start immediately, so the contention is exercised
        // in milliseconds.
        const int callerCount = 64;
        using var barrier = new Barrier(callerCount);
        var threads = new Thread[callerCount];
        for (var i = 0; i < callerCount; i++)
        {
            threads[i] = new Thread(() =>
            {
                barrier.SignalAndWait();
                router.WireIfNeeded(bridge);
            }) { IsBackground = true };
            threads[i].Start();
        }
        foreach (var thread in threads)
            thread.Join();

        // Fire a single notification; if more than one subscription was installed,
        // the sender records the message multiple times.
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"sessionId\":\"s1\"}").RootElement);

        Assert.Single(transport.Snapshot());
    }

    [Fact]
    public void WireIfNeeded_SequentialCallsSameBridge_SubscribesOnce()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge);
        router.WireIfNeeded(bridge);
        router.WireIfNeeded(bridge);

        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"sessionId\":\"s1\"}").RootElement);

        Assert.Single(transport.Snapshot());
    }

    [Fact]
    public void WireIfNeeded_DifferentBridges_EachSubscribedOnce()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var b1 = new FakeBridge();
        var b2 = new FakeBridge();

        router.WireIfNeeded(b1);
        router.WireIfNeeded(b2);

        b1.FireNotification("sm.output", JsonDocument.Parse("{\"sessionId\":\"a\"}").RootElement);
        b2.FireNotification("sm.output", JsonDocument.Parse("{\"sessionId\":\"b\"}").RootElement);

        Assert.Equal(2, transport.Snapshot().Count);
    }

    // ── DESIGN-1a: correlation tuple injection ─────────────────────────────────────

    [Fact]
    public void WireIfNeeded_WithSessionManagerId_InjectsSessionIdWhenMissing()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge, sessionManagerId: "mgr-abc");

        // Notification that lacks sessionId — router must inject it.
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"exec-1\",\"output\":{}}").RootElement);

        var msg = Assert.Single(transport.Snapshot());
        var doc = JsonDocument.Parse(msg);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("mgr-abc", payload.GetProperty("sessionId").GetString());
        Assert.Equal("exec-1", payload.GetProperty("executionId").GetString());
    }

    [Fact]
    public void WireIfNeeded_WithSessionManagerId_PreservesExistingSessionId()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge, sessionManagerId: "mgr-abc");

        // Notification already contains sessionId from session server — server value wins.
        bridge.FireNotification("sm.output",
            JsonDocument.Parse("{\"sessionId\":\"server-sid\",\"executionId\":\"exec-2\"}").RootElement);

        var msg = Assert.Single(transport.Snapshot());
        var doc = JsonDocument.Parse(msg);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("server-sid", payload.GetProperty("sessionId").GetString());
    }

    [Fact]
    public void WireIfNeeded_WithSessionManagerId_InjectsSessionIdOnEachNotification()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge, sessionManagerId: "mgr-xyz");

        // Fire two notifications — both must carry sessionId.
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e1\"}").RootElement);
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e2\"}").RootElement);

        var msgs = transport.Snapshot();
        Assert.Equal(2, msgs.Count);
        foreach (var raw in msgs)
        {
            var payload = JsonDocument.Parse(raw).RootElement.GetProperty("payload");
            Assert.Equal("mgr-xyz", payload.GetProperty("sessionId").GetString());
        }
    }

    [Fact]
    public void ASecondManagerOnTheSameBridge_StopsInjection_RatherThanLabelItsOutputAsTheFirsts()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge, sessionManagerId: "mgr-first-tab");
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-first-tab");
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e1\"}").RootElement);
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-second-tab");
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e2\"}").RootElement);
        bridge.FireNotification("sm.output",
            JsonDocument.Parse("{\"sessionId\":\"mgr-second-tab\",\"executionId\":\"e3\"}").RootElement);

        var payloads = transport.Snapshot()
            .Select(raw => JsonDocument.Parse(raw).RootElement.GetProperty("payload")).ToList();
        Assert.Equal("mgr-first-tab", payloads[0].GetProperty("sessionId").GetString());
        Assert.False(payloads[1].TryGetProperty("sessionId", out _));
        Assert.Equal("mgr-second-tab", payloads[2].GetProperty("sessionId").GetString());
    }

    [Fact]
    public void AHostWideNotice_IsSentOncePerLiveManagerOnTheBridge()
    {
        var transport = new RecordingTransport();
        var router = new BridgeNotificationRouter(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new Dictionary<string, string> { ["server.shuttingDown"] = "sm:daemon-stopped" },
            hostWideMethods: new HashSet<string> { "server.shuttingDown" },
            isLive: id => id != "mgr-closed");
        var bridge = new FakeBridge();
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-closed");
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-tab-1");
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-tab-2");

        bridge.FireNotification("server.shuttingDown", JsonDocument.Parse("{\"reason\":\"stop\"}").RootElement);

        var told = transport.Snapshot()
            .Select(raw => JsonDocument.Parse(raw).RootElement.GetProperty("payload"))
            .Select(payload => (payload.GetProperty("sessionId").GetString(), payload.GetProperty("reason").GetString()))
            .ToList();
        Assert.Equal(new[] { ("mgr-tab-1", "stop"), ("mgr-tab-2", "stop") }, told);
    }

    /// <summary>
    /// A cancelled or abandoned execution is told apart from a finished one by the daemon's own
    /// <c>cancelled</c> / <c>abandoned</c> flags on <c>sm.complete</c>; they must cross this hop.
    /// </summary>
    [Fact]
    public void SmComplete_ForwardsCancelledAndAbandoned()
    {
        var transport = new RecordingTransport();
        var router = new BridgeNotificationRouter(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new Dictionary<string, string> { ["sm.complete"] = "sm:complete" });
        var bridge = new FakeBridge();
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");

        bridge.FireNotification("sm.complete", JsonDocument.Parse(
            "{\"executionId\":\"e1\",\"exitCode\":-1,\"cancelled\":true,\"abandoned\":true}").RootElement);

        var payload = JsonDocument.Parse(Assert.Single(transport.Snapshot())).RootElement.GetProperty("payload");
        Assert.True(payload.GetProperty("cancelled").GetBoolean());
        Assert.True(payload.GetProperty("abandoned").GetBoolean());
        Assert.Equal(-1, payload.GetProperty("exitCode").GetInt32());
        Assert.Equal("mgr-a", payload.GetProperty("sessionId").GetString());
    }

    /// <summary>
    /// B1: the repository identity and its sequence ride <c>sm.complete</c> beside the cwd, and the
    /// GUI passes them through untouched — the page's Projects lens reads them as the daemon wrote them.
    /// </summary>
    [Fact]
    public void SmComplete_ForwardsRepoIdentityAndSequence()
    {
        var transport = new RecordingTransport();
        var router = new BridgeNotificationRouter(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new Dictionary<string, string> { ["sm.complete"] = "sm:complete" });
        var bridge = new FakeBridge();
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");

        bridge.FireNotification("sm.complete", JsonDocument.Parse(
            "{\"executionId\":\"e1\",\"exitCode\":0,\"cwd\":\"/w/app/src\",\"repoSeq\":7," +
            "\"repo\":{\"state\":\"repo\",\"root\":\"/w/app\",\"mainRoot\":\"/w/app\",\"branch\":\"main\"," +
            "\"isLinkedWorktree\":false,\"originUrl\":\"github.com/Acme/App\",\"detached\":false}}").RootElement);

        var payload = JsonDocument.Parse(Assert.Single(transport.Snapshot())).RootElement.GetProperty("payload");
        Assert.Equal(7, payload.GetProperty("repoSeq").GetInt64());
        var repo = payload.GetProperty("repo");
        Assert.Equal("repo", repo.GetProperty("state").GetString());
        Assert.Equal("/w/app", repo.GetProperty("root").GetString());
        Assert.Equal("main", repo.GetProperty("branch").GetString());
        Assert.Equal("github.com/Acme/App", repo.GetProperty("originUrl").GetString());
        Assert.Equal("/w/app/src", payload.GetProperty("cwd").GetString());
    }

    // ── Forgetting: a manager that leaves must not keep the bridge ambiguous ───────

    /// <summary>
    /// Ids were never removed from a bridge's entry, so once a second tab had shared a host the
    /// bridge stayed "ambiguous" forever — after that tab disconnected, the remaining tab's
    /// notifications still went out with no session id.
    /// </summary>
    [Fact]
    public void AManagerThatUnregisters_IsForgotten_AndInjectionResumesForTheOneLeft()
    {
        var transport = new RecordingTransport();
        var registry = new SessionTransportRegistry();
        var router = new BridgeNotificationRouter(
            new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new Dictionary<string, string> { ["sm.output"] = "sm:output" },
            registry: registry);
        var bridge = new FakeBridge();
        registry.Register("mgr-a", new WslTransportConfig { Distro = "Ubuntu" });
        registry.Register("mgr-b", new WslTransportConfig { Distro = "Ubuntu" });
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-b");

        registry.Unregister("mgr-b");
        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e1\"}").RootElement);

        var payload = JsonDocument.Parse(Assert.Single(transport.Snapshot())).RootElement.GetProperty("payload");
        Assert.Equal("mgr-a", payload.GetProperty("sessionId").GetString());
    }

    /// <summary>
    /// A reconnect hands a manager a NEW bridge. Its id stayed on the old one, which then still
    /// counted it — a manager is served by one bridge at a time.
    /// </summary>
    [Fact]
    public void AManagerWiredOnANewBridge_LeavesItsOldOne()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var old = new FakeBridge();
        var replacement = new FakeBridge();
        router.WireIfNeeded(old, sessionManagerId: "mgr-a");
        router.WireIfNeeded(old, sessionManagerId: "mgr-b");

        router.WireIfNeeded(replacement, sessionManagerId: "mgr-b");
        old.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e1\"}").RootElement);

        var payload = JsonDocument.Parse(Assert.Single(transport.Snapshot())).RootElement.GetProperty("payload");
        Assert.Equal("mgr-a", payload.GetProperty("sessionId").GetString());
    }

    /// <summary>A dead bridge is dropped and unsubscribed, not held for the life of the GUI.</summary>
    [Fact]
    public void ADisconnectedBridge_IsUnwired()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");

        bridge.FireDisconnected();

        Assert.Equal(0, bridge.NotificationSubscribers);
        Assert.Equal(0, bridge.DisconnectedSubscribers);
        // Wired afresh — once — if a caller brings it back.
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");
        router.WireIfNeeded(bridge, sessionManagerId: "mgr-a");
        Assert.Equal(1, bridge.NotificationSubscribers);
    }

    [Fact]
    public void WireIfNeeded_WithNullSessionManagerId_ForwardsNotificationUnchanged()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge, sessionManagerId: null);

        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"executionId\":\"e3\"}").RootElement);

        var msg = Assert.Single(transport.Snapshot());
        var payload = JsonDocument.Parse(msg).RootElement.GetProperty("payload");
        // No sessionId injected — field must be absent.
        Assert.False(payload.TryGetProperty("sessionId", out _));
    }

    [Fact]
    public void WireIfNeeded_ParameterlessOverload_ForwardsNotificationUnchanged()
    {
        // The no-arg WireIfNeeded() is a backward-compat shim; verify it still works
        // without injection (same as null sessionManagerId).
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridge = new FakeBridge();

        router.WireIfNeeded(bridge);

        bridge.FireNotification("sm.output", JsonDocument.Parse("{\"sessionId\":\"s-existing\"}").RootElement);

        var msg = Assert.Single(transport.Snapshot());
        var payload = JsonDocument.Parse(msg).RootElement.GetProperty("payload");
        Assert.Equal("s-existing", payload.GetProperty("sessionId").GetString());
    }

    /// <summary>
    /// A bridge closed deliberately (a disconnect, a connect replacing a stale connection) never
    /// raises Disconnected — the read loop is unsubscribed first — so its entry, subscriptions and
    /// the bridge object itself stayed in the table for the life of the window, one per disconnect.
    /// </summary>
    [Fact]
    public void DeliberatelyClosedBridge_IsUnwired_AndReleased()
    {
        var transport = new RecordingTransport();
        var router = CreateRouter(transport);
        var bridges = Enumerable.Range(0, 5).Select(_ => new FakeBridge()).ToList();
        foreach (var b in bridges) router.WireIfNeeded(b, sessionManagerId: Guid.NewGuid().ToString());
        Assert.Equal(5, router.WiredBridgeCount);

        foreach (var b in bridges) b.FireClosed();

        Assert.Equal(0, router.WiredBridgeCount);
        Assert.All(bridges, b =>
        {
            Assert.Equal(0, b.NotificationSubscribers);
            Assert.Equal(0, b.DisconnectedSubscribers);
            Assert.Equal(0, b.ClosedSubscribers);
        });
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived;

        public void Send(string message) => _messages.Enqueue(message);
        public List<string> Snapshot() => _messages.ToList();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }

    private sealed class FakeBridge : ISessionBridge
    {
        public string Host => "fake";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public event EventHandler? Closed;

        public int NotificationSubscribers => NotificationReceived?.GetInvocationList().Length ?? 0;
        public int DisconnectedSubscribers => Disconnected?.GetInvocationList().Length ?? 0;
        public int ClosedSubscribers => Closed?.GetInvocationList().Length ?? 0;

        /// <summary>A deliberate close: no Disconnected, only Closed (as Dispose raises it).</summary>
        public void FireClosed() => Closed?.Invoke(this, EventArgs.Empty);

        public void FireNotification(string method, JsonElement @params)
        {
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, @params));
        }

        public void FireDisconnected()
            => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("gone"));

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose()
        {
            _ = Disconnected; // suppress unused-event warning
        }
    }
}
