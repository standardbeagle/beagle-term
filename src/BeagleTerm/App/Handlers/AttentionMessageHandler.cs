using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles <c>attention:*</c> — the frontend telling the host that an agent is blocked waiting
/// for the user, so the taskbar can flash and a tray notification can be raised.
///
/// <para>
/// The host, not this handler, decides whether the OS signals actually fire (see
/// <see cref="WindowAttention"/>): the frontend's idea of window focus is already stale by the
/// time the message lands.
/// </para>
/// </summary>
internal sealed class AttentionMessageHandler : IMessageHandler
{
    private readonly WindowAttention _attention;

    public AttentionMessageHandler(WindowAttention attention) => _attention = attention;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("attention:request", p => { HandleRequest(p); return Task.CompletedTask; });
        register("attention:clear", _ => { _attention.Clear(); return Task.CompletedTask; });
    }

    private void HandleRequest(JsonElement payload)
    {
        var title = GetString(payload, "title") ?? "An agent needs input";
        var body = GetString(payload, "body") ?? "Waiting for your response.";
        _attention.Request(title, body);
    }

    private static string? GetString(JsonElement payload, string name)
        => payload.ValueKind == JsonValueKind.Object
           && payload.TryGetProperty(name, out var el)
           && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
