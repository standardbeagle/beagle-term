using System.Text.Json;
using System.Text.Json.Serialization;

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
        var message = new { type, payload };
        var json = JsonSerializer.Serialize(message, _jsonOptions);
        _transport.Send(json);
    }

    public void SendError(string error)
    {
        Send("error", new { message = error });
    }
}
