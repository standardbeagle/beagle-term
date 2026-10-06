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

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"str\"")]
    [InlineData("true")]
    public void HandleMessage_RejectsNonObjectRootWithoutThrowing(string json)
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive(json);

        Assert.Single(transport.SentMessages);
        Assert.Contains("invalid_message", transport.SentMessages[0]);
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

    /// <summary>
    /// <c>{"type":1}</c> used to throw <see cref="InvalidOperationException"/> out of
    /// <c>GetString()</c> — past the <c>JsonException</c> catch, onto the transport read thread,
    /// where whether the read loop survives is the WebSocket handler's business rather than this
    /// one's. It is malformed input, so it gets the same reply a missing type gets.
    /// </summary>
    [Theory]
    [InlineData("""{"type":1,"payload":{"correlationId":"c-1"}}""")]
    [InlineData("""{"type":null,"payload":{"correlationId":"c-1"}}""")]
    [InlineData("""{"type":true,"payload":{"correlationId":"c-1"}}""")]
    [InlineData("""{"type":{},"payload":{"correlationId":"c-1"}}""")]
    [InlineData("""{"type":"","payload":{"correlationId":"c-1"}}""")]
    public void HandleMessage_NonStringType_RepliesInvalidMessageInsteadOfThrowing(string message)
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        // The assertion is as much that Receive returns at all: an escaping exception would
        // surface here as a failure, not as a reply.
        transport.Receive(message);

        var error = Assert.Single(transport.SentMessages);
        using var doc = JsonDocument.Parse(error);
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("invalid_message", payload.GetProperty("code").GetString());
        Assert.Contains("type", payload.GetProperty("message").GetString()!);
    }

    [Fact]
    public void RegisterHandler_ThrowsOnDuplicateType()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);
        dispatcher.RegisterHandler("dup:action", _ => Task.CompletedTask);

        // A silent overwrite is how a feature stops answering with no error anywhere; the
        // wiring bug must fail at startup and name the type.
        var ex = Assert.Throws<InvalidOperationException>(
            () => dispatcher.RegisterHandler("dup:action", _ => Task.CompletedTask));
        Assert.Contains("dup:action", ex.Message);
    }

    [Fact]
    public void HandleMessage_UnknownType_EchoesPayloadCorrelationId()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive("""{"type":"unknown:type","payload":{"correlationId":"corr-1"}}""");

        // rpc.ts routes the generic `error` reply by payload correlationId only, and the
        // frontend never sets the envelope requestId — an error without the payload id is
        // an error nobody receives.
        var error = Assert.Single(transport.SentMessages, m => m.Contains("\"type\":\"error\""));
        using var doc = JsonDocument.Parse(error);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("corr-1", payload.GetProperty("correlationId").GetString());
        Assert.Equal("corr-1", payload.GetProperty("requestId").GetString());
        Assert.Equal("unknown_type", payload.GetProperty("code").GetString());
    }

    [Fact]
    public void HandleMessage_UnknownType_AcceptsRequestIdSpelling()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);

        transport.Receive("""{"type":"unknown:type","payload":{"requestId":"req-9"}}""");

        var error = Assert.Single(transport.SentMessages, m => m.Contains("\"type\":\"error\""));
        using var doc = JsonDocument.Parse(error);
        Assert.Equal("req-9", doc.RootElement.GetProperty("payload").GetProperty("correlationId").GetString());
    }

    [Fact]
    public void HandleMessage_HandlerThrows_EchoesCorrelationIdAndHidesExceptionMessage()
    {
        var transport = new FakeTransport();
        using var dispatcher = new MessageDispatcher(transport);
        const string secret = "C:\\Users\\someone\\.ssh\\id_ed25519";
        dispatcher.RegisterHandler("boom:action", _ => throw new IOException($"cannot open {secret}"));

        transport.Receive("""{"type":"boom:action","payload":{"correlationId":"corr-2","sessionId":"sm-1"}}""");

        var error = Assert.Single(transport.SentMessages, m => m.Contains("\"type\":\"error\""));
        using var doc = JsonDocument.Parse(error);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("corr-2", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-1", payload.GetProperty("sessionId").GetString());
        Assert.Equal("handler_error", payload.GetProperty("code").GetString());

        // The raw exception message is the one channel through which internal detail reached
        // the client without anyone choosing to send it. Type name only.
        var message = payload.GetProperty("message").GetString()!;
        Assert.DoesNotContain(secret, message);
        Assert.Contains(nameof(IOException), message);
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

    /// <summary>
    /// The router always installs a fallback (for <c>plugin:*</c>), so in production the
    /// dispatcher's own unknown-type branch never ran and the fallback composed a code-less error
    /// of its own. Both paths now go through <c>ReplyUnknownType</c>: same message, same
    /// <c>code</c>, same ids — the reply is byte-identical whichever branch produced it.
    /// </summary>
    [Fact]
    public void ReplyUnknownType_FromAFallback_MatchesTheDispatchersOwnUnknownTypeError()
    {
        const string message = """{"type":"unknown:type","payload":{"correlationId":"corr-7","sessionManagerId":"sm-3"}}""";

        var direct = new FakeTransport();
        using (var dispatcher = new MessageDispatcher(direct))
            direct.Receive(message);

        var viaFallback = new FakeTransport();
        using (var dispatcher = new MessageDispatcher(viaFallback))
        {
            dispatcher.SetFallbackHandler((type, payload) =>
            {
                dispatcher.ReplyUnknownType(type, payload);
                return Task.CompletedTask;
            });
            viaFallback.Receive(message);
        }

        var expected = Assert.Single(direct.SentMessages);
        var actual = Assert.Single(viaFallback.SentMessages);
        Assert.Equal(expected, actual);

        using var doc = JsonDocument.Parse(actual);
        var payload = doc.RootElement.GetProperty("payload");
        Assert.Equal("unknown_type", payload.GetProperty("code").GetString());
        Assert.Equal("corr-7", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm-3", payload.GetProperty("sessionManagerId").GetString());
        Assert.Contains("unknown:type", payload.GetProperty("message").GetString());
    }
}
