using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A desktop that recorded a Copilot SDK chat restores it read-only from its transcript. The page asks
/// <c>copilot:transcript</c>; the GUI relays <c>copilot.transcript</c> to the host that ran the chat and answers on
/// the request/reply convention (<c>:result</c> / <c>:error</c>, the request's ids echoed).
/// </summary>
public sealed class CopilotTranscriptRelayTests
{
    private static async Task<(string Type, JsonElement Payload, FakeBridgeManager Manager)> Ask(
        string payloadJson, JsonRpcResponse? daemonReply = null)
    {
        var manager = new FakeBridgeManager();
        if (daemonReply is not null) manager.Bridge.ResponseQueue.Enqueue(daemonReply);
        var transport = new RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var handler = new ProcessHandler(sender, manager, new SessionTransportRegistry());
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        handler.Register((t, h) => routes[t] = h);

        await routes["copilot:transcript"](JsonDocument.Parse(payloadJson).RootElement).WaitAsync(TestTimeouts.Hang);

        using var doc = JsonDocument.Parse(Assert.Single(transport.Snapshot()));
        return (doc.RootElement.GetProperty("type").GetString()!, doc.RootElement.GetProperty("payload").Clone(), manager);
    }

    [Fact]
    public async Task ARecordedChat_IsAskedOfItsHost_AndTheAnswerRelayed()
    {
        var daemon = new JsonRpcResponse(1L, JsonDocument.Parse(
            """{ "sessionId": "cp-1", "found": true, "messages": [ { "role": "assistant", "content": "hi" } ] }""")
            .RootElement.Clone(), null);

        var (type, payload, manager) = await Ask(
            """{ "sessionManagerId": "sm-1", "sessionId": "cp-1", "correlationId": "corr-t" }""", daemon);

        var (method, _) = Assert.Single(manager.Bridge.SentRequests);
        Assert.Equal("copilot.transcript", method);
        Assert.Equal("copilot:transcript:result", type);
        Assert.Equal("corr-t", payload.GetProperty("correlationId").GetString());
        var result = payload.GetProperty("result");
        Assert.True(result.GetProperty("found").GetBoolean());
        Assert.Equal("hi", result.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ARequestNamingNoChat_IsAnErrorWithItsIds_AndAsksNoHost()
    {
        var (type, payload, manager) = await Ask("""{ "sessionManagerId": "sm-1", "correlationId": "corr-n" }""");

        Assert.Equal("copilot:transcript:error", type);
        Assert.Equal("corr-n", payload.GetProperty("correlationId").GetString());
        Assert.Empty(manager.Bridge.SentRequests);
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
