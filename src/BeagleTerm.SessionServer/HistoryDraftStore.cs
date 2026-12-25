using System.Globalization;
using System.Text.Json;
using BeagleTerm.PowerShell.Git;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The user's unfinished history edits on this host, one draft per worktree and branch (<c>history-drafts.db</c> in
/// the daemon's data directory), so they outlive the window, a lost connection and a restart. A draft changes nothing
/// in a repository.
/// <para>
/// An edit names the version it was made on and is refused when the draft has moved since, so two windows cannot
/// overwrite each other. A write that fails is thrown to the caller, because the edit is then not saved. A database
/// that cannot be opened is left as it is, and drafts live in memory until the daemon ends.
/// </para>
/// </summary>
internal sealed class HistoryDraftStore : IDisposable
{
    internal const int MaxDrafts = 500;
    internal const int MaxVersions = 100;
    private const int SchemaVersion = 1;

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly TimeProvider _time;
    private readonly int _maxDrafts;
    /// <summary>Holds an in-memory database open; null when there is a file.</summary>
    private readonly SqliteConnection? _memory;

    /// <param name="path">The database; null keeps drafts in memory.</param>
    public HistoryDraftStore(string? path, TimeProvider? time = null, int maxDrafts = MaxDrafts)
    {
        _time = time ?? TimeProvider.System;
        _maxDrafts = maxDrafts;
        if (path is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var db = OpenFile(path);
                Exec(db, "PRAGMA journal_mode = WAL");
                Prepare(db);
                _path = path;
                return;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"history drafts: {path} could not be opened ({ex.GetType().Name}: {ex.Message}); " +
                    "keeping drafts in memory for this daemon's life, the file is left as it is");
            }
        }
        _memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        _memory.Open();
        Prepare(_memory);
    }

    public bool IsPersistent => _path is not null;

    public HistoryDraft Get(string root, string? branch)
    {
        lock (_lock) return Use(db => Read(db, null, root, branch));
    }

    /// <summary>
    /// Adds <paramref name="edit"/> after the version on screen; versions that were undone go. Not accepted when the
    /// draft is no longer at <paramref name="version"/>; the answer is then the draft as it is.
    /// </summary>
    public (bool Accepted, HistoryDraft Draft) Edit(string root, string? branch, long version, HistoryVersion edit) =>
        Change(root, branch, version, draft =>
        {
            HistoryVersion[] versions = [.. draft.Versions.Take(draft.At), edit];
            if (versions.Length > MaxVersions) versions = versions[^MaxVersions..];
            return draft with { At = versions.Length, Versions = versions };
        });

    /// <summary>Goes back or forward to a version; 0 is the branch as it is.</summary>
    public (bool Accepted, HistoryDraft Draft) GoTo(string root, string? branch, long version, int at) =>
        Change(root, branch, version, draft => at < 0 || at > draft.Versions.Count ? null : draft with { At = at });

    /// <summary>The draft is done with. One that was edited since <paramref name="version"/> stays.</summary>
    public void Forget(string root, string? branch, long version)
    {
        lock (_lock)
        {
            Use(db =>
            {
                using var forget = Command(db, null, "DELETE FROM drafts WHERE root = $r AND branch = $b AND version = $v", root, branch);
                forget.Parameters.AddWithValue("$v", version);
                return forget.ExecuteNonQuery();
            });
        }
    }

    private (bool, HistoryDraft) Change(string root, string? branch, long version, Func<HistoryDraft, HistoryDraft?> change)
    {
        lock (_lock)
        {
            return Use(db =>
            {
                using var tx = db.BeginTransaction();
                var draft = Read(db, tx, root, branch);
                if (draft.Version != version || change(draft) is not { } next) return (false, draft);
                // From the clock, so a draft that was forgotten and made again never repeats a version.
                next = next with { Version = Math.Max(draft.Version + 1, _time.GetUtcNow().ToUnixTimeMilliseconds()) };
                using (var write = Command(db, tx,
                    "INSERT INTO drafts(root, branch, version, at, versions) VALUES ($r, $b, $v, $a, $j) ON CONFLICT(root, branch) " +
                    "DO UPDATE SET version = excluded.version, at = excluded.at, versions = excluded.versions", root, branch))
                {
                    write.Parameters.AddWithValue("$v", next.Version);
                    write.Parameters.AddWithValue("$a", next.At);
                    write.Parameters.AddWithValue("$j", JsonSerializer.Serialize(next.Versions));
                    write.ExecuteNonQuery();
                }
                Trim(db, tx);
                tx.Commit();
                return (true, next);
            });
        }
    }

    private void Trim(SqliteConnection db, SqliteTransaction tx)
    {
        // The version is the time of the last edit, so the lowest is the draft left alone the longest.
        using var trim = db.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = "DELETE FROM drafts WHERE rowid IN (SELECT rowid FROM drafts ORDER BY version DESC LIMIT -1 OFFSET $n) RETURNING root, branch";
        trim.Parameters.AddWithValue("$n", _maxDrafts);
        using var gone = trim.ExecuteReader();
        while (gone.Read())
            ServerLog.Log($"history drafts: over {_maxDrafts}; forgot the oldest, {gone.GetString(1)} in {gone.GetString(0)}");
    }

    private static HistoryDraft Read(SqliteConnection db, SqliteTransaction? tx, string root, string? branch)
    {
        using var read = Command(db, tx, "SELECT version, at, versions FROM drafts WHERE root = $r AND branch = $b", root, branch);
        using var row = read.ExecuteReader();
        return row.Read()
            ? new HistoryDraft(row.GetInt64(0), row.GetInt32(1), JsonSerializer.Deserialize<HistoryVersion[]>(row.GetString(2))!)
            : HistoryDraft.None;
    }

    /// <summary>A detached HEAD has no name, and git allows no empty one, so it is kept under that.</summary>
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, string root, string? branch)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$r", root);
        command.Parameters.AddWithValue("$b", branch ?? "");
        return command;
    }

    private T Use<T>(Func<SqliteConnection, T> work)
    {
        if (_memory is not null) return work(_memory);
        using var db = OpenFile(_path!);
        return work(db);
    }

    private static SqliteConnection OpenFile(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            Exec(db, "PRAGMA busy_timeout = 5000");
            // The first statement that reads the file, so it is the one that fails when that is no database.
            Exec(db, "PRAGMA synchronous = NORMAL");
            return db;
        }
        catch
        {
            // Nobody else has it yet: left open, it would keep the file in use on Windows.
            db.Dispose();
            throw;
        }
    }

    private static void Prepare(SqliteConnection db)
    {
        using (var v = db.CreateCommand())
        {
            v.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(v.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > SchemaVersion)
                throw new InvalidOperationException($"history-drafts.db is schema {version}; this daemon reads {SchemaVersion}");
        }
        Exec(db, "CREATE TABLE IF NOT EXISTS drafts(root TEXT NOT NULL, branch TEXT NOT NULL, version INTEGER NOT NULL, " +
            "at INTEGER NOT NULL, versions TEXT NOT NULL, PRIMARY KEY(root, branch))");
        Exec(db, $"PRAGMA user_version = {SchemaVersion}");
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _memory?.Dispose();
}
