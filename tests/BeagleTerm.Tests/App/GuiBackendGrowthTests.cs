using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.App;
using BeagleTerm.App.Browser;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.PowerShell;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Things the GUI backend keyed by an id that came and went, and never let go of. Each case pins
/// the release (or the cap) that bounds one table; without it the count only ever grows.
/// </summary>
public sealed class GuiBackendGrowthTests
{
    private sealed class NullTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private static MessageSender Sender() =>
        new(new NullTransport(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonRpcResponse Ok(string json) =>
        new(1L, JsonDocument.Parse(json).RootElement.Clone(), null);

    // ── SessionManagerRetirement ────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"known":false}""", true)]
    [InlineData("""{"known":true}""", false)]
    [InlineData("""{}""", false)]
    [InlineData("""{"known":"false"}""", false)]
    public void ProvesAbsent_OnlyForAnExplicitKnownFalse(string json, bool expected)
        => Assert.Equal(expected, SessionManagerRetirement.ProvesAbsent(Ok(json)));

    [Fact]
    public void ProvesAbsent_NeverForAnError()
        => Assert.False(SessionManagerRetirement.ProvesAbsent(
            new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "boom"))));

    [Fact]
    public async Task RetireIfGone_RetiresAManagerTheDaemonDoesNotHold()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-gone", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""{"known":false}"""));
        bridge.ResponseQueue.Enqueue(Ok("""{"processes":[{"processId":"p-1","sessionManagerId":"sm-other"}]}"""));

        Assert.True(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-gone")
            .WaitAsync(TestTimeouts.Hang));

        Assert.False(registry.TryGet("sm-gone", out _));
        Assert.Equal(["sm.reconcile", "process.listActivity"], bridge.SentRequests.Select(r => r.Method));
    }

    [Fact]
    public async Task RetireIfGone_ADaemonWithoutTheProcessList_RetiresAsBefore()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-gone", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""{"known":false}"""));
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, "no")));

        Assert.True(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-gone")
            .WaitAsync(TestTimeouts.Hang));
        Assert.False(registry.TryGet("sm-gone", out _));
    }

    [Fact]
    public async Task RetireIfGone_AProcessListThatProvesNothing_KeepsTheManager()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-maybe", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""{"known":false}"""));
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "boom")));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-maybe")
            .WaitAsync(TestTimeouts.Hang));
        Assert.True(registry.TryGet("sm-maybe", out _));
    }

    [Fact]
    public async Task RetireIfGone_TerminalsStillRunUnderTheId_KeepsTheManager()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-orphan", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""{"known":false}"""));
        bridge.ResponseQueue.Enqueue(Ok("""{"processes":[{"processId":"p-1","sessionManagerId":"sm-orphan"}]}"""));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-orphan")
            .WaitAsync(TestTimeouts.Hang));
        Assert.True(registry.TryGet("sm-orphan", out _));
    }

    /// <summary>The daemon has yet to take over terminals a crashed one left: whose they are is not known, so nothing is gone.</summary>
    [Theory]
    [InlineData("""{"ids":["p-1"],"unnamed":false}""")]
    [InlineData("""{"ids":[],"unnamed":true}""")]
    public async Task RetireIfGone_TerminalsAreStillToBeTakenOver_KeepsTheManager(string stillRunning)
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-left", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok($$"""{"known":false,"stillRunning":{{stillRunning}}}"""));
        bridge.ResponseQueue.Enqueue(Ok("""{"processes":[]}"""));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-left")
            .WaitAsync(TestTimeouts.Hang));
        Assert.True(registry.TryGet("sm-left", out _));
    }

    // ── Orphaned terminals at restore ───────────────────────────────────────────

    [Fact]
    public async Task OrphanedTerminals_ARecordedTerminalLiveUnderAnUnheldManager_IsListedRunning()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""
            {"processes":[
              {"processId":"p-orphan-1","sessionManagerId":"sm-gone"},
              {"processId":"p-orphan-2","sessionManagerId":"sm-gone"},
              {"processId":"p-unrecorded","sessionManagerId":"sm-gone"}]}
            """));
        var list = Ok("""{"processes":[{"id":"p-listed","state":"running"}],"daemonInstanceId":"d-1"}""").Result!.Value;
        RecordedSession[] records = [new("p-listed", "d-0"), new("p-orphan-1", "d-0"), new("p-orphan-2", "d-0"), new("p-dead", "d-0")];

        var merged = await SmQueryRelay.WithOrphanedTerminalsAsync(bridge, list, records).WaitAsync(TestTimeouts.Hang);

        var ids = merged.GetProperty("processes").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Equal(["p-listed", "p-orphan-1", "p-orphan-2"], ids);
        Assert.Equal("d-1", merged.GetProperty("daemonInstanceId").GetString());
        Assert.Equal(["process.listActivity"], bridge.SentRequests.Select(r => r.Method));
        var verdicts = SessionReconciler.FromProcessList(merged, records, null);
        Assert.Equal(ReconcileVerdict.IsAlive, verdicts["p-orphan-1"]);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(verdicts["p-dead"]);
    }

    /// <summary>
    /// Live upgrade, then restore (the tablet, 2026-12-19). A <c>/claude</c> started inline in a local PowerShell ran
    /// under the shell's manager of that time; the shell later got a new manager, and every live upgrade since rebuilt
    /// the old one for that terminal alone. The record still named the daemon it was spawned on. Restore asked the
    /// shell's CURRENT manager, which does not list it, and the record's daemon was not the one answering — so a live,
    /// idle claude was reported "lost · daemon restarted" and its desktop row read "1 failed". The daemon still runs
    /// it, under a manager it holds: that is alive, never a casualty.
    /// </summary>
    [Fact]
    public async Task OrphanedTerminals_LiveUpgradeThenRestore_ATerminalUnderAnotherHeldManager_IsAlive()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""
            {"processes":[
              {"processId":"p-claude","sessionManagerId":"sm-shell-before"},
              {"processId":"p-other","sessionManagerId":"sm-shell-now"}]}
            """));
        // The shell's current manager, on the successor daemon: it lists only what it started itself.
        var list = Ok("""{"processes":[{"id":"p-other","state":"running"}],"daemonInstanceId":"d-successor"}""").Result!.Value;
        RecordedSession[] records = [new("p-claude", "d-before-upgrade")];

        Assert.IsType<ReconcileVerdict.DaemonRestarted>(SessionReconciler.FromProcessList(list, records, null)["p-claude"]);

        var merged = await SmQueryRelay.WithOrphanedTerminalsAsync(bridge, list, records).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(ReconcileVerdict.IsAlive, SessionReconciler.FromProcessList(merged, records, null)["p-claude"]);
        // No manager probe: a process the daemon lists live is live, whoever holds its manager.
        Assert.Equal(["process.listActivity"], bridge.SentRequests.Select(r => r.Method));
    }

    [Fact]
    public async Task OrphanedTerminals_AProcessListThatProvesNothing_ClaimsNothing()
    {
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(new JsonRpcResponse(1L, null, new JsonRpcError(-32603, "boom")));
        var list = Ok("""{"processes":[],"daemonInstanceId":"d-1"}""").Result!.Value;

        var merged = await SmQueryRelay.WithOrphanedTerminalsAsync(bridge, list, [new("p-1", "d-0")])
            .WaitAsync(TestTimeouts.Hang);

        Assert.Empty(merged.GetProperty("processes").EnumerateArray());
    }

    [Fact]
    public async Task OrphanedTerminals_NothingMissing_AsksNothing()
    {
        var bridge = new FakeBridge();
        var list = Ok("""{"processes":[{"id":"p-1","state":"running"}]}""").Result!.Value;

        await SmQueryRelay.WithOrphanedTerminalsAsync(bridge, list, [new("p-1", null)]).WaitAsync(TestTimeouts.Hang);

        Assert.Empty(bridge.SentRequests);
    }

    [Fact]
    public async Task RetireIfGone_KeepsAManagerTheDaemonStillHolds()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-shared", new LocalTransportConfig());
        var bridge = new FakeBridge();
        bridge.ResponseQueue.Enqueue(Ok("""{"known":true}"""));

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-shared")
            .WaitAsync(TestTimeouts.Hang));

        Assert.True(registry.TryGet("sm-shared", out _));
    }

    [Fact]
    public async Task RetireIfGone_AnUnansweredProbe_KeepsTheManager()
    {
        var registry = new SessionTransportRegistry();
        registry.Register("sm-unknown", new LocalTransportConfig());
        var gate = new TaskCompletionSource();
        gate.SetException(new IOException("bridge dropped"));
        var bridge = new FakeBridge { RequestGate = gate };

        Assert.False(await SessionManagerRetirement.RetireIfGoneAsync(registry, bridge, "sm-unknown")
            .WaitAsync(TestTimeouts.Hang));

        Assert.True(registry.TryGet("sm-unknown", out _));
    }

    [Fact]
    public void FollowRegistry_ARetiredId_TakesItsBridgeContextAndAgentRoutesWithIt()
    {
        var managers = new FakeBridgeManager();
        using var contexts = new SessionContextManager(managers, managers);
        var registry = new SessionTransportRegistry();
        var config = new WslTransportConfig { Distro = "Ubuntu" };
        contexts.RegisterBridgeSession("sm-1", config);
        registry.Register("sm-1", config);
        var alsoRetired = new List<string>();

        using (SessionManagerRetirement.FollowRegistry(registry, contexts, alsoRetired.Add))
        {
            Assert.Equal(1, contexts.Count);
            registry.Unregister("sm-1");
            Assert.Equal(0, contexts.Count);
            Assert.Equal(["sm-1"], alsoRetired);
        }

        // Disposed: a later retirement is no longer followed (a GUI reconnect's old router).
        contexts.RegisterBridgeSession("sm-2", config);
        registry.Register("sm-2", config);
        registry.Unregister("sm-2");
        Assert.Equal(1, contexts.Count);
        Assert.Equal(["sm-1"], alsoRetired);
    }

    [Fact]
    public void FollowRegistry_AConnectedManagerHasAContext_AndARetiredOneHasNone()
    {
        var managers = new FakeBridgeManager();
        using var contexts = new SessionContextManager(managers, managers);
        var registry = new SessionTransportRegistry();
        registry.Register("sm-tile", new WslTransportConfig { Distro = "Ubuntu" });

        using (SessionManagerRetirement.FollowRegistry(registry, contexts, _ => { }))
        {
            var context = Assert.IsType<BridgeSessionContext>(contexts.TryGetContext("sm-tile"));
            registry.Unregister("sm-tile");
            Assert.True(context.IsDisposed);
            Assert.Null(contexts.TryGetContext("sm-tile"));
            Assert.Equal(0, contexts.Count);
        }

        registry.Register("sm-later", new WslTransportConfig { Distro = "Ubuntu" });
        Assert.Null(contexts.TryGetContext("sm-later"));
    }

    // ── Desktop shutdown retires the ids it stopped ─────────────────────────────

    private static DesktopSnapshot DetachedDesktop(string processId) =>
        new("detached", "Detached", 0, false, null, DateTime.UtcNow,
            [new ProcessSnapshot(processId, "PS", "powershell", null, null, "local", null, null, "running", true, 0)],
            DetachedAt: DateTime.UtcNow);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Shutdown_RetiresTheBoundManager_OnlyWhenTheDaemonProvesItGone(bool stillKnown, bool expectRegistered)
    {
        var manager = new FakeBridgeManager();
        var registry = new SessionTransportRegistry();
        registry.Register("stale-manager", new LocalTransportConfig());
        manager.Bridge.ResponseQueue.Enqueue(Ok("""{"stopped":true,"found":true}"""));
        manager.Bridge.ResponseQueue.Enqueue(Ok(stillKnown ? """{"known":true}""" : """{"known":false}"""));
        // Not held: the retirement then asks whether any terminal still runs under it (none does).
        manager.Bridge.ResponseQueue.Enqueue(Ok("""{"processes":[]}"""));

        var outcome = await new DesktopShutdown(manager, new TransportResolver(manager, manager), registry)
            .StopAsync(DetachedDesktop("durable-owner"), [new("durable-owner", null, "stale-manager")])
            .WaitAsync(TestTimeouts.Hang);
        // Retirement waits for the owner's daemon to have answered the shutdown (LayoutHandler).
        await outcome.RetireAsync().WaitAsync(TestTimeouts.Hang);

        Assert.Contains(manager.Bridge.SentRequests, r => r.Method == "sm.reconcile");
        Assert.Equal(expectRegistered, registry.TryGet("stale-manager", out _));
    }

    // ── Bridges report a deliberate close exactly once ──────────────────────────

    [Fact]
    public void WorkspaceConnection_Dispose_RaisesClosedOnce()
    {
        var connection = new WorkspaceConnection(new WorkspaceTransportConfig { Hostname = "devbox" });
        var closed = 0;
        ((ISessionBridge)connection).Closed += (_, _) => closed++;

        connection.Dispose();
        connection.Dispose();

        Assert.Equal(1, closed);
    }

    // ── Port forwarding lets go of a closed connection ──────────────────────────

    [Fact]
    public void PortForward_AClosedConnection_DropsItsService_AndTheLastWatcherLeavingForgetsTheKey()
    {
        var registry = new SessionTransportRegistry();
        var hostConfig = new WorkspaceTransportConfig { Hostname = "devbox" };
        registry.Register("sm-ssh", hostConfig);
        var manager = new WorkspaceConnectionManager();
        try
        {
            using var store = TempStore.Create();
            using var handler = new PortForwardMessageHandler(Sender(), registry, manager, new SessionStoreForwardPolicyStore(store));
            var connection = new WorkspaceConnection(hostConfig);
            handler.StartServiceForTest("sm-ssh", "me@devbox:22", connection);
            Assert.Equal((1, 0, 1), handler.Counts);

            connection.Dispose();

            // The service (and the dead connection it pinned) is gone; the owner is remembered
            // so a reconnect of that key can rebuild it.
            Assert.Equal((0, 1, 1), handler.Counts);

            registry.Unregister("sm-ssh");
            Assert.Equal((0, 0, 0), handler.Counts);
        }
        finally
        {
            manager.Dispose();
        }
    }

    // ── Desktop routing tables forget a shut-down desktop's contents ────────────

    private sealed class ListingDaemon : ISessionBridge
    {
        public string Host => "fake";
        public string DesktopsJson { get; set; } = "[]";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.FromResult(method == "desktop.list"
                ? Ok($$"""{"daemonInstanceId":"d","desktops":{{DesktopsJson}}}""")
                : Ok("""{"ok":true}"""));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public async Task DaemonDesktopBackend_Shutdown_ForgetsTheDesktopsProcessesAndAttachments()
    {
        var remote = new ListingDaemon
        {
            DesktopsJson = """[{"id":"far","name":"far","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[{"id":"p-far","name":"n","type":"pty","state":"running","isForeground":false,"sortOrder":0}],"attachments":[]}]""",
        };
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(remote));

        await backend.GetLayoutAsync("workspace://me@host:22");
        await backend.AddProcessAsync("far", new DesktopProcess { Id = "p-added", DesktopId = "far", Name = "n", Type = "pty" });
        await backend.RecordAttachmentAsync("far", "e1", "editor", null, null, null, null, null, null);
        Assert.Equal((1, 2, 1), backend.RoutingCounts);

        // No expected snapshot: what was added after the listing must still be forgotten.
        await backend.ShutdownAsync("far", null);

        Assert.Equal((0, 0, 0), backend.RoutingCounts);
    }

    /// <summary>
    /// A full listing is the host's truth. A desktop shut down while this backend was not listening
    /// used to stay in its rows — and so in the directory it publishes to every daemon — forever:
    /// half of the duplicate "buildhost2" in <c>bctl desktop list</c>.
    /// </summary>
    [Fact]
    public async Task DaemonDesktopBackend_AListing_ForgetsADesktopTheHostNoLongerHas()
    {
        const string Row = """{"id":"ID","name":"buildhost2","sortOrder":0,"isActive":false,"createdAt":"2026-10-23T00:00:00Z","processes":[],"attachments":[]}""";
        var remote = new ListingDaemon { DesktopsJson = "[" + Row.Replace("ID", "old") + "," + Row.Replace("ID", "new") + "]" };
        var backend = new DaemonDesktopBackend((_, _) => Task.FromResult<ISessionBridge>(remote));

        await backend.GetLayoutAsync("workspace://me@host:22");
        Assert.Equal(2, backend.DirectoryFor(null).Count);

        remote.DesktopsJson = "[" + Row.Replace("ID", "new") + "]";
        await backend.GetLayoutAsync("workspace://me@host:22");

        var entry = Assert.Single(backend.DirectoryFor(null));
        Assert.Equal("new", JsonSerializer.SerializeToElement(entry).GetProperty("id").GetString());
    }

    // ── PTY markers go with a closed session ────────────────────────────────────

    [Fact]
    public void PtyEventCoordinator_ClosingASession_ForgetsItsMarkers()
    {
        using var ptyManager = new PtySessionManager();
        using var coordinator = new PtyEventCoordinator(ptyManager, (_, _) => { }, _ => { });
        ptyManager.AdoptForTest(new PtySession("s1"));
        coordinator.MarkPtyCreatedSent("s1");
        coordinator.BackgroundedPtySessions["s1"] = true;

        Assert.True(ptyManager.CloseSession("s1"));

        Assert.Empty(coordinator.PtyCreatedSent);
        Assert.Empty(coordinator.BackgroundedPtySessions);
    }

    // ── Background processes are capped, completed ones first ───────────────────

    [Fact]
    public void BackgroundProcesses_AreCapped_EvictingCompletedBeforeRunning()
    {
        var manager = new BackgroundProcessManager();
        var running = manager.Create("running", "sleep 1000", "s");
        for (var i = 0; i < BackgroundProcessManager.MaxProcesses * 2; i++)
        {
            var p = manager.Create($"done-{i}", "echo", "s");
            manager.Complete(p.Id, 0);
        }

        Assert.Equal(BackgroundProcessManager.MaxProcesses, manager.Count);
        Assert.NotNull(manager.Get(running.Id));
    }

    [Fact]
    public void BackgroundProcesses_AllRunning_StillStayWithinTheCap()
    {
        var manager = new BackgroundProcessManager();
        for (var i = 0; i < BackgroundProcessManager.MaxProcesses + 10; i++)
            manager.Create($"r-{i}", "sleep", "s");

        Assert.Equal(BackgroundProcessManager.MaxProcesses, manager.Count);
    }

    // ── A line that never ends is not held forever ──────────────────────────────

    [Fact]
    public void PtyStreamMonitor_ALineWithNoEnd_IsBoundedAndNothingIsLost()
    {
        var monitor = new PtyStreamMonitor();
        var emitted = 0;
        monitor.RichOutput += s => emitted += s.Length;

        const int chunks = 100, chunk = 1000;
        var dots = new string('x', chunk);
        for (var i = 0; i < chunks; i++)
        {
            monitor.ProcessOutput(dots);
            Assert.True(monitor.PendingLength <= PtyStreamMonitor.MaxPendingChars,
                $"pending {monitor.PendingLength} after chunk {i}");
        }

        Assert.Equal(TerminalMode.Rich, monitor.CurrentMode);
        Assert.Equal(chunks * chunk, emitted + monitor.PendingLength);
    }

    // ── Browser proxies are capped, least recently used goes first ──────────────

    [Fact]
    public void BrowserHub_ManyOrigins_KeepsAtMostTheCap_AndTheRecentlyUsedOneSurvives()
    {
        using var hub = new BrowserHub(Sender());
        var first = hub.Resolve("http://127.0.0.1:1000/");
        for (var i = 1; i < BrowserHub.MaxProxies; i++)
            hub.Resolve($"http://127.0.0.1:{1000 + i}/");
        Assert.Equal(BrowserHub.MaxProxies, hub.ProxyCount);

        // Touch the first origin, then push past the cap: the next-oldest goes, not this one.
        hub.Resolve("http://127.0.0.1:1000/again");
        for (var i = 0; i < 5; i++)
            hub.Resolve($"http://127.0.0.1:{2000 + i}/");

        Assert.Equal(BrowserHub.MaxProxies, hub.ProxyCount);
        Assert.Equal(new Uri(first.ProxyUrl).Port, new Uri(hub.Resolve("http://127.0.0.1:1000/").ProxyUrl).Port);
    }

    // ── ACP routes go with a retired session manager ────────────────────────────

    [Fact]
    public void Acp_RetiringASessionManager_ForgetsOnlyTheSessionsHostedOnIt()
    {
        var managers = new FakeBridgeManager();
        using var contexts = new SessionContextManager(managers, managers);
        using var handler = new AcpMessageHandler(Sender(), new AcpService(), contexts);
        handler.RecordSessionHostForTest("chat-1", "sm-gone");
        handler.RecordSessionHostForTest("chat-2", "sm-gone");
        handler.RecordSessionHostForTest("chat-3", "sm-live");

        handler.OnSessionManagerRetired("sm-gone");

        Assert.Equal(1, handler.SessionHostCountForTest);
    }
}

/// <summary>PerfTrace is process-global, so these run with the other PerfTrace tests, alone.</summary>
[Collection("PerfTrace")]
public sealed class PerfTraceGrowthTests : IDisposable
{
    public PerfTraceGrowthTests()
    {
        PerfTrace.SetEnabled(true);
        PerfTrace.Reset();
    }

    public void Dispose()
    {
        PerfTrace.SetEnabled(null);
        PerfTrace.Reset();
    }

    [Fact]
    public void ManyDistinctKeys_AreCappedAtTheBucketLimit_AndNoSampleIsLost()
    {
        const int keys = 5_000;
        for (var i = 0; i < keys; i++)
            PerfTrace.Record($"op.{i % 200}", 10, $"key-{i}");

        Assert.True(PerfTrace.BucketCount <= PerfTrace.MaxBuckets + PerfTrace.OverflowHeadroom + 1,
            $"{PerfTrace.BucketCount} buckets");
        Assert.Equal(keys, PerfTrace.Snapshot().Sum(s => s.Count));
    }

    [Fact]
    public void ARing_StartsSmall_AndGrowsOnlyToItsCapacity()
    {
        PerfTrace.Record("op.small", 10);
        Assert.Equal(64, PerfTrace.RingCapacityFor("op.small"));

        for (var i = 0; i < PerfTrace.RingCapacity * 2; i++)
            PerfTrace.Record("op.big", 10);
        Assert.Equal(PerfTrace.RingCapacity, PerfTrace.RingCapacityFor("op.big"));
    }

    private sealed class FakeTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived;
        public void Send(string message) { }
        public void Receive(string message) => MessageReceived?.Invoke(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    [Fact]
    public void Dispatcher_UnregisteredTypes_ShareOneBucket()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);
        dispatcher.RegisterHandler("known:type", _ => Task.CompletedTask);

        for (var i = 0; i < 1_000; i++)
            transport.Receive("{\"type\":\"junk:" + i + "\",\"payload\":{}}");
        transport.Receive("""{"type":"known:type","payload":{}}""");

        var parseKeys = PerfTrace.Snapshot().Where(s => s.Op == "msg.parse").Select(s => s.Key).ToHashSet();
        Assert.Contains(MessageDispatcher.UnregisteredPerfKey, parseKeys);
        Assert.Contains("known:type", parseKeys);
        Assert.DoesNotContain(parseKeys, k => k?.StartsWith("junk:", StringComparison.Ordinal) == true);
    }
}
