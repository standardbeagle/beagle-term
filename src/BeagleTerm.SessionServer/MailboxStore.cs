using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The mailboxes' file: the <c>inbox</c> table in this daemon's <c>posts.db</c>. <see cref="ProcessMailboxes"/> is the
/// view over it and the only caller (under its lock); a message is in a mailbox only once its row is committed.
///
/// <para>
/// The table is additive: created with <c>IF NOT EXISTS</c>, and <c>user_version</c> is not raised, because
/// <see cref="Posts.PostStore"/> in an older daemon treats a higher one as unreadable. An older daemon ignores the
/// table; its rows are still there when a newer one returns. Commits are <c>synchronous = FULL</c>: the sender is told
/// "queued" on the strength of one, so a power cut must not take it back.
/// </para>
/// <para>
/// What a row holds. The recipient is its <b>process id</b>, and so is a sender on this host: a pane number starts again
/// from 1 in the next daemon, where <c>%3</c> is somebody else. No connection ids, no process tokens, and the text is
/// passed through the output redactor (<see cref="Secrets.SecretText"/>), so a leased secret or a live token someone put
/// in a message is delivered as written from memory but never saved. A row that is read or dropped loses its text at
/// once and stays, without it, as the receipt and the duplicate check (<see cref="SettledKept"/> of them).
/// </para>
/// <para>
/// A message another host sent (<see cref="Taken"/>) is written together with its id and the answer given for it
/// (<c>inbox_outcomes</c>), so a courier that hands it over again is given that answer. Its row's <c>origin_host</c> stays
/// empty: an older daemon reads only those rows, and after a rollback the mail must still be there to read.
/// </para>
/// </summary>
internal sealed class MailboxStore
{
    /// <summary>Settled rows kept, for <c>msg.status</c>, <c>replyTo</c> and the duplicate check.</summary>
    internal const int SettledKept = ProcessMailboxes.RecentIndexSize;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal sealed record Row(long Seq, ProcessMailboxes.Message Message, string State, DateTime At, string? Via, bool Pinged);

    internal enum SaveResult { Saved, Duplicate, Failed }

    private readonly string _path;
    internal string DbPath => _path;
    private readonly DiskSpaceGuard? _disk;
    private bool _ready;
    private int _settledSinceTrim;
    private string? _loadFailure;
    /// <summary>Settled in memory, but the write failed: tried again with the next write, so they do not come back after a restart.</summary>
    private readonly List<Settlement> _owed = [];

    /// <summary>A message's id on the host that sent it, and the answer its courier is given (<see cref="DeliveryStore"/>).</summary>
    internal sealed record Taken(string OriginHost, string Id, long Seq, string OutcomeJson);

    private sealed record Settlement(string Id, string Process, string State, string? Via, DateTime At);

    public MailboxStore(string path, DiskSpaceGuard? disk = null)
    {
        _path = path;
        _disk = disk;
    }

    /// <summary>The recipient a row is keyed by.</summary>
    internal static string KeyOf(ProcessMailboxes.Message m) => m.ToProcessId ?? m.To;

    /// <summary>Whether the disk is above its free-space floor; below it nothing new is taken.</summary>
    internal bool HasRoom()
    {
        if (_disk is null || _disk.HasRoom(out var transition)) return true;
        if (transition is not null) ServerLog.Log($"Mailboxes: {transition}");
        return false;
    }

    /// <summary>Saves a message, committed and synced. <c>Failed</c> is logged with its reason and leaves nothing behind.</summary>
    /// <param name="taken">Where it came from, when another host sent it: recorded in the same commit.</param>
    public (SaveResult Result, long Seq) Save(ProcessMailboxes.Message m, Taken? taken = null)
    {
        if (!HasRoom())
        {
            ServerLog.Log($"Mailboxes: {m.Id} to {KeyOf(m)} refused: the disk is below its free-space floor, so it cannot be saved");
            return (SaveResult.Failed, 0);
        }
        try
        {
            using var db = Open();
            PayOwed(db);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inbox(id, to_process, envelope_json, body, received_at, state)
                VALUES ($i, $p, $e, $b, $t, $s) ON CONFLICT(origin_host, id, to_process) DO NOTHING RETURNING seq
                """;
            cmd.Parameters.AddWithValue("$i", m.Id);
            cmd.Parameters.AddWithValue("$p", KeyOf(m));
            cmd.Parameters.AddWithValue("$e", JsonSerializer.Serialize(Envelope(m), Json));
            cmd.Parameters.AddWithValue("$b", Secrets.SecretText.Redact(m.Text));
            cmd.Parameters.AddWithValue("$t", m.SentAt.ToString("O"));
            cmd.Parameters.AddWithValue("$s", ProcessMailboxes.Queued);
            long? seq = null;
            using (var r = cmd.ExecuteReader())
                while (r.Read()) seq = r.GetInt64(0);
            if (taken is not null) SaveTaken(db, tx, taken, m.SentAt);
            tx.Commit();
            return seq is { } s ? (SaveResult.Saved, s) : (SaveResult.Duplicate, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            ServerLog.Log($"Mailboxes: {m.Id} to {KeyOf(m)} refused: it could not be saved ({ex.GetType().Name}: {ex.Message})");
            return (SaveResult.Failed, 0);
        }
    }

    /// <summary>Records that a message from another host was taken (or refused), and the answer given. The first answer stays.</summary>
    internal static void SaveTaken(SqliteConnection db, SqliteTransaction? tx, Taken taken, DateTime at)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO inbox_outcomes(origin_host, id, seq, received_at, outcome_json) VALUES ($o, $i, $n, $t, $j)
            ON CONFLICT(origin_host, id) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$o", taken.OriginHost);
        cmd.Parameters.AddWithValue("$i", taken.Id);
        cmd.Parameters.AddWithValue("$n", taken.Seq);
        cmd.Parameters.AddWithValue("$t", at.ToString("O"));
        cmd.Parameters.AddWithValue("$j", taken.OutcomeJson);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Records messages as read or dropped and deletes their text. A failed write is owed, never lost track of.</summary>
    public void Settle(IReadOnlyCollection<ProcessMailboxes.Message> messages, string state, string? via, DateTime at)
    {
        if (messages.Count == 0) return;
        _owed.AddRange(messages.Select(m => new Settlement(m.Id, KeyOf(m), state, via, at)));
        try
        {
            using var db = Open();
            PayOwed(db);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            ServerLog.Log($"Mailboxes: {messages.Count} message(s) {state} but not yet recorded ({ex.GetType().Name}: {ex.Message}); " +
                "tried again with the next write, and handed over again if this daemon ends first");
        }
    }

    private void PayOwed(SqliteConnection db)
    {
        if (_owed.Count == 0) return;
        using (var tx = db.BeginTransaction())
        {
            foreach (var s in _owed)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE inbox SET state = $s, via = $v, settled_at = $t, body = NULL WHERE id = $i AND to_process = $p AND origin_host = ''";
                cmd.Parameters.AddWithValue("$s", s.State);
                cmd.Parameters.AddWithValue("$v", (object?)s.Via ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$t", s.At.ToString("O"));
                cmd.Parameters.AddWithValue("$i", s.Id);
                cmd.Parameters.AddWithValue("$p", s.Process);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        _settledSinceTrim += _owed.Count;
        _owed.Clear();
        if (_settledSinceTrim >= 256) Trim(db);
    }

    private void Trim(SqliteConnection db)
    {
        Exec(db, $"""
            DELETE FROM inbox WHERE body IS NULL AND seq <=
              (SELECT seq FROM inbox WHERE body IS NULL ORDER BY seq DESC LIMIT 1 OFFSET {SettledKept})
            """);
        _settledSinceTrim = 0;
    }

    /// <summary>
    /// Gives queued messages to another process (the one that resumed their recipient's agent), in one synced transaction:
    /// the rows keep their place in the order. Returns the ids whose new recipient already had them (those rows go), or
    /// null (logged) when nothing was changed.
    /// </summary>
    public IReadOnlyCollection<string>? Readdress(IReadOnlyCollection<(ProcessMailboxes.Message Was, ProcessMailboxes.Message Now)> messages)
    {
        try
        {
            using var db = Open();
            PayOwed(db);
            using var tx = db.BeginTransaction();
            var twice = new List<string>();
            foreach (var (was, now) in messages)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE OR IGNORE inbox SET to_process = $n, envelope_json = $e, pinged = 0
                    WHERE id = $i AND to_process = $p AND origin_host = '' AND state = $s
                    """;
                cmd.Parameters.AddWithValue("$n", KeyOf(now));
                cmd.Parameters.AddWithValue("$e", JsonSerializer.Serialize(Envelope(now), Json));
                cmd.Parameters.AddWithValue("$i", was.Id);
                cmd.Parameters.AddWithValue("$p", KeyOf(was));
                cmd.Parameters.AddWithValue("$s", ProcessMailboxes.Queued);
                if (cmd.ExecuteNonQuery() > 0) continue;
                twice.Add(was.Id);
                cmd.CommandText = "DELETE FROM inbox WHERE id = $i AND to_process = $p AND origin_host = '' AND state = $s";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return twice;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            ServerLog.Log($"Mailboxes: {messages.Count} message(s) could not be given to the process that resumed their agent ({ex.GetType().Name}); tried again later");
            return null;
        }
    }

    /// <summary>These messages were announced to their idle reader: a successor does not announce them again. Best effort.</summary>
    public void MarkPinged(IReadOnlyCollection<ProcessMailboxes.Message> messages)
    {
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction();
            foreach (var m in messages)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE inbox SET pinged = 1 WHERE id = $i AND to_process = $p AND origin_host = ''";
                cmd.Parameters.AddWithValue("$i", m.Id);
                cmd.Parameters.AddWithValue("$p", KeyOf(m));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"Mailboxes: a ping was not recorded ({ex.GetType().Name}); the next daemon may ping again");
        }
    }

    /// <summary>Every row of this host, oldest first; null (logged) when the file cannot be read.</summary>
    public IReadOnlyList<Row>? Load()
    {
        try
        {
            using var db = Open();
            PayOwed(db);
            Trim(db);
            var rows = new List<Row>();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT seq, envelope_json, body, state, via, settled_at, received_at, pinged FROM inbox WHERE origin_host = '' ORDER BY seq";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var seq = r.GetInt64(0);
                try
                {
                    if (JsonSerializer.Deserialize<ProcessMailboxes.Message>(r.GetString(1), Json) is not { Id.Length: > 0, From: not null } m)
                        throw new JsonException("no message in it");
                    rows.Add(new Row(seq, m with { Text = r.IsDBNull(2) ? "" : r.GetString(2) }, r.GetString(3),
                        DateTime.Parse(r.GetString(r.IsDBNull(5) ? 6 : 5), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(7) != 0));
                }
                catch (Exception ex) when (ex is JsonException or FormatException)
                {
                    ServerLog.Log($"Mailboxes: skipped an unreadable row {seq}; it is left in the file ({ex.GetType().Name})");
                }
            }
            _loadFailure = null;
            return rows;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            // Tried again at every prune, so said once for each reason.
            if (_loadFailure != ex.Message)
                ServerLog.Log($"Mailboxes: saved mail could not be read ({ex.GetType().Name}: {ex.Message}); it is left as it is and tried again");
            _loadFailure = ex.Message;
            return null;
        }
    }

    /// <summary>The message as it is saved, without its text: process ids for addresses, no connection id.</summary>
    private static ProcessMailboxes.Message Envelope(ProcessMailboxes.Message m)
    {
        var sender = m.From with
        {
            ClientId = "",
            Name = Secrets.SecretText.RedactOrNull(m.From.Name),
            Label = Secrets.SecretText.RedactOrNull(m.From.Label),
        };
        if (sender is { Host: null, ProcessId: { Length: > 0 } pid }) sender = sender with { Address = pid, PaneId = null };
        return m with { From = sender, To = KeyOf(m), Text = "" };
    }

    /// <summary>Opens the file as the mailboxes do (synced commits, owner-only, the schema checked), for <see cref="DeliveryStore"/>.</summary>
    internal SqliteConnection Open()
    {
        if (!_ready)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // Owner-only from the moment it exists; SQLite gives -wal and -shm the mode of the file they belong to.
            if (!OperatingSystem.IsWindows())
                using (new FileStream(_path, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                })) { }
        }
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            Exec(db, "PRAGMA busy_timeout = 5000");
            Exec(db, "PRAGMA synchronous = FULL");
            if (!_ready)
            {
                using (var v = db.CreateCommand())
                {
                    v.CommandText = "PRAGMA user_version";
                    var version = Convert.ToInt32(v.ExecuteScalar());
                    if (version > Posts.PostStore.SchemaVersion)
                        throw new InvalidOperationException($"posts.db is schema {version}; this daemon reads {Posts.PostStore.SchemaVersion}");
                }
                Exec(db, "PRAGMA journal_mode = WAL");
                // origin_host is '' in every row, also for mail from another host (inbox_outcomes has where it came from).
                Exec(db, """
                    CREATE TABLE IF NOT EXISTS inbox(seq INTEGER PRIMARY KEY AUTOINCREMENT,
                      origin_host TEXT NOT NULL DEFAULT '', id TEXT NOT NULL, to_process TEXT NOT NULL,
                      envelope_json TEXT NOT NULL, body TEXT, received_at TEXT NOT NULL,
                      state TEXT NOT NULL, via TEXT, settled_at TEXT, pinged INTEGER NOT NULL DEFAULT 0,
                      UNIQUE(origin_host, id, to_process));
                    CREATE TABLE IF NOT EXISTS inbox_outcomes(n INTEGER PRIMARY KEY AUTOINCREMENT,
                      origin_host TEXT NOT NULL, id TEXT NOT NULL, seq INTEGER NOT NULL, received_at TEXT NOT NULL,
                      outcome_json TEXT NOT NULL, UNIQUE(origin_host, id));
                    """);
                Restrict();
                _ready = true;
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>A file an older daemon made with the umask's mode becomes owner-only, as the transcripts are.</summary>
    private void Restrict()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            try { if (File.Exists(file)) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (Exception ex) { ServerLog.Log($"Mailboxes: {Path.GetFileName(file)} could not be made owner-only ({ex.GetType().Name})"); }
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
