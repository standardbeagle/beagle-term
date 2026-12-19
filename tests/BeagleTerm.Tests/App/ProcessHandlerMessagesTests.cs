using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The window's side of unread messages, against this version's daemon and an older one: an older daemon has no
/// <c>msg.waiting</c> and no <c>mail</c> on its activity rows, and the page must be told the same true thing. Nothing
/// the window sends may take a message from the agent.
/// </summary>
public sealed class ProcessHandlerMessagesTests
{
    private static readonly JsonRpcResponse NoSuchMethod = new(1L, null, new JsonRpcError(-32601, "Method not found", null));
    private static JsonRpcResponse Ok(string json) => new(1L, JsonDocument.Parse(json).RootElement.Clone(), null);

    private static async Task<(JsonElement Reply, string Type, ConcurrentQueue<(string Method, JsonElement Params)> Sent)> AskAsync(
        Func<string, JsonRpcResponse> daemon, string type, string payloadJson)
    {
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var bridge = new Daemon(daemon);
        using var handler = new ProcessHandler(sender, new StubBridgeManager(bridge), new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);
        await routes[type](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);
        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        return (doc.RootElement.GetProperty("payload").Clone(), doc.RootElement.GetProperty("type").GetString()!, bridge.Sent);
    }

    [Fact]
    public async Task Messages_AreAskedOfMsgWaiting_AsTheWindow()
    {
        var (reply, type, sent) = await AskAsync(_ => Ok("""{"processId":"p1","unread":2,"messages":[{"messageId":"m1"},{"messageId":"m2"}]}"""),
            "process:messages", """{ "processId": "p1", "correlationId": "c-1" }""");

        var (method, args) = Assert.Single(sent);
        Assert.Equal("msg.waiting", method);
        Assert.True(args.GetProperty("window").GetBoolean());
        Assert.Equal("process:messages:result", type);
        Assert.Equal("c-1", reply.GetProperty("correlationId").GetString());
        Assert.Equal(2, reply.GetProperty("unread").GetInt32());
        Assert.Equal(2, reply.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task AnOlderDaemon_IsPeeked_NeverRead()
    {
        var (reply, type, sent) = await AskAsync(m => m == "msg.waiting" ? NoSuchMethod
                : Ok("""{"address":"%1","messages":[{"messageId":"m1"}],"remaining":1}"""),
            "process:messages", """{ "processId": "p1", "correlationId": "c-1" }""");

        var (method, args) = sent.Last();
        Assert.Equal("msg.recv", method);
        Assert.True(args.GetProperty("peek").GetBoolean());
        Assert.Equal("process:messages:result", type);
        Assert.Equal(1, reply.GetProperty("unread").GetInt32());
        Assert.Single(reply.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task ADaemonWithNoMailAtAll_IsUnsupported_NotAnEmptyMailbox()
    {
        var (reply, type, _) = await AskAsync(_ => NoSuchMethod, "process:messages", """{ "processId": "p1" }""");
        Assert.Equal("process:messages:error", type);
        Assert.Equal("unsupported", reply.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AListing_RelaysTheDaemonsCount_WithoutAskingTwice()
    {
        var (reply, _, sent) = await AskAsync(_ => Ok("""{"processes":[{"processId":"p1","state":"idle","mail":{"unread":3}}]}"""),
            "process:listActivity", "{}");
        Assert.Single(sent);
        Assert.Equal(3, reply.GetProperty("processes")[0].GetProperty("mail").GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task AnOlderDaemonsListing_IsFilledFromItsDirectory()
    {
        var (reply, _, _) = await AskAsync(m => m == "process.listActivity"
                ? Ok("""{"processes":[{"processId":"p1","state":"idle"},{"processId":"p2","state":"idle"}]}""")
                : Ok("""{"processes":[{"processId":"p1","unread":4},{"processId":"p2","unread":0}]}"""),
            "process:listActivity", "{}");
        Assert.Equal(4, reply.GetProperty("processes")[0].GetProperty("mail").GetProperty("unread").GetInt32());
        Assert.Equal(0, reply.GetProperty("processes")[1].GetProperty("mail").GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task AListingWhoseDirectoryFails_IsStillAnswered_WithNoCount()
    {
        var (reply, type, _) = await AskAsync(m => m == "process.listActivity"
                ? Ok("""{"processes":[{"processId":"p1","state":"idle"}]}""") : NoSuchMethod,
            "process:listActivity", "{}");
        Assert.Equal("process:listActivity:result", type);
        Assert.False(reply.GetProperty("processes")[0].TryGetProperty("mail", out _));
    }

    private sealed class Daemon(Func<string, JsonRpcResponse> answer) : ISessionBridge
    {
        public readonly ConcurrentQueue<(string Method, JsonElement Params)> Sent = new();
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            Sent.Enqueue((method, JsonDocument.Parse(JsonSerializer.Serialize(@params)).RootElement.Clone()));
            return Task.FromResult(answer(method));
        }
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class StubBridgeManager(ISessionBridge bridge) : ISessionBridgeManager
    {
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
            CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) => Task.FromResult(bridge);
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
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }
}
