using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>An agent stood in a project with this branch checked out.</summary>
/// <param name="ProcessId">Its terminal, which may have ended since.</param>
internal sealed record WorkSighting(string ProcessId, string Project, string Branch, string Agent, string Name, DateTime FirstSeen, DateTime LastSeen);

/// <summary>
/// Which agent was on which branch, kept after its terminal has ended: the link from a pull request back to who made
/// it. Written when an agent takes a prompt, when its turn ends and when an answer about projects places it, always from the
/// branch read at that moment: what a slow folder said earlier (<see cref="LiveTerminal.PlacedEarlier"/>) is none. A plain shell is not recorded.
/// <para>
/// Kept in <c>work.db</c> beside <c>projects.db</c> and handled as it is: loaded whole at start, written in the background
/// over an unpooled connection; a database that cannot be opened stays as it is on disk and the record lives in memory. The least recently
/// seen go first over <see cref="MaxSightings"/>, and the log says so.
/// </para>
/// <para>
/// Beside them, when each branch was last merged: a repository's read holds its last 50 merges, and a branch that is merged stays
/// so after that. The last <see cref="MaxMerges"/> are kept.
/// </para>
/// </summary>
internal sealed class WorkSightings
{
    internal const int MaxSightings = 5000;
    internal const int MaxMerges = 5000;
    /// <summary>An added table does not change it: a daemon that does not know the table leaves it alone.</summary>
    internal const int SchemaVersion = 1;
    /// <summary>A sighting repeated sooner than this is not written again.</summary>
    internal static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(60);

    /// <summary>One terminal can hold one agent after another, so the agent is part of it.</summary>
    private readonly record struct Key(string ProcessId, string Project, string Branch, string Agent);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _max;
    private readonly Dictionary<Key, WorkSighting> _seen = [];
    /// <summary>What the file does not have yet; one that is not in <see cref="_seen"/> is to be removed from it.</summary>
    private readonly HashSet<Key> _unsaved = [];
    private readonly int _maxMerges;
    /// <summary>When each branch of a project was last merged, epoch ms.</summary>
    private readonly Dictionary<(string Project, string Branch), long> _merges = [];
    private readonly HashSet<(string Project, string Branch)> _unsavedMerges = [];
    /// <summary>The latest merge that had to go. One that is no later would only push out another.</summary>
    private long _mergesAfter = long.MinValue;
    private Task _saving = Task.CompletedTask;
    private readonly bool _persistent;

    /// <param name="path">The database; null keeps the record in memory (tests).</param>
    public WorkSightings(string? path, TimeProvider? time = null, int max = MaxSightings, int maxMerges = MaxMerges)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _max = Math.Max(1, max);
        _maxMerges = Math.Max(1, maxMerges);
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
                    throw new InvalidOperationException($"work.db is schema {version}; this daemon reads {SchemaVersion}");
            }
            Exec(db, "CREATE TABLE IF NOT EXISTS sightings(process_id TEXT NOT NULL, project TEXT NOT NULL, branch TEXT NOT NULL, " +
                "agent TEXT NOT NULL, entry_json TEXT NOT NULL, PRIMARY KEY(process_id, project, branch, agent))");
            Exec(db, "CREATE TABLE IF NOT EXISTS merges(project TEXT NOT NULL, branch TEXT NOT NULL, merged_at INTEGER NOT NULL, PRIMARY KEY(project, branch))");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            foreach (var row in Read(db)) TakeIn(row);
            foreach (var (key, at) in ReadMerges(db)) TakeInMerge(key, at);
            _persistent = true;
            lock (_lock)
            {
                Trim(null);
                TrimMerges();
                SaveSoon();
            }
        }
        catch (Exception ex)
        {
            _seen.Clear();
            _merges.Clear();
            ServerLog.Log($"work sightings: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping them in memory for this daemon's life, the file is left as it is");
        }
    }

    public bool IsPersistent => _persistent;

    /// <summary>Done when everything recorded so far has been written, or failed to be.</summary>
    internal Task Saved { get { lock (_lock) return _saving; } }

    /// <summary>
    /// Records that <paramref name="terminal"/> stands on <paramref name="branch"/> now. No branch or no agent is no
    /// sighting. Never waits for the disk: an agent's own hook waits for this.
    /// </summary>
    public void Record(LiveTerminal terminal, string project, string? branch)
    {
        if (terminal.Agent is not { Length: > 0 } agent || string.IsNullOrEmpty(branch)) return;
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var old = _seen.GetValueOrDefault(new Key(terminal.ProcessId, project, branch, agent));
            if (old is not null && old.Name == terminal.Name && now - old.LastSeen < TouchInterval) return;
            // The clock may be set back; the last sighting never moves back with it.
            var seen = new WorkSighting(terminal.ProcessId, project, branch, agent, terminal.Name, old?.FirstSeen ?? now,
                old is not null && old.LastSeen > now ? old.LastSeen : now);
            _seen[KeyOf(seen)] = seen;
            _unsaved.Add(KeyOf(seen));
            Trim(KeyOf(seen));
            SaveSoon();
        }
    }

    /// <summary>
    /// Takes in what another daemon wrote to the file since this one read it: the one this daemon replaced in a live
    /// upgrade went on recording for a moment.
    /// </summary>
    public void Reload()
    {
        if (!_persistent) return;
        try
        {
            using var db = Open();
            var rows = Read(db);
            var merges = ReadMerges(db);
            lock (_lock)
            {
                foreach (var row in rows) TakeIn(row);
                foreach (var (key, at) in merges)
                    if (!TakeInMerge(key, at) && _merges[key] > at) _unsavedMerges.Add(key);
                Trim(null);
                TrimMerges();
                SaveSoon();
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"work sightings: not read again ({ex.GetType().Name}); going on with those read at the start");
        }
    }

    /// <summary>A project's sightings, the last seen first.</summary>
    public IReadOnlyList<WorkSighting> Of(string project)
    {
        lock (_lock) return _seen.Values.Where(s => s.Project == project).OrderByDescending(s => s.LastSeen).ThenBy(s => s.ProcessId, StringComparer.Ordinal).ToList();
    }

    /// <summary>When each branch of a project was last merged: what was just read of it, and what earlier reads found.</summary>
    public IReadOnlyDictionary<string, long> Merges(string project, IReadOnlyDictionary<string, long> read)
    {
        lock (_lock)
        {
            foreach (var (branch, at) in read)
                if (at > _mergesAfter && TakeInMerge((project, branch), at)) _unsavedMerges.Add((project, branch));
            TrimMerges();
            SaveSoon();
            var merges = new Dictionary<string, long>(read, StringComparer.Ordinal);
            foreach (var ((of, branch), at) in _merges)
                if (of == project) merges[branch] = at;
            return merges;
        }
    }

    /// <summary>A project has another key now: what was seen on its branches, and when they were merged, go along.</summary>
    public void MoveProject(string from, string to)
    {
        lock (_lock)
        {
            foreach (var (key, seen) in _seen.Where(s => s.Key.Project == from).ToList())
            {
                _seen.Remove(key);
                TakeIn(seen with { Project = to });
                _unsaved.UnionWith([key, key with { Project = to }]);
            }
            foreach (var (key, at) in _merges.Where(m => m.Key.Project == from).ToList())
            {
                _merges.Remove(key);
                TakeInMerge((to, key.Branch), at);
                _unsavedMerges.UnionWith([key, (to, key.Branch)]);
            }
            SaveSoon();
        }
    }

    /// <summary>Under the lock. Whether this is later than what was known.</summary>
    private bool TakeInMerge((string, string) key, long at)
    {
        if (_merges.TryGetValue(key, out var have) && have >= at) return false;
        _merges[key] = at;
        return true;
    }

    /// <summary>Under the lock.</summary>
    private void TrimMerges()
    {
        if (_merges.Count <= _maxMerges) return;
        var dropped = _merges.OrderBy(m => m.Value).Take(_merges.Count - _maxMerges).ToList();
        foreach (var (key, _) in dropped)
        {
            _merges.Remove(key);
            _unsavedMerges.Add(key);
        }
        _mergesAfter = Math.Max(_mergesAfter, dropped[^1].Value);
        ServerLog.Log($"work sightings: over {_maxMerges} merged branches; removed {dropped.Count}");
    }

    private static Key KeyOf(WorkSighting s) => new(s.ProcessId, s.Project, s.Branch, s.Agent);

    /// <summary>Under the lock. Of two accounts of one sighting, the earliest start and the latest end hold.</summary>
    private void TakeIn(WorkSighting row)
    {
        var key = KeyOf(row);
        if (!_seen.TryGetValue(key, out var have))
        {
            _seen[key] = row;
            return;
        }
        var merged = (have.LastSeen >= row.LastSeen ? have : row) with { FirstSeen = have.FirstSeen < row.FirstSeen ? have.FirstSeen : row.FirstSeen };
        _seen[key] = merged;
        if (merged != row) _unsaved.Add(key);
    }

    /// <summary>Under the lock.</summary>
    private void Trim(Key? keep)
    {
        if (_seen.Count <= _max) return;
        var dropped = _seen.Values.Where(s => KeyOf(s) != keep).OrderBy(s => s.LastSeen).Take(_seen.Count - _max).ToList();
        foreach (var s in dropped)
        {
            _seen.Remove(KeyOf(s));
            _unsaved.Add(KeyOf(s));
        }
        ServerLog.Log($"work sightings: over {_max}; removed {dropped.Count}, last seen {dropped[^1].LastSeen:o}");
    }

    /// <summary>Under the lock. The saves run one after another, each taking all there is, so the file never gets an older state last.</summary>
    private void SaveSoon()
    {
        if (_persistent && _unsaved.Count + _unsavedMerges.Count > 0)
            _saving = _saving.ContinueWith(_ => Save(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Save()
    {
        List<(Key Key, WorkSighting? Seen)> changes;
        List<((string Project, string Branch) Key, long? At)> merges;
        lock (_lock)
        {
            changes = _unsaved.Select(k => (k, _seen.GetValueOrDefault(k))).ToList();
            _unsaved.Clear();
            merges = _unsavedMerges.Select(k => (k, _merges.TryGetValue(k, out var at) ? at : (long?)null)).ToList();
            _unsavedMerges.Clear();
        }
        if (changes.Count + merges.Count == 0) return;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            foreach (var (key, seen) in changes)
                if (seen is null) Write(db, tx, "DELETE FROM sightings WHERE process_id = $p AND project = $k AND branch = $b AND agent = $a", key, null);
                else Write(db, tx, "INSERT INTO sightings(process_id, project, branch, agent, entry_json) VALUES ($p, $k, $b, $a, $j) " +
                    "ON CONFLICT(process_id, project, branch, agent) DO UPDATE SET entry_json = excluded.entry_json", key, JsonSerializer.Serialize(seen));
            foreach (var (key, at) in merges) WriteMerge(db, tx, key, at);
            tx.Commit();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"work sightings: {changes.Count + merges.Count} not saved ({ex.GetType().Name}); kept in memory and tried again with the next one");
            // A removal is not kept: the next start trims what is over the limit again.
            lock (_lock)
            {
                _unsaved.UnionWith(changes.Where(c => c.Seen is not null).Select(c => c.Key));
                _unsavedMerges.UnionWith(merges.Where(m => m.At is not null).Select(m => m.Key));
            }
        }
    }

    private static List<WorkSighting> Read(SqliteConnection db)
    {
        using var read = db.CreateCommand();
        read.CommandText = "SELECT entry_json FROM sightings";
        using var r = read.ExecuteReader();
        List<WorkSighting> rows = [];
        while (r.Read())
        {
            WorkSighting? s;
            try { s = JsonSerializer.Deserialize<WorkSighting>(r.GetString(0)); }
            catch (JsonException) { s = null; }
            if (s is { ProcessId: not null, Project: not null, Branch: not null, Agent: not null, Name: not null }) rows.Add(s);
        }
        return rows;
    }

    private static List<((string Project, string Branch) Key, long At)> ReadMerges(SqliteConnection db)
    {
        using var read = db.CreateCommand();
        read.CommandText = "SELECT project, branch, merged_at FROM merges";
        using var r = read.ExecuteReader();
        List<((string, string), long)> rows = [];
        while (r.Read()) rows.Add(((r.GetString(0), r.GetString(1)), r.GetInt64(2)));
        return rows;
    }

    /// <param name="at">Null removes it.</param>
    private static void WriteMerge(SqliteConnection db, SqliteTransaction tx, (string Project, string Branch) key, long? at)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = at is null ? "DELETE FROM merges WHERE project = $k AND branch = $b"
            : "INSERT INTO merges(project, branch, merged_at) VALUES ($k, $b, $m) ON CONFLICT(project, branch) DO UPDATE SET merged_at = excluded.merged_at";
        cmd.Parameters.AddWithValue("$k", key.Project);
        cmd.Parameters.AddWithValue("$b", key.Branch);
        if (at is { } ms) cmd.Parameters.AddWithValue("$m", ms);
        cmd.ExecuteNonQuery();
    }

    private static void Write(SqliteConnection db, SqliteTransaction tx, string sql, Key s, string? json)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p", s.ProcessId);
        cmd.Parameters.AddWithValue("$k", s.Project);
        cmd.Parameters.AddWithValue("$b", s.Branch);
        cmd.Parameters.AddWithValue("$a", s.Agent);
        if (json is not null) cmd.Parameters.AddWithValue("$j", json);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            Exec(db, "PRAGMA busy_timeout = 5000");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
