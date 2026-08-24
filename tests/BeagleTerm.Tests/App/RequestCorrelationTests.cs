using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The correlation layer shared by every handler. Its whole purpose is that "which request does
/// this reply belong to" is answered identically everywhere, so these lock down the two rules that
/// make that safe: both wire spellings are accepted, and a blank id is treated as absent — a blank
/// id matches another blank id, which is the null===null hazard with quotes around it.
/// </summary>
public sealed class RequestCorrelationTests
{
    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("""{"correlationId":"abc"}""", "abc")]
    [InlineData("""{"requestId":"abc"}""", "abc")]
    [InlineData("""{"correlationId":"canonical","requestId":"legacy"}""", "canonical")]
    public void From_ReadsEitherSpelling_PreferringCanonical(string json, string expected)
        => Assert.Equal(expected, RequestCorrelation.From(Payload(json)));

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"correlationId":""}""")]
    [InlineData("""{"correlationId":"   "}""")]
    [InlineData("""{"correlationId":null}""")]
    [InlineData("""{"correlationId":42}""")]
    [InlineData("""[]""")]
    public void From_TreatsBlankAndNonStringAsAbsent(string json)
        => Assert.Null(RequestCorrelation.From(Payload(json)));

    [Fact]
    public void From_FallsBackToRequestId_WhenCorrelationIdIsBlank()
        => Assert.Equal("legacy", RequestCorrelation.From(Payload("""{"correlationId":"","requestId":"legacy"}""")));
}

public sealed class RequestIdsTests
{
    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void From_ParsesEveryIdentityField()
    {
        var ids = RequestIds.From(Payload("""
            {"correlationId":"c","sessionId":"s","sessionManagerId":"sm",
             "executionId":"e","desktopId":"d","processId":"p"}
            """));

        Assert.Equal("c", ids.CorrelationId);
        Assert.Equal("s", ids.SessionId);
        Assert.Equal("sm", ids.SessionManagerId);
        Assert.Equal("e", ids.ExecutionId);
        Assert.Equal("d", ids.DesktopId);
        Assert.Equal("p", ids.ProcessId);
    }

    [Fact]
    public void From_TreatsBlankFieldsAsAbsent()
    {
        var ids = RequestIds.From(Payload("""{"sessionId":"  ","sessionManagerId":""}"""));
        Assert.Null(ids.SessionId);
        Assert.Null(ids.SessionManagerId);
        Assert.Null(ids.RoutingSessionId);
    }

    /// <summary>
    /// The two spellings disagree in the wild (`git:*` and `db:*` call a session-manager id
    /// `sessionId`), so a handler that picks one field and ignores the other silently runs a
    /// request that named its session against the local default instead.
    /// </summary>
    [Fact]
    public void RoutingSessionId_PrefersTheUnambiguousSpelling()
    {
        Assert.Equal("sm", RequestIds.From(Payload("""{"sessionId":"s","sessionManagerId":"sm"}""")).RoutingSessionId);
        Assert.Equal("s", RequestIds.From(Payload("""{"sessionId":"s"}""")).RoutingSessionId);
    }

    [Fact]
    public void MergeInto_EchoesPresentIdsUnderBothCorrelationSpellings()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        RequestIds.From(Payload("""{"requestId":"c","sessionManagerId":"sm"}""")).MergeInto(payload);

        Assert.Equal("c", payload["correlationId"]);
        Assert.Equal("c", payload["requestId"]);
        Assert.Equal("sm", payload["sessionManagerId"]);
        Assert.False(payload.ContainsKey("sessionId"));
        Assert.False(payload.ContainsKey("executionId"));
    }

    /// <summary>
    /// The handler's own richer value wins: it may know the session id the request omitted.
    /// </summary>
    [Fact]
    public void MergeInto_DoesNotOverwriteValuesTheResponderAlreadySet()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionId"] = "resolved" };
        RequestIds.From(Payload("""{"sessionId":"requested"}""")).MergeInto(payload);
        Assert.Equal("resolved", payload["sessionId"]);
    }
}

public sealed class MessageSenderReplyTests
{
    private static (MessageSender Sender, RecordingTransport Transport) Create()
    {
        var transport = new RecordingTransport();
        return (new MessageSender(transport, new JsonSerializerOptions()), transport);
    }

    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Reply_UsesDerivedResultTypeAndEchoesIds()
    {
        var (sender, transport) = Create();
        var ids = RequestIds.From(Payload("""{"correlationId":"c","sessionManagerId":"sm"}"""));

        sender.Reply("demo:thing", ids, new Dictionary<string, object?> { ["value"] = 7 });

        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("demo:thing:result", message.RootElement.GetProperty("type").GetString());
        var payload = message.RootElement.GetProperty("payload");
        Assert.Equal(7, payload.GetProperty("value").GetInt32());
        Assert.Equal("c", payload.GetProperty("correlationId").GetString());
        Assert.Equal("sm", payload.GetProperty("sessionManagerId").GetString());
    }

    [Fact]
    public void ReplyError_CarriesTheErrorAndTheIds()
    {
        var (sender, transport) = Create();
        sender.ReplyError("demo:thing", RequestIds.From(Payload("""{"correlationId":"c"}""")), "nope");

        using var message = JsonDocument.Parse(Assert.Single(transport.Messages));
        Assert.Equal("demo:thing:error", message.RootElement.GetProperty("type").GetString());
        var payload = message.RootElement.GetProperty("payload");
        Assert.Equal("nope", payload.GetProperty("error").GetString());
        Assert.Equal("c", payload.GetProperty("correlationId").GetString());
    }

    /// <summary>
    /// An object result becomes top-level fields so the frontend reads `entries`, not
    /// `result.entries`; anything else lands under `result`.
    /// </summary>
    [Fact]
    public void Flatten_LiftsObjectPropertiesAndBoxesScalars()
    {
        var flattenedObject = MessageSenderReplyExtensions.Flatten(Payload("""{"entries":[1,2],"truncated":true}"""));
        Assert.Equal(new[] { "entries", "truncated" }, flattenedObject.Keys.Order());

        var flattenedScalar = MessageSenderReplyExtensions.Flatten(Payload("""7"""));
        Assert.Equal("result", Assert.Single(flattenedScalar.Keys));

        Assert.Empty(MessageSenderReplyExtensions.Flatten(null));
    }

    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public event Action<string>? MessageReceived;

        public IReadOnlyList<string> Messages => _messages.ToList();
        public void Send(string message) => _messages.Enqueue(message);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        internal void SuppressWarnings() => MessageReceived?.Invoke("");
    }
}
