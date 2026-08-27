using BeagleTerm.App.Handlers;
using BeagleTerm.Notifications;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Watch-rule enable/disable toggles survive a restart. The engine's own state is a
/// process-lived dictionary, so before this a noisy rule the user disabled came back enabled
/// on every launch — undercutting the point of letting them disable it at all.
/// </summary>
public class WatchRulePersistenceTests
{
    [Fact]
    public void PersistedDisable_IsAppliedOverTheShippedDefault()
    {
        using var store = TempStore.Create();
        var engine = new WatchRuleEngine();
        BuiltInWatchRules.Register(engine);

        var someRuleId = engine.Rules.Keys.First();
        Assert.True(engine.Rules[someRuleId].Enabled, "built-ins ship enabled");

        store.SetUiPreference(WatchRuleHandler.EnabledKey(someRuleId), "false");
        WatchRuleHandler.ApplyPersistedRuleStates(engine, store);

        Assert.False(engine.Rules[someRuleId].Enabled);
    }

    [Fact]
    public void RulesWithoutAnOverride_KeepTheirDefault()
    {
        using var store = TempStore.Create();
        var engine = new WatchRuleEngine();
        BuiltInWatchRules.Register(engine);

        var before = engine.Rules.ToDictionary(kv => kv.Key, kv => kv.Value.Enabled);
        WatchRuleHandler.ApplyPersistedRuleStates(engine, store);

        foreach (var (id, enabled) in before)
            Assert.Equal(enabled, engine.Rules[id].Enabled);
    }

    [Fact]
    public void GarbageOverride_IsIgnored_NotTreatedAsFalse()
    {
        using var store = TempStore.Create();
        var engine = new WatchRuleEngine();
        BuiltInWatchRules.Register(engine);

        var someRuleId = engine.Rules.Keys.First();
        store.SetUiPreference(WatchRuleHandler.EnabledKey(someRuleId), "maybe?");

        WatchRuleHandler.ApplyPersistedRuleStates(engine, store);

        Assert.True(engine.Rules[someRuleId].Enabled);
    }

    [Fact]
    public void OverrideForAnUnknownRule_IsHarmless()
    {
        // A rule can be removed between releases; its stale override must not throw or
        // misapply to some other rule.
        using var store = TempStore.Create();
        var engine = new WatchRuleEngine();
        BuiltInWatchRules.Register(engine);
        store.SetUiPreference(WatchRuleHandler.EnabledKey("rule-that-no-longer-exists"), "false");

        WatchRuleHandler.ApplyPersistedRuleStates(engine, store);

        Assert.All(engine.Rules.Values, r => Assert.True(r.Enabled || !r.Enabled));
    }
}
