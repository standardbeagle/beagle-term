using System.Text.Json;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App;

public class MessageDispatcherTests
{
    private class FakeTransport : IMessageTransport
    {
        public event Action<string>? MessageReceived;
        public readonly List<string> SentMessages = [];

        public void Send(string message) => SentMessages.Add(message);

        public void Receive(string message) => MessageReceived?.Invoke(message);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;
    }

    [Fact]
    public void HandleMessage_DispatchesToRegisteredHandler()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        var received = false;
        dispatcher.RegisterHandler("test:action", _ =>
        {
            received = true;
            return Task.CompletedTask;
        });

        transport.Receive("""{"type":"test:action","payload":{}}""");

        Assert.True(received);
    }

    [Fact]
    public void HandleMessage_SendsErrorForUnknownType()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive("""{"type":"unknown:type","payload":{}}""");

        Assert.Single(transport.SentMessages);
        Assert.Contains("error", transport.SentMessages[0]);
        Assert.Contains("Unknown message type", transport.SentMessages[0]);
    }

    [Fact]
    public void HandleMessage_SendsErrorForMissingType()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive("""{"payload":{}}""");

        Assert.Single(transport.SentMessages);
        var actual = transport.SentMessages[0];
        Assert.Contains("Missing", actual);
        Assert.Contains("type", actual);
    }

    [Fact]
    public void HandleMessage_SendsErrorForInvalidJson()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive("not json");

        Assert.Single(transport.SentMessages);
        Assert.Contains("Invalid JSON", transport.SentMessages[0]);
    }

    [Fact]
    public void Send_SerializesMessageToTransport()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        dispatcher.Send("test:event", new { value = 42 });

        Assert.Single(transport.SentMessages);
        var doc = JsonDocument.Parse(transport.SentMessages[0]);
        Assert.Equal("test:event", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("payload").GetProperty("value").GetInt32());
    }

    [Fact]
    public void Sender_IsAvailableToHandlers()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        Assert.NotNull(dispatcher.Sender);
    }

    [Fact]
    public void HandleMessage_FallbackHandler_CalledForUnknownType()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        var fallbackCalled = false;
        dispatcher.SetFallbackHandler((type, payload) =>
        {
            fallbackCalled = true;
            return Task.CompletedTask;
        });

        transport.Receive("""{"type":"fallback:type","payload":{}}""");

        Assert.True(fallbackCalled);
        Assert.Empty(transport.SentMessages);
    }

    [Fact]
    public void HandleMessage_RegisteredHandlerTakesPriorityOverFallback()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        var handlerCalled = false;
        var fallbackCalled = false;

        dispatcher.RegisterHandler("test:action", _ =>
        {
            handlerCalled = true;
            return Task.CompletedTask;
        });

        dispatcher.SetFallbackHandler((type, payload) =>
        {
            fallbackCalled = true;
            return Task.CompletedTask;
        });

        transport.Receive("""{"type":"test:action","payload":{}}""");

        Assert.True(handlerCalled);
        Assert.False(fallbackCalled);
    }
}
