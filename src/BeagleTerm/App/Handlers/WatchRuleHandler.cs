using BeagleTerm.Notifications;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Persistence of watch-rule enabled/disabled overrides, applied at startup by
/// <see cref="ServiceContainer"/>.
///
/// <para>
/// This was a message handler (<c>watchRule:list</c> / <c>watchRule:toggle</c>), but no frontend
/// ever sent those, so the routes are gone. The persisted-state helpers stay because the engine's
/// dictionary alone forgot every toggle on restart; a future toggle UI should write
/// <see cref="EnabledKey"/> the same way.
/// </para>
/// </summary>
internal static class WatchRuleHandler
{
    /// <summary>
    /// UI-preference key for one rule's enabled override. Applied at startup by
    /// <see cref="ApplyPersistedRuleStates"/>.
    /// </summary>
    internal static string EnabledKey(string ruleId) => $"watchrule.enabled::{ruleId}";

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
}
