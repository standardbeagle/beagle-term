using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Every <c>sm:*</c> route must be TOTAL: a reply the handler did not anticipate has to produce an
/// answer, never silence.
///
/// <para>
/// A daemon of a slightly different build answers <c>result: null</c>. That is not
/// <see cref="JsonRpcResponse.IsError"/>, so no error path ran, and the success path was skipped —
/// nothing at all reached the frontend. The caller cannot tell that from a lost reply: an
/// <c>sm:connect</c> timed out and reported a connect failure that never happened, and
/// <c>sm:get-history</c>'s restore subscriber (which has no timeout by design) waited forever
/// behind a blank scrollback.
/// </para>
///
/// <para>Also covers the daemonInstanceId forwarding and the reconnect bookkeeping, which share
/// this harness rather than a second copy of it.</para>
/// </summary>
public sealed class SmHandlerNoResultTests : IDisposable
{
    private readonly RecordingTransport _transport = new();
    private readonly StubBridge _bridge = new();
    private readonly SessionTransportRegistry _registry = new();
    private readonly SmHandler _handler;
    private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

    public SmHandlerNoResultTests()
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        // The routes' "sm-1" is a manager this backend connected (an exec naming an unknown one is refused before the bridge).
        _registry.Register("sm-1", new LocalTransportConfig());
        _handler = new SmHandler(sender, new StubBridgeManager(_bridge), new StubResolver(), _registry);
        // The stub manager never announces a reconnect, so the dead-bridge path must fall
        // through to its plain re-acquire quickly rather than wait the production budget.
        _handler.DeadBridgeReconnectWait = TimeSpan.FromMilliseconds(100);
        _handler.Register((type, handler) => _routes[type] = handler);
    }

    public void Dispose() => _handler.Dispose();

    private Task Dispatch(string type, string payloadJson)
        => _routes[type](JsonDocument.Parse(payloadJson).RootElement);

    private (string Type, JsonElement Payload) SingleMessage()
    {
        var raw = Assert.Single(_transport.Snapshot());
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!,
            doc.RootElement.GetProperty("payload").Clone());
    }

    /// <summary>
    /// One route per line: the message it answers, and the channel its caller is actually waiting
    /// on. <c>sm:exec</c> settles the pending execution, a <c>tryRequest</c> route settles on
    /// <c>{method}:error</c>, and the rest on <c>sm:error</c> — the same channel each route's
    /// existing IsError branch uses, because that is what the frontend subscribes to.
    /// </summary>
    [Theory]
    [InlineData("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""", "sm:error")]
    [InlineData("sm:exec", """{ "sessionManagerId": "sm-1", "command": "ls", "executionId": "e1", "correlationId": "c1" }""", "sm:exec:error")]
    [InlineData("sm:get-history", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""", "sm:error")]
    [InlineData("sm:list-processes", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""", "sm:error")]
    [InlineData("sm:completions", """{ "sessionManagerId": "sm-1", "input": "l", "correlationId": "c1" }""", "sm:completions:error")]
    [InlineData("sm:children", """{ "sessionManagerId": "sm-1", "path": "/", "correlationId": "c1" }""", "sm:children:error")]
    [InlineData("sm:command-help", """{ "sessionManagerId": "sm-1", "input": "Get-Item ", "cursorPosition": 9, "correlationId": "c1" }""", "sm:command-help:error")]
    [InlineData("sm:mark-cleared", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""", "sm:mark-cleared:error")]
    public async Task NullResult_AnswersOnTheRoutesOwnErrorChannel(
        string route, string payloadJson, string expectedType)
    {
        _bridge.NextResult = null;

        await Dispatch(route, payloadJson);

        var (type, payload) = SingleMessage();
        Assert.Equal(expectedType, type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        // Allowlisted text naming OUR method — no daemon internals, no exception message.
        Assert.StartsWith("The host returned no result for sm.", payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// A result without <c>entries</c> settles the transcript subscriber with an empty transcript.
    /// "This host has no history for you" is an answer; nothing is not, and that subscriber has no
    /// timeout to rescue it.
    /// </summary>
    // --- A connect that lands on a dying bridge ---------------------------------------------
    // Another client's daemon was just killed (a redeploy, a --stop-local, a test reset). For the
    // ~10s until the watchdog notices, the manager still hands out the old connection, and the
    // sm.connect on it throws "Session bridge disconnected". That used to escape to the
    // dispatcher's catch-all, which answers on a channel the connect request does not listen on,
    // so the tab waited out its whole silence deadline and reported a failure the next attempt
    // would not have had. A second client must ride the reconnect, not be failed by it.

    /// <summary>
    /// A connect answered by a DIFFERENT daemon on the same host retires the managers the old one
    /// held — and tells the page, once per id, that their processes died with it (<c>sm:retired</c>).
    /// Retiring silently left the page's panes naming an id that every later keystroke was refused
    /// under; and the retired id is remembered, so a request still naming it is answered as a
    /// casualty, never as an unknown.
    /// A daemon from before <c>stillRunning</c> answers like this one, without it: its word is final at once, as before.
    /// </summary>
    [Fact]
    public async Task Connect_ToAReplacedDaemon_AnnouncesTheRetiredManager()
    {
        _registry.Register("sm-old", new LocalTransportConfig(), "uri:local", "d-old");
        _bridge.NextResult = """{ "sessionManagerId": "sm-new", "daemonInstanceId": "d-new" }""";

        await Dispatch("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""");

        var retired = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (Type: doc.RootElement.GetProperty("type").GetString()!, Payload: doc.RootElement.GetProperty("payload").Clone());
        }).Single(m => m.Type == "sm:retired").Payload;
        Assert.Equal("sm-old", retired.GetProperty("sessionManagerId").GetString());
        Assert.Equal("daemon-restarted", retired.GetProperty("reason").GetString());
        Assert.Equal("d-old", retired.GetProperty("previousDaemonInstanceId").GetString());
        Assert.False(_registry.TryGet("sm-old", out _));
        Assert.True(_registry.TryGetRetirement("sm-old", out _));
    }

    /// <summary>
    /// The daemon that replaced a crashed one has terminals of it still to take over. They run, so the page is not told they
    /// were lost: it marked them so for good, refused what was typed into them, and offered to start them a second time.
    /// Once the daemon has them all its word on the old manager is final, either way.
    /// </summary>
    [Theory]
    [InlineData("""{"ids":["p-1"],"unnamed":false}""", true)]
    [InlineData("""{"ids":[],"unnamed":true}""", true)]
    [InlineData("""{"ids":["p-1"],"unnamed":false}""", false)]
    public async Task Connect_WhileTerminalsAreStillToBeTakenOver_RetiresTheirManagerOnlyOnceItIsProvenGone(string stillRunning, bool takenOver)
    {
        _handler.AskAgainEvery = TimeSpan.FromMilliseconds(5);
        _registry.Register("sm-old", new LocalTransportConfig(), "uri:local", "d-old");
        var settled = false;
        var asked = 0;
        _bridge.ResultFor = method => method switch
        {
            "sm.connect" => $$"""{ "sessionManagerId": "sm-new", "daemonInstanceId": "d-new", "stillRunning": {{stillRunning}} }""",
            "sm.reconcile" when Volatile.Read(ref settled) => $$"""{ "known": {{(takenOver ? "true" : "false")}}, "daemonInstanceId": "d-new" }""",
            "sm.reconcile" when Interlocked.Increment(ref asked) > 0 =>
                $$"""{ "known": false, "daemonInstanceId": "d-new", "stillRunning": {{stillRunning}} }""",
            "process.listActivity" => """{ "processes": [] }""",
            _ => null,
        };

        await Dispatch("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""");
        await UntilAsync(() => Volatile.Read(ref asked) > 1, "the daemon is asked again");
        Assert.Equal(0, RetiredCount());
        Assert.True(_registry.TryGet("sm-old", out _));

        Volatile.Write(ref settled, true);
        if (takenOver)
        {
            // Held by the new daemon now, and known as its own.
            await UntilAsync(() => _registry.Supersession("sm-new").Retired.Count == 0, "it is the new daemon's");
            Assert.True(_registry.TryGet("sm-old", out _));
            Assert.Equal(0, RetiredCount());
            return;
        }
        await UntilAsync(() => RetiredCount() > 0, "the page is told");
        Assert.Equal(1, RetiredCount());
        Assert.True(_registry.TryGetRetirement("sm-old", out _));
    }

    private int RetiredCount() => _transport.Snapshot().Count(raw => raw.Contains("\"sm:retired\""));

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var by = DateTime.UtcNow + TestTimeouts.Hang; !condition(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < by, what);
    }

    [Fact]
    public async Task Connect_DeadBridgeOnFirstTry_ReacquiresAndSucceeds()
    {
        _bridge.DeadForNextRequests = 1;
        _bridge.NextResult = """{ "sessionId": "sm-1", "daemonInstanceId": "d-1" }""";

        await Dispatch("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""");

        // Retried on the (re-acquired) bridge rather than given up.
        Assert.Equal(2, _bridge.Sent.Count(m => m == "sm.connect"));
        var types = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.GetProperty("type").GetString()!;
        }).ToList();
        Assert.DoesNotContain("sm:error", types);
        Assert.Contains("sm:connected", types);
        // The retry is announced as a stage, so the connecting tab says why it is taking longer.
        Assert.Contains("sm:connecting", types);
    }

    [Fact]
    public async Task Connect_DeadBridgeTwice_AnswersOnTheConnectsOwnErrorChannel()
    {
        _bridge.DeadForNextRequests = 2;

        await Dispatch("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""");

        var errors = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (Type: doc.RootElement.GetProperty("type").GetString()!,
                    Payload: doc.RootElement.GetProperty("payload").Clone());
        }).Where(m => m.Type == "sm:error").ToList();

        var error = Assert.Single(errors);
        Assert.Equal("c1", error.Payload.GetProperty("correlationId").GetString());
        // Allowlisted text — never the IOException's own message.
        Assert.DoesNotContain("stub", error.Payload.GetProperty("error").GetString());
    }

    /// <summary>
    /// Any other request on that dying bridge throws the same way. <c>sm:exec</c> is sent with an
    /// executionId and no correlation id, so the dispatcher's generic <c>error</c> reached nobody
    /// and the execution sat at "Running…" forever: the failure has to arrive on
    /// <c>sm:exec:error</c>, naming the execution. The others answer on <c>sm:error</c>, as their
    /// IsError branches do.
    /// </summary>
    [Theory]
    [InlineData("sm:exec", """{ "sessionManagerId": "sm-1", "command": "ls", "executionId": "e1" }""", "sm:exec:error")]
    [InlineData("sm:cancel", """{ "sessionManagerId": "sm-1", "executionId": "e1" }""", "sm:cancel:error")]
    [InlineData("sm:get-history", """{ "sessionManagerId": "sm-1", "executionId": "e1" }""", "sm:error")]
    [InlineData("sm:list-processes", """{ "sessionManagerId": "sm-1", "executionId": "e1" }""", "sm:error")]
    [InlineData("sm:completions", """{ "sessionManagerId": "sm-1", "input": "l", "executionId": "e1" }""", "sm:completions:error")]
    [InlineData("sm:children", """{ "sessionManagerId": "sm-1", "path": "/", "executionId": "e1" }""", "sm:children:error")]
    [InlineData("sm:command-help", """{ "sessionManagerId": "sm-1", "input": "Get-Item", "executionId": "e1" }""", "sm:command-help:error")]
    [InlineData("sm:disconnect", """{ "sessionManagerId": "sm-1", "executionId": "e1" }""", "sm:error")]
    [InlineData("sm:mark-cleared", """{ "sessionManagerId": "sm-1", "executionId": "e1" }""", "sm:mark-cleared:error")]
    public async Task DeadBridge_AnswersOnTheRoutesOwnErrorChannel(
        string route, string payloadJson, string expectedType)
    {
        _bridge.DeadForNextRequests = 1;

        await Dispatch(route, payloadJson);

        var (type, payload) = SingleMessage();
        Assert.Equal(expectedType, type);
        Assert.Equal("e1", payload.GetProperty("executionId").GetString());
        // Allowlisted text — never the IOException's own message.
        var error = payload.GetProperty("error").GetString();
        Assert.StartsWith("The session server did not answer sm.", error);
        Assert.DoesNotContain("stub", error);
    }

    /// <summary>
    /// The reconnect can land BEFORE the connect subscribes to BridgeReconnected (the read loop
    /// reports the death, the manager reconnects fast, and only then does the handler start
    /// waiting). The doc promised a probe after subscribing that did not exist, so such a connect
    /// sat out the whole 60s wait although a live bridge was already published.
    /// </summary>
    [Fact]
    public async Task Connect_DeadBridge_WhenTheReplacementIsAlreadyLive_DoesNotWaitForAnEvent()
    {
        var dead = new StubBridge { DeadForNextRequests = 1 };
        var replacement = new StubBridge
        {
            NextResult = """{ "sessionId": "sm-1", "daemonInstanceId": "d-2" }"""
        };
        var handler = new SmHandler(
            new MessageSender(_transport,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new AlreadyReconnectedBridgeManager(dead, replacement),
            new StubResolver(),
            _registry)
        {
            // Longer than the hang bound: a connect that waits for the event instead of probing
            // never finishes inside it, so the regression fails on the outcome, not on a stopwatch.
            DeadBridgeReconnectWait = TestTimeouts.Hang * 2
        };
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        using var _ = handler;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await routes["sm:connect"](
            JsonDocument.Parse("""{ "connectionKind": "local", "correlationId": "c1" }""").RootElement)
            .WaitAsync(TestTimeouts.Hang);
        sw.Stop();

        PerfBudget.Check("connect over an already-replaced bridge", sw.Elapsed, TimeSpan.FromSeconds(10));
        Assert.Contains("sm.connect", replacement.Sent);
        var types = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.GetProperty("type").GetString()!;
        }).ToList();
        Assert.Contains("sm:connected", types);
        Assert.DoesNotContain("sm:error", types);
    }

    /// <summary>
    /// sm:reconnect used to pass its token to Task.Run: a token cancelled before the delegate was
    /// scheduled skipped the delegate — and its finally — entirely, and a cancel racing the
    /// attempt's own dispose threw ObjectDisposedException out of the handler.
    /// </summary>
    [Fact]
    public async Task Reconnect_RapidSupersedeAndCancel_NeverThrows_AndLeavesNothingTracked()
    {
        var manager = new GatedBridgeManager();
        var handler = new SmHandler(
            new MessageSender(_transport,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new StubBridgeManager(_bridge),
            new StubResolver(wslManager: manager),
            _registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        using var _ = handler;

        _registry.Register("sm-q", new WslTransportConfig { Distro = "Ubuntu" });
        var reconnect = JsonDocument.Parse("""{ "sessionManagerId": "sm-q" }""").RootElement;

        for (var i = 0; i < 50; i++)
        {
            await routes["sm:reconnect"](reconnect);
            await routes["sm:reconnect"](reconnect);
            await routes["sm:cancel-reconnect"](reconnect);
        }

        var deadline = Environment.TickCount64 + (long)TestTimeouts.Hang.TotalMilliseconds;
        while (handler.TrackedReconnect("sm-q") is not null && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.Null(handler.TrackedReconnect("sm-q"));
    }

    /// <summary>
    /// The local daemon holds a PowerShell remoting session's link, and no bridge manager here knows it: the press used to be
    /// answered "reconnecting" and to do nothing. The daemon's answer is the reply, and its own states follow.
    /// </summary>
    [Fact]
    public async Task Reconnect_OfASessionTheLocalDaemonHolds_AsksTheDaemon()
    {
        _registry.Register("sm-ps", TransportConfig.Parse("psremote://ops@srv01?transport=wsman")!);
        _bridge.NextResult = """{ "sessionManagerId": "sm-ps", "state": "failed", "error": "refused" }""";

        await Dispatch("sm:reconnect", """{ "sessionManagerId": "sm-ps", "correlationId": "c1" }""");

        Assert.Equal("sm.reconnect", Assert.Single(_bridge.Sent));
        Assert.Equal("sm-ps", _bridge.SentParams[0].GetProperty("sessionManagerId").GetString());
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:reconnect:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("failed", payload.GetProperty("state").GetString());
    }

    /// <summary>Cancel stopped nothing for such a session: it looked for an attempt of this process's own.</summary>
    [Fact]
    public async Task CancelReconnect_OfASessionTheLocalDaemonHolds_AsksTheDaemon()
    {
        _registry.Register("sm-ps", TransportConfig.Parse("psremote://ops@srv01?transport=wsman")!);
        _bridge.NextResult = """{ "sessionManagerId": "sm-ps", "state": "failed", "error": "stopped" }""";

        await Dispatch("sm:cancel-reconnect", """{ "sessionManagerId": "sm-ps", "correlationId": "c1" }""");

        Assert.Equal("sm.cancelReconnect", Assert.Single(_bridge.Sent));
        Assert.Equal("sm-ps", _bridge.SentParams[0].GetProperty("sessionManagerId").GetString());
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel-reconnect:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task GetHistory_ResultWithoutEntries_AnswersWithAnEmptyTranscript()
    {
        _bridge.NextResult = """{ "sessionId": "sm-1" }""";

        await Dispatch("sm:get-history", """{ "sessionManagerId": "sm-1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:history", type);
        Assert.Equal(0, payload.GetProperty("entries").GetArrayLength());
        // An older daemon sends no line: read as no clear.
        Assert.Equal(0, payload.GetProperty("clearedThroughSeq").GetInt64());
    }

    /// <summary>The user's last clear (<c>sm.markCleared</c>) reaches the page, so a reload opens folded there.</summary>
    [Fact]
    public async Task GetHistory_ForwardsTheClearLine()
    {
        _bridge.NextResult = """{ "entries": [], "clearedThroughSeq": 17 }""";

        await Dispatch("sm:get-history", """{ "sessionManagerId": "sm-1" }""");

        var (_, payload) = SingleMessage();
        Assert.Equal(17, payload.GetProperty("clearedThroughSeq").GetInt64());
    }

    /// <summary>Outputs cleared one by one go to their own method, by name, and come back with the history.</summary>
    [Fact]
    public async Task MarkExecutionsCleared_ForwardsTheNames_AndHistoryReturnsThem()
    {
        _bridge.NextResult = """{ "throughSeq": 9 }""";
        await Dispatch("sm:mark-executions-cleared",
            """{ "sessionManagerId": "sm-1", "correlationId": "c1", "executionIds": ["x1"] }""");
        Assert.Equal(new[] { "sm.markExecutionsCleared" }, _bridge.Sent);
        Assert.Equal("sm:mark-executions-cleared:result", SingleMessage().Type);
    }

    [Fact]
    public async Task GetHistory_ForwardsTheOutputsClearedOneByOne()
    {
        _bridge.NextResult = """{ "entries": [], "clearedExecutionIds": ["x1"] }""";
        await Dispatch("sm:get-history", """{ "sessionManagerId": "sm-1" }""");
        Assert.Equal("x1", SingleMessage().Payload.GetProperty("clearedExecutionIds")[0].GetString());
    }

    /// <summary>
    /// The frontend's clear tells the daemon where the line is (<c>sm:mark-cleared</c>); the daemon
    /// is addressed by <c>sessionId</c>, which is what it calls a session-manager id.
    /// </summary>
    [Fact]
    public async Task MarkCleared_ForwardsToTheDaemon_AndRepliesWithTheLine()
    {
        _bridge.NextResult = """{ "throughSeq": 42 }""";

        await Dispatch("sm:mark-cleared", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""");

        Assert.Equal(new[] { "sm.markCleared" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:mark-cleared:result", type);
        Assert.Equal(42, payload.GetProperty("throughSeq").GetInt64());
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// The page says only WHICH process asks for the clear (<c>ending</c>); the backend names what
    /// that owns from the layout record by the stop rule's DesktopStopNames, and the daemon decides.
    /// A PowerShell tab names its own shell, so the daemon may mark the shell's timeline.
    /// </summary>
    [Fact]
    public async Task MarkCleared_NamesWhatTheEndingOwns_FromTheLayoutRecord()
    {
        _handler.FindDesktop = id => Task.FromResult<DesktopSnapshot?>(id == "d1"
            ? new DesktopSnapshot("d1", "D", 0, true, null, DateTime.UtcNow,
                [new ProcessSnapshot("tab", "tab", "powershell", null, null, "local", null, null, "running", true, 0)])
            : null);
        _bridge.NextResult = """{ "throughSeq": 3 }""";

        await Dispatch("sm:mark-cleared",
            """{ "sessionManagerId": "sm-1", "correlationId": "c1", "ending": { "desktopId": "d1", "processId": "tab", "type": "powershell" } }""");

        var sent = Assert.Single(_bridge.SentParams);
        var named = sent.GetProperty("processIds").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("tab", named);
    }

    /// <summary>
    /// A tile riding another tab's manager (a tmux pane, a PTY tile with no shell of its own) names
    /// no shell, so the clear goes out naming nothing and the daemon refuses it — the shared
    /// timeline is not one pane's to fold. And a request with no ending names nothing either.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-1", "correlationId": "c1" }""")]
    [InlineData("""{ "sessionManagerId": "sm-1", "correlationId": "c1", "ending": { "desktopId": "nowhere", "processId": "pane", "type": "pty", "sessionKey": "leader" } }""")]
    public async Task MarkCleared_ForACallerThatOwnsNoShell_NamesNoShell(string payloadJson)
    {
        _handler.FindDesktop = _ => Task.FromResult<DesktopSnapshot?>(null);
        _bridge.NextResult = """{ "throughSeq": 3 }""";

        await Dispatch("sm:mark-cleared", payloadJson);

        var sent = Assert.Single(_bridge.SentParams);
        var named = sent.TryGetProperty("processIds", out var ids)
            ? ids.EnumerateArray().Select(e => e.GetString()).ToArray()
            : [];
        Assert.DoesNotContain("leader", named);
        Assert.DoesNotContain("sm-1", named);
    }

    /// <summary>The page's clear reaches the daemon with what it names, and the daemon's answer reaches the page.</summary>
    [Fact]
    public async Task ClearOutput_ForwardsToTheDaemon_AndSaysTheOutputIsGone()
    {
        _bridge.NextResult = """{ "cleared": 2 }""";

        await Dispatch("sm:clear-output",
            """{ "sessionManagerId": "sm-1", "correlationId": "c1", "executionIds": ["x1"], "clearing": "x2" }""");

        Assert.Equal(new[] { "sm.clearOutput" }, _bridge.Sent);
        var sent = Assert.Single(_bridge.SentParams);
        Assert.Equal("x1", sent.GetProperty("executionIds")[0].GetString());
        Assert.Equal("x2", sent.GetProperty("clearing").GetString());
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:clear-output:result", type);
        Assert.True(payload.GetProperty("removed").GetBoolean());
    }

    /// <summary>
    /// A host whose daemon predates the clear cannot delete, so it is asked for its own mark instead and the window,
    /// which hides what a mark covers, shows the output no more. The answer says it was not deleted.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-1", "correlationId": "c1" }""", "sm.markCleared")]
    [InlineData("""{ "sessionManagerId": "sm-1", "correlationId": "c1", "executionIds": ["x1"] }""", "sm.markExecutionsCleared")]
    public async Task ClearOutput_OnAnOlderDaemon_FallsBackToItsMark(string request, string mark)
    {
        _bridge.UnknownMethods.Add("sm.clearOutput");
        _bridge.NextResult = """{ "throughSeq": 5 }""";

        await Dispatch("sm:clear-output", request);

        Assert.Equal(new[] { "sm.clearOutput", mark }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:clear-output:result", type);
        Assert.False(payload.GetProperty("removed").GetBoolean());
    }

    /// <summary>A console's spare shell is merged by its daemon, which says whether it was, or why not yet.</summary>
    [Fact]
    public async Task MergeShell_ForwardsToTheDaemon_AndAnswersWhatItSaid()
    {
        _bridge.NextResult = """{ "merged": false, "busy": true, "found": false }""";

        await Dispatch("sm:merge-shell", """{ "sessionManagerId": "sm-1", "correlationId": "c1", "into": "sm-2" }""");

        Assert.Equal(new[] { "sm.mergeShell" }, _bridge.Sent);
        Assert.Equal("sm-2", Assert.Single(_bridge.SentParams).GetProperty("into").GetString());
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:merge-shell:result", type);
        Assert.False(payload.GetProperty("merged").GetBoolean());
        Assert.True(payload.GetProperty("busy").GetBoolean());
        Assert.False(payload.GetProperty("found").GetBoolean());
    }

    /// <summary>A daemon that predates the merge keeps the shell: the window is told, and nothing else is tried.</summary>
    [Fact]
    public async Task MergeShell_OnAnOlderDaemon_IsAnError()
    {
        _bridge.UnknownMethods.Add("sm.mergeShell");
        await Dispatch("sm:merge-shell", """{ "sessionManagerId": "sm-1", "correlationId": "c1", "into": "sm-2" }""");
        Assert.Equal(new[] { "sm.mergeShell" }, _bridge.Sent);
        var (type, _) = SingleMessage();
        Assert.Equal("sm:merge-shell:error", type);
    }

    /// <summary>A reply that does not name the line is not a success the caller can act on.</summary>
    [Fact]
    public async Task MarkCleared_ResultWithoutThroughSeq_IsAnError()
    {
        _bridge.NextResult = """{ }""";

        await Dispatch("sm:mark-cleared", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:mark-cleared:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task ListProcesses_ForwardsTheDaemonInstanceIdVerbatim()
    {
        _bridge.NextResult = """{ "processes": [], "daemonInstanceId": "daemon-xyz" }""";

        await Dispatch("sm:list-processes", """{ "sessionManagerId": "sm-1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:processes", type);
        Assert.Equal("daemon-xyz", payload.GetProperty("daemonInstanceId").GetString());
    }

    /// <summary>
    /// A daemon older than the field omits it, and so must the reply: absent means "cannot prove a
    /// restart", which keeps the pre-migration forget-on-missing behaviour. A null would compare
    /// equal to the recorded null and read as proof of the same daemon.
    /// </summary>
    [Fact]
    public async Task ListProcesses_OmitsTheDaemonInstanceIdWhenTheHostReportedNone()
    {
        _bridge.NextResult = """{ "processes": [] }""";

        await Dispatch("sm:list-processes", """{ "sessionManagerId": "sm-1" }""");

        var (_, payload) = SingleMessage();
        Assert.False(payload.TryGetProperty("daemonInstanceId", out _));
    }

    /// <summary>
    /// A superseded reconnect must remove ITS OWN entry. A by-key removal evicts whatever is
    /// registered now — the successor — which then runs untracked: <c>sm:cancel-reconnect</c>
    /// finds nothing to cancel and a third reconnect races it. Same defect, same fix, as
    /// <c>RemoteConnectionManagerBase.StartReconnect</c>.
    /// </summary>
    [Fact]
    public async Task Reconnect_SupersededAttempt_DoesNotEvictTheSuccessorsTracking()
    {
        var manager = new GatedBridgeManager();
        var handler = new SmHandler(
            new MessageSender(_transport,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new StubBridgeManager(_bridge),
            new StubResolver(wslManager: manager),
            _registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        using var _ = handler;

        _registry.Register("sm-r", new WslTransportConfig { Distro = "Ubuntu" });

        // A: takes the tracking slot and blocks inside the manager.
        await routes["sm:reconnect"](JsonDocument.Parse("""{ "sessionManagerId": "sm-r" }""").RootElement);
        var first = await manager.NextAttempt();

        // B: cancels A and takes the slot.
        await routes["sm:reconnect"](JsonDocument.Parse("""{ "sessionManagerId": "sm-r" }""").RootElement);
        var second = await manager.NextAttempt();
        var trackedForB = handler.TrackedReconnect("sm-r");
        Assert.NotNull(trackedForB);

        // A is cancelled, so its finally has run (or is about to). The delay only guards against a
        // slow continuation: correct code never removes B's entry, so this cannot fail spuriously
        // — it can only fail to catch the by-key removal on an impossibly slow machine.
        await first.Cancelled;
        await Task.Delay(100);

        Assert.Same(trackedForB, handler.TrackedReconnect("sm-r"));

        // And the successor is still cancellable, which is the user-visible half.
        await routes["sm:cancel-reconnect"](
            JsonDocument.Parse("""{ "sessionManagerId": "sm-r" }""").RootElement);
        await second.Cancelled.WaitAsync(TestTimeouts.Hang);
    }

    // --- Every reply echoes its request's ids --------------------------------------------------
    // The frontend's correlated request settles ONLY on a reply carrying its own correlationId.
    // sm:processes echoed none, so restore's list settled through a fallback keyed on
    // sessionManagerId — and two concurrent lists of one manager both took the first reply.

    [Fact]
    public async Task ListProcesses_EchoesTheRequestsCorrelationId()
    {
        _bridge.NextResult = """{ "processes": [] }""";

        await Dispatch("sm:list-processes", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:processes", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
    }

    [Theory]
    [InlineData("sm:completions", """{ "sessionManagerId": "sm-1", "input": "l", "correlationId": "c1" }""", "completions:result")]
    [InlineData("sm:children", """{ "sessionManagerId": "sm-1", "path": "/", "correlationId": "c1" }""", "children:result")]
    [InlineData("sm:command-help", """{ "sessionManagerId": "sm-1", "input": "Get-Item", "correlationId": "c1" }""", "sm:command-help:result")]
    public async Task LegacyResultNames_EchoTheRequestsCorrelationId(string route, string payloadJson, string expectedType)
    {
        _bridge.NextResult = """{ "items": [] }""";

        await Dispatch(route, payloadJson);

        var (type, payload) = SingleMessage();
        Assert.Equal(expectedType, type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    // --- sm:cancel is a request with an answer -----------------------------------------------
    // Cancel is how a user gets out of a stuck command. It used to answer success on
    // `sm:cancelled`, which nothing subscribed to and which carried no correlation id, and failure
    // on the generic sm:error — so nothing could learn whether a cancel had landed.

    [Fact]
    public async Task Cancel_AnswersOnItsResultChannel_WithTheDaemonsAnswerAndTheRequestsIds()
    {
        _bridge.NextResult = """{ "cancelled": true }""";

        await Dispatch("sm:cancel", """{ "sessionManagerId": "sm-1", "executionId": "e1", "correlationId": "c1" }""");

        Assert.Equal(new[] { "sm.cancel" }, _bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("e1", payload.GetProperty("executionId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionManagerId").GetString());
        Assert.True(payload.GetProperty("cancelled").GetBoolean());
    }

    /// <summary>
    /// The daemon's reply is forwarded whole: its <c>state</c> is what tells the frontend whether
    /// an <c>sm.complete</c> is still coming (running) or already sent (queued), and a not-found
    /// carries the daemon instance that said so.
    /// </summary>
    [Theory]
    [InlineData("""{ "cancelled": true, "executionId": "e1", "state": "queued", "exitCode": -1 }""", "queued")]
    [InlineData("""{ "cancelled": false, "executionId": "e1", "state": "completed", "exitCode": 0 }""", "completed")]
    [InlineData("""{ "cancelled": false, "executionId": "e1", "state": "not-found", "daemonInstanceId": "d-9" }""", "not-found")]
    public async Task Cancel_ForwardsTheDaemonsWholeReply(string reply, string state)
    {
        _bridge.NextResult = reply;

        await Dispatch("sm:cancel", """{ "sessionManagerId": "sm-1", "executionId": "e1", "force": true, "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel:result", type);
        Assert.Equal(state, payload.GetProperty("state").GetString());
        Assert.Equal("e1", payload.GetProperty("executionId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        using var expected = JsonDocument.Parse(reply);
        foreach (var property in expected.RootElement.EnumerateObject())
            Assert.Equal(property.Value.GetRawText(), payload.GetProperty(property.Name).GetRawText());
    }

    [Fact]
    public async Task Cancel_DaemonRefusal_AnswersOnItsErrorChannel()
    {
        _bridge.NextError = "Session manager belongs to another window";

        await Dispatch("sm:cancel", """{ "sessionManagerId": "sm-1", "executionId": "e1", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("e1", payload.GetProperty("executionId").GetString());
    }

    [Fact]
    public async Task Cancel_HostUnreachable_AnswersOnItsErrorChannel_NotSilence()
    {
        var handler = new SmHandler(
            new MessageSender(_transport,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new UnreachableBridgeManager(), new StubResolver(), _registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        using var _ = handler;

        await routes["sm:cancel"](JsonDocument.Parse(
            """{ "sessionManagerId": "sm-1", "executionId": "e1", "correlationId": "c1" }""").RootElement);

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("unreachable (stub)", payload.GetProperty("error").GetString());
    }

    // --- An unnamed sm:disconnect is refused ----------------------------------------------------

    /// <summary>
    /// An id-less disconnect used to resolve to the DEFAULT manager and tear it down — some other
    /// tab's session, chosen by registration order. A destructive request must name its target.
    /// </summary>
    [Fact]
    public async Task Disconnect_WithoutASessionManagerId_IsRefused_AndStopsNothing()
    {
        _registry.Register("sm-default", new LocalTransportConfig());

        await Dispatch("sm:disconnect", """{ "correlationId": "c1" }""");

        Assert.Empty(_bridge.Sent);
        Assert.True(_registry.TryGet("sm-default", out _));
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Disconnect_Succeeded_EchoesTheRequestsIds()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true }""";

        await Dispatch("sm:disconnect", """{ "sessionManagerId": "sm-1", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:disconnected", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.False(_registry.TryGet("sm-1", out _));
    }

    [Fact]
    public async Task Disconnect_OfAManagerTheDaemonForgot_UnregistersAndSaysItWasNotFound()
    {
        // After a daemon restart the id is the previous daemon's. The daemon answers the
        // disconnect as an idempotent success with found:false; the dead id must not stay
        // registered (listed by sm:list-active, emitting state forever).
        _registry.Register("sm-dead", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true, "found": false, "daemonInstanceId": "d2" }""";

        await Dispatch("sm:disconnect", """{ "sessionManagerId": "sm-dead", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:disconnected", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.False(payload.GetProperty("found").GetBoolean());
        Assert.False(_registry.TryGet("sm-dead", out _));
    }

    /// <summary>
    /// A tile opened on a terminal another session runs (one started from the backlog) has a session of its own.
    /// The daemon's disconnect ends nothing outside the session it names, so the terminal is stopped by its id too,
    /// or closing the tile left it running with nothing pointing at it.
    /// </summary>
    [Fact]
    public async Task Disconnect_OfATile_AlsoStopsItsTerminal_WhicheverSessionRunsIt()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true, "stopped": true, "found": true }""";

        await Dispatch("sm:disconnect", TileEnding);

        Assert.Equal(["sm.disconnect", "sm.stop"], _bridge.Sent);
        Assert.Equal("""{"processId":"p1"}""", _bridge.SentParams[1].GetRawText());
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:disconnected", type);
        Assert.False(payload.TryGetProperty("terminalKept", out _));
        Assert.False(_registry.TryGet("sm-1", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disconnect_OfATile_WhoseTerminalCouldNotBeStopped_SaysSo(bool refused)
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true }""";
        _bridge.OnRequest = method =>
        {
            if (method != "sm.stop") return;
            if (refused) _bridge.NextError = "Another window holds it";
            else _bridge.DeadForNextRequests = 1;
        };

        await Dispatch("sm:disconnect", TileEnding);

        // The session is gone whatever became of the terminal: the page must drop it, and hear of the rest.
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:disconnected", type);
        Assert.False(string.IsNullOrEmpty(payload.GetProperty("terminalKept").GetString()));
        if (refused) Assert.Equal("Another window holds it", payload.GetProperty("terminalKept").GetString());
        Assert.False(_registry.TryGet("sm-1", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_OfATile_ThroughAnUnknownSession_IsStoppedOnTheLocalDaemonOnlyWhenItKnewIt(bool found)
    {
        // Not registered (the backend restarted): the request goes to the local daemon, whatever host the terminal is on.
        _registry.Unregister("sm-1");
        _bridge.NextResult = found ? """{ "disconnected": true, "found": true }""" : """{ "disconnected": true, "found": false }""";

        await Dispatch("sm:disconnect", TileEnding);

        Assert.Equal(found ? ["sm.disconnect", "sm.stop"] : ["sm.disconnect"], _bridge.Sent);
        var payload = SingleMessage().Payload;
        Assert.Equal(!found, payload.TryGetProperty("terminalUnasked", out var unasked));
        if (!found) Assert.False(string.IsNullOrEmpty(unasked.GetString()));
        Assert.False(payload.TryGetProperty("terminalKept", out _));
    }

    [Fact]
    public async Task Disconnect_OfATile_WhoseDaemonWasReplaced_CountsItsTerminalAsEnded()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        Assert.NotNull(_registry.RetireWithDaemon("sm-1"));

        await Dispatch("sm:disconnect", TileEnding);

        // The new daemon is not asked, so one that cannot be reached is no reason to warn.
        Assert.Empty(_bridge.Sent);
        var (type, payload) = SingleMessage();
        Assert.Equal("sm:disconnected", type);
        Assert.False(payload.TryGetProperty("terminalKept", out _));
        Assert.False(payload.TryGetProperty("terminalUnasked", out _));
    }

    [Fact]
    public async Task Detach_OfAConsole_NamesNothing_SoItsShellAndTerminalsRunOn()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true, "retained": true }""";

        await Dispatch("sm:disconnect", """
            { "sessionManagerId": "sm-1", "correlationId": "c-1", "keepTerminal": true,
              "ending": { "processId": "tab", "type": "powershell", "shownDaemonProcessIds": ["p1"] } }
            """);

        Assert.Equal(["sm.disconnect"], _bridge.Sent);
        Assert.False(_bridge.SentParams[0].TryGetProperty("processIds", out _));
    }

    [Fact]
    public async Task Detach_OfATile_LeavesItsTerminalRunning()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true }""";

        await Dispatch("sm:disconnect", TileEnding.Replace("\"ending\"", "\"keepTerminal\": true, \"ending\""));

        Assert.Equal(["sm.disconnect"], _bridge.Sent);
        // Nor named to the daemon, which ends whatever a disconnect names: only the tile's own shell is.
        Assert.Equal(["tile"], _bridge.SentParams[0].GetProperty("processIds").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Disconnect_OfAConsole_StopsNoTerminalById()
    {
        _registry.Register("sm-1", new LocalTransportConfig());
        _bridge.NextResult = """{ "disconnected": true }""";

        await Dispatch("sm:disconnect", """{ "sessionManagerId": "sm-1", "ending": { "processId": "tab", "type": "powershell" } }""");

        Assert.Equal(["sm.disconnect"], _bridge.Sent);
    }

    private const string TileEnding =
        """{ "sessionManagerId": "sm-1", "correlationId": "c1", "ending": { "processId": "tile", "type": "pty", "sessionKey": "tile", "daemonProcessId": "p1" } }""";

    // --- The reconnect controls answer ---------------------------------------------------------

    [Fact]
    public async Task CancelReconnect_NothingInFlight_AnswersThatNothingWasCancelled()
    {
        await Dispatch("sm:cancel-reconnect", """{ "sessionManagerId": "sm-idle", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:cancel-reconnect:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.False(payload.GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task CancelReconnect_InFlight_CancelsAndSaysSo()
    {
        var manager = new GatedBridgeManager();
        var handler = new SmHandler(
            new MessageSender(_transport,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new StubBridgeManager(_bridge),
            new StubResolver(wslManager: manager),
            _registry);
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        using var _ = handler;
        _registry.Register("sm-r", new WslTransportConfig { Distro = "Ubuntu" });

        await routes["sm:reconnect"](JsonDocument.Parse("""{ "sessionManagerId": "sm-r" }""").RootElement);
        var attempt = await manager.NextAttempt();
        await routes["sm:cancel-reconnect"](
            JsonDocument.Parse("""{ "sessionManagerId": "sm-r", "correlationId": "c1" }""").RootElement);

        await attempt.Cancelled.WaitAsync(TestTimeouts.Hang);
        var reply = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (Type: doc.RootElement.GetProperty("type").GetString()!,
                    Payload: doc.RootElement.GetProperty("payload").Clone());
        }).Single(m => m.Type == "sm:cancel-reconnect:result");
        Assert.True(reply.Payload.GetProperty("cancelled").GetBoolean());
        Assert.Equal("c1", reply.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Reconnect_UnknownSessionManager_IsAnsweredWithAnError()
    {
        await Dispatch("sm:reconnect", """{ "sessionManagerId": "sm-gone", "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:reconnect:error", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    // --- The computer's name (ComputerName) -----------------------------------------------------

    /// <summary>
    /// <c>sm:connected</c> names the computer the connection reaches (<c>computerName</c>), decided
    /// by the config from what the daemon reported — for this computer, its own name.
    /// </summary>
    [Fact]
    public async Task Connect_NamesTheComputer()
    {
        _bridge.NextResult = """{ "sessionManagerId": "sm-1", "hostName": "some-other-box", "daemonInstanceId": "d-1" }""";

        await Dispatch("sm:connect", """{ "connectionKind": "local", "correlationId": "c1" }""");

        var connected = _transport.Snapshot().Select(raw =>
        {
            using var doc = JsonDocument.Parse(raw);
            return (Type: doc.RootElement.GetProperty("type").GetString()!, Payload: doc.RootElement.GetProperty("payload").Clone());
        }).Single(m => m.Type == "sm:connected").Payload;
        Assert.Equal("local", connected.GetProperty("connectionKey").GetString());
        Assert.Equal(BeagleTerm.Utilities.ComputerName.Current, connected.GetProperty("computerName").GetString());
        Assert.Equal(BeagleTerm.Utilities.ComputerName.Current, _registry.ComputerNames.For("local"));
    }

    /// <summary>
    /// <c>sm:active-list</c> names an adopted manager's computer as its connect did, and a manager
    /// whose connect this backend never saw by the config's own fallback (the alias, never "").
    /// </summary>
    [Fact]
    public async Task ListActive_NamesEachManagersComputer()
    {
        var hub = new WorkspaceTransportConfig { Hostname = "100.64.0.12", Username = "beagle", Port = 22 };
        var aliased = new WorkspaceTransportConfig { Hostname = "100.64.0.20", HostAlias = "buildhost3", Username = "beagle", Port = 22 };
        _registry.Register("sm-hub", hub);
        _registry.Register("sm-b3", aliased);
        _registry.ComputerNames.Note(hub.ConnectionKey, "basehub");

        await Dispatch("sm:list-active", """{ "correlationId": "c1" }""");

        var (type, payload) = SingleMessage();
        Assert.Equal("sm:active-list", type);
        var byId = payload.GetProperty("sessionManagers").EnumerateArray()
            .ToDictionary(e => e.GetProperty("sessionManagerId").GetString()!, e => e.GetProperty("computerName").GetString());
        Assert.Equal("basehub", byId["sm-hub"]);
        Assert.Equal("buildhost3", byId["sm-b3"]);
    }

    // -- Stubs ----------------------------------------------------------------

    /// <summary>A bridge that answers every RPC with <see cref="NextResult"/> (null by default).</summary>
    private sealed class StubBridge : ISessionBridge
    {
        /// <summary>Raw JSON for the next result, or null for a <c>result: null</c> answer.</summary>
        public string? NextResult { get; set; }

        /// <summary>The raw JSON result by method, in place of <see cref="NextResult"/>; nothing is recorded, as it may be called off the test's thread.</summary>
        public Func<string, string?>? ResultFor { get; set; }

        /// <summary>
        /// How many of the next requests fail as a DEAD bridge fails — the IOException
        /// <c>SessionBridge.SendRequestAsync</c> throws once the transport has closed under it.
        /// </summary>
        public int DeadForNextRequests { get; set; }

        /// <summary>When set, every answer is a JSON-RPC error with this message.</summary>
        public string? NextError { get; set; }

        /// <summary>Called with each method before it is answered, so a test can change what the answer is.</summary>
        public Action<string>? OnRequest { get; set; }

        /// <summary>Methods this daemon does not know (an older build): refused as the daemon refuses them.</summary>
        public HashSet<string> UnknownMethods { get; } = [];

        /// <summary>Every method sent, in order, so a test can see a retry happened.</summary>
        public List<string> Sent { get; } = [];

        /// <summary>The params of every request, serialized, in the order sent.</summary>
        public List<JsonElement> SentParams { get; } = [];

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
            CancellationToken ct = default)
        {
            if (ResultFor is { } resultFor)
                return Task.FromResult(new JsonRpcResponse(1L, resultFor(method) is { } raw ? JsonDocument.Parse(raw).RootElement.Clone() : null, null));
            Sent.Add(method);
            SentParams.Add(JsonSerializer.SerializeToElement(@params));
            OnRequest?.Invoke(method);
            if (DeadForNextRequests > 0)
            {
                DeadForNextRequests--;
                throw new IOException("Session bridge disconnected (stub)");
            }
            if (UnknownMethods.Contains(method))
                return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(JsonRpcProtocol.MethodNotFound, $"Method not found: {method}")));
            if (NextError is { } error)
                return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32000, error)));
            JsonElement? result = NextResult is null
                ? null
                : JsonDocument.Parse(NextResult).RootElement.Clone();
            return Task.FromResult(new JsonRpcResponse(1L, result, null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose()
        {
            NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs("noop", null));
            Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("noop"));
        }
    }

    private sealed class StubBridgeManager : ISessionBridgeManager
    {
        private readonly ISessionBridge _bridge;
        public StubBridgeManager(ISessionBridge bridge) => _bridge = bridge;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(_bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>A manager whose host cannot be reached: every connect fails.</summary>
    private sealed class UnreachableBridgeManager : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromException<ISessionBridge>(new IOException("unreachable (stub)"));

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>
    /// A manager that still hands out the DEAD bridge from get-or-create (the watchdog has not
    /// noticed yet) but whose reconnect has already published a live replacement — and whose
    /// BridgeReconnected already fired, so no event will ever arrive for a late subscriber.
    /// </summary>
    private sealed class AlreadyReconnectedBridgeManager(ISessionBridge dead, ISessionBridge replacement)
        : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(dead);

        public void RemoveBridge(TransportConfig config) { }

        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => replacement;

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>One reconnect attempt: the token it was given, and when that token was cancelled.</summary>
    private sealed record Attempt(CancellationToken Token, Task Cancelled);

    /// <summary>
    /// A bridge manager whose connect never completes on its own — it finishes only when the
    /// caller's token is cancelled, which is what a reconnect being superseded looks like.
    /// </summary>
    private sealed class GatedBridgeManager : ISessionBridgeManager
    {
        private readonly ConcurrentQueue<Attempt> _attempts = new();
        private readonly SemaphoreSlim _arrived = new(0);

        public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => cancelled.TrySetResult());
            _attempts.Enqueue(new Attempt(ct, cancelled.Task));
            _arrived.Release();

            await cancelled.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("unreachable");
        }

        /// <summary>Waits for the next attempt to reach the manager.</summary>
        public async Task<Attempt> NextAttempt()
        {
            await _arrived.WaitAsync(TestTimeouts.Hang);
            Assert.True(_attempts.TryDequeue(out var attempt));
            return attempt!;
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class StubResolver : ITransportResolver
    {
        private readonly ISessionBridgeManager? _wslManager;
        public StubResolver(ISessionBridgeManager? wslManager = null) => _wslManager = wslManager;

        public bool TryParse(string? host, out TransportConfig? config)
        {
            config = null;
            return false;
        }

        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WslTransportConfig ? _wslManager : null;

        public bool IsRemoteDaemon(TransportConfig? config)
            => config is WslTransportConfig or WorkspaceTransportConfig;

        // False, so HandleSmReconnectAsync falls through to GetBridgeManager — the path the
        // bookkeeping lives on.
        public bool TriggerReconnect(string connectionKey) => false;

        public bool CancelConnect(string connectionKey) => false;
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
