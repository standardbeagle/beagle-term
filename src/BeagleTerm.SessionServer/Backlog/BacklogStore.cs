using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The backlog's persistence: <c>backlog.db</c> beside <c>desktops.db</c> and <c>projects.db</c> in the daemon's data
/// directory (SQLite, WAL, unpooled, one connection per write), loaded whole at start, written through on every
/// change. The items and the pause switches survive a daemon restart and an upgrade; a schema newer than this build
/// reads is left on disk untouched and the backlog runs in memory (as <see cref="Projects.ProjectRegistry"/> does).
///
/// <para>
/// An item is one JSON column, so a later field is an additive change that needs no migration: an older build reading
/// a newer row ignores what it does not know. <c>user_version</c> moves only for a change an older build must not read.
/// </para>
/// </summary>
internal sealed class BacklogStore
{
    internal const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _path;
    private readonly object _lock = new();
    private Dictionary<string, BacklogItem> _items = new(StringComparer.Ordinal);
    private Dictionary<string, BacklogSourceConfig> _sources = new(StringComparer.Ordinal);
    private BacklogPause _pause = BacklogPause.None;
    private bool _persistent;

    /// <param name="path">The database; null keeps the backlog in memory (tests).</param>
    public BacklogStore(string? path)
    {
        _path = path;
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var db = Open();
            Exec(db, "PRAGMA journal_mode = WAL");
            Exec(db, "PRAGMA synchronous = NORMAL");
            using (var v = db.CreateCommand())
            {
                v.CommandText = "PRAGMA user_version";
                var version = Convert.ToInt32(v.ExecuteScalar());
                if (version > SchemaVersion)
                    throw new InvalidOperationException($"backlog.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, "CREATE TABLE IF NOT EXISTS items(id TEXT PRIMARY KEY, item_json TEXT NOT NULL)");
            Exec(db, "CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
            // Configured sources (DESIGN.md §8): a table an older build never reads, so no version move.
            Exec(db, "CREATE TABLE IF NOT EXISTS sources(id TEXT PRIMARY KEY, source_json TEXT NOT NULL)");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            (_items, _sources, _pause) = ReadAll(db);
            _persistent = true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping the backlog in memory for this daemon's life, the file is left as it is");
        }
    }

    private static (Dictionary<string, BacklogItem> Items, Dictionary<string, BacklogSourceConfig> Sources, BacklogPause Pause) ReadAll(SqliteConnection db) =>
        (ReadRows<BacklogItem>(db, "SELECT item_json FROM items", i => i.Id),
         ReadRows<BacklogSourceConfig>(db, "SELECT source_json FROM sources", s => s.Id),
         ReadPause(db));

    /// <summary>One table of JSON rows by id; a row this build cannot read is left where it is and not shown.</summary>
    private static Dictionary<string, T> ReadRows<T>(SqliteConnection db, string sql, Func<T, string> idOf) where T : class
    {
        var rows = new Dictionary<string, T>(StringComparer.Ordinal);
        using var read = db.CreateCommand();
        read.CommandText = sql;
        using var r = read.ExecuteReader();
        while (r.Read())
        {
            T? row;
            try { row = JsonSerializer.Deserialize<T>(r.GetString(0), Json); }
            catch (JsonException) { row = null; }
            if (row is null || string.IsNullOrEmpty(idOf(row))) continue;
            rows[idOf(row)] = row;
        }
        return rows;
    }

    /// <summary>
    /// Takes the file's rows over what is in memory: another daemon wrote it last (a live upgrade, or one that failed after its
    /// successor had started). Every change here is on disk as it is made, so nothing of this daemon's own is lost; a file that
    /// cannot be read leaves the memory as it was. Returns the items that differ now, and the ids that are gone.
    /// </summary>
    public (IReadOnlyList<BacklogItem> Changed, IReadOnlyList<string> Gone) Reload()
    {
        lock (_lock)
        {
            if (!_persistent) return ([], []);
            try
            {
                using var db = Open();
                var before = _items;
                (_items, _sources, _pause) = ReadAll(db);
                static string Text(BacklogItem i) => JsonSerializer.Serialize(i, Json);
                return (_items.Values.Where(i => !before.TryGetValue(i.Id, out var was) || Text(was) != Text(i)).ToList(),
                    before.Keys.Where(id => !_items.ContainsKey(id)).ToList());
            }
            catch (Exception ex)
            {
                ServerLog.Log($"backlog: {_path} could not be read again ({ex.GetType().Name}); going on with what is in memory");
                return ([], []);
            }
        }
    }

    /// <summary>The file is another daemon's from here on: nothing this one still records reaches it.</summary>
    public void LetGo() { lock (_lock) _persistent = false; }

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public IReadOnlyList<BacklogItem> List() { lock (_lock) return _items.Values.ToList(); }

    public BacklogItem? Get(string id) { lock (_lock) return _items.GetValueOrDefault(id); }

    public BacklogPause Pause { get { lock (_lock) return _pause; } }

    /// <summary>Adds or replaces items, in memory and on disk, in one transaction.</summary>
    public void Put(params BacklogItem[] items)
    {
        lock (_lock)
        {
            foreach (var i in items) _items[i.Id] = i;
            if (!_persistent) return;
            Write(db =>
            {
                foreach (var i in items)
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "INSERT INTO items(id, item_json) VALUES($id, $j) ON CONFLICT(id) DO UPDATE SET item_json = $j";
                    cmd.Parameters.AddWithValue("$id", i.Id);
                    cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(i, Json));
                    cmd.ExecuteNonQuery();
                }
            });
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (!_items.Remove(id)) return false;
            if (_persistent)
                Write(db =>
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "DELETE FROM items WHERE id = $id";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                });
            return true;
        }
    }

    public IReadOnlyList<BacklogSourceConfig> Sources() { lock (_lock) return _sources.Values.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToList(); }

    public BacklogSourceConfig? Source(string id) { lock (_lock) return _sources.GetValueOrDefault(id); }

    public void PutSource(BacklogSourceConfig source)
    {
        lock (_lock)
        {
            _sources[source.Id] = source;
            if (!_persistent) return;
            Write(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO sources(id, source_json) VALUES($id, $j) ON CONFLICT(id) DO UPDATE SET source_json = $j";
                cmd.Parameters.AddWithValue("$id", source.Id);
                cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(source, Json));
                cmd.ExecuteNonQuery();
            });
        }
    }

    public bool RemoveSource(string id)
    {
        lock (_lock)
        {
            if (!_sources.Remove(id)) return false;
            if (_persistent)
                Write(db =>
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "DELETE FROM sources WHERE id = $id";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                });
            return true;
        }
    }

    public void SetPause(BacklogPause pause)
    {
        lock (_lock)
        {
            _pause = pause;
            if (!_persistent) return;
            Write(db =>
            {
                SetMeta(db, "paused.global", pause.Global ? "1" : "0");
                SetMeta(db, "paused.projects", JsonSerializer.Serialize(pause.Projects.OrderBy(p => p, StringComparer.Ordinal)));
            });
        }
    }

    private static BacklogPause ReadPause(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('paused.global', 'paused.projects')";
        using var r = cmd.ExecuteReader();
        var global = false;
        var projects = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read())
        {
            if (r.GetString(0) == "paused.global") global = r.GetString(1) == "1";
            else
            {
                try
                {
                    foreach (var p in JsonSerializer.Deserialize<string[]>(r.GetString(1)) ?? []) projects.Add(p);
                }
                catch (JsonException) { /* an unreadable list pauses nothing extra; the global switch still holds */ }
            }
        }
        return new BacklogPause(global, projects);
    }

    private static void SetMeta(SqliteConnection db, string key, string value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>A write that fails is logged; the in-memory state stands, so the daemon keeps working for its life.</summary>
    private void Write(Action<SqliteConnection> body)
    {
        try
        {
            using var db = Open();
            // A plain BEGIN/COMMIT: the commands the body creates then need no SqliteTransaction handed to each.
            Exec(db, "BEGIN IMMEDIATE");
            try
            {
                body(db);
                Exec(db, "COMMIT");
            }
            catch
            {
                try { Exec(db, "ROLLBACK"); } catch (SqliteException) { /* already rolled back */ }
                throw;
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: write to {_path} failed ({ex.GetType().Name}); the change is kept in memory");
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        db.Open();
        Exec(db, "PRAGMA busy_timeout = 5000");
        return db;
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
