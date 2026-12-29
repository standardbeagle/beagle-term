using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Surfaces;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// What the user answered, pressed or dismissed and the asking terminal has not acknowledged yet, on disk: the table
/// <c>unheard_answers</c> in <c>posts.db</c>. A row is written before the waiter is woken (with the answered post, in
/// one transaction: <see cref="PostStore.SaveAnswer"/>) and deleted when the waiter has it, so a lost reply, a crash
/// or a live upgrade in between costs nothing: the next <c>surface.waitEvent</c> reads it again
/// (<see cref="SurfaceStore"/>).
///
/// <para>
/// The table is additive and the schema version is not raised, so an older daemon opens the file and ignores it.
/// Rows are addressed by process id. A row whose process has ended stays (the process that resumes its agent is given it:
/// <see cref="Follow"/>) until the table is full; then the oldest such rows go, each logged. A row a
/// live terminal has not heard is never removed for room: the new one is refused instead, logged.
/// </para>
/// <para>Every commit is synced to disk (<c>synchronous = FULL</c>): the user is told "answered" on the strength of it.</para>
/// </summary>
internal sealed class UnheardAnswers
{
    internal const int MaxRows = 2000;
    internal const long MaxBytes = 16L * 1024 * 1024;

    internal enum AddResult { Added, Full, Failed, Changed }

    private readonly Func<SqliteConnection>? _open;
    private readonly int _maxRows;
    private readonly long _maxBytes;

    /// <param name="open">Opens <c>posts.db</c>; null when there is no file, and nothing is kept here.</param>
    internal UnheardAnswers(Func<SqliteConnection>? open, int maxRows = MaxRows, long maxBytes = MaxBytes)
    {
        _open = open;
        _maxRows = maxRows;
        _maxBytes = maxBytes;
    }

    /// <summary>Whether answers reach the disk at all. False over a store that runs in memory.</summary>
    internal bool IsDurable => _open is not null;

    /// <summary>Test seam: called before each write; throwing fails it as a full disk would.</summary>
    internal Action<string>? Fault { get; set; }

    internal static void CreateTable(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS unheard_answers(seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
              owner TEXT NOT NULL, surface TEXT NOT NULL, at TEXT NOT NULL, event_json TEXT NOT NULL, bytes INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS unheard_answers_owner ON unheard_answers(owner, seq);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Writes one act for <paramref name="owner"/>, with whatever <paramref name="also"/> writes in the same
    /// transaction. Nothing is kept unless it returns <see cref="AddResult.Added"/>.
    /// </summary>
    internal AddResult Add(string owner, SurfaceEvent e, Func<string, bool> isLive, Action<SqliteConnection, SqliteTransaction>? also = null)
    {
        if (_open is null) return AddResult.Failed;
        try
        {
            Fault?.Invoke("add");
            using var db = _open();
            Run(db, null, "PRAGMA synchronous = FULL");
            using var tx = db.BeginTransaction();
            var json = JsonSerializer.Serialize(e with { HandsOn = true }, PostStore.Json);
            var bytes = Encoding.UTF8.GetByteCount(json);
            var pruned = new List<string>();
            if (!MakeRoom(db, tx, owner, bytes, isLive, pruned))
            {
                ServerLog.Log($"unheard answers: refused {e.Type} {owner}/{e.SurfaceId}: the store is full " +
                    $"({_maxRows} answers or {_maxBytes / 1024} KB waiting for terminals that still run)");
                return AddResult.Full;
            }
            using (var cmd = db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO unheard_answers(id, owner, surface, at, event_json, bytes) VALUES($i, $o, $s, $a, $j, $b)";
                cmd.Parameters.AddWithValue("$i", e.EventId);
                cmd.Parameters.AddWithValue("$o", owner);
                cmd.Parameters.AddWithValue("$s", e.SurfaceId);
                cmd.Parameters.AddWithValue("$a", e.At.ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$j", json);
                cmd.Parameters.AddWithValue("$b", bytes);
                cmd.ExecuteNonQuery();
            }
            also?.Invoke(db, tx);
            tx.Commit();
            Recount();
            foreach (var line in pruned) ServerLog.Log(line);
            return AddResult.Added;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"unheard answers: {e.Type} {owner}/{e.SurfaceId} not saved ({ex.GetType().Name})");
            return AddResult.Failed;
        }
    }

    private bool MakeRoom(SqliteConnection db, SqliteTransaction tx, string owner, int adding, Func<string, bool> isLive, List<string> pruned)
    {
        long rows, bytes;
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(bytes), 0) FROM unheard_answers";
            using var r = cmd.ExecuteReader();
            r.Read();
            (rows, bytes) = (r.GetInt64(0), r.GetInt64(1));
        }
        bool Fits() => rows + 1 <= _maxRows && bytes + adding <= _maxBytes;
        if (Fits()) return true;
        var held = new List<(long Seq, string Id, string Owner, string Surface, long Bytes)>();
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT seq, id, owner, surface, bytes FROM unheard_answers ORDER BY seq";
            using var r = cmd.ExecuteReader();
            while (r.Read()) held.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
        }
        foreach (var h in held)
        {
            if (Fits()) return true;
            if (h.Owner == owner || isLive(h.Owner)) continue;
            Run(db, tx, "DELETE FROM unheard_answers WHERE seq = $v", h.Seq);
            rows--;
            bytes -= h.Bytes;
            pruned.Add($"unheard answers: over the bound; removed {h.Id} for {h.Owner}/{h.Surface}, whose terminal has ended (its post keeps the answer)");
        }
        return Fits();
    }

    /// <summary>
    /// Gives what <paramref name="from"/> has not heard to <paramref name="to"/>, the process that resumed its agent, with
    /// whatever <paramref name="also"/> writes, in one synced transaction. What belongs to a surface in
    /// <paramref name="except"/> is removed instead: <paramref name="to"/> asks something else under that id now.
    /// </summary>
    internal bool Follow(string from, string to, IReadOnlyCollection<string> except, Action<SqliteConnection, SqliteTransaction>? also)
    {
        if (_open is null) return true;
        try
        {
            Fault?.Invoke("follow");
            using var db = _open();
            Run(db, null, "PRAGMA synchronous = FULL");
            using var tx = db.BeginTransaction();
            foreach (var surface in except) Run(db, tx, "DELETE FROM unheard_answers WHERE owner = $o AND surface = $v", surface, from);
            Run(db, tx, "UPDATE unheard_answers SET owner = $o WHERE owner = $v", from, to);
            also?.Invoke(db, tx);
            tx.Commit();
            Recount();
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"unheard answers: {from}'s could not be given to {to} ({ex.GetType().Name}); tried again later");
            return false;
        }
    }

    /// <summary>Every process with an act it has not heard; null when that cannot be read now.</summary>
    internal IReadOnlyList<string>? Owners()
    {
        if (_open is null) return [];
        try
        {
            using var db = _open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT owner FROM unheard_answers";
            var list = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"unheard answers: the owners could not be read ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>The acts <paramref name="owner"/> has not acknowledged, oldest first; null when they cannot be read now.</summary>
    internal IReadOnlyList<SurfaceEvent>? Read(string owner)
    {
        if (_open is null) return null;
        try
        {
            using var db = _open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT event_json FROM unheard_answers WHERE owner = $o ORDER BY seq";
            cmd.Parameters.AddWithValue("$o", owner);
            var list = new List<SurfaceEvent>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    if (JsonSerializer.Deserialize<SurfaceEvent>(r.GetString(0), PostStore.Json) is { EventId.Length: > 0 } e)
                        list.Add(e with { Saved = true });
                }
                catch (JsonException ex) { ServerLog.Log($"unheard answers: skipped an unreadable row ({ex.GetType().Name})"); }
            }
            return list;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"unheard answers: {owner} could not be read ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>Removes acts <paramref name="owner"/> has heard. False when the file could not be written.</summary>
    internal bool Remove(string owner, IReadOnlyCollection<string> ids) => Delete(owner, (db, tx) =>
    {
        foreach (var id in ids) Run(db, tx, "DELETE FROM unheard_answers WHERE owner = $o AND id = $v", id, owner);
    });

    /// <summary>Removes every act queued for one surface id of <paramref name="owner"/>.</summary>
    internal bool RemoveSurface(string owner, string surfaceId) => Delete(owner, (db, tx) =>
        Run(db, tx, "DELETE FROM unheard_answers WHERE owner = $o AND surface = $v", surfaceId, owner));

    /// <summary>Removes everything kept for <paramref name="owner"/>.</summary>
    internal bool RemoveOwner(string owner) => Delete(owner, (db, tx) =>
        Run(db, tx, "DELETE FROM unheard_answers WHERE owner = $v", owner));

    /// <summary>
    /// Removes acts that went on to a backlog item instead (<see cref="AnswerHandoff"/>), with whatever <paramref name="also"/> writes,
    /// in one synced transaction.
    /// </summary>
    internal bool HandOn(string owner, IReadOnlyCollection<string> ids, Action<SqliteConnection, SqliteTransaction> also) => Delete(owner, (db, tx) =>
    {
        foreach (var id in ids) Run(db, tx, "DELETE FROM unheard_answers WHERE owner = $o AND id = $v", id, owner);
        also(db, tx);
    }, "hand");

    /// <summary>Whether an act still waits for somebody, whoever that is by now. True when it cannot be told.</summary>
    internal bool Holds(string eventId)
    {
        if (_open is null) return true;
        try
        {
            using var db = _open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM unheard_answers WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", eventId);
            return cmd.ExecuteScalar() is not null;
        }
        catch (SqliteException ex)
        {
            ServerLog.Log($"unheard answers: {eventId} could not be looked up ({ex.GetType().Name})");
            return true;
        }
    }

    // ---- what waits, for whoever shows it ------------------------------------------------------------

    private readonly Lock _counting = new();
    private volatile IReadOnlyDictionary<(string Owner, string Surface), DateTime> _waiting = new Dictionary<(string, string), DateTime>();

    /// <summary>When the oldest answer or press was given that nobody has taken from a thread yet; null: none waits there.</summary>
    internal DateTime? OldestWaiting(string owner, string surface) => _waiting.TryGetValue((owner, surface), out var at) ? at : null;

    /// <summary>What waited in these threads (owner, surface) was taken. Said on another thread, under no lock.</summary>
    internal Action<IReadOnlyList<(string Owner, string Surface)>>? Taken { get; set; }

    /// <summary>
    /// Reads anew what waits, after every write and at the start: asked for each post that is shown, so it is not read from the
    /// file then. Whole, so it cannot drift from the file.
    /// </summary>
    internal void Recount()
    {
        if (_open is null) return;
        List<(string, string)> taken;
        lock (_counting)
        {
            try
            {
                var now = new Dictionary<(string, string), DateTime>();
                using var db = _open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT owner, surface, MIN(at) FROM unheard_answers WHERE json_extract(event_json, '$.type') = 'action' GROUP BY owner, surface";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    now[(r.GetString(0), r.GetString(1))] = DateTime.Parse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                taken = [.. _waiting.Keys.Where(k => !now.ContainsKey(k))];
                _waiting = now;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"unheard answers: what waits could not be read ({ex.GetType().Name}); shown as before");
                return;
            }
        }
        if (taken.Count > 0 && Taken is { } tell) _ = Task.Run(() => tell(taken));
    }

    private bool Delete(string owner, Action<SqliteConnection, SqliteTransaction> delete, string fault = "remove")
    {
        if (_open is null) return true;
        try
        {
            Fault?.Invoke(fault);
            using var db = _open();
            if (fault != "remove") Run(db, null, "PRAGMA synchronous = FULL");
            using var tx = db.BeginTransaction();
            delete(db, tx);
            tx.Commit();
            Recount();
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"unheard answers: removal for {owner} not saved ({ex.GetType().Name}); tried again later");
            return false;
        }
    }

    private static void Run(SqliteConnection db, SqliteTransaction? tx, string sql, object? value = null, string? owner = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        if (value is not null) cmd.Parameters.AddWithValue("$v", value);
        if (owner is not null) cmd.Parameters.AddWithValue("$o", owner);
        cmd.ExecuteNonQuery();
    }
}
