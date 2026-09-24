using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.Fixtures;

/// <summary>
/// Single smoke test verifying the fixture wires up correctly: the default
/// ctor opens a SessionStore at the latest schema and a UI-pref round-trips
/// through both the typed API and the raw-row helper; the
/// <see cref="SessionStoreFixture.AtSchemaVersion(int)"/> mode produces a DB
/// frozen at the requested version that can later be upgraded to latest by
/// <see cref="SessionStoreFixture.OpenStore"/>; and Dispose cleans up the
/// temp DB files. Detailed coverage of UiPreferencesHandler / v2→v3
/// migration semantics belongs to Fix-5 (ZR6arAXHWDIG), not here.
/// </summary>
public class SessionStoreFixtureSmokeTests
{
    [Fact]
    public void Fixture_BothModes_WorkAndCleanUp()
    {
        string defaultDbPath;
        string frozenDbPath;

        // Mode 1: default ctor → opened at latest schema, pref round-trips.
        using (var fx = new SessionStoreFixture())
        {
            defaultDbPath = fx.DbPath;

            Assert.NotNull(fx.Store);
            Assert.True(File.Exists(fx.DbPath));
            Assert.Equal(SessionStore.LatestSchemaVersion, fx.Store!.GetSchemaVersion());

            fx.Store.SetUiPreference("smoke.key", "smoke.value");
            Assert.Equal("smoke.value", fx.Store.GetUiPreference("smoke.key"));

            var raw = fx.GetRawRow("ui_preferences", "key", "smoke.key");
            Assert.NotNull(raw);
            Assert.Equal("smoke.value", raw!["value"]);
        }

        // Mode 2: frozen at v2 → Store null until OpenStore, then upgrades.
        using (var fx = SessionStoreFixture.AtSchemaVersion(2))
        {
            frozenDbPath = fx.DbPath;

            Assert.Null(fx.Store);
            Assert.True(File.Exists(fx.DbPath));

            var store = fx.OpenStore();
            Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());

            store.SetUiPreference("upgraded.key", "upgraded.value");
            Assert.Equal("upgraded.value", store.GetUiPreference("upgraded.key"));
        }

        Assert.False(File.Exists(defaultDbPath), "default-mode temp DB should be deleted on dispose");
        Assert.False(File.Exists(frozenDbPath), "frozen-mode temp DB should be deleted on dispose");
    }
}
