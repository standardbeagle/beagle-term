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

        public Rig(bool deviceInput = true)
        {
            Bridge.On("server.capabilities", deviceInput
                ? """{"methods":[],"features":["window.remote","input.device"]}"""
                : """{"methods":[],"features":["window.remote"]}""");
            var sender = new MessageSender(Transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var registry = new SessionTransportRegistry();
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
    public async Task Send_IsTypedWhenReady_AsADevice_AndSaysWhatBecameOfIt()
    {
        var rig = new Rig();
        rig.Bridge.On("msg.send", """{"messageId":"m1","results":[{"address":"%1","processId":"p1","delivered":false,"mode":"typed","reason":"queued","queued":true,"status":"queued"}]}""");
        var (type, payload) = await rig.SendAsync("msg:send", """{"correlationId":"c1","processId":"p1","text":"run the tests"}""");
        Assert.Equal("msg:send:result", type);
        Assert.Equal("queued", payload.GetProperty("status").GetString());
        var sent = Assert.Single(rig.Bridge.Requests, r => r.Method != "server.capabilities").Params;
        Assert.Contains("\"mode\":\"typed\"", sent);
        Assert.Contains("\"whenReady\":true", sent);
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

    // -- Stubs ----------------------------------------------------------------

    private sealed class ScriptBridge : ISessionBridge
    {
        private readonly ConcurrentDictionary<string, JsonRpcResponse> _answers = new();
        private readonly ConcurrentQueue<(string, string)> _log = new();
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
