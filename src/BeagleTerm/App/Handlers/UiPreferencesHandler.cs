using System.Text.Json;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles ui:pref:* messages for persisting UI preferences (sidebar width, etc.)
/// to SessionStore. Replaces browser localStorage usage per the no-local-storage rule.
/// </summary>
internal sealed class UiPreferencesHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionStore _store;

    public UiPreferencesHandler(MessageSender sender, SessionStore store)
    {
        _sender = sender;
        _store = store;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("ui:pref:get", p => { HandleGet(p); return Task.CompletedTask; });
        register("ui:pref:list", p => { HandleList(); return Task.CompletedTask; });
        register("ui:pref:set", p => { HandleSet(p); return Task.CompletedTask; });
    }

    private void HandleGet(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var key = payload.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
        if (string.IsNullOrEmpty(key))
        {
            _sender.ReplyErrorAs("ui:pref:error", ids, "ui:pref:get requires 'key'");
            return;
        }

        var value = _store.GetUiPreference(key);
        // Echo the request's ids so a correlated caller (settingsStore's per-key load) can settle on
        // exactly its own reply; uncorrelated listeners still key on `key`.
        _sender.ReplyAs("ui:pref:value", ids,
            new Dictionary<string, object?> { ["key"] = key, ["value"] = value });
    }

    private void HandleList()
    {
        var prefs = _store.GetAllUiPreferences();
        _sender.Send("ui:pref:list:result", new { prefs });
    }

    private void HandleSet(JsonElement payload)
    {
        var key = payload.TryGetProperty("key", out var keyEl) ? keyEl.GetString() : null;
        var value = payload.TryGetProperty("value", out var valEl) ? valEl.GetString() : null;

        if (string.IsNullOrEmpty(key) || value is null)
        {
            _sender.Send("ui:pref:error", new { error = "ui:pref:set requires 'key' and 'value'" });
            return;
        }

        _store.SetUiPreference(key, value);
        _sender.Send("ui:pref:saved", new { key });
    }
}
