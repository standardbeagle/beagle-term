using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BeagleTerm.Store;

/// <summary>Whether a database's own content is sound. It changes nothing in the file.</summary>
internal static class StoreCheck
{
    /// <summary>Above this the start does not read every page (seconds on a slow disk): what opening reads, and the daily copy, still find damage.</summary>
    internal const long MaxBytesAtStart = 64L * 1024 * 1024;

    /// <summary>
    /// Throws what is wrong: a newer build's file first (a build never judges a file it does not know), then damage.
    /// Rows that only break a table's own rules are no damage: the file is readable and stays in use.
    /// </summary>
    public static void Run(SqliteConnection db, bool everyPage = true)
    {
        KeepWalOnClose(db, true);
        var version = SchemaVersion(db);
        if (version > SessionStore.LatestSchemaVersion)
            throw new SessionStoreSchemaTooNewException(version, SessionStore.LatestSchemaVersion);
        if (!everyPage) return;
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(100)";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            var row = rows.GetString(0);
            if (row != "ok" && !row.Contains(" value in ", StringComparison.Ordinal) && !row.Contains("CHECK constraint failed", StringComparison.Ordinal))
                throw new StoreDamagedException(row.ReplaceLineEndings(" "));
        }
    }

    /// <summary>Opens the file, checks it and closes it again.</summary>
    public static void RunOn(string path, bool readOnly)
    {
        using var db = Connect(path, readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite);
        Run(db);
    }

    public static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = SessionStore.BusyTimeoutSeconds,
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    /// <summary>
    /// The last connection to close writes the WAL into the file. Not into one that is damaged, or not yet checked: it is
    /// kept exactly as it was found.
    /// </summary>
    public static void KeepWalOnClose(SqliteConnection db, bool keep) =>
        raw.sqlite3_db_config(db.Handle, raw.SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE, keep ? 1 : 0, out _);

    /// <summary>SQLite fell back to reading only, without an error.</summary>
    public static bool IsReadOnly(SqliteConnection db) => raw.sqlite3_db_readonly(db.Handle, "main") == 1;

    private static int SchemaVersion(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'schema_version'";
        if (cmd.ExecuteScalar() is not > 0L) return 0;
        cmd.CommandText = "SELECT max(version) FROM schema_version";
        return cmd.ExecuteScalar() is long v ? (int)v : 0;
    }
}
