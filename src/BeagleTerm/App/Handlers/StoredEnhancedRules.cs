using System.Text.Json;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The user's enhanced-command rules (docs/features/enhanced-commands.md) on their way to the session's host. They are
/// stored here, with the other preferences, and read only there: this hop passes the text on and decides nothing.
/// </summary>
internal sealed class StoredEnhancedRules(SessionStore? store)
{
    /// <summary>settings.svelte.ts writes this key.</summary>
    internal const string PreferenceKey = "settings.console.enhancedCommands";

    internal string? Text => store?.GetUiPreference(PreferenceKey) is { Length: > 0 } text ? text : null;

    /// <summary>
    /// The <c>enhance</c> of an exec of a typed line, from the key the page names (<c>enhanced</c>: a run again of one); null for any other exec, which then
    /// runs the command as written.
    /// </summary>
    internal object? ForExec(JsonElement payload) =>
        JsonPayload.String(payload, "enhance") is "enter" or "other" or "enhanced" ? new { key = JsonPayload.String(payload, "enhance"), rules = Text } : null;
}
