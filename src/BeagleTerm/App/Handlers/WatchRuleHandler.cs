using System.Text.Json;
using BeagleTerm.Notifications;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

internal sealed class WatchRuleHandler : IMessageHandler
{
    /// <summary>
    /// UI-preference key for one rule's enabled override. Written on toggle, applied at startup
    /// by <see cref="ApplyPersistedRuleStates"/> — the engine's dictionary alone forgot every
    /// toggle on restart, so a noisy rule the user disabled came back on every launch.
    /// </summary>
    internal static string EnabledKey(string ruleId) => $"watchrule.enabled::{ruleId}";

    private readonly MessageSender _sender;
    private readonly NotificationService _notificationService;
    private readonly SessionStore _store;

    public WatchRuleHandler(MessageSender sender, NotificationService notificationService,
        SessionStore store)
    {
        _sender = sender;
        _notificationService = notificationService;
        _store = store;
    }

    /// <summary>
    /// Re-applies persisted enabled/disabled overrides onto the engine's registered rules.
    /// Call once after the rules are registered. Only rules with a stored override are touched,
    /// so a new rule ships with its own default rather than an inferred one.
    /// </summary>
    internal static void ApplyPersistedRuleStates(WatchRuleEngine engine, SessionStore store)
    {
        foreach (var ruleId in engine.Rules.Keys.ToList())
        {
            var stored = store.GetUiPreference(EnabledKey(ruleId));
            if (stored is "true" or "false")
                engine.SetRuleEnabled(ruleId, stored == "true");
        }
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("watchRule:list", _ => { HandleWatchRuleList(); return Task.CompletedTask; });
        register("watchRule:toggle", p => { HandleWatchRuleToggle(p); return Task.CompletedTask; });
    }

    private void HandleWatchRuleList()
    {
        var rules = _notificationService.WatchRuleEngine.Rules.Values
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                toolMatcher = r.ToolMatcher,
                isBuiltIn = r.IsBuiltIn,
                enabled = r.Enabled,
                patternCount = r.Patterns.Count
            })
            .ToList();
        _sender.Send("watchRule:list", new { rules });
    }

    private void HandleWatchRuleToggle(JsonElement payload)
    {
        var ruleId = payload.TryGetProperty("ruleId", out var ridEl) ? ridEl.GetString() : null;
        var enabled = payload.TryGetProperty("enabled", out var enEl) && enEl.GetBoolean();
        if (ruleId is null)
        {
            _sender.SendError("watchRule:toggle requires 'ruleId'");
            return;
        }
        _notificationService.WatchRuleEngine.SetRuleEnabled(ruleId, enabled);
        // Persisted so the decision survives a restart; the engine's own state is process-lived.
        _store.SetUiPreference(EnabledKey(ruleId), enabled ? "true" : "false");
        _sender.Send("watchRule:toggled", new { ruleId, enabled });
    }
}
