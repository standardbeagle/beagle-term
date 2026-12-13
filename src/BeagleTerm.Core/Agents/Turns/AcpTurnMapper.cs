using System.Text.Json;

namespace BeagleTerm.Agents.Turns;

/// <summary>
/// ACP's half of the one point where the two chat adapters differ (design §4.6): one
/// <c>session/update</c> → the common turn-event calls on <see cref="ChatTurnFold"/>. Nothing after
/// this branches on the adapter.
///
/// <para>
/// Tool call updates are SPARSE and keyed by <c>toolCallId</c>: only changed fields are sent, so
/// they merge into the call (<see cref="ChatTurnFold.ToolUpdated"/>), never append a row. The kind
/// and the first location's path are read here — <c>AcpService</c> types tool events by title and
/// status only.
/// </para>
/// </summary>
public static class AcpTurnMapper
{
    /// <summary>
    /// Applies one update. Returns whether the fold changed in a way the window shows (a call
    /// started or changed, not streamed tool output or prose). <paramref name="segmentKey"/> is the
    /// text segment an <c>agent_message_chunk</c> went into.
    /// </summary>
    public static bool Apply(ChatTurnFold fold, string kind, JsonElement update, out string? segmentKey)
    {
        segmentKey = null;
        if (update.ValueKind != JsonValueKind.Object) return false;
        switch (kind)
        {
            case "agent_message_chunk":
                segmentKey = fold.Text(TextOf(update));
                return false;
            case "tool_call":
            {
                var id = Str(update, "toolCallId");
                if (id is null) return false;
                return fold.ToolStarted(id, Str(update, "kind"), Str(update, "title"), PathOf(update), Str(update, "status"));
            }
            case "tool_call_update":
            {
                var id = Str(update, "toolCallId");
                if (id is null) return false;
                return fold.ToolUpdated(id, Str(update, "status"), Str(update, "title"), Str(update, "kind"), PathOf(update));
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// A <c>session/request_permission</c> (its request JSON as <c>AcpService</c> forwards it): the call
    /// it is about is blocked on the user, and is materialised from the request when the agent asked
    /// before announcing it. Returns whether the fold changed.
    /// </summary>
    public static bool ApplyPermission(ChatTurnFold fold, string requestJson)
    {
        string? id = null, kind = null, title = null, path = null;
        try
        {
            using var doc = JsonDocument.Parse(requestJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object)
            {
                id = Str(call, "toolCallId");
                kind = Str(call, "kind");
                title = Str(call, "title");
                path = PathOf(call);
            }
        }
        catch (JsonException) { }

        var changed = id is not null && fold.ToolStarted(id, kind, title, path);
        return fold.AwaitUser(id) | changed;
    }

    private static string TextOf(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var c)) return "";
        return c.ValueKind switch
        {
            JsonValueKind.Object => Str(c, "text") ?? "",
            JsonValueKind.String => c.GetString() ?? "",
            _ => "",
        };
    }

    private static string? PathOf(JsonElement update)
    {
        if (!update.TryGetProperty("locations", out var locs) || locs.ValueKind != JsonValueKind.Array) return null;
        foreach (var loc in locs.EnumerateArray())
            if (loc.ValueKind == JsonValueKind.Object && Str(loc, "path") is { } path) return path;
        return null;
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
