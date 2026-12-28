using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Drain → Replace → Continue, from the window's backend: a spawn the daemon refuses as <c>draining</c> is HELD, not
/// failed, and sent again when the flow moves on — to the old daemon when the replace is cancelled, with the plan's
/// override when the user starts it now, and through the route (answered <c>session-manager-gone</c>, which the block
/// recovers by rebinding onto the new daemon) once the replacement is up.
/// </summary>
public sealed class DrainHoldTests
{
    private const string Spawn =
        """{ "sessionManagerId": "sm-1", "command": "claude --model opus", "cols": 80, "rows": 24, "cwd": "/home/u/work", "correlationId": "corr-1" }""";

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonRpcError Draining(string planId = "sd-1-abc", int working = 2)
        => new(-32050, "draining", Data($$"""{ "reason": "draining", "code": "draining", "planId": "{{planId}}", "working": {{working}}, "needsInput": 1, "daemonInstanceId": "d1" }"""));

    private sealed class Rig : IDisposable
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptedBridge Bridge = new();
        public readonly SessionTransportRegistry Registry = new();
        public readonly ReplaceFlows Flows;
        public readonly ProcessHandler Handler;
        public readonly Dictionary<string, Func<JsonElement, Task>> Routes = new();

        public Rig(TimeProvider? time = null)
        {
            Flows = new ReplaceFlows(time);
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Registry.Register("sm-1", new LocalTransportConfig());
            Handler = new ProcessHandler(sender, new StubBridgeManager(Bridge), Registry) { Flows = Flows };
            Handler.Register((t, h) => Routes[t] = h);
        }

        public Task SpawnAsync() => Routes["process:spawn"](JsonDocument.Parse(Spawn).RootElement);

        public async Task<HeldWork> HeldAsync()
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (DateTime.UtcNow < deadline)
            {
                if (Flows.Held() is [var h]) return h;
                await Task.Delay(10);
            }
            throw new TimeoutException("the spawn was never held");
        }

        public JsonElement Single(string type)
        {
            var found = Transport.Snapshot().Select(m => JsonDocument.Parse(m).RootElement.Clone())
                .Where(e => e.GetProperty("type").GetString() == type).ToArray();
            return Assert.Single(found).GetProperty("payload");
        }

        public void Dispose() => Handler.Dispose();
    }

    [Fact]
    public async Task ADrainingRefusal_IsHeld_AndACancelledReplace_StartsItOnTheOldDaemon()
    {
        using var rig = new Rig();
        rig.Bridge.Replies.Enqueue(Draining());
        rig.Bridge.Replies.Enqueue(null); // success

        var spawn = rig.SpawnAsync();
        var held = await rig.HeldAsync();

        Assert.Equal("local", held.Key);
        Assert.Equal("sd-1-abc", held.PlanId);
        Assert.Equal("claude", held.Request.Program);
        Assert.Equal("/home/u/work", held.Request.Cwd);
        Assert.Equal("corr-1", held.Request.CorrelationId);
        var flow = Assert.Single(rig.Flows.Flows());
        Assert.Equal(ReplaceFlowPhase.Drain, flow.Phase);
        Assert.Equal(2, flow.Working);
        Assert.Equal(1, flow.Held);
        // Held, not failed: nothing went to the page yet.
        Assert.DoesNotContain(rig.Transport.Snapshot(), m => m.Contains("process:error"));

        rig.Flows.Cancel("local");
        await spawn.WaitAsync(TestTimeouts.Hang);

        Assert.Equal("corr-1", rig.Single("process:spawned").GetProperty("correlationId").GetString());
        Assert.Empty(rig.Flows.Held());
        Assert.Equal(2, rig.Bridge.Sent.Count);
        Assert.False(rig.Bridge.Sent[1].ContainsKey("drainOverride"));
        Assert.Equal("/home/u/work", rig.Bridge.Sent[1]["cwd"]);
    }

    [Fact]
    public async Task StartNowOnTheCurrentServer_SendsThePlansOverride_ForThatRequestOnly()
    {
        using var rig = new Rig();
        rig.Bridge.Replies.Enqueue(Draining("sd-7-xyz"));
        rig.Bridge.Replies.Enqueue(null);

        var spawn = rig.SpawnAsync();
        await rig.HeldAsync();
        Assert.True(rig.Flows.StartNow("corr-1"));
        await spawn.WaitAsync(TestTimeouts.Hang);

        Assert.Equal("sd-7-xyz", rig.Bridge.Sent[1]["drainOverride"]);
        rig.Single("process:spawned");
        // The flow itself is untouched: the host still drains for everything else.
        Assert.Equal(ReplaceFlowPhase.Drain, rig.Flows.PhaseOf("local"));
    }

    [Fact]
    public async Task OnceTheReplacementIsUp_TheHeldSpawnIsAnsweredGone_SoTheBlockStartsItOnTheNewDaemon()
    {
        using var rig = new Rig();
        rig.Bridge.Replies.Enqueue(Draining());

        var spawn = rig.SpawnAsync();
        await rig.HeldAsync();

        // Replace: the old daemon goes and its managers are retired; Continue: the new one is up.
        rig.Flows.Replace("local");
        Assert.Equal(ReplaceFlowPhase.Replace, rig.Flows.PhaseOf("local"));
        rig.Registry.RetireWithDaemon("sm-1");
        rig.Flows.Continue("local");
        await spawn.WaitAsync(TestTimeouts.Hang);

        var error = rig.Single("process:error");
        Assert.Equal("session-manager-gone", error.GetProperty("code").GetString());
        Assert.Equal("corr-1", error.GetProperty("correlationId").GetString());
        Assert.Single(rig.Bridge.Sent);
        Assert.Equal(ReplaceFlowPhase.Continue, rig.Flows.PhaseOf("local"));
        Assert.Empty(rig.Flows.Held());
    }

    [Fact]
    public async Task KeepingTheServer_WhileAHeldStartIsRefusedOnceMore_StartsItSoon_AndTheDrainStaysOver()
    {
        // "Keep older server" releases what is held and cancels the daemon's plan at the same time: the released start can
        // reach the daemon first, and its refusal still names the plan.
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var rig = new Rig(time);
        rig.Bridge.Replies.Enqueue(Draining());
        rig.Bridge.Replies.Enqueue(Draining());
        rig.Bridge.Replies.Enqueue(null);
        var phases = new ConcurrentQueue<ReplaceFlowPhase>();

        var spawn = rig.SpawnAsync();
        await rig.HeldAsync();
        rig.Flows.Changed += (_, c) => { if (c.Flow is { } f) phases.Enqueue(f.Phase); };
        rig.Flows.Cancel("local");

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (!spawn.IsCompleted && DateTime.UtcNow < deadline)
        {
            await Task.WhenAny(spawn, Task.Delay(10));
            time.Advance(TimeSpan.FromSeconds(1));
        }
        await spawn.WaitAsync(TestTimeouts.Hang);
        rig.Single("process:spawned");
        Assert.Equal(ReplaceFlowPhase.Cancelled, rig.Flows.PhaseOf("local"));
        Assert.DoesNotContain(ReplaceFlowPhase.Drain, phases);
    }

    [Fact]
    public async Task StartNow_PressedWhileTheHeldStartIsBeingTriedAgain_IsNotLost()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var flows = new ReplaceFlows(time);
        var held = flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "c", null, null, null))!;
        var look = flows.WaitAsync(held, CancellationToken.None);
        time.Advance(ReplaceFlows.RetryEvery + TimeSpan.FromSeconds(1));
        Assert.Equal(HoldOutcome.Retry, await look.WaitAsync(TestTimeouts.Hang));

        // It is on its way to the daemon now. The user presses the button; then the refusal comes back.
        Assert.True(flows.StartNow("c"));
        flows.StillHeld(held, "sd-1");
        flows.Drain("h", "sd-1", 1, 0);

        Assert.Equal(HoldOutcome.StartNow, await flows.WaitAsync(held, CancellationToken.None).WaitAsync(TestTimeouts.Hang));
        // Taken once: the wait after it is a new one.
        Assert.False(flows.WaitAsync(held, CancellationToken.None).IsCompleted);
    }

    [Theory]
    [InlineData(ReplaceFlowPhase.Cancelled)]
    [InlineData(ReplaceFlowPhase.Replace)]
    [InlineData(ReplaceFlowPhase.Continue)]
    public void ALateWordOfAnEndedDrain_DoesNotOpenItAgain_AndANewPlanDoes(ReplaceFlowPhase phase)
    {
        var flows = new ReplaceFlows(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        flows.Drain("h", "sd-1", 1, 0);
        if (phase == ReplaceFlowPhase.Cancelled) flows.Cancel("h");
        else flows.Replace("h");
        if (phase == ReplaceFlowPhase.Continue) flows.Continue("h");

        flows.Drain("h", "sd-1", 1, 0);
        Assert.NotNull(flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "c", null, null, null)));
        Assert.Equal(phase, flows.PhaseOf("h"));

        flows.Drain("h", "sd-2", 1, 0);
        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf("h"));
    }

    [Fact]
    public void AFailedReplace_WhoseDaemonGoesOnDraining_IsADrainAgain()
    {
        var flows = new ReplaceFlows(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        flows.Drain("h", "sd-1", 1, 0);
        flows.Replace("h");
        flows.Fail("h", "The host could not be reconnected after the update.");
        flows.Drain("h", "sd-1", 1, 0);
        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf("h"));
    }

    [Fact]
    public async Task AnOlderDaemonThatCannotDrain_IsHeldHere_WithoutBeingSent()
    {
        using var rig = new Rig();
        rig.Flows.Drain("local", null, 1, 0, legacy: true);
        rig.Bridge.Replies.Enqueue(null);

        var spawn = rig.SpawnAsync();
        var held = await rig.HeldAsync();
        Assert.Empty(rig.Bridge.Sent);
        Assert.StartsWith("legacy:", held.PlanId);

        rig.Flows.Cancel("local");
        await spawn.WaitAsync(TestTimeouts.Hang);
        rig.Single("process:spawned");
        // No override is ever sent to a daemon that would not know it.
        Assert.False(rig.Bridge.Sent.Single().ContainsKey("drainOverride"));
    }

    [Fact]
    public async Task PastTheBound_ARequestIsRefusedAtOnce_NotHeld()
    {
        using var rig = new Rig();
        for (var i = 0; i < ReplaceFlows.MaxHeldPerHost; i++)
            Assert.NotNull(rig.Flows.TryHold("local", "sd-1-abc", new HeldRequest("process.spawn", "c" + i, "sm-1", null, null)));
        rig.Bridge.Replies.Enqueue(Draining());

        await rig.SpawnAsync().WaitAsync(TestTimeouts.Hang);

        var error = rig.Single("process:error");
        Assert.Equal("drain-full", error.GetProperty("code").GetString());
        Assert.Equal(ReplaceFlows.MaxHeldPerHost, rig.Flows.Held().Count);
    }

    [Fact]
    public async Task AnyOtherRefusal_IsNotHeld()
    {
        using var rig = new Rig();
        rig.Bridge.Replies.Enqueue(new JsonRpcError(-32603, "Internal error"));
        await rig.SpawnAsync().WaitAsync(TestTimeouts.Hang);
        rig.Single("process:error");
        Assert.Empty(rig.Flows.Held());
        Assert.Empty(rig.Flows.Flows());
    }

    // ---- the flow itself ----------------------------------------------------------------------------------

    [Fact]
    public async Task AHeldRequest_ExpiresAfterTheAgeBound()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var flows = new ReplaceFlows(time);
        var held = flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "c", null, null, null))!;
        flows.Replace("h"); // no periodic retry while the old daemon is torn down
        var wait = flows.WaitAsync(held, CancellationToken.None);
        time.Advance(ReplaceFlows.MaxHeldAge + TimeSpan.FromSeconds(1));
        Assert.Equal(HoldOutcome.Expired, await wait.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public async Task WhileDraining_AHeldRequestLooksAgainPeriodically()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var flows = new ReplaceFlows(time);
        var held = flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "c", null, null, null))!;
        var wait = flows.WaitAsync(held, CancellationToken.None);
        time.Advance(ReplaceFlows.RetryEvery + TimeSpan.FromSeconds(1));
        Assert.Equal(HoldOutcome.Retry, await wait.WaitAsync(TestTimeouts.Hang));
    }

    [Fact]
    public void AReconnectDuringTheDrain_IsNotTheReplacement()
    {
        var flows = new ReplaceFlows();
        var held = flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "c", null, null, null))!;
        flows.Continue("h");
        Assert.Equal(ReplaceFlowPhase.Drain, flows.PhaseOf("h"));
        Assert.False(held.Released.Task.IsCompleted);
    }

    [Fact]
    public void TheFlow_OutlivesAnyOnePage_AndListsItsHeldWork()
    {
        var flows = new ReplaceFlows();
        flows.Drain("h", "sd-1", 3, 0);
        flows.TryHold("h", "sd-1", new HeldRequest("process.spawn", "corr-9", "sm-1", "bash", "/work"));

        // What a page that reloads mid-flow reads (connection:replaceFlows).
        var flow = Assert.Single(flows.Flows());
        var wire = JsonSerializer.Serialize(flow.Wire());
        Assert.Contains("\"phase\":\"drain\"", wire);
        Assert.Contains("\"held\":1", wire);
        Assert.Contains("\"working\":3", wire);
        var heldWire = JsonSerializer.Serialize(ReplaceFlows.HeldWire(Assert.Single(flows.Held()), flow));
        Assert.Contains("\"correlationId\":\"corr-9\"", heldWire);
        Assert.Contains("\"planId\":\"sd-1\"", heldWire);
    }

    [Fact]
    public void EndedFlows_AreForgottenAfterAWhile()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var flows = new ReplaceFlows(time);
        flows.Drain("h", "sd-1", 1, 0);
        flows.Cancel("h");
        Assert.Single(flows.Flows());
        time.Advance(ReplaceFlows.EndedKeep + TimeSpan.FromSeconds(1));
        Assert.Empty(flows.Flows());
    }

    [Fact]
    public void TheDrainingRefusal_IsReadFromItsData_NeverItsText()
    {
        Assert.True(DrainRefusal.TryRead(Draining("sd-2"), out var plan, out var working, out var needsInput));
        Assert.Equal(("sd-2", 2, 1), (plan, working, needsInput));
        Assert.False(DrainRefusal.TryRead(new JsonRpcError(-32050, "draining"), out _, out _, out _));
        Assert.False(DrainRefusal.TryRead(new JsonRpcError(-32603, "draining", Data("""{ "reason": "draining", "planId": "x" }""")), out _, out _, out _));
    }

    // ---- stubs ----------------------------------------------------------------------------------------------

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>A held spawn with its placement: where its block goes when Continue brings it back.</summary>
    private const string PlacedSpawn =
        """
        { "sessionManagerId": "sm-1", "command": "htop", "args": ["-d", "5"], "cols": 80, "rows": 24, "cwd": "/srv", "correlationId": "corr-1",
          "placement": { "desktopId": "d1", "ownerProcessId": "d1-p0", "executionId": "exec-1" } }
        """;

    [Fact]
    public async Task Continue_StartsTheHeldSpawnOnTheNewServer_AndBringsItBackInPlace_EvenWithItsPageGone()
    {
        using var rig = new Rig();
        // The shell it was typed in is connected under a session key — how its successor is found after the replace.
        rig.Registry.Register("sm-1", new LocalTransportConfig(), sessionKey: "d1-p0", daemonInstanceId: "old-daemon");
        var recorded = new List<(string Desktop, string Id, string Kind, string? Command, string? Owner, string? Payload)>();
        rig.Handler.RecordAttachment = (desktop, id, kind, command, owner, _, _, _, payload) =>
        {
            lock (recorded) recorded.Add((desktop, id, kind, command, owner, payload));
            return Task.CompletedTask;
        };
        rig.Bridge.Replies.Enqueue(Draining());
        rig.Bridge.Replies.Enqueue(null); // the new server starts it

        var spawn = rig.Routes["process:spawn"](JsonDocument.Parse(PlacedSpawn).RootElement);
        var held = await rig.HeldAsync();
        // The hold carries what it takes to bring the block back: where it lives and what it runs.
        Assert.Equal(new HeldPlacement("d1", "d1-p0", "exec-1"), held.Request.Placement);
        Assert.Equal("htop", held.Request.Command);
        var wire = ReplaceFlows.HeldWire(held, null);
        Assert.Equal("d1", wire["desktopId"]);
        Assert.Equal("d1-p0", wire["ownerProcessId"]);

        rig.Flows.Replace("local");
        rig.Registry.RetireWithDaemon("sm-1");
        rig.Flows.Continue("local");
        // A page (this one, or the one that reloaded) reconnects the shell on the new daemon.
        await Task.Delay(50);
        rig.Registry.Register("sm-2", new LocalTransportConfig(), sessionKey: "d1-p0", daemonInstanceId: "new-daemon");
        await spawn.WaitAsync(TestTimeouts.Hang);

        // Started on the new server, under the successor, with the same request.
        Assert.Equal(2, rig.Bridge.Sent.Count);
        // The first went to the old server's manager, the replay to the NEW server's.
        Assert.Equal("sm-1", rig.Bridge.Sent[0]["sessionManagerId"]);
        Assert.Equal("sm-2", rig.Bridge.Sent[1]["sessionManagerId"]);
        Assert.Equal("/srv", rig.Bridge.Sent[1]["cwd"]);
        Assert.Equal(new[] { "-d", "5" }, (string[])rig.Bridge.Sent[1]["args"]!);
        // The block that asked binds it as usual, under its new manager.
        var spawned = rig.Single("process:spawned");
        Assert.Equal("corr-1", spawned.GetProperty("correlationId").GetString());
        Assert.Equal("sm-2", spawned.GetProperty("sessionManagerId").GetString());
        // Recorded where the block was, so any later restore renders it…
        var (desktop, id, kind, command, owner, payload) = Assert.Single(recorded);
        Assert.Equal(("d1", "p-1", "pty", "htop", "d1-p0"), (desktop, id, kind, command, owner));
        Assert.Contains("/srv", payload);
        // …and every page is told, so one without the block renders it now.
        var continued = rig.Single("process:drainContinued");
        Assert.Equal("p-1", continued.GetProperty("processId").GetString());
        Assert.Equal("sm-2", continued.GetProperty("sessionManagerId").GetString());
        Assert.Equal("d1-p0", continued.GetProperty("ownerProcessId").GetString());
        Assert.Equal("exec-1", continued.GetProperty("executionId").GetString());
        Assert.Empty(rig.Flows.Held());
        Assert.DoesNotContain(rig.Transport.Snapshot(), m => m.Contains("process:error"));
    }

    [Fact]
    public void ThePlacement_IsReadBoundedAndOnlyWhole()
    {
        Assert.Equal(new HeldPlacement("d1", "p0", null),
            ProcessHandler.PlacementOf(Data("""{ "placement": { "desktopId": "d1", "ownerProcessId": "p0" } }""")));
        Assert.Null(ProcessHandler.PlacementOf(Data("""{ "placement": { "desktopId": "d1" } }""")));
        Assert.Null(ProcessHandler.PlacementOf(Data($$"""{ "placement": { "desktopId": "{{new string('x', 200)}}", "ownerProcessId": "p0" } }""")));
        Assert.Null(ProcessHandler.PlacementOf(Data("""{ "command": "htop" }""")));
    }

    private sealed class ScriptedBridge : ISessionBridge
    {
        public readonly ConcurrentQueue<JsonRpcError?> Replies = new();
        public readonly List<Dictionary<string, object?>> Sent = [];
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            lock (Sent) Sent.Add(new Dictionary<string, object?>((Dictionary<string, object?>)@params!));
            Replies.TryDequeue(out var refusal);
            return Task.FromResult(refusal is null
                ? new JsonRpcResponse(1L, Data("""{ "processId": "p-1", "pid": 42 }"""), null)
                : new JsonRpcResponse(1L, null, refusal));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived { add { } remove { } }

        public void Send(string message) => _messages.Enqueue(message);
        public string[] Snapshot() => _messages.ToArray();
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
