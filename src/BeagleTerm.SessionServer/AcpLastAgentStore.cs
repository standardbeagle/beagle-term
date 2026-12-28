using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The agent each project last started on this host (D10): what a bare <c>/acp</c> preselects, so one Enter in a
/// project starts the agent it used last. And what each agent last said it takes (<see cref="AcpAgentSettings"/>). The daemon's fact, not the window's — every window and <c>bctl</c> on
/// this host sees the same answer, and a project on another host has its own (each daemon keeps its own file).
/// <para>
/// Keyed by the project key the daemon's project registry uses (<c>origin:…</c>, <c>repo:…</c>, <c>folder:…</c>), so
/// two checkouts of one repository share their last agent. Persisted in <c>acp-agents.db</c> beside
/// <c>projects.db</c> (SQLite, WAL, unpooled, one connection per write). Bounded at <see cref="MaxEntries"/>: past it the
/// least recently used row goes, logged. A database that cannot be opened is left on disk untouched and the store runs
/// in memory for this daemon's life; a write that fails is logged and the value is kept in memory. Nothing here is
/// core data — losing it costs one keypress — so a failure never refuses the chat that recorded it.
/// </para>
/// </summary>
internal sealed class AcpLastAgentStore
{
    internal const int MaxEntries = 2000;
    internal const int MaxKeyChars = 4096;
    internal const int MaxAgentIdChars = 128;
    internal const int SchemaVersion = 1;

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _maxEntries;
    private readonly Dictionary<string, (string AgentId, DateTime UsedAt)> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpAgentSettings> _settings = new(StringComparer.Ordinal);
    private bool _persistent;

    /// <param name="path">The database; null keeps the store in memory (tests, a daemon with no data directory).</param>
    public AcpLastAgentStore(string? path, TimeProvider? time = null, int maxEntries = MaxEntries)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _maxEntries = Math.Max(1, maxEntries);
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
                    throw new InvalidOperationException($"acp-agents.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, "CREATE TABLE IF NOT EXISTS last_agent(project_key TEXT PRIMARY KEY, agent_id TEXT NOT NULL, used_at TEXT NOT NULL)");
            // An older daemon passes over this table.
            Exec(db, "CREATE TABLE IF NOT EXISTS agent_settings(agent_id TEXT PRIMARY KEY, settings TEXT NOT NULL)");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using var read = db.CreateCommand();
            read.CommandText = "SELECT project_key, agent_id, used_at FROM last_agent";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                var usedAt = DateTime.TryParse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                    ? t : DateTime.MinValue;
                _entries[r.GetString(0)] = (r.GetString(1), usedAt);
            }
            using var readSettings = db.CreateCommand();
            readSettings.CommandText = "SELECT agent_id, settings FROM agent_settings";
            using var s = readSettings.ExecuteReader();
            while (s.Read())
            {
                // One that cannot be read is learned again when the agent next starts; the rest of the store is not its business.
                try { if (JsonSerializer.Deserialize<AcpAgentSettings>(s.GetString(1)) is { Models: not null, Efforts: not null } settings) _settings[s.GetString(0)] = settings; }
                catch (JsonException) { ServerLog.Log($"acp last-agent store: the settings of {s.GetString(0)} could not be read"); }
            }
            _persistent = true;
        }
        catch (Exception ex)
        {
            _entries.Clear();
            _settings.Clear();
            ServerLog.Log($"acp last-agent store: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping last agents in memory for this daemon's life, the file is left as it is");
        }
    }

    /// <summary>Whether writes reach the file.</summary>
    public bool IsPersistent { get { lock (_lock) return _persistent; } }

    public int Count { get { lock (_lock) return _entries.Count; } }

    /// <summary>The agent <paramref name="projectKey"/> last started, or null.</summary>
    public string? Get(string? projectKey)
    {
        if (string.IsNullOrEmpty(projectKey)) return null;
        lock (_lock) return _entries.TryGetValue(projectKey, out var e) ? e.AgentId : null;
    }

    /// <summary>Records that <paramref name="projectKey"/> started <paramref name="agentId"/>. Oversized input is ignored.</summary>
    public void Record(string? projectKey, string? agentId)
    {
        if (string.IsNullOrEmpty(projectKey) || projectKey.Length > MaxKeyChars) return;
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > MaxAgentIdChars) return;
        var now = _time.GetUtcNow().UtcDateTime;
        List<string> evicted = [];
        bool persistent;
        lock (_lock)
        {
            _entries[projectKey] = (agentId, now);
            while (_entries.Count > _maxEntries)
            {
                var oldest = _entries.Where(e => e.Key != projectKey).MinBy(e => e.Value.UsedAt).Key;
                _entries.Remove(oldest);
                evicted.Add(oldest);
            }
            persistent = _persistent;
        }
        foreach (var key in evicted)
            ServerLog.Log($"acp last-agent store: over {_maxEntries} projects; forgot the last agent of {key}");
        if (!persistent) return;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            using (var upsert = db.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = "INSERT INTO last_agent(project_key, agent_id, used_at) VALUES ($k, $a, $t) " +
                    "ON CONFLICT(project_key) DO UPDATE SET agent_id = excluded.agent_id, used_at = excluded.used_at";
                upsert.Parameters.AddWithValue("$k", projectKey);
                upsert.Parameters.AddWithValue("$a", agentId);
                upsert.Parameters.AddWithValue("$t", now.ToString("O"));
                upsert.ExecuteNonQuery();
            }
            foreach (var key in evicted)
            {
                using var del = db.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM last_agent WHERE project_key = $k";
                del.Parameters.AddWithValue("$k", key);
                del.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"acp last-agent store: write failed ({ex.GetType().Name}: {ex.Message}); kept in memory");
        }
    }

    /// <summary>What <paramref name="agentId"/> said it takes when it last started here.</summary>
    public AcpAgentSettings SettingsOf(string agentId)
    {
        lock (_lock) return _settings.GetValueOrDefault(agentId, AcpAgentSettings.Unknown);
    }

    /// <summary>Keeps what a known agent said. An agent that said nothing (signed out) does not take back what it said before.</summary>
    public void RecordSettings(string agentId, AcpAgentSettings settings)
    {
        if (settings.Models.Count == 0 && settings.Efforts.Count == 0) return;
        lock (_lock)
        {
            if (_settings.TryGetValue(agentId, out var before) && before.Models.SequenceEqual(settings.Models) && before.Efforts.SequenceEqual(settings.Efforts)) return;
            _settings[agentId] = settings;
            if (!_persistent) return;
        }
        try
        {
            using var db = Open();
            using var upsert = db.CreateCommand();
            upsert.CommandText = "INSERT INTO agent_settings(agent_id, settings) VALUES ($a, $s) ON CONFLICT(agent_id) DO UPDATE SET settings = excluded.settings";
            upsert.Parameters.AddWithValue("$a", agentId);
            upsert.Parameters.AddWithValue("$s", JsonSerializer.Serialize(settings));
            upsert.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"acp last-agent store: write failed ({ex.GetType().Name}: {ex.Message}); kept in memory");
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
