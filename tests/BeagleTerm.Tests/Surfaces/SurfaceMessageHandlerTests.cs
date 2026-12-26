using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>The GUI relay for <c>surface:*</c>: what it forwards, what it refuses itself, and what it echoes.</summary>
public sealed class SurfaceMessageHandlerTests
{
    private sealed class Rig
    {
        public readonly RecordingTransport Transport = new();
        public readonly ScriptBridge Bridge = new();
        private readonly Dictionary<string, Func<JsonElement, Task>> _routes = new();

        public Rig()
        {
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var registry = new SessionTransportRegistry();
            var routes = new SessionManagerBridgeResolver(new StubManager(Bridge), null, registry);
            var pipeline = new BridgeRequestPipeline(routes, (_, _) => { }, "test");
            new ProjectSummaryMessageHandler(sender, _ => Task.FromResult<ISessionBridge>(Bridge), routes).Register((t, h) => _routes[t] = h);
            new SurfaceMessageHandler(sender, pipeline, () => null).Register((t, h) => _routes[t] = h);
            new ProjectMessageHandler(sender, pipeline, () => null).Register((t, h) => _routes[t] = h);
        }

        public async Task<(string Type, JsonElement Payload)> SendAsync(string type, string json)
        {
            await _routes[type](JsonDocument.Parse(json).RootElement).WaitAsync(TestTimeouts.Hang);
            using var doc = JsonDocument.Parse(Assert.Single(Transport.Snapshot()));
            return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone());
        }
    }

    [Fact]
    public async Task List_SubscribesAndEchoesTheCorrelationId()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.list", """{"surfaces":[{"id":"plan"}],"daemonInstanceId":"d1"}""");

        var (type, payload) = await rig.SendAsync("surface:list", """{"correlationId":"c1"}""");

        Assert.Equal("surface:list:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("plan", payload.GetProperty("surfaces")[0].GetProperty("id").GetString());
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("surface.list", method);
        Assert.Contains("\"subscribe\":true", sent);
        // The GUI is the user's window: only a window may answer for the user (surface.action, consent).
        Assert.Contains("\"window\":true", sent);
    }

    [Fact]
    public async Task PageRead_ForwardsOnePart_AndTheWindowSaysItReadsPages()
    {
        var hash = new string('a', 64);
        var rig = new Rig();
        rig.Bridge.On("page.read", "{\"hash\":\"" + hash + "\",\"offset\":3,\"bytes\":5,\"data\":\"aGk=\"}");
        var (type, payload) = await rig.SendAsync("page:read", "{\"correlationId\":\"c9\",\"hash\":\"" + hash + "\",\"offset\":3}");
        Assert.Equal("page:read:result", type);
        Assert.Equal(5, payload.GetProperty("bytes").GetInt32());
        Assert.Equal("aGk=", payload.GetProperty("data").GetString());
        Assert.Contains("\"offset\":3", Assert.Single(rig.Bridge.Requests).Item2);

        var list = new Rig();
        list.Bridge.On("surface.list", """{"surfaces":[]}""");
        await list.SendAsync("surface:list", "{}");
        Assert.Contains("\"pages\":true", Assert.Single(list.Bridge.Requests).Item2);
    }

    [Fact]
    public async Task Action_ForwardsTheValues()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.action", """{"delivered":true}""");

        var (type, _) = await rig.SendAsync("surface:action",
            """{"correlationId":"c2","ownerProcessId":"p1","id":"plan","actionId":"approve","values":{"comment":"ok"}}""");

        Assert.Equal("surface:action:result", type);
        var (_, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Contains("\"comment\":\"ok\"", sent);
    }

    /// <summary>The page keeps an answer for later only when its host gave no word: that must not look like the host's refusal.</summary>
    [Theory]
    [InlineData("surface:action", """{"ownerProcessId":"p1","id":"plan","actionId":"approve"}""")]
    [InlineData("post:answer", """{"id":"n-1","text":"yes"}""")]
    [InlineData("project:pin", """{"key":"folder:/w/app","pinned":true}""")]
    public async Task WhatTheHostDidNotAnswer_SaysSo_AndARefusalDoesNot(string type, string json)
    {
        var silent = new Rig();
        silent.Bridge.Dead = true;
        Assert.Equal(BridgeRequestPipeline.Unreachable, (await silent.SendAsync(type, json)).Payload.GetProperty("code").GetString());

        var (_, refused) = await new Rig().SendAsync(type, json);
        Assert.False(refused.TryGetProperty("code", out var code) && code.GetString() == BridgeRequestPipeline.Unreachable);
    }

    [Fact]
    public async Task Action_PassesOnThatItIsAPartOfTheAnswer()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.action", """{"delivered":true}""");
        await rig.SendAsync("surface:action",
            """{"correlationId":"c2","ownerProcessId":"p1","id":"plan","actionId":"upload","partial":true}""");
        Assert.Contains("\"partial\":true", Assert.Single(rig.Bridge.Requests).Item2);
    }

    [Fact]
    public async Task ListArchive_And_GetArchived_RelayTheDaemonsArchive()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.archiveList", """{"entries":[{"archiveId":"rv-1","outcome":"submitted"}],"persistent":true}""");
        var (type, payload) = await rig.SendAsync("surface:listArchive", """{"correlationId":"c3"}""");
        Assert.Equal("surface:listArchive:result", type);
        Assert.Equal("c3", payload.GetProperty("correlationId").GetString());
        Assert.Equal("rv-1", payload.GetProperty("entries")[0].GetProperty("archiveId").GetString());

        var get = new Rig();
        get.Bridge.On("surface.archiveGet", """{"entry":{"archiveId":"rv-1","data":{"markdown":"q"}}}""");
        var (getType, got) = await get.SendAsync("surface:getArchived", """{"correlationId":"c4","archiveId":"rv-1"}""");
        Assert.Equal("surface:getArchived:result", getType);
        Assert.Equal("q", got.GetProperty("entry").GetProperty("data").GetProperty("markdown").GetString());
        Assert.Contains("\"archiveId\":\"rv-1\"", Assert.Single(get.Bridge.Requests).Item2);
    }

    [Fact]
    public async Task Action_WithoutAnActionId_IsRefusedWithoutAskingTheDaemon()
    {
        var rig = new Rig();
        var (type, payload) = await rig.SendAsync("surface:action", """{"correlationId":"c3","ownerProcessId":"p1","id":"plan"}""");

        Assert.Equal("surface:action:error", type);
        Assert.Equal("bad-request", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    [Fact]
    public async Task Action_WithOversizedValues_IsRefusedWithoutAskingTheDaemon()
    {
        var rig = new Rig();
        var big = new string('x', 17 * 1024);
        var (type, payload) = await rig.SendAsync("surface:action",
            "{\"ownerProcessId\":\"p1\",\"id\":\"plan\",\"actionId\":\"a\",\"values\":{\"v\":\"" + big + "\"}}");

        Assert.Equal("surface:action:error", type);
        Assert.Equal("too-large", payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    [Fact]
    public async Task ADaemonRefusal_PassesOnItsReason()
    {
        var rig = new Rig();
        rig.Bridge.Refuse("surface.action", -32602, "That action is not an event", """{"reason":"not-an-event"}""");

        var (type, payload) = await rig.SendAsync("surface:action", """{"ownerProcessId":"p1","id":"plan","actionId":"open"}""");

        Assert.Equal("surface:action:error", type);
        Assert.Equal("not-an-event", payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnOlderDaemon_IsUnsupported_NotAFailure()
    {
        var rig = new Rig();
        var (type, payload) = await rig.SendAsync("surface:list", "{}");

        Assert.Equal("surface:list:error", type);
        Assert.Equal("unsupported", payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Dismiss_ClosesOnTheUsersBehalf()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.close", """{"closed":true}""");

        var (type, _) = await rig.SendAsync("surface:dismiss", """{"ownerProcessId":"p1","id":"note"}""");

        Assert.Equal("surface:dismiss:result", type);
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("surface.close", method);
        Assert.Contains("\"by\":\"user\"", sent);
    }

    [Fact]
    public async Task UsePick_SendsTheTickedRowsOfThatWait()
    {
        var rig = new Rig();
        rig.Bridge.On("surface.usePick", """{"used":2}""");

        var (type, payload) = await rig.SendAsync("surface:usePick",
            """{"correlationId":"c1","ownerProcessId":"p1","id":"tbl","pickId":"k1","rows":["3","0"]}""");

        Assert.Equal("surface:usePick:result", type);
        Assert.Equal("c1", payload.GetProperty("correlationId").GetString());
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("surface.usePick", method);
        Assert.Equal("""{"ownerProcessId":"p1","id":"tbl","pickId":"k1","rows":["3","0"]}""", sent);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[1]")]
    [InlineData("\"0\"")]
    [InlineData("[\"\"]")]
    public async Task UsePick_RefusesRowsThatAreNotRowIds_WithoutAskingTheHost(string rows)
    {
        var rig = new Rig();

        var (type, _) = await rig.SendAsync("surface:usePick",
            $$"""{"ownerProcessId":"p1","id":"tbl","pickId":"k1","rows":{{rows}}}""");

        Assert.Equal("surface:usePick:error", type);
        Assert.Empty(rig.Bridge.Requests);
    }

    private const string Press =
        """{"correlationId":"a1","hostKey":"local","processId":"p1","promptId":"q1","choice":1,"label":"Yes, I trust this folder"}""";

    [Fact]
    public async Task AnswerPrompt_SendsThePressedChoice_AndOnlyThat()
    {
        var rig = new Rig();
        rig.Bridge.On("process.answerPrompt", """{"sent":true,"confirmed":true}""");

        var (type, payload) = await rig.SendAsync("project:answerPrompt", Press);

        Assert.Equal("project:answerPrompt:result", type);
        Assert.Equal("a1", payload.GetProperty("correlationId").GetString());
        Assert.True(payload.GetProperty("confirmed").GetBoolean());
        var (method, sent) = Assert.Single(rig.Bridge.Requests);
        Assert.Equal("process.answerPrompt", method);
        Assert.Equal("""{"processId":"p1","promptId":"q1","choice":1,"label":"Yes, I trust this folder"}""", sent);
    }

    [Fact]
    public async Task AnswerPrompt_PassesOnTheHostsRefusal()
    {
        var rig = new Rig();
        rig.Bridge.Refuse("process.answerPrompt", -32602, "Nothing was sent. The question changed.", """{"reason":"changed"}""");

        var (type, payload) = await rig.SendAsync("project:answerPrompt", Press);

        Assert.Equal("project:answerPrompt:error", type);
        Assert.Equal("changed", payload.GetProperty("code").GetString());
        Assert.Equal("Nothing was sent. The question changed.", payload.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AnswerPrompt_OnAnOlderHost_SaysItIsTooOld()
    {
        var (_, payload) = await new Rig().SendAsync("project:answerPrompt", Press);
        Assert.Equal("unsupported", payload.GetProperty("code").GetString());
    }

    /// <summary>The host was asked and gave no word: the answer may be in, so the page must not read "nothing was sent".</summary>
    [Fact]
    public async Task AnswerPrompt_WhenTheHostGoesSilent_DoesNotClaimNothingWasSent()
    {
        var rig = new Rig();
        rig.Bridge.Dead = true;
        var (_, payload) = await rig.SendAsync("project:answerPrompt", Press);
        Assert.Equal("no-word", payload.GetProperty("code").GetString());
        Assert.DoesNotContain("Nothing was sent", payload.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("""{"processId":"p1","promptId":"q1","choice":1,"label":"Yes"}""", "bad-request")]
    [InlineData("""{"hostKey":"local","processId":"p1","promptId":"q1","label":"Yes"}""", "bad-request")]
    [InlineData("""{"hostKey":"local","processId":"p1","promptId":"q1","choice":"1","label":"Yes"}""", "bad-request")]
    [InlineData("""{"hostKey":"local","processId":"p1","promptId":"q1","choice":1}""", "bad-request")]
    [InlineData("""{"hostKey":"me@elsewhere:22","processId":"p1","promptId":"q1","choice":1,"label":"Yes"}""", "not-connected")]
    public async Task AnswerPrompt_ThatNamesTooLittle_OrAHostNotConnected_AsksNobody(string json, string code)
    {
        var rig = new Rig();
        rig.Bridge.On("process.answerPrompt", """{"sent":true,"confirmed":true}""");
        var (_, payload) = await rig.SendAsync("project:answerPrompt", json);
        Assert.Equal(code, payload.GetProperty("code").GetString());
        Assert.Empty(rig.Bridge.Requests);
    }

    // -- Stubs ----------------------------------------------------------------

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
        /// <summary>Fails every request as a bridge whose transport closed.</summary>
        public bool Dead;
        public IReadOnlyList<(string Method, string Params)> Requests => _log.ToArray();

        public void On(string method, string resultJson)
            => _answers[method] = new JsonRpcResponse(1L, JsonDocument.Parse(resultJson).RootElement.Clone(), null);

        public void Refuse(string method, int code, string message, string dataJson)
            => _answers[method] = new JsonRpcResponse(1L, null,
                new JsonRpcError(code, message, JsonDocument.Parse(dataJson).RootElement.Clone()));

        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _log.Enqueue((method, JsonSerializer.Serialize(@params)));
            if (Dead) throw new IOException("closed (stub)");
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
}
