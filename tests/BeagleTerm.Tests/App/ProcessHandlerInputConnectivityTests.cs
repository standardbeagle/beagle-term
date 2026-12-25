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
/// Keystrokes and resizes must never START a connect. They used to go through
/// <c>GetOrCreateBridgeAsync(config)</c> with no token, so while a host was down every queued
/// keystroke ran a full bootstrap (up to 180s on WSL), one after another. Now they take the live
/// bridge if there is one and otherwise report "not connected" and drop.
/// </summary>
public sealed class ProcessHandlerInputConnectivityTests
{
    private readonly RecordingTransport _transport = new();
    private readonly SessionTransportRegistry _registry = new();

    private Dictionary<string, Func<JsonElement, Task>> Routes(ISessionBridgeManager local, ISessionBridgeManager wsl)
    {
        var sender = new MessageSender(_transport,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var handler = new ProcessHandler(sender, local, _registry, new Resolver(wsl));
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((type, h) => routes[type] = h);
        return routes;
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement;

    private List<(string Type, JsonElement Payload)> Messages() => _transport.Snapshot().Select(raw =>
    {
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
    }).ToList();

    [Theory]
    [InlineData("process:input", """{ "sessionManagerId": "sm-w", "processId": "p1", "data": "x" }""")]
    [InlineData("process:resize", """{ "sessionManagerId": "sm-w", "processId": "p1", "cols": 80, "rows": 24 }""")]
    public async Task RemoteHostDown_InputAndResize_DoNotConnect_AndReportNotConnected(string route, string payload)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var wsl = new ProbeManager(live: null);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes[route](Json(payload)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, wsl.ConnectCalls);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("not-connected", error.Payload.GetProperty("code").GetString());
        // Never stamped with the processId: ClaudeChat reads a process:error naming its attach
        // target as a failed reattach and forgets the linkage.
        Assert.False(error.Payload.TryGetProperty("processId", out _));
    }

    [Fact]
    public async Task RemoteHostUp_Input_UsesTheLiveBridge_WithoutConnecting()
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var wsl = new ProbeManager(live: bridge);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "x" }"""));

        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Equal(new[] { "process.input" }, bridge.Sent);
    }

    [Theory]
    [InlineData("process:input", """{ "sessionManagerId": "sm-unknown", "processId": "p1", "data": "x" }""")]
    [InlineData("process:resize", """{ "sessionManagerId": "sm-unknown", "processId": "p1", "cols": 80, "rows": 24 }""")]
    public async Task UnknownSessionManager_InputAndResize_AreRefused_NotRoutedToTheLocalDefault(string route, string payload)
    {
        var local = new ProbeManager(live: new RecordingBridge());
        var routes = Routes(local, new ProbeManager(live: null));

        await routes[route](Json(payload)).WaitAsync(TestTimeouts.Hang);

        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("unknown-session-manager", error.Payload.GetProperty("code").GetString());
        Assert.Equal(0, local.ConnectCalls);
    }

    // ── A manager retired with its REPLACED daemon ────────────────────────────────────────────
    // The user pressed "Replace now" on an SSH host: the backend retired the old manager id
    // ("its daemon was replaced"), and every terminal it ran died with that daemon. The panes
    // still named the old id. Input was refused as "unknown session manager" and dropped without a
    // word, a reattach or takeover was asked of the LOCAL daemon, and the panes sat live-looking
    // over dead terminals. A retired id is proof, not an unknown, and every route answers it alike.

    /// <summary>Registers sm-old under daemon d-1, then a reconnect's sm-new under d-2, and retires sm-old as SmConnectHandler does.</summary>
    private void RetireOldManagerWithItsDaemon()
    {
        _registry.Register("sm-old", new WslTransportConfig { Distro = "Ubuntu" }, "uri:wsl://Ubuntu", "d-1");
        _registry.Register("sm-new", new WslTransportConfig { Distro = "Ubuntu" }, "uri:wsl://Ubuntu", "d-2");
        foreach (var id in _registry.Supersession("sm-new").Retired) _registry.RetireWithDaemon(id);
    }

    [Theory]
    [InlineData("process:input", """{ "sessionManagerId": "sm-old", "processId": "p1", "data": "x", "correlationId": "k1" }""")]
    [InlineData("process:resize", """{ "sessionManagerId": "sm-old", "processId": "p1", "cols": 80, "rows": 24, "correlationId": "k1" }""")]
    public async Task RetiredWithDaemon_InputAndResize_SayTheDaemonWasReplaced_ToTheWriteThatAsked(string route, string payload)
    {
        RetireOldManagerWithItsDaemon();
        var localBridge = new RecordingBridge();
        var wslBridge = new RecordingBridge();
        var routes = Routes(new ProbeManager(live: localBridge), new ProbeManager(live: wslBridge));

        await routes[route](Json(payload)).WaitAsync(TestTimeouts.Hang);

        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("daemon-restarted", error.Payload.GetProperty("code").GetString());
        // The terminal matches its refused write on the write's correlation id.
        Assert.Equal("k1", error.Payload.GetProperty("correlationId").GetString());
        Assert.False(error.Payload.TryGetProperty("processId", out _));
        Assert.Empty(localBridge.Sent);
        Assert.Empty(wslBridge.Sent);
    }

    [Fact]
    public async Task RetiredWithDaemon_AttachAndTakeover_AreAnsweredHere_NeverAskedOfTheLocalDaemon()
    {
        RetireOldManagerWithItsDaemon();
        var localBridge = new RecordingBridge();
        var local = new ConnectingManager(localBridge);
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:attach"](Json("""{ "sessionManagerId": "sm-old", "processId": "p1", "takeover": "client-9", "correlationId": "a1" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, local.ConnectCalls);
        Assert.Empty(localBridge.Sent);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("daemon-restarted", error.Payload.GetProperty("code").GetString());
        // An attach's failure names its target, so the block (and a takeover) can match it.
        Assert.Equal("p1", error.Payload.GetProperty("processId").GetString());
        Assert.Equal("a1", error.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task RetiredWithDaemon_Spawn_IsSessionManagerGone_SoTheSpawnerRebindsAndResends()
    {
        RetireOldManagerWithItsDaemon();
        var local = new ConnectingManager(new RecordingBridge());
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:spawn"](Json("""{ "sessionManagerId": "sm-old", "command": "claude", "correlationId": "s1" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, local.ConnectCalls);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("session-manager-gone", error.Payload.GetProperty("code").GetString());
        Assert.Equal("s1", error.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task RetiredWithDaemon_Kill_IsAlreadyDone()
    {
        RetireOldManagerWithItsDaemon();
        var localBridge = new RecordingBridge();
        var routes = Routes(new ConnectingManager(localBridge), new ProbeManager(live: null));

        await routes["process:kill"](Json("""{ "sessionManagerId": "sm-old", "processId": "p1", "correlationId": "x1" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Empty(localBridge.Sent);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("not-found", error.Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheManagerThatReplacedIt_StillTakesInput()
    {
        RetireOldManagerWithItsDaemon();
        var wslBridge = new RecordingBridge();
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: wslBridge));

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-new", "processId": "p2", "data": "eA==" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { "process.input" }, wslBridge.Sent);
        Assert.Empty(Messages());
    }

    // ── Numbered keys (process:input {typed}) ─────────────────────────────────────────────────

    private const string NumberedKey =
        """{ "sessionManagerId": "sm-w", "processId": "p1", "data": "bA==", "typist": "page-1", "correlationId": "k1", "typed": { "run": 2, "seq": 5, "again": true, "place": "77.runs" } }""";

    [Theory]
    [InlineData("""{"processId":"p1","written":true,"typed":{"run":2,"through":5,"shows":"shown","place":"77.runs"}}""", true)]
    [InlineData("""{"processId":"p1","written":true}""", false)] // an older session server
    public async Task ANumberedKey_ReachesTheDaemonAsSent_AndItsAnswerReachesThePage(string result, bool numbered)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge { Result = result };

        await Routes(new ProbeManager(live: null), new ProbeManager(live: bridge))["process:input"](Json(NumberedKey));

        var typed = Json(Assert.Single(bridge.Params)).GetProperty("typed");
        Assert.Equal((2, 5, true, "77.runs"), (typed.GetProperty("run").GetInt32(), typed.GetProperty("seq").GetInt32(),
            typed.GetProperty("again").GetBoolean(), typed.GetProperty("place").GetString()));
        var answer = Assert.Single(Messages());
        Assert.Equal("process:input-ack", answer.Type);
        Assert.Equal("k1", answer.Payload.GetProperty("correlationId").GetString());
        var has = answer.Payload.TryGetProperty("typed", out var back) && back.ValueKind == JsonValueKind.Object;
        Assert.Equal(numbered, has);
        if (numbered) Assert.Equal(5, back.GetProperty("through").GetInt32());
    }

    [Fact]
    public async Task ARefusedNumberedKey_SaysWhy_AndWhichKeysTheDaemonHas()
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var data = Json("""{"processId":"p1","code":"typed-elsewhere","typed":{"run":2,"through":4}}""");
        var bridge = new RecordingBridge { Refusal = new JsonRpcError(-32602, "Not typed", data) };

        await Routes(new ProbeManager(live: null), new ProbeManager(live: bridge))["process:input"](Json(NumberedKey));

        var error = Assert.Single(Messages());
        Assert.Equal("process:error", error.Type);
        Assert.Equal("typed-elsewhere", error.Payload.GetProperty("code").GetString());
        Assert.Equal(4, error.Payload.GetProperty("typedThrough").GetInt32());
    }

    // ── Typing the program never read (process:take-unread) ────────────────────────────────────

    [Fact]
    public async Task Input_NamesItsTypist_AndTheAnswerGoesOnlyToTheQuestionThatAsked()
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: bridge));

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "bA==", "typist": "page-1" }"""));
        bridge.Result = """{"processId":"p1","text":"ls\n","withheld":true}""";
        await routes["process:take-unread"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "typist": "page-1", "correlationId": "t1" }"""));

        Assert.Equal(new[] { "process.input", "process.takeUnread" }, bridge.Sent);
        Assert.All(bridge.Params, p => Assert.Equal("page-1", Json(p).GetProperty("typist").GetString()));
        var answer = Assert.Single(Messages());
        Assert.Equal("process:take-unread:result", answer.Type);
        Assert.Equal("t1", answer.Payload.GetProperty("correlationId").GetString());
        Assert.Equal("ls\n", answer.Payload.GetProperty("text").GetString());
        Assert.True(answer.Payload.GetProperty("withheld").GetBoolean());
    }

    /// <summary>"Run again" is always answered, with the daemon's reason in a word the page knows and none of its text.</summary>
    [Theory]
    [InlineData(null, "process:run-command:result", null)]
    [InlineData("draft-present", "process:run-command:error", "draft-present")]
    [InlineData("not-at-prompt", "process:run-command:error", "not-at-prompt")]
    [InlineData("something-new", "process:run-command:error", null)]
    public async Task RunCommand_IsAnswered_WithTheReasonItWasNotTyped(string? refused, string type, string? code)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge { Result = """{"processId":"p1","written":true}""" };
        if (refused is not null) bridge.Refusal = new JsonRpcError(-32602, "typed: hunter2", Json($$"""{ "code": "{{refused}}" }"""));

        await Routes(new ProbeManager(live: null), new ProbeManager(live: bridge))["process:run-command"](
            Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "line": "npm run dev", "correlationId": "r1" }"""));

        var sent = Json(Assert.Single(bridge.Params));
        Assert.True(sent.GetProperty("command").GetBoolean());
        Assert.Equal("npm run dev", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(sent.GetProperty("data").GetString()!)));
        var answer = Assert.Single(Messages());
        Assert.Equal(type, answer.Type);
        Assert.Equal("r1", answer.Payload.GetProperty("correlationId").GetString());
        Assert.Equal(code, answer.Payload.TryGetProperty("code", out var c) ? c.GetString() : null);
        Assert.DoesNotContain("hunter2", answer.Payload.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>Never a connect for it, never the daemon's words, and never without saying who typed.</summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "correlationId": "t1" }""", true)]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "typist": "page-1", "correlationId": "t1" }""", false)]
    public async Task TakeUnread_ThatCannotBeAsked_IsAnError_WithoutConnecting(string payload, bool hostUp)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var wsl = new ProbeManager(live: hostUp ? bridge : null);

        await Routes(new ProbeManager(live: null), wsl)["process:take-unread"](Json(payload)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Empty(bridge.Sent);
        Assert.Equal("t1", Assert.Single(Messages()).Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task TakeUnread_RefusedByTheDaemon_SaysNothingOfWhatItSaid()
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge { Refusal = new JsonRpcError(-32603, "typed: hunter2") };

        await Routes(new ProbeManager(live: null), new ProbeManager(live: bridge))["process:take-unread"](
            Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "typist": "page-1", "correlationId": "t1" }"""));

        Assert.DoesNotContain("hunter2", Assert.Single(Messages()).Payload.GetRawText(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Flow-control acks ride the live bridge as notifications and never answer the page: an ack
    /// sent by a closing terminal after the host went away is nobody's error.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "bytes": 65536 }""", """{"processId":"p1","bytes":65536}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "stop": true }""", """{"processId":"p1","stop":true}""")]
    public async Task OutputAcks_AreNotificationsOnTheLiveBridge(string payload, string forwarded)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var wsl = new ProbeManager(live: bridge);
        var routes = Routes(new ProbeManager(live: null), wsl);

        await routes["process:ack-output"](Json(payload)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { "process.ackOutput" }, bridge.Notified);
        Assert.Equal(new[] { forwarded }, bridge.NotifiedParams);
        Assert.Empty(bridge.Sent);
        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Empty(Messages());
    }

    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1" }""")]       // host down
    [InlineData("""{ "sessionManagerId": "sm-unknown", "processId": "p1" }""")] // never registered
    public async Task OutputAcks_WithNowhereToGo_AreDroppedSilently(string payload)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var localBridge = new RecordingBridge();
        var local = new ProbeManager(live: localBridge);
        var wsl = new ProbeManager(live: null);
        var routes = Routes(local, wsl);

        await routes["process:ack-output"](Json(payload)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, wsl.ConnectCalls);
        Assert.Equal(0, local.ConnectCalls);
        Assert.Empty(localBridge.Notified); // an unknown manager is never defaulted to the local daemon
        Assert.Empty(Messages());
    }

    /// <summary>
    /// A spawn naming a manager this backend does not know used to fall through to the LOCAL
    /// daemon, the same hole input and resize had already closed: a stale remote id after a
    /// backend restart started its program on the wrong machine, or was refused there with a
    /// "not found" that said nothing about the host it named.
    /// </summary>
    [Fact]
    public async Task UnknownSessionManager_Spawn_IsRefused_WithTheRequestsCorrelationId()
    {
        var local = new ConnectingManager(new RecordingBridge());
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:spawn"](Json("""{ "sessionManagerId": "sm-unknown", "command": "htop", "correlationId": "c1" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(0, local.ConnectCalls);
        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("unknown-session-manager", error.Payload.GetProperty("code").GetString());
        Assert.Equal("c1", error.Payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-unknown", error.Payload.GetProperty("sessionManagerId").GetString());
    }

    /// <summary>
    /// <c>"sessionManagerId": null</c> is "none named", exactly as an absent field is. It used to
    /// read as a null id that skipped the default, so the spawn reached the daemon naming no
    /// manager and was refused for a missing parameter.
    /// </summary>
    [Fact]
    public async Task ExplicitNullSessionManagerId_Spawn_UsesTheDefault()
    {
        _registry.Register("sm-local", new LocalTransportConfig());
        var bridge = new RecordingBridge();
        var routes = Routes(new ConnectingManager(bridge), new ProbeManager(live: null));

        await routes["process:spawn"](Json("""{ "sessionManagerId": null, "command": "htop", "correlationId": "c1" }"""))
            .WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { "process.spawn" }, bridge.Sent);
        Assert.Contains("\"sessionManagerId\":\"sm-local\"", bridge.Params[0]);
        var spawned = Assert.Single(Messages(), m => m.Type == "process:spawned");
        Assert.Equal("c1", spawned.Payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task LocalDaemonDown_Input_DoesNotRespawnIt()
    {
        var local = new ProbeManager(live: null);
        var routes = Routes(local, new ProbeManager(live: null));

        await routes["process:input"](Json("""{ "processId": "p1", "data": "x" }"""));

        Assert.Equal(0, local.ConnectCalls);
        Assert.Contains(Messages(), m => m.Type == "process:error");
    }

    /// <summary>
    /// B11: the chat marks the write that starts a /claude turn, and that mark survives the GUI
    /// hop; input without it is forwarded exactly as before.
    /// </summary>
    [Theory]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": true }""", """{"processId":"p1","data":"eA==","turnStart":true}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==" }""", """{"processId":"p1","data":"eA=="}""")]
    [InlineData("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": false }""", """{"processId":"p1","data":"eA=="}""")]
    public async Task TurnStart_IsForwardedToTheDaemon(string payload, string forwarded)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge();
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: bridge));

        await routes["process:input"](Json(payload)).WaitAsync(TestTimeouts.Hang);

        Assert.Equal(new[] { forwarded }, bridge.Params);
    }

    /// <summary>
    /// A refused input reaches the chat with the daemon's reason: who holds the process, that it
    /// is gone, or that the write may have reached it part-way. The holder used to be dropped here.
    /// </summary>
    [Theory]
    [InlineData("""{"processId":"p1","code":"delivery-uncertain"}""", "delivery-uncertain", null)]
    [InlineData("""{"processId":"p1","code":"process-exited"}""", "process-exited", null)]
    [InlineData("""{"holderClientId":"client-7"}""", "held-elsewhere", "client-7")]
    [InlineData("""{"processId":"p1","code":"something-new"}""", null, null)]
    public async Task ARefusedInput_CarriesTheDaemonsCode_AndHolder(string data, string? code, string? holder)
    {
        _registry.Register("sm-w", new WslTransportConfig { Distro = "Ubuntu" });
        var bridge = new RecordingBridge
        {
            Refusal = new JsonRpcError(JsonRpcProtocol.InternalError, "refused", Json(data)),
        };
        var routes = Routes(new ProbeManager(live: null), new ProbeManager(live: bridge));

        await routes["process:input"](Json("""{ "sessionManagerId": "sm-w", "processId": "p1", "data": "eA==", "turnStart": true }"""))
            .WaitAsync(TestTimeouts.Hang);

        var error = Assert.Single(Messages(), m => m.Type == "process:error");
        Assert.Equal("p1", error.Payload.GetProperty("processId").GetString());
        Assert.Equal(code, error.Payload.TryGetProperty("code", out var c) ? c.GetString() : null);
        Assert.Equal(holder, error.Payload.TryGetProperty("holderClientId", out var h) ? h.GetString() : null);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ProbeManager(ISessionBridge? live) : ISessionBridgeManager
    {
        public int ConnectCalls;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromException<ISessionBridge>(new InvalidOperationException("must not connect"));
        }

        public void RemoveBridge(TransportConfig config) { }
        public bool CanReportConnectedBridge => true;
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => live;

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    /// <summary>A manager whose connect succeeds with <paramref name="bridge"/>.</summary>
    private sealed class ConnectingManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public int ConnectCalls;

        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
        {
            Interlocked.Increment(ref ConnectCalls);
            return Task.FromResult(bridge);
        }

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
    }

    private sealed class RecordingBridge : ISessionBridge
    {
        public List<string> Sent { get; } = [];
        /// <summary>Each request's params, serialized, in the order they were sent.</summary>
        public List<string> Params { get; } = [];
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Sent.Add(method);
            Params.Add(JsonSerializer.Serialize(@params));
            return Task.FromResult(Refusal is { } refusal
                ? new JsonRpcResponse(1L, null, refusal)
                : new JsonRpcResponse(1L, JsonDocument.Parse(Result).RootElement.Clone(), null));
        }

        public string Result { get; set; } = "{}";

        /// <summary>When set, every request is answered with this error.</summary>
        public JsonRpcError? Refusal { get; set; }

        public List<string> Notified { get; } = [];
        public List<string> NotifiedParams { get; } = [];

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Notified.Add(method);
            NotifiedParams.Add(JsonSerializer.Serialize(@params));
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class Resolver(ISessionBridgeManager wsl) : ITransportResolver
    {
        public bool TryParse(string? host, out TransportConfig? config) { config = null; return false; }
        public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
            => config is WslTransportConfig ? wsl : null;
        public bool IsRemoteDaemon(TransportConfig? config) => config is WslTransportConfig;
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
