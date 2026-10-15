using System.Reflection;
using BeagleTerm.Store;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Tests.Fixtures;

/// <summary>
/// Reusable test fixture providing a temp-SQLite-backed <see cref="SessionStore"/>.
/// Default ctor opens a fresh DB and migrates to the latest schema. Use
/// <see cref="AtSchemaVersion(int)"/> to obtain a fixture whose DB is frozen at
/// an older schema version (no <see cref="Store"/> opened) so migration tests
/// can drive the upgrade themselves.
/// </summary>
public sealed class SessionStoreFixture : IDisposable
{
    private SessionStore? _store;
    private bool _disposed;

    /// <summary>Absolute path to the temp SQLite database file.</summary>
    public string DbPath { get; }

    /// <summary>
    /// The opened <see cref="SessionStore"/>, or null when the fixture was
    /// constructed via <see cref="AtSchemaVersion(int)"/> and the caller has
    /// not yet invoked <see cref="OpenStore"/>.
    /// </summary>
    public SessionStore? Store => _store;

    /// <summary>
    /// Creates a fixture with a fresh temp DB migrated to the latest schema.
    /// </summary>
    public SessionStoreFixture()
    {
        DbPath = NewTempDbPath();
        _store = new SessionStore(DbPath);
    }

    private SessionStoreFixture(string dbPath)
    {
        DbPath = dbPath;
        _store = null;
    }

    /// <summary>
    /// Returns a fixture whose DB has been migrated up to (and including)
    /// schema version <paramref name="version"/> only. <see cref="Store"/> is
    /// not opened — call <see cref="OpenStore"/> to run the remaining
    /// migrations and populate <see cref="Store"/>.
    /// </summary>
    public static SessionStoreFixture AtSchemaVersion(int version)
    {
        if (version < 0)
            throw new ArgumentOutOfRangeException(nameof(version));

        var path = NewTempDbPath();
        ApplyMigrationsUpTo(path, version);
        return new SessionStoreFixture(path);
    }

    /// <summary>
    /// Opens (or returns the already-open) <see cref="SessionStore"/> on the
    /// fixture's DB path. Triggers any pending migrations to the latest
    /// schema.
    /// </summary>
    public SessionStore OpenStore()
    {
        ThrowIfDisposed();
        return _store ??= new SessionStore(DbPath);
    }

    /// <summary>
    /// Inserts a row directly into the <c>ui_preferences</c> table, bypassing
    /// <see cref="SessionStore"/>. Useful for seeding pre-existing prefs in
    /// migration / read-path tests.
    /// </summary>
    public void SeedUiPref(string key, string value)
    {
        ThrowIfDisposed();
        using var conn = OpenRawConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ui_preferences (key, value, updated_at)
            VALUES ($k, $v, $u)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Returns column-name → value for the first row in <paramref name="table"/>
    /// where <paramref name="whereColumn"/> equals <paramref name="whereValue"/>,
    /// or null if no row matches. Reads via a fresh raw connection, bypassing
    /// the <see cref="SessionStore"/> typed accessors.
    /// </summary>
    public Dictionary<string, object?>? GetRawRow(string table, string whereColumn, object whereValue)
    {
        ThrowIfDisposed();
        ValidateIdentifier(table);
        ValidateIdentifier(whereColumn);

        using var conn = OpenRawConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {table} WHERE {whereColumn} = $v LIMIT 1";
        cmd.Parameters.AddWithValue("$v", whereValue);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var v = reader.GetValue(i);
            row[reader.GetName(i)] = v is DBNull ? null : v;
        }
        return row;
    }

    /// <summary>
    /// Closes the currently-open <see cref="SessionStore"/> (if any) and
    /// clears the SQLite connection pool so the underlying file handles are
    /// released. The DB file is preserved so it can be reopened (e.g.
    /// crash/reopen tests).
    /// </summary>
    public void ForceClose()
    {
        if (_store is null) return;
        _store.Dispose();
        _store = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _store?.Dispose(); } catch { /* best-effort */ }
        _store = null;

        // Every connection to DbPath is unpooled (the store's and our raw ones), so closing them
        // released the file. Never ClearAllPools() here: it reaches every pool in the process and
        // can dispose a handle another test is opening (hygiene rule R6).
        TryDeleteDbAndSidecars(DbPath);
    }

    // -- Internals -----------------------------------------------------------

    private static string NewTempDbPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"beagleterm-fixture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "sessions.db");
    }

    private SqliteConnection OpenRawConnection()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private static void ApplyMigrationsUpTo(string dbPath, int targetVersion)
    {
        var migrations = LoadMigrations();

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(cs);
        conn.Open();

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_version (
                    version INTEGER PRIMARY KEY,
                    applied_at TEXT NOT NULL
                )
                """;
            setup.ExecuteNonQuery();
        }

        foreach (var (version, sql) in migrations)
        {
            if (version > targetVersion)
                break;

            using var tx = conn.BeginTransaction();
            using (var migrate = conn.CreateCommand())
            {
                migrate.Transaction = tx;
                migrate.CommandText = sql;
                migrate.ExecuteNonQuery();
            }
            using (var stamp = conn.CreateCommand())
            {
                stamp.Transaction = tx;
                stamp.CommandText = "INSERT INTO schema_version (version, applied_at) VALUES ($v, $a)";
                stamp.Parameters.AddWithValue("$v", version);
                stamp.Parameters.AddWithValue("$a", DateTime.UtcNow.ToString("o"));
                stamp.ExecuteNonQuery();
            }
            tx.Commit();
        }

        conn.Close();
    }

    private static IReadOnlyList<(int Version, string Sql)> LoadMigrations()
    {
        var field = typeof(SessionStore).GetField(
            "Migrations",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (field is null)
            throw new InvalidOperationException(
                "SessionStore.Migrations field not found via reflection — fixture is out of sync with prod.");

        var raw = field.GetValue(null)
            ?? throw new InvalidOperationException("SessionStore.Migrations was null.");

        var tuples = (System.Collections.IEnumerable)raw;
        var list = new List<(int, string)>();
        foreach (var item in tuples)
        {
            var t = item!.GetType();
            var version = (int)t.GetField("Item1")!.GetValue(item)!;
            var sql = (string)t.GetField("Item2")!.GetValue(item)!;
            list.Add((version, sql));
        }
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    private static void ValidateIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("identifier required", nameof(name));
        foreach (var c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
                throw new ArgumentException(
                    $"unsafe identifier '{name}' — only [A-Za-z0-9_] allowed", nameof(name));
        }
    }

    private static void TryDeleteDbAndSidecars(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        // Best-effort: WAL + SHM sidecar files share the prefix.
        foreach (var p in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
        try
        {
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { /* file still locked on Windows — leave it; CI cleans temp */ }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SessionStoreFixture));
    }
}
