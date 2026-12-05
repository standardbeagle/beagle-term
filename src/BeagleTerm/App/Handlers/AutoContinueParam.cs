using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The page's <c>autoContinue: {text, cut}</c> on a resume (a terminal's <c>process:spawn</c>, a chat's
/// <c>acp:create</c> / <c>copilot:create</c>), carried to the daemon, which decides whether to use it
/// (<c>AutoContinue</c> in the session server). This hop only bounds it: a string of each, within the daemon's caps.
/// </summary>
internal sealed record AutoContinueParam(string Text, string Cut)
{
    internal const int MaxTextChars = 200;
    internal const int MaxCutChars = 128;

    /// <summary>The param from a page payload, or null when absent or malformed.</summary>
    public static AutoContinueParam? From(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("autoContinue", out var el) || el.ValueKind != JsonValueKind.Object) return null;
        var text = el.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
        var cut = el.TryGetProperty("cut", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (text is not { Length: > 0 and <= MaxTextChars } || cut is not { Length: > 0 and <= MaxCutChars }) return null;
        return new AutoContinueParam(text, cut);
    }

    /// <summary>The daemon's wire shape.</summary>
    public object ToWire() => new { text = Text, cut = Cut };
}
