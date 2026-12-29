using BeagleTerm.Store;
using BeagleTerm.Tests.Fixtures;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.Store;

/// <summary>
/// Migration-focused tests for SessionStore schema v3 (the ui_preferences table
/// added by commit 63e8dc8). Complements the round-trip tests already in
/// <c>SessionStoreTests.cs</c> by exercising the v2 → v3 upgrade path on a DB
/// that was first frozen at v2, plus fresh-install and idempotency scenarios.
/// </summary>
public class SessionStoreSchemaV3Tests
{
    [Fact]
    public void V2ToV3_Upgrade_CreatesUiPreferencesTable_AndPreservesV2Data()
    {
        // Freeze a fresh DB at schema v2 (no ui_preferences table yet),
        // seed v1 + v2 data, then open SessionStore which auto-migrates to v3.
        using var fixture = SessionStoreFixture.AtSchemaVersion(2);

        // Seed v2-era data via raw SQL to prove the migration preserves it.
        SeedV2Data(fixture.DbPath);

        // Confirm baseline: v2 table exists, v3 table does not.
        Assert.True(TableExists(fixture.DbPath, "pty_sessions"));
        Assert.False(TableExists(fixture.DbPath, "ui_preferences"));

        // Opening SessionStore runs pending migrations.
        var store = fixture.OpenStore();

        // Opening runs ALL pending migrations (2 → 3 → 4 = head). The v3 outcome
        // we care about here is the ui_preferences table; head is now 4.
        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());
        Assert.True(TableExists(fixture.DbPath, "ui_preferences"));

        // v2 data survived.
        Assert.NotNull(store.GetConnectionProfile("p-v2"));
        Assert.NotNull(store.GetDesktop("d-v2"));
        Assert.Equal("bash", fixture.GetRawRow("pty_sessions", "id", "pty-v2")?["command"]);

        // ui_preferences works on the upgraded DB.
        store.SetUiPreference("after.upgrade", "ok");
        Assert.Equal("ok", store.GetUiPreference("after.upgrade"));
    }

    [Fact]
    public void FreshInstall_AtV3_NoPriorVersion_HasUiPreferencesTable()
    {
        // Default fixture ctor migrates a brand-new temp DB straight to latest.
        using var fixture = new SessionStoreFixture();

        Assert.Equal(SessionStore.LatestSchemaVersion, fixture.Store!.GetSchemaVersion());
        Assert.True(TableExists(fixture.DbPath, "ui_preferences"));
        Assert.Empty(fixture.Store.GetAllUiPreferences());

        // schema_version row count: one entry per migration.
        Assert.Equal(SessionStore.LatestSchemaVersion, GetSchemaVersionRowCount(fixture.DbPath));
    }

    [Fact]
    public void Migration_Idempotent_OnRepeatedReopen()
    {
        using var fixture = new SessionStoreFixture();

        // First open already ran all migrations. Set a pref so we can verify
        // re-running migrations doesn't drop or re-create the table.
        fixture.Store!.SetUiPreference("persist.me", "v1");
        var schemaRowsAfterFirst = GetSchemaVersionRowCount(fixture.DbPath);

        // Close and reopen multiple times — each reopen runs RunMigrations()
        // and must be a no-op for already-applied versions.
        fixture.ForceClose();
        using (var s2 = new SessionStore(fixture.DbPath))
        {
            Assert.Equal(SessionStore.LatestSchemaVersion, s2.GetSchemaVersion());
            Assert.Equal("v1", s2.GetUiPreference("persist.me"));
        }

        using (var s3 = new SessionStore(fixture.DbPath))
        {
            Assert.Equal(SessionStore.LatestSchemaVersion, s3.GetSchemaVersion());
            Assert.Equal("v1", s3.GetUiPreference("persist.me"));
        }

        // No extra schema_version rows added on re-open.
        Assert.Equal(schemaRowsAfterFirst, GetSchemaVersionRowCount(fixture.DbPath));
    }

    [Fact]
    public void V2ToV3_PreservesSeededV2UiPreferenceFreeData_AndAcceptsNewSeed()
    {
        // Variation: a DB that was at v2 (no ui_preferences) is seeded by the
        // fixture helper after upgrade to confirm SeedUiPref + GetRawRow work
        // on the migrated table.
        using var fixture = SessionStoreFixture.AtSchemaVersion(2);
        Assert.False(TableExists(fixture.DbPath, "ui_preferences"));

        var store = fixture.OpenStore();
        Assert.Equal(SessionStore.LatestSchemaVersion, store.GetSchemaVersion());

        fixture.SeedUiPref("seeded.key", "seeded-val");
        Assert.Equal("seeded-val", store.GetUiPreference("seeded.key"));

        var row = fixture.GetRawRow("ui_preferences", "key", "seeded.key");
        Assert.NotNull(row);
        Assert.Equal("seeded-val", row!["value"]);
        Assert.NotNull(row["updated_at"]);
    }

    // ---- Raw SQL helpers (intentionally bypass SessionStore) ----

    private static bool TableExists(string dbPath, string table)
    {
        using var conn = OpenRaw(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name=$n";
        cmd.Parameters.AddWithValue("$n", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static int GetSchemaVersionRowCount(string dbPath)
    {
        using var conn = OpenRaw(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM schema_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void SeedV2Data(string dbPath)
    {
        using var conn = OpenRaw(dbPath);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO connection_profiles
                    (id, name, transport_kind, port, sort_order, created_at, updated_at)
                VALUES ('p-v2', 'V2 Profile', 'local', 22, 0, $now, $now)
                """;
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO desktops (id, name, sort_order, is_active, created_at, updated_at)
                VALUES ('d-v2', 'V2 Desktop', 0, 1, $now, $now)
                """;
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO pty_sessions
                    (id, name, command, cwd, host, transport_kind, pid, state, created_at, last_attached_at)
                VALUES ('pty-v2', 'pty', 'bash', '/tmp', 'local', 'local', 1234, 'detached', $now, $now)
                """;
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    private static SqliteConnection OpenRaw(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }
}
