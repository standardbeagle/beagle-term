using System.Text.Json;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>An agent was at work in a project with this branch checked out where it stood.</summary>
/// <param name="ProcessId">Its terminal, which may have ended since.</param>
internal sealed record WorkSighting(string ProcessId, string Project, string Branch, string Agent, string Name, DateTime FirstSeen, DateTime LastSeen);

/// <summary>
/// Which agent worked on which branch, kept after its terminal has ended: the link from a pull request back to who made
/// it. Written when an agent takes a prompt, when its turn ends and when <c>project.work</c> places it, always from the
/// branch read at that moment. A plain shell is not recorded.
/// <para>
/// Kept in <c>work.db</c> beside <c>projects.db</c> and handled as it is: loaded whole at start, one unpooled connection
/// per write; a database that cannot be opened stays as it is on disk and the record lives in memory. The least recently
/// seen go first over <see cref="MaxSightings"/>, and the log says so.
/// </para>
/// </summary>
internal sealed class WorkSightings
{
    internal const int MaxSightings = 5000;
    internal const int SchemaVersion = 1;
    /// <summary>A sighting repeated sooner than this is not written again.</summary>
    internal static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _max;
    private readonly Dictionary<(string ProcessId, string Project, string Branch), WorkSighting> _seen = [];
    private readonly bool _persistent;

    /// <param name="path">The database; null keeps the record in memory (tests).</param>
    public WorkSightings(string? path, TimeProvider? time = null, int max = MaxSightings)
    {
        _path = path;
        _time = time ?? TimeProvider.System;
        _max = Math.Max(1, max);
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
                "entry_json TEXT NOT NULL, PRIMARY KEY(process_id, project, branch))");
            Exec(db, $"PRAGMA user_version = {SchemaVersion}");
            using var read = db.CreateCommand();
            read.CommandText = "SELECT entry_json FROM sightings";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                WorkSighting? s;
                try { s = JsonSerializer.Deserialize<WorkSighting>(r.GetString(0)); }
                catch (JsonException) { s = null; }
                if (s is { ProcessId: not null, Project: not null, Branch: not null, Agent: not null, Name: not null }) _seen[KeyOf(s)] = s;
            }
            _persistent = true;
        }
        catch (Exception ex)
        {
            _seen.Clear();
            ServerLog.Log($"work sightings: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                "keeping them in memory for this daemon's life, the file is left as it is");
        }
    }

    public bool IsPersistent => _persistent;

    /// <summary>Records that <paramref name="terminal"/> stands on <paramref name="branch"/> now. No branch or no agent is no sighting.</summary>
    public void Record(LiveTerminal terminal, string project, string? branch)
    {
        if (terminal.Agent is not { Length: > 0 } agent || string.IsNullOrEmpty(branch)) return;
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            var old = _seen.GetValueOrDefault((terminal.ProcessId, project, branch));
            if (old is not null && old.Agent == agent && old.Name == terminal.Name && now - old.LastSeen < TouchInterval) return;
            // The clock may be set back; the last sighting never moves back with it.
            var seen = new WorkSighting(terminal.ProcessId, project, branch, agent, terminal.Name, old?.FirstSeen ?? now,
                old is not null && old.LastSeen > now ? old.LastSeen : now);
            _seen[KeyOf(seen)] = seen;
            List<WorkSighting> dropped = [];
            while (_seen.Count > _max)
            {
                var oldest = _seen.Values.Where(s => KeyOf(s) != KeyOf(seen)).MinBy(s => s.LastSeen)!;
                _seen.Remove(KeyOf(oldest));
                dropped.Add(oldest);
            }
            if (dropped.Count > 0)
                ServerLog.Log($"work sightings: over {_max}; removed {dropped.Count}, last seen {dropped[^1].LastSeen:o}");
            Persist(seen, dropped);
        }
    }

    /// <summary>A project's sightings, the last seen first.</summary>
    public IReadOnlyList<WorkSighting> Of(string project)
    {
        lock (_lock) return _seen.Values.Where(s => s.Project == project).OrderByDescending(s => s.LastSeen).ThenBy(s => s.ProcessId, StringComparer.Ordinal).ToList();
    }

    private static (string, string, string) KeyOf(WorkSighting s) => (s.ProcessId, s.Project, s.Branch);

    private void Persist(WorkSighting seen, List<WorkSighting> dropped)
    {
        if (!_persistent) return;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            Write(db, tx, "INSERT INTO sightings(process_id, project, branch, entry_json) VALUES ($p, $k, $b, $j) " +
                "ON CONFLICT(process_id, project, branch) DO UPDATE SET entry_json = excluded.entry_json", seen, JsonSerializer.Serialize(seen));
            foreach (var s in dropped) Write(db, tx, "DELETE FROM sightings WHERE process_id = $p AND project = $k AND branch = $b", s, null);
            tx.Commit();
        }
        catch (Exception ex)
        {
            ServerLog.Log($"work sightings: one not saved ({ex.GetType().Name}); kept in memory");
        }
    }

    private static void Write(SqliteConnection db, SqliteTransaction tx, string sql, WorkSighting s, string? json)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p", s.ProcessId);
        cmd.Parameters.AddWithValue("$k", s.Project);
        cmd.Parameters.AddWithValue("$b", s.Branch);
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
