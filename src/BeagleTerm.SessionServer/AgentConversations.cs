using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Which agent conversation each process ran last, on disk: the table <c>agent_conversations</c> in <c>posts.db</c>, beside
/// the mail, the questions and the answers that follow a conversation from a closed agent to the one that resumes it
/// (<see cref="ConversationFollow"/>, the only writer).
///
/// <para>
/// A row is the daemon's own evidence: the conversation in the command it started the agent with, or one the agent reported
/// over its terminal's secret (OSC 7577); of an agent that ended with open questions and neither, that it is not known.
/// Nothing a client merely says is ever written here. A row of an ended process stays
/// only while something waits for its agent.
/// </para>
/// <para>
/// Additive like the tables beside it: <c>user_version</c> is not raised, so an older daemon opens the file and ignores it.
/// A write that fails is kept owed and tried again at the next pass; memory is what this daemon acts on meanwhile.
/// </para>
/// </summary>
internal sealed class AgentConversations(Func<SqliteConnection>? open)
{
    /// <param name="Claim">The order conversations were taken up in: of two processes running one, the lower holds it.</param>
    /// <param name="Left">Its agent ended, or went on to nothing, while the process (a shell) may still run.</param>
    /// <param name="Told">What the Inbox last said for this row, so a notice the user dismissed does not come back unchanged.</param>
    internal sealed record Row(string Process, string Conversation, long Claim, bool Left, string? Name, string? Cwd,
        DateTime SeenAt, string? Told = null)
    {
        /// <summary>Recorded as the process was being started: neither running nor ended yet. Never on disk.</summary>
        public bool Starting { get; init; }
        /// <summary>False for an ended agent whose conversation nobody told of (<see cref="ConversationFollow.KeepAsked"/>).</summary>
        public bool Known => !Conversation.StartsWith(UnknownPrefix, StringComparison.Ordinal);
        /// <summary>Read from the file: this daemon did not see its agent start, so it may not see it leave either.</summary>
        public bool FromDisk { get; init; }
    }

    /// <summary>Stands for a conversation that is not known (<see cref="Row.Known"/>).</summary>
    internal const string UnknownPrefix = "unknown:";

    private readonly object _lock = new();
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _owed = new(StringComparer.Ordinal);
    private long _claim;

    internal static void CreateTable(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS agent_conversations(process TEXT PRIMARY KEY, conversation TEXT NOT NULL,
              claim INTEGER NOT NULL, left_it INTEGER NOT NULL DEFAULT 0, name TEXT, cwd TEXT, seen_at TEXT NOT NULL, told TEXT);
            """;
        cmd.ExecuteNonQuery();
    }

    internal IReadOnlyList<Row> All() { lock (_lock) return [.. _rows.Values]; }

    internal Row? Get(string process) { lock (_lock) return _rows.GetValueOrDefault(process); }

    /// <summary>The process runs this conversation from now on, after every process that took it up before.</summary>
    /// <param name="starting">It is being started: this daemon has not got it yet.</param>
    /// <param name="fromRecord">As <see cref="Row.FromDisk"/>: read from a record of it, not seen as it started.</param>
    internal Row Take(string process, string conversation, string? name, string? cwd, DateTime now, bool starting, bool fromRecord = false)
    {
        lock (_lock)
        {
            var row = new Row(process, conversation, ++_claim, false, name, cwd, now) { Starting = starting, FromDisk = fromRecord };
            _rows[process] = row;
            _owed.Add(process);
            return row;
        }
    }

    /// <summary>It ended in a conversation nobody told of. False, and nothing changes, when one is known by now.</summary>
    internal bool TakeUnknown(string process, string? name, string? cwd, DateTime now)
    {
        lock (_lock)
        {
            if (_rows.ContainsKey(process)) return false;
            Take(process, UnknownPrefix + process, name, cwd, now, starting: false);
            return true;
        }
    }

    /// <summary>Changes a row that is there. <paramref name="save"/> false: only what is never on disk changed.</summary>
    internal void Change(string process, Func<Row, Row> change, bool save = true)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(process, out var row)) return;
            _rows[process] = change(row);
            if (save) _owed.Add(process);
        }
    }

    internal void Remove(string process)
    {
        lock (_lock) if (_rows.Remove(process)) _owed.Add(process);
    }

    /// <summary>Reads the file again: what the daemon before this one knew. What this one still owes the file stands,
    /// except that it did not know a conversation the file names.</summary>
    internal void Load()
    {
        if (open is null) return;
        try
        {
            var read = new List<Row>();
            using (var db = open())
            {
                CreateTable(db);
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT process, conversation, claim, left_it, name, cwd, seen_at, told FROM agent_conversations";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    read.Add(new Row(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3) != 0, Text(r, 4), Text(r, 5),
                        DateTime.TryParse(r.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : DateTime.UnixEpoch,
                        Text(r, 7)) { FromDisk = true });
            }
            lock (_lock)
            {
                foreach (var gone in _rows.Keys.Where(k => !_owed.Contains(k)).ToList()) _rows.Remove(gone);
                foreach (var row in read.Where(row => !_owed.Contains(row.Process) || _rows.GetValueOrDefault(row.Process) is { Known: false })) _rows[row.Process] = row;
                _claim = Math.Max(_claim, _rows.Values.Select(row => row.Claim).DefaultIfEmpty().Max());
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"agent conversations: could not be read ({ex.GetType().Name}); left as they are");
        }
    }

    /// <summary>Writes what is owed, in one transaction. False (logged) when the file did not take it.</summary>
    internal bool Save()
    {
        List<(string Process, Row? Row)> owed;
        lock (_lock) owed = [.. _owed.Select(p => (p, _rows.GetValueOrDefault(p)))];
        if (owed.Count == 0) return true;
        if (open is null) { Paid(owed); return true; }
        try
        {
            using var db = open();
            using (var sync = db.CreateCommand()) { sync.CommandText = "PRAGMA synchronous = FULL"; sync.ExecuteNonQuery(); }
            using var tx = db.BeginTransaction();
            foreach (var (process, row) in owed)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$p", process);
                cmd.CommandText = "DELETE FROM agent_conversations WHERE process = $p";
                if (row is not null)
                {
                    cmd.CommandText = """
                        INSERT OR REPLACE INTO agent_conversations(process, conversation, claim, left_it, name, cwd, seen_at, told)
                        VALUES ($p, $c, $n, $l, $m, $d, $s, $t)
                        """;
                    cmd.Parameters.AddWithValue("$c", row.Conversation);
                    cmd.Parameters.AddWithValue("$n", row.Claim);
                    cmd.Parameters.AddWithValue("$l", row.Left ? 1 : 0);
                    cmd.Parameters.AddWithValue("$m", (object?)Secrets.SecretText.RedactOrNull(row.Name) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$d", (object?)row.Cwd ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$s", row.SeenAt.ToString("O", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("$t", (object?)row.Told ?? DBNull.Value);
                }
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            Paid(owed);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ServerLog.Log($"agent conversations: {owed.Count} not saved ({ex.GetType().Name}); tried again later");
            return false;
        }
    }

    /// <summary>What was written is no longer owed, unless it changed again meanwhile.</summary>
    private void Paid(List<(string Process, Row? Row)> written)
    {
        lock (_lock)
            foreach (var (process, row) in written)
                if (_rows.GetValueOrDefault(process) == row) _owed.Remove(process);
    }

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
