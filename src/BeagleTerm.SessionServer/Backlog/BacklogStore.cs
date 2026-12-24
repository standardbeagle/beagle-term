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
    private Dictionary<string, BacklogItem> _items = new(StringComparer.Ordinal);
    private Dictionary<string, BacklogSourceConfig> _sources = new(StringComparer.Ordinal);
    /// <summary>Oldest first, at most <see cref="MaxRuns"/>.</summary>
    private List<BacklogRun> _runs = [];
    private BacklogPause _pause = BacklogPause.None;
    private bool _persistent;
    /// <summary>The file is, or may already be, another daemon's: what is recorded stays in memory until <see cref="Reload"/>.</summary>
    private bool _writesHeld;
    private bool _letGo;
    /// <summary>What the file does not have yet: ids put or removed since the last write that worked.</summary>
    private readonly HashSet<string> _unsavedItems = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsavedSources = new(StringComparer.Ordinal);
    private readonly HashSet<(string ItemId, DateTime StartedAt)> _unsavedRuns = [];
    private bool _unsavedPause;

    /// <param name="path">The database; null keeps the backlog in memory (tests).</param>
    public BacklogStore(string? path)
    {
        _path = path;
        if (path is null) return;
        try
        {
            Prepare();
            using var db = Open();
            (_items, _sources, _runs, _pause) = ReadAll(db);
            _persistent = true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping the backlog in memory for this daemon's life, the file is left as it is");
        }
    }

    /// <summary>Creates what the file lacks. Throws for a file a newer build has changed.</summary>
    private void Prepare()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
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
    }

    private static (Dictionary<string, BacklogItem> Items, Dictionary<string, BacklogSourceConfig> Sources, List<BacklogRun> Runs, BacklogPause Pause) ReadAll(SqliteConnection db) =>
        (ReadRows<BacklogItem>(db, "SELECT item_json FROM items", i => i.Id),
         ReadRows<BacklogSourceConfig>(db, "SELECT source_json FROM sources", s => s.Id),
         ReadRuns(db),
         ReadPause(db));

    /// <summary>The newest <see cref="MaxRuns"/>, oldest first, as they are added.</summary>
    private static List<BacklogRun> ReadRuns(SqliteConnection db)
    {
        var runs = new List<BacklogRun>();
        using var read = db.CreateCommand();
        read.CommandText = "SELECT run_json FROM runs ORDER BY started_at DESC LIMIT $max";
        read.Parameters.AddWithValue("$max", MaxRuns);
        using var r = read.ExecuteReader();
        while (r.Read())
            if (ReadRun(r.GetString(0)) is { } run) runs.Add(run);
        runs.Reverse();
        return runs;
    }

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
    /// successor had started). What a failed write left only in memory stays with <paramref name="keepUnsaved"/>; without it the
    /// other daemon is right about everything. A file that cannot be read leaves the memory as it was; one that could not be
    /// opened at this daemon's start is tried again. What was held back since <see cref="HoldWrites"/> is written. Returns the items that
    /// differ now, and the ids that are gone.
    /// </summary>
    public (IReadOnlyList<BacklogItem> Changed, IReadOnlyList<string> Gone) Reload(bool keepUnsaved)
    {
        lock (_lock)
        {
            _writesHeld = false;
            if (_path is null || _letGo) return ([], []);
            try
            {
                if (!_persistent) Prepare();
                using var db = Open();
                var (before, sources, runs, pause) = (_items, _sources, _runs, _pause);
                (_items, _sources, _runs, _pause) = ReadAll(db);
                _persistent = true;
                if (!keepUnsaved)
                {
                    _unsavedItems.Clear();
                    _unsavedSources.Clear();
                    _unsavedRuns.Clear();
                    _unsavedPause = false;
                }
                Keep(_unsavedItems, before, _items);
                Keep(_unsavedSources, sources, _sources);
                foreach (var run in runs.Where(r => _unsavedRuns.Contains(KeyOf(r)))) KeepRun(run);
                if (_unsavedPause) _pause = pause;
                if (HasUnsaved) Save();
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

        static void Keep<T>(HashSet<string> unsaved, Dictionary<string, T> memory, Dictionary<string, T> read)
        {
            foreach (var id in unsaved)
                if (memory.TryGetValue(id, out var mine)) read[id] = mine;
                else read.Remove(id);
        }
    }

    /// <summary>
    /// Writes everything this daemon holds, so that the next one reads what is true: a write that failed earlier, and whatever a
    /// successor put there while it started. False when the file does not take it, or could not be opened
    /// and there is something to lose. A backlog without a file has nothing to write.
    /// </summary>
    public bool SaveAll()
    {
        lock (_lock)
        {
            if (_path is null) return true;
            if (!_persistent) return NothingToLose;
            _unsavedItems.UnionWith(_items.Keys);
            _unsavedSources.UnionWith(_sources.Keys);
            _unsavedRuns.UnionWith(_runs.Select(KeyOf));
            _unsavedPause = true;
            return Save();
        }
    }

    /// <summary>The file is another daemon's from here on: nothing this one still records reaches it.</summary>
    public void LetGo() { lock (_lock) (_persistent, _letGo) = (false, true); }

    /// <summary>
    /// From when the other daemon may write until it is known who serves: what ends here meanwhile is kept in memory, so an old
    /// row never replaces a newer one of the other daemon. <see cref="Reload"/> ends it. What the file lacks is written first; false
    /// when it does not take that, and nothing is held then: the other daemon must not go by this file.
    /// </summary>
    public bool HoldWrites()
    {
        lock (_lock) return _writesHeld = Flush();
    }

    /// <summary>Writes only what an earlier write failed to. False when there is something the file does not take.</summary>
    public bool Flush()
    {
        lock (_lock)
        {
            if (_path is null) return true;
            if (!_persistent) return NothingToLose;
            return !HasUnsaved || Save();
        }
    }

    /// <summary>For a backlog whose file could not be opened. How long runs took is not asked: a few measures never stop an upgrade.</summary>
    private bool NothingToLose => _items.Count == 0 && _sources.Count == 0 && !_pause.Global && _pause.Projects.Count == 0;

    private bool HasUnsaved => _unsavedPause || _unsavedItems.Count + _unsavedSources.Count + _unsavedRuns.Count > 0;

    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public IReadOnlyList<BacklogItem> List() { lock (_lock) return _items.Values.ToList(); }

    public BacklogItem? Get(string id) { lock (_lock) return _items.GetValueOrDefault(id); }

    public BacklogPause Pause { get { lock (_lock) return _pause; } }

    /// <summary>Adds or replaces items, in memory and on disk, in one transaction.</summary>
    public void Put(params BacklogItem[] items)
    {
        lock (_lock)
        {
            foreach (var i in items)
            {
                _items[i.Id] = i;
                _unsavedItems.Add(i.Id);
            }
            Save();
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (!_items.Remove(id)) return false;
            _unsavedItems.Add(id);
            Save();
            return true;
        }
    }

    public IReadOnlyList<BacklogRun> Runs() { lock (_lock) return _runs.ToList(); }

    /// <summary>Keeps how long a run held its slot, once per start of an item; the oldest go past <see cref="MaxRuns"/>.</summary>
    public void AddRun(BacklogRun run)
    {
        lock (_lock)
        {
            if (!KeepRun(run)) return;
            _unsavedRuns.Add(KeyOf(run));
            Save();
        }
    }

    private static (string ItemId, DateTime StartedAt) KeyOf(BacklogRun run) => (run.ItemId, run.StartedAt);

    /// <summary>Adds a run in memory; false when that start is measured already.</summary>
    private bool KeepRun(BacklogRun run)
    {
        if (_runs.Any(r => KeyOf(r) == KeyOf(run))) return false;
        _runs.Add(run);
        if (_runs.Count <= MaxRuns) return true;
        var oldest = _runs.MinBy(r => r.StartedAt)!;
        _runs.Remove(oldest);
        _unsavedRuns.Remove(KeyOf(oldest));
        return oldest != run;
    }

    private void SaveRuns(SqliteConnection db)
    {
        if (_unsavedRuns.Count == 0) return;
        foreach (var run in _runs.Where(r => _unsavedRuns.Contains(KeyOf(r))).ToList())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO runs(item_id, started_at, run_json) VALUES($id, $at, $j)";
            cmd.Parameters.AddWithValue("$id", run.ItemId);
            cmd.Parameters.AddWithValue("$at", StartKey(run));
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(run, Json));
            // Already measured by the daemon before this one: its measure stands, here too.
            if (cmd.ExecuteNonQuery() == 0 && StoredRun(db, run) is { } stored) _runs[_runs.IndexOf(run)] = stored;
        }
        using var trim = db.CreateCommand();
        trim.CommandText = "DELETE FROM runs WHERE started_at < (SELECT started_at FROM runs ORDER BY started_at DESC LIMIT 1 OFFSET $last)";
        trim.Parameters.AddWithValue("$last", MaxRuns - 1);
        trim.ExecuteNonQuery();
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
            _unsavedSources.Add(source.Id);
            Save();
        }
    }

    public bool RemoveSource(string id)
    {
        lock (_lock)
        {
            if (!_sources.Remove(id)) return false;
            _unsavedSources.Add(id);
            Save();
            return true;
        }
    }

    public void SetPause(BacklogPause pause)
    {
        lock (_lock)
        {
            _pause = pause;
            _unsavedPause = true;
            Save();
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

    /// <summary>
    /// Writes what the file does not have yet, in one transaction. A write that fails is logged; the in-memory state stands, so
    /// the daemon keeps working, and the next write carries it too.
    /// </summary>
    private bool Save()
    {
        if (!_persistent || _writesHeld) return false;
        try
        {
            using var db = Open();
            // A plain BEGIN/COMMIT: the commands then need no SqliteTransaction handed to each.
            Exec(db, "BEGIN IMMEDIATE");
            try
            {
                foreach (var id in _unsavedItems) SaveRow(db, "items", "item_json", id, _items.GetValueOrDefault(id));
                foreach (var id in _unsavedSources) SaveRow(db, "sources", "source_json", id, _sources.GetValueOrDefault(id));
                SaveRuns(db);
                if (_unsavedPause)
                {
                    SetMeta(db, "paused.global", _pause.Global ? "1" : "0");
                    SetMeta(db, "paused.projects", JsonSerializer.Serialize(_pause.Projects.OrderBy(p => p, StringComparer.Ordinal)));
                }
                Exec(db, "COMMIT");
            }
            catch
            {
                try { Exec(db, "ROLLBACK"); } catch (SqliteException) { /* already rolled back */ }
                throw;
            }
            _unsavedItems.Clear();
            _unsavedSources.Clear();
            _unsavedRuns.Clear();
            _unsavedPause = false;
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: write to {_path} failed ({ex.GetType().Name}); the change is kept in memory");
            return false;
        }
    }

    /// <summary>One row as it is in memory: written, or deleted when it is gone there.</summary>
    private static void SaveRow<T>(SqliteConnection db, string table, string column, string id, T? row) where T : class
    {
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$id", id);
        if (row is null) cmd.CommandText = $"DELETE FROM {table} WHERE id = $id";
        else
        {
            cmd.CommandText = $"INSERT INTO {table}(id, {column}) VALUES($id, $j) ON CONFLICT(id) DO UPDATE SET {column} = $j";
            cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(row, Json));
        }
        cmd.ExecuteNonQuery();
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
