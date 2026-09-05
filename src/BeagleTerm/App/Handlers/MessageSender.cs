using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Provides Send/SendError to message handlers without exposing the full MessageRouter.
/// </summary>
internal sealed class MessageSender
{
    private readonly IMessageTransport _transport;
    private readonly JsonSerializerOptions _jsonOptions;

    public MessageSender(IMessageTransport transport, JsonSerializerOptions jsonOptions)
    {
        _transport = transport;
        _jsonOptions = jsonOptions;
    }

    public void Send(string type, object payload)
    {
        // Serialize + enqueue cost for outbound frames. On the echo path this fires once per
        // PTY output chunk, so it is a direct component of perceived typing latency.
        using var _perf = PerfTrace.Span("msg.out", type);
        var message = new { type, payload };
        var json = JsonSerializer.Serialize(message, _jsonOptions);
        _transport.Send(json);
    }

    /// <summary>
    /// Generic <c>error</c> stamped with every id the originating request carried, so the
    /// frontend can settle the right pending request instead of guessing. There is deliberately
    /// no id-less overload: the frontend routes <c>error</c> solely by correlation id, so an
    /// unstamped one reached nobody, and the two callers it had were silently invisible.
    /// </summary>
    public void SendError(string error, RequestIds ids)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = error };
        ids.MergeInto(payload);
        Send("error", payload);
    }
}
