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
    /// <summary>Measured runs kept for the plan: enough for every project's usual time, and old ones say little about new work.</summary>
    internal const int MaxRuns = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, BacklogItem> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BacklogSourceConfig> _sources = new(StringComparer.Ordinal);
    /// <summary>Oldest first, at most <see cref="MaxRuns"/>.</summary>
    private readonly List<BacklogRun> _runs = [];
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
            // How long started items held their slot (BacklogPlan): kept apart, since ended items are cleared. No version move either.
            Exec(db, "CREATE TABLE IF NOT EXISTS runs(item_id TEXT NOT NULL, started_at TEXT NOT NULL, run_json TEXT NOT NULL, PRIMARY KEY(item_id, started_at))");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using (var read = db.CreateCommand())
            {
                read.CommandText = "SELECT item_json FROM items";
                using var r = read.ExecuteReader();
                while (r.Read())
                {
                    BacklogItem? item;
                    try { item = JsonSerializer.Deserialize<BacklogItem>(r.GetString(0), Json); }
                    catch (JsonException) { item = null; }
                    if (item is null || string.IsNullOrEmpty(item.Id)) continue;
                    _items[item.Id] = item;
                }
            }
            using (var read = db.CreateCommand())
            {
                read.CommandText = "SELECT source_json FROM sources";
                using var r = read.ExecuteReader();
                while (r.Read())
                {
                    BacklogSourceConfig? source;
                    try { source = JsonSerializer.Deserialize<BacklogSourceConfig>(r.GetString(0), Json); }
                    catch (JsonException) { source = null; }
                    if (source is null || string.IsNullOrEmpty(source.Id)) continue;
                    _sources[source.Id] = source;
                }
            }
            using (var read = db.CreateCommand())
            {
                read.CommandText = "SELECT run_json FROM runs ORDER BY started_at DESC LIMIT $max";
                read.Parameters.AddWithValue("$max", MaxRuns);
                using var r = read.ExecuteReader();
                while (r.Read())
                    if (ReadRun(r.GetString(0)) is { } run) _runs.Add(run);
                _runs.Reverse(); // oldest first, as they are added
            }
            _pause = ReadPause(db);
            _persistent = true;
        }
        catch (Exception ex)
        {
            _items.Clear();
            _sources.Clear();
            _runs.Clear();
            _pause = BacklogPause.None;
            ServerLog.Log($"backlog: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping the backlog in memory for this daemon's life, the file is left as it is");
        }
    }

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

    public IReadOnlyList<BacklogRun> Runs() { lock (_lock) return _runs.ToList(); }

    /// <summary>Keeps how long a run held its slot, once per start of an item; the oldest go past <see cref="MaxRuns"/>.</summary>
    public void AddRun(BacklogRun run)
    {
        lock (_lock)
        {
            if (_runs.Any(r => r.ItemId == run.ItemId && r.StartedAt == run.StartedAt)) return;
            _runs.Add(run);
            if (_runs.Count > MaxRuns) _runs.Remove(_runs.MinBy(r => r.StartedAt)!);
            if (!_persistent) return;
            Write(db =>
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR IGNORE INTO runs(item_id, started_at, run_json) VALUES($id, $at, $j)";
                    cmd.Parameters.AddWithValue("$id", run.ItemId);
                    cmd.Parameters.AddWithValue("$at", StartKey(run));
                    cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(run, Json));
                    // Already measured by the daemon before this one: its measure stands, here too.
                    if (cmd.ExecuteNonQuery() == 0 && StoredRun(db, run) is { } stored && _runs.IndexOf(run) is >= 0 and var at) _runs[at] = stored;
                }
                using var trim = db.CreateCommand();
                trim.CommandText = "DELETE FROM runs WHERE started_at < (SELECT started_at FROM runs ORDER BY started_at DESC LIMIT 1 OFFSET $last)";
                trim.Parameters.AddWithValue("$last", MaxRuns - 1);
                trim.ExecuteNonQuery();
            });
        }
    }

    private static BacklogRun? StoredRun(SqliteConnection db, BacklogRun run)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT run_json FROM runs WHERE item_id = $id AND started_at = $at";
        cmd.Parameters.AddWithValue("$id", run.ItemId);
        cmd.Parameters.AddWithValue("$at", StartKey(run));
        return cmd.ExecuteScalar() is string json ? ReadRun(json) : null;
    }

    private static BacklogRun? ReadRun(string json)
    {
        try { return JsonSerializer.Deserialize<BacklogRun>(json, Json) is { ItemId.Length: > 0, Project.Length: > 0, Agent.Length: > 0, HeldSeconds: >= 0 } run ? run : null; }
        catch (JsonException) { return null; }
    }

    private static string StartKey(BacklogRun run) => run.StartedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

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
