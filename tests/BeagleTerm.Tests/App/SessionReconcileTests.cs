using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A reconcile has four answers — alive, exited, daemon-restarted, unverified — and only a proven
/// exit may end anything. The local reconcile used to send a clean <c>process:exited</c> for every
/// process of a manager the daemon answered <c>known: false</c> for (it restarted), and the
/// frontend then forgot their layout records: a restart silently erased the desktop.
/// </summary>
public sealed class SessionReconcileTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonRpcResponse Ok(string json) => new(1L, Json(json), null);

    // ---- SessionReconciler: sm.reconcile -------------------------------------------------

    /// <summary>A terminal the new daemon says still runs, unheld, is never a loss, whatever else the reply says.</summary>
    [Theory]
    [InlineData("""{"known":false,"daemonInstanceId":"d2","stillRunning":{"ids":["p1"],"unnamed":false}}""")]
    [InlineData("""{"known":true,"daemonInstanceId":"d2","alive":[],"exited":[],"stillRunning":{"ids":["p1"],"unnamed":false}}""")]
    public void ATerminalThatStillRuns_IsNotLost(string reply)
    {
        var result = System.Text.Json.JsonDocument.Parse(reply).RootElement;
        var verdicts = SessionReconciler.FromSmReconcile(Ok(reply), ["p1", "p2"], recordedDaemonInstanceId: "d1");
        Assert.StartsWith("Still running.", Assert.IsType<ReconcileVerdict.Unverified>(verdicts["p1"]).Reason);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(verdicts["p2"]);
        Assert.Equal(BeagleTerm.SessionServer.SessionServer.StillRunningMessage, LeftRunning.Reason);

        var listed = SessionReconciler.FromProcessList(result, [new RecordedSession("p1", "d1"), new RecordedSession("p2", "d1")], null);
        Assert.IsType<ReconcileVerdict.Unverified>(listed["p1"]);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(listed["p2"]);
    }

    /// <summary>
    /// A program that holds terminals of another computer does not answer. That makes nothing unsure about this computer's; a
    /// PowerShell session on another computer, and one whose connection is not known, waits. One that is named still runs, whoever asks.
    /// </summary>
    [Theory]
    [InlineData("local", false)]
    [InlineData("psremote", true)]
    [InlineData(null, true)]
    public void ASilentHolderOfRemoteTerminals_LeavesOnlyRemoteOnesUnsure(string? connection, bool unsure)
    {
        TransportConfig? config = connection switch
        {
            "local" => new LocalTransportConfig(),
            "psremote" => TransportConfig.Parse("psremote://user@host.example?transport=wsman"),
            _ => null,
        };
        const string reply = """{"known":false,"daemonInstanceId":"d2","stillRunning":{"ids":["p1"],"unnamed":false,"remoteIds":["p1"],"unnamedRemote":true}}""";
        var reconciled = SessionReconciler.FromSmReconcile(Ok(reply), ["p1", "p2"], recordedDaemonInstanceId: "d1", config: config);
        var listed = SessionReconciler.FromProcessList(Json(reply), [new RecordedSession("p1", "d1"), new RecordedSession("p2", "d1")], null, config);
        foreach (var verdicts in new[] { reconciled, listed })
        {
            Assert.IsType<ReconcileVerdict.Unverified>(verdicts["p1"]);
            Assert.Equal(unsure, verdicts["p2"] is ReconcileVerdict.Unverified);
            Assert.Equal(!unsure, verdicts["p2"] is ReconcileVerdict.DaemonRestarted);
        }
        Assert.Equal(unsure, LeftRunning.Read(Json(reply), config).Any);
    }

    [Fact]
    public void UnknownManager_IsADaemonRestart_ForEveryProcess_NeverAnExit()
    {
        var verdicts = SessionReconciler.FromSmReconcile(
            Ok("""{ "known": false, "daemonInstanceId": "d2", "alive": [], "exited": [], "lost": [] }"""),
            ["p1", "p2"]);

        Assert.All(verdicts.Values, v =>
            Assert.Equal("d2", Assert.IsType<ReconcileVerdict.DaemonRestarted>(v).DaemonInstanceId));
        Assert.Equal(2, verdicts.Count);
    }

    [Fact]
    public void KnownManager_ListedIsAliveOrExited_UnlistedIsAnExit()
    {
        var verdicts = SessionReconciler.FromSmReconcile(
            Ok("""
               { "known": true, "daemonInstanceId": "d1",
                 "alive": [ { "id": "p1" } ], "exited": [ { "id": "p2", "exitCode": 3 } ], "lost": [] }
               """),
            ["p1", "p2", "p3"]);

        Assert.IsType<ReconcileVerdict.Alive>(verdicts["p1"]);
        Assert.Equal(3, Assert.IsType<ReconcileVerdict.Exited>(verdicts["p2"]).ExitCode);
        Assert.Null(Assert.IsType<ReconcileVerdict.Exited>(verdicts["p3"]).ExitCode);
    }

    [Fact]
    public void AManagerASuccessorTookOver_UnlistedWasCutOff_NotAnExit()
    {
        const string reply = """{ "known": true, "daemonInstanceId": "d2", "alive": [ { "id": "p1" } ], "exited": [ { "id": "p2", "exitCode": 0 } ], "lost": [] }""";
        var verdicts = SessionReconciler.FromSmReconcile(Ok(reply), ["p1", "p2", "p3"], recordedDaemonInstanceId: "d1");

        Assert.IsType<ReconcileVerdict.Alive>(verdicts["p1"]);
        Assert.IsType<ReconcileVerdict.Exited>(verdicts["p2"]);
        Assert.Equal("d2", Assert.IsType<ReconcileVerdict.DaemonRestarted>(verdicts["p3"]).DaemonInstanceId);
        // The daemon it was recorded under, still answering: it ended.
        Assert.IsType<ReconcileVerdict.Exited>(SessionReconciler.FromSmReconcile(Ok(reply), ["p3"], recordedDaemonInstanceId: "d2")["p3"]);
    }

    /// <summary>A live upgrade came between the terminal and its end: not listed is a loss, but the host saw this one end.</summary>
    [Theory]
    [InlineData("""{"known":true,"daemonInstanceId":"d2","alive":[],"exited":[],"ended":{"p1":{"exitCode":0},"p2":{}}}""", "d1")]
    [InlineData("""{"known":false,"daemonInstanceId":"d2","ended":{"p1":{"exitCode":0},"p2":{"exitCode":null}}}""", "d1")]
    [InlineData("""{"known":true,"daemonInstanceId":"d2","alive":[],"exited":[],"ended":{"p1":{"exitCode":0},"p2":{}}}""", null)]
    public void WhatTheHostSawEnd_IsAnExit_WhicheverDaemonItWasRecordedUnder(string reply, string? recorded)
    {
        var reconciled = SessionReconciler.FromSmReconcile(Ok(reply), ["p1", "p2", "p3"], recordedDaemonInstanceId: recorded);
        var listed = SessionReconciler.FromProcessList(Json(reply), [new("p1", recorded), new("p2", recorded), new("p3", recorded)], null);
        foreach (var verdicts in new[] { reconciled, listed })
        {
            Assert.Equal(0, Assert.IsType<ReconcileVerdict.Exited>(verdicts["p1"]).ExitCode);
            Assert.Null(Assert.IsType<ReconcileVerdict.Exited>(verdicts["p2"]).ExitCode);
        }
        Assert.IsNotType<ReconcileVerdict.Exited>(listed["p3"]);
    }

    [Fact]
    public void WhatWentWithThePtyHost_IsALoss_NotAnExit_OnTheSameDaemon()
    {
        var reconciled = SessionReconciler.FromSmReconcile(
            Ok("""{ "known": true, "daemonInstanceId": "d1", "alive": [], "exited": [ { "id": "p1", "exitCode": -1 } ], "lost": [], "lostWithHost": [ "p1", "p2" ] }"""),
            ["p1", "p2", "p3"]);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(reconciled["p1"]);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(reconciled["p2"]);
        Assert.IsType<ReconcileVerdict.Exited>(reconciled["p3"]);

        using var list = JsonDocument.Parse("""{ "daemonInstanceId": "d1", "processes": [ { "id": "p1", "state": "exited" }, { "id": "p4", "state": "running" } ], "lostWithHost": [ "p1", "p2" ] }""");
        var listed = SessionReconciler.FromProcessList(list.RootElement,
            [new("p1", "d1"), new("p2", "d1"), new("p3", "d1"), new("p4", "d1")], null);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(listed["p1"]);
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(listed["p2"]);
        Assert.IsType<ReconcileVerdict.Exited>(listed["p3"]);
        Assert.IsType<ReconcileVerdict.Alive>(listed["p4"]);
    }

    [Fact]
    public void AnExitThatNamesWhatItWasLostWith_IsSentToThePageAsAnInterruption()
    {
        using var lost = JsonDocument.Parse("""{ "processId": "p1", "sessionManagerId": "sm", "exitCode": -1, "exitCodeKnown": false, "lostWith": "terminal-host" }""");
        var fields = BridgeNotificationRouter.LostWith(lost.RootElement)!;
        Assert.Equal(new[] { "p1" }, Assert.IsType<string?[]>(fields["processIds"]));
        Assert.Equal("daemon-restarted", fields["reason"]);
        Assert.Equal("terminal-host", fields["lostWith"]);
        Assert.Equal("sm", fields["sessionManagerId"]);

        using var exit = JsonDocument.Parse("""{ "processId": "p1", "exitCode": 0, "lostWith": null }""");
        Assert.Null(BridgeNotificationRouter.LostWith(exit.RootElement));
    }

    [Fact]
    public void OlderDaemonWithoutKnown_UnlistedIsUnverified()
    {
        var verdicts = SessionReconciler.FromSmReconcile(
            Ok("""{ "alive": [], "exited": [], "lost": [] }"""), ["p1"]);

        Assert.IsType<ReconcileVerdict.Unverified>(verdicts["p1"]);
    }

    [Fact]
    public void FailedOrErroredReconcile_IsUnverified()
    {
        Assert.IsType<ReconcileVerdict.Unverified>(
            SessionReconciler.FromSmReconcile(null, ["p1"], failure: "timeout")["p1"]);
        Assert.IsType<ReconcileVerdict.Unverified>(
            SessionReconciler.FromSmReconcile(new JsonRpcResponse(1L, null, new JsonRpcError(-1, "x")), ["p1"])["p1"]);
    }

    // ---- SessionReconciler: session.list -------------------------------------------------

    private const string List =
        """
        { "daemonInstanceId": "d1", "sessions": [
            { "sessionId": "s-live", "type": "pty", "running": true },
            { "sessionId": "s-done", "type": "pty", "running": false, "exitCode": 7 },
            { "sessionId": "sm-ps", "type": "ps" } ] }
        """;

    [Fact]
    public void SessionList_SameDaemon_UnlistedIsAnExit()
    {
        var r = SessionReconciler.FromSessionList(Ok(List), ["s-live", "s-done", "sm-ps", "s-gone"], "d1");

        Assert.IsType<ReconcileVerdict.Alive>(r.Verdicts["s-live"]);
        Assert.Equal(7, Assert.IsType<ReconcileVerdict.Exited>(r.Verdicts["s-done"]).ExitCode);
        Assert.IsType<ReconcileVerdict.Alive>(r.Verdicts["sm-ps"]);
        Assert.IsType<ReconcileVerdict.Exited>(r.Verdicts["s-gone"]);
        Assert.Equal("d1", r.DaemonInstanceId);
    }

    [Fact]
    public void SessionList_DifferentDaemon_UnlistedIsARestart()
    {
        var r = SessionReconciler.FromSessionList(Ok(List), ["s-gone"], "d0");
        Assert.IsType<ReconcileVerdict.DaemonRestarted>(r.Verdicts["s-gone"]);
    }

    [Fact]
    public void SessionList_UnknownRecordedDaemon_UnlistedIsUnverified()
    {
        var r = SessionReconciler.FromSessionList(Ok(List), ["s-gone"], null);
        Assert.IsType<ReconcileVerdict.Unverified>(r.Verdicts["s-gone"]);
    }

    [Fact]
    public void DaemonRestartedSince_UnknownSideProvesNothing()
    {
        Assert.True(SessionReconciler.DaemonRestartedSince("a", "b"));
        Assert.False(SessionReconciler.DaemonRestartedSince("a", "a"));
        Assert.Null(SessionReconciler.DaemonRestartedSince(null, "a"));
        Assert.Null(SessionReconciler.DaemonRestartedSince("a", ""));
    }

    // ---- SessionReconcileHandler -----------------------------------------------------------

    /// <param name="lastScreen">The daemon still has the last screen of what ended, and hands it over on an attach.</param>
    private static async Task<List<(string Type, JsonElement Payload)>> Reconcile(Func<JsonRpcResponse> answer, bool lastScreen = false)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new SessionReconcileHandler(sender, new StubBridgeManager(new AnsweringBridge(answer, lastScreen)), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["session:reconcile"](Json(
            """{ "sessions": [ { "sessionManagerId": "sm-1", "processIds": ["p1", "p2"] } ] }"""))
            .WaitAsync(TestTimeouts.Hang);

        return transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }).ToList();
    }

    [Fact]
    public async Task Handler_DaemonRestart_SendsOneInterruption_AndNoExits()
    {
        var sent = await Reconcile(() =>
            Ok("""{ "known": false, "daemonInstanceId": "d2", "alive": [], "exited": [], "lost": [] }"""));

        Assert.DoesNotContain(sent, m => m.Type == "process:exited");
        var (_, payload) = Assert.Single(sent, m => m.Type == "process:interrupted");
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("daemon-restarted", payload.GetProperty("reason").GetString());
        Assert.Equal("d2", payload.GetProperty("daemonInstanceId").GetString());
        Assert.Equal(["p1", "p2"], payload.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Handler_ProvenExit_SendsProcessExitedWithItsCode()
    {
        var sent = await Reconcile(() => Ok(
            """{ "known": true, "daemonInstanceId": "d1", "alive": [ { "id": "p1" } ], "exited": [ { "id": "p2", "exitCode": 0 } ], "lost": [] }"""));

        var (_, payload) = Assert.Single(sent);
        Assert.Equal("p2", payload.GetProperty("processId").GetString());
        Assert.Equal(0, payload.GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task Handler_ProvenExit_WhoseLastScreenTheDaemonHands_IsNotAnnouncedTwice()
    {
        var sent = await Reconcile(() => Ok(
            """{ "known": true, "daemonInstanceId": "d1", "alive": [ { "id": "p1" } ], "exited": [ { "id": "p2", "exitCode": 0 } ], "lost": [] }"""),
            lastScreen: true);

        Assert.Empty(sent); // the screen and the exit after it come over the daemon's own notifications
    }

    [Fact]
    public async Task Handler_FailedRpc_EndsNothing()
    {
        var sent = await Reconcile(() => throw new TimeoutException("bridge timed out"));
        Assert.Empty(sent);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class AnsweringBridge(Func<JsonRpcResponse> answer, bool lastScreen) : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            if (method == "process.attach" && !lastScreen)
                return Task.FromResult(new JsonRpcResponse(1, null, new JsonRpcError(-32602, "not found")));
            try { return Task.FromResult(answer()); }
            catch (Exception ex) { return Task.FromException<JsonRpcResponse>(ex); }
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
