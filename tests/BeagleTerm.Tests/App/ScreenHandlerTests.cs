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
/// The GUI relay for a phone's terminal view and input (W5, <c>screen:*</c> / <c>msg:send</c>): what it asks the
/// daemon, that every typing request says it is a device's, and that a refusal reaches the phone with its reason.
/// </summary>
public sealed class ScreenHandlerTests
{
    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptBridge Bridge = new();
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public Rig(bool deviceInput = true, bool atPrompt = true)
        {
            Bridge.On("server.capabilities", deviceInput
                ? atPrompt ? """{"methods":[],"features":["window.remote","input.atPrompt","input.device"]}"""
                    : """{"methods":[],"features":["window.remote","input.device"]}"""
                : """{"methods":[],"features":["window.remote"]}""");
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var registry = new SessionTransportRegistry();
            // A host route leads to its connection or nowhere; one nothing made is refused.
            registry.SetHostLink(new HostLink("host:me@box:22", TransportConfig.Parse("workspace://me@box:22")!, Bridge, 1));
            new ScreenHandler(sender, new SessionManagerBridgeResolver(new StubManager(Bridge), null, registry), registry, () => null)
                .Register((t, h) => _routes[t] = h);
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
        {
            await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(Assert.Single(Transport.Snapshot()));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
    }

    [Fact]
    public async Task Watch_AsksForAStyledWatch_AndAnswersWithItsId()
    {
        var rig = new Rig();
        rig.Bridge.On("process.watch", """{"watchId":"w1","processId":"p1","intervalMs":100,"daemonInstanceId":"d1"}""");
        var (type, payload) = await rig.SendAsync("screen:watch", """{"correlationId":"c1","processId":"p1"}""");
        Assert.Equal("screen:watch:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("w1", payload.GetProperty("watchId").GetString());
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("process.watch", method);
        Assert.Contains("\"styles\":true", sent);
        // Nothing that could size or claim the terminal.
        Assert.DoesNotContain("cols", sent);
        Assert.DoesNotContain("attach", sent);
    }

    [Fact]
    public async Task Input_IsADevicesKeys_AndFullTerminalOnlyFromItsOwnType()
    {
        var rig = new Rig();
        rig.Bridge.On("process.input", """{"written":true}""");
        var (type, _) = await rig.SendAsync("screen:input", """{"correlationId":"c1","processId":"p1","data":"MQ=="}""");
        Assert.Equal("screen:input:result", type);
        var sent = Assert.Single(rig.Bridge.Requests, r => r.Method != "server.capabilities").Params;
        Assert.Contains("\"device\":true", sent);
        Assert.DoesNotContain("fullTerminal", sent);

        var any = new Rig();
        any.Bridge.On("process.input", """{"written":true}""");
        await any.SendAsync("screen:inputAny", """{"correlationId":"c2","processId":"p1","data":"MQ==","fullTerminal":false}""");
        Assert.Contains("\"fullTerminal\":true", Assert.Single(any.Bridge.Requests, r => r.Method == "process.input").Params);
    }

    [Fact]
    public async Task ANumberedKey_KeepsItsNumber_AndItsAnswerOrRefusalSaysHowFarTheyGot()
    {
        const string key = """{"correlationId":"c1","processId":"p1","data":"MQ==","typist":"phone-1","typed":{"run":2,"seq":3,"place":"9.runs"}}""";
        var rig = new Rig();
        rig.Bridge.On("process.input", """{"written":true,"typed":{"run":2,"through":3,"shows":"shown","place":"9.runs"}}""");
        var (_, payload) = await rig.SendAsync("screen:input", key);
        var sent = Assert.Single(rig.Bridge.Requests, r => r.Method == "process.input").Params;
        Assert.Contains("\"typist\":\"phone-1\"", sent);
        Assert.Contains("\"seq\":3", sent);
        Assert.Equal(3, payload.GetProperty("typed").GetProperty("through").GetInt32());

        var refused = new Rig();
        refused.Bridge.Refuse("process.input", -32602, "Not typed", """{"processId":"p1","reason":"typed-elsewhere","typed":{"run":2,"through":2}}""");
        (_, payload) = await refused.SendAsync("screen:input", key);
        Assert.Equal("typed-elsewhere", payload.GetProperty("code").GetString());
        Assert.Equal(2, payload.GetProperty("typedThrough").GetInt32());

        // A no without a reason is still a no, not a lost link.
        var bare = new Rig();
        bare.Bridge.Refuse("process.input", -32602, "No", "{}");
        (_, payload) = await bare.SendAsync("screen:input", key);
        Assert.Equal("refused", payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ALineForAPrompt_IsRelayedAsOne_FromAFullTerminalOnly()
    {
        var any = new Rig();
        any.Bridge.On("process.input", """{"written":true}""");
        await any.SendAsync("screen:inputAny", """{"correlationId":"c1","processId":"p1","data":"MQ==","atPrompt":true}""");
        Assert.Contains("\"atPrompt\":true", Assert.Single(any.Bridge.Requests, r => r.Method == "process.input").Params);

        var agent = new Rig();
        agent.Bridge.On("process.input", """{"written":true}""");
        await agent.SendAsync("screen:input", """{"correlationId":"c2","processId":"p1","data":"MQ==","atPrompt":true}""");
        Assert.DoesNotContain("atPrompt", Assert.Single(agent.Bridge.Requests, r => r.Method == "process.input").Params);
    }

    [Fact]
    public async Task ALineForAPrompt_IsNotSentToADaemonThatWouldTypeItAnywhere()
    {
        var rig = new Rig(atPrompt: false);
        rig.Bridge.On("process.input", """{"written":true}""");
        var (type, payload) = await rig.SendAsync("screen:inputAny", """{"correlationId":"c1","processId":"p1","data":"MQ==","atPrompt":true}""");
        Assert.Equal("screen:inputAny:error", type);
        Assert.Equal("cannot-check", payload.GetProperty("code").GetString());
        Assert.DoesNotContain(rig.Bridge.Requests, r => r.Method == "process.input");
    }

    [Fact]
    public async Task Resume_ContinuesAStoppedProgram_AsTheUsersWindow()
    {
        var rig = new Rig();
        rig.Bridge.On("process.resume", """{"processId":"p1","resumed":true,"suspended":false}""");
        var (type, payload) = await rig.SendAsync("screen:resume", """{"correlationId":"c1","processId":"p1"}""");
        Assert.Equal("screen:resume:result", type);
        Assert.False(payload.GetProperty("suspended").GetBoolean());
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("process.resume", method);
        Assert.Contains("\"window\":true", sent);
    }

    [Fact]
    public async Task ARefusal_ReachesThePhone_WithItsReason_AndTheHolderToName()
    {
        var rig = new Rig();
        rig.Bridge.Refuse("process.input", -32602, "Held by another client",
            """{"processId":"p1","reason":"held","holderClientId":"win-1"}""");
        var (type, payload) = await rig.SendAsync("screen:input", """{"correlationId":"c1","processId":"p1","data":"DQ=="}""");
        Assert.Equal("screen:input:error", type);
        Assert.Equal("held", payload.GetProperty("code").GetString());
        Assert.Equal("win-1", payload.GetProperty("holderClientId").GetString());
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task Send_IsTypedNow_AsADevice_NeverHeldUntilReady_AndSaysWhatBecameOfIt()
    {
        // A terminal is never queued by BeagleTerm: a busy TUI (Claude Code mid-turn) queues a typed line itself.
        var rig = new Rig();
        rig.Bridge.On("msg.send", """{"messageId":"m1","results":[{"address":"%1","processId":"p1","delivered":true,"mode":"typed","status":"delivered","submitted":true}]}""");
        var (type, payload) = await rig.SendAsync("msg:send", """{"correlationId":"c1","processId":"p1","text":"run the tests"}""");
        Assert.Equal("msg:send:result", type);
        Assert.Equal("delivered", payload.GetProperty("status").GetString());
        var sent = Assert.Single(rig.Bridge.Requests, r => r.Method != "server.capabilities").Params;
        Assert.Contains("\"mode\":\"typed\"", sent);
        Assert.Contains("\"interrupt\":true", sent);
        Assert.DoesNotContain("whenReady", sent);
        Assert.Contains("\"device\":true", sent);
    }

    /// <summary>
    /// A daemon older than W5 would ignore device: true and take a phone's keys under a remote window's W1 rules
    /// (plain shells, password prompts): typing is refused there before it is sent; watching still works.
    /// </summary>
    [Fact]
    public async Task ADaemonWithoutDeviceInput_IsNotTypedInto_ButCanBeWatched()
    {
        var rig = new Rig(deviceInput: false);
        rig.Bridge.On("process.input", """{"written":true}""");
        var (type, payload) = await rig.SendAsync("screen:input",
            """{"correlationId":"c1","processId":"p1","data":"MQ==","sessionManagerId":"host:me@box:22"}""");
        Assert.Equal("screen:input:error", type);
        Assert.Equal("too-old", payload.GetProperty("code").GetString());
        Assert.DoesNotContain(rig.Bridge.Requests, r => r.Method == "process.input");

        var send = new Rig(deviceInput: false);
        var (sendType, sendPayload) = await send.SendAsync("msg:send", """{"correlationId":"c2","processId":"p1","text":"hi"}""");
        Assert.Equal("msg:send:error", sendType);
        Assert.Equal("too-old", sendPayload.GetProperty("code").GetString());
        Assert.DoesNotContain(send.Bridge.Requests, r => r.Method == "msg.send");

        var watch = new Rig(deviceInput: false);
        watch.Bridge.On("process.watch", """{"watchId":"w1"}""");
        var (watchType, _) = await watch.SendAsync("screen:watch", """{"correlationId":"c3","processId":"p1"}""");
        Assert.Equal("screen:watch:result", watchType);
    }

    [Theory]
    [InlineData("screen:watch", """{"correlationId":"c1"}""")]
    [InlineData("screen:resume", """{"correlationId":"c1"}""")]
    [InlineData("screen:input", """{"correlationId":"c1","processId":"p1"}""")]
    [InlineData("msg:send", """{"correlationId":"c1","processId":"p1","text":"   "}""")]
    public async Task AMalformedRequest_IsRefusedWithoutAskingTheDaemon(string type, string json)
    {
        var rig = new Rig();
        var (reply, payload) = await rig.SendAsync(type, json);
        Assert.Equal(type + ":error", reply);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    // -- "Type anyway", remembered (the web host's typeWhileHeld) -----------------------------------------------

    private const string HeldData = """{"processId":"p1","reason":"held","holderClientId":"win-1"}""";

    /// <summary>A daemon that holds the terminal for win-1: refuses until the request names it.</summary>
    private static Func<string, JsonRpcResponse> HeldUnlessNamed(string okJson) => json =>
        json.Contains("\"force\":\"win-1\"") ? ScriptBridge.Ok(okJson) : ScriptBridge.Error(-32602, "Held by another client", HeldData);

    [Fact]
    public async Task AGrantedSession_IsNotAskedAgain_TheHeldKeysAreResentNamingTheHolder()
    {
        var rig = new Rig();
        rig.Bridge.When("process.input", HeldUnlessNamed("""{"written":true}"""));
        var (type, payload) = await rig.SendAsync("screen:input",
            """{"correlationId":"c1","processId":"p1","data":"DQ==","typeWhileHeld":true}""");
        Assert.Equal("screen:input:result", type);
        Assert.True(payload.GetProperty("typedWhileHeld").GetBoolean());
        var inputs = rig.Bridge.Requests.Where(r => r.Method == "process.input").Select(r => r.Params).ToList();
        Assert.Equal(2, inputs.Count);
        Assert.DoesNotContain("force", inputs[0]);
        Assert.Contains("\"force\":\"win-1\"", inputs[1]);
        // Still a device's keys: the resend lifts only the holder, every other device rule is the daemon's again.
        Assert.Contains("\"device\":true", inputs[1]);
        Assert.DoesNotContain("typeWhileHeld", inputs[1]);
    }

    [Fact]
    public async Task WithoutAGrant_AHeldTerminal_IsStillAsked()
    {
        var rig = new Rig();
        rig.Bridge.When("process.input", HeldUnlessNamed("""{"written":true}"""));
        var (type, payload) = await rig.SendAsync("screen:input", """{"correlationId":"c1","processId":"p1","data":"DQ=="}""");
        Assert.Equal("screen:input:error", type);
        Assert.Equal("held", payload.GetProperty("code").GetString());
        Assert.Single(rig.Bridge.Requests, r => r.Method == "process.input");
    }

    [Fact]
    public async Task AGrant_LiftsOnlyTheHolder_ASecretPromptIsStillRefused()
    {
        var rig = new Rig();
        rig.Bridge.Refuse("process.input", -32602, "It asks for a secret", """{"processId":"p1","reason":"secret-prompt"}""");
        var (type, payload) = await rig.SendAsync("screen:input",
            """{"correlationId":"c1","processId":"p1","data":"DQ==","typeWhileHeld":true}""");
        Assert.Equal("screen:input:error", type);
        Assert.Equal("secret-prompt", payload.GetProperty("code").GetString());
        Assert.Single(rig.Bridge.Requests, r => r.Method == "process.input");
    }

    [Fact]
    public async Task AGrantedSession_SendsALine_IntoAHeldAgent_WithoutBeingAskedAgain()
    {
        var rig = new Rig();
        rig.Bridge.When("msg.send", json => json.Contains("\"force\":\"win-1\"")
            ? ScriptBridge.Ok("""{"messageId":"m2","results":[{"processId":"p1","status":"delivered","submitted":true}]}""")
            : ScriptBridge.Ok("""{"messageId":"m1","results":[{"processId":"p1","status":"refused","reason":"held","holderClientId":"win-1"}]}"""));
        var (type, payload) = await rig.SendAsync("msg:send",
            """{"correlationId":"c1","processId":"p1","text":"go on","typeWhileHeld":true}""");
        Assert.Equal("msg:send:result", type);
        Assert.Equal("delivered", payload.GetProperty("status").GetString());
        Assert.True(payload.GetProperty("typedWhileHeld").GetBoolean());
        Assert.Equal(2, rig.Bridge.Requests.Count(r => r.Method == "msg.send"));
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        private readonly ConcurrentDictionary<string, Func<string, JsonRpcResponse>> _dynamic = new();

        /// <summary>Answers <paramref name="method"/> by what its params say (each request's serialized params).</summary>
        public void When(string method, Func<string, JsonRpcResponse> answer) => _dynamic[method] = answer;

        public static JsonRpcResponse Ok(string resultJson) => new(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public static JsonRpcResponse Error(int code, string message, string dataJson) =>
            new(1L, null, new JsonRpcError(code, message, JsonDocument.Parse(dataJson).RootElement.Clone()));

        public void Refuse(string method, int code, string message, string dataJson)
            => _answers[method] = new JsonRpcResponse(1L, null,
                new JsonRpcError(code, message, JsonDocument.Parse(dataJson).RootElement.Clone()));

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var json = JsonSerializer.Serialize(@params);
            _log.Enqueue((method, json));
            if (_dynamic.TryGetValue(method, out var answer)) return Task.FromResult(answer(json));
            return Task.FromResult(_answers.TryGetValue(method, out var r)
                ? r
                : new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found")));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public void Dispose() { }
    }

    private sealed class StubManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
            => Task.FromResult(bridge);

        public void RemoveBridge(TransportConfig config) { }

        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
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

    [Fact]
    public async Task APromptAnswer_IsRelayedAsADevices_AndALostRaceSaysWhereItWasAnswered()
    {
        var rig = new Rig();
        rig.Bridge.On("sm.promptAnswer", """{"answered":true}""");
        var (type, _) = await rig.SendAsync("prompt:answer",
            """{"correlationId":"c1","promptId":"0123456789abcdef0123456789abcdef","values":{"name":"ada"}}""");
        Assert.Equal("prompt:answer:result", type);
        var sent = Assert.Single(rig.Bridge.Requests, r => r.Method == "sm.promptAnswer").Params;
        Assert.Contains("\"device\":true", sent);
        Assert.Contains("\"values\":{\"name\":\"ada\"}", sent);
        // A device never names a verified device itself: only /api/prompt/answer adds approvedBy, after an assertion.
        Assert.DoesNotContain("approvedBy", sent);

        var late = new Rig();
        late.Bridge.Refuse("sm.promptAnswer", -32602, "Already answered on the desktop", """{"reason":"answered","on":"desktop"}""");
        var (lateType, payload) = await late.SendAsync("prompt:answer",
            """{"correlationId":"c2","promptId":"0123456789abcdef0123456789abcdef","choices":[0],"approvedBy":{"deviceId":"d_x","method":"webauthn"}}""");
        Assert.Equal("prompt:answer:error", lateType);
        Assert.Equal("answered", payload.GetProperty("code").GetString());
        Assert.Equal("desktop", payload.GetProperty("on").GetString());
        Assert.DoesNotContain("approvedBy", Assert.Single(late.Bridge.Requests, r => r.Method == "sm.promptAnswer").Params);
    }

    [Fact]
    public async Task APromptAnswer_ThatIsNeitherValuesNorChoices_IsRefusedBeforeTheDaemon()
    {
        var rig = new Rig();
        var (type, payload) = await rig.SendAsync("prompt:answer", """{"correlationId":"c1","promptId":"p1","values":{"n":3}}""");
        Assert.Equal("prompt:answer:error", type);
        Assert.Equal("invalid", payload.GetProperty("code").GetString());
        Assert.DoesNotContain(rig.Bridge.Requests, r => r.Method == "sm.promptAnswer");
    }
}
