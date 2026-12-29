using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>One machine of a CLI: its connection key and its sticky number.</summary>
/// <param name="HostKey">The machine's connection key (<c>TransportConfig.ConnectionKey</c>), <c>local</c> for this computer.</param>
/// <param name="Number">
/// Sticky for the CLI's life: <c>Ctrl+Alt+N</c> and <c>@N</c> name it. A closed machine's number is retired and
/// leaves a gap; adding the machine again gives it a new number.
/// </param>
/// <param name="Closed">The user closed this machine's shell; the number stays retired.</param>
/// <param name="ProcessId">The machine shell's process row; null for the CLI's home machine (the CLI's own shell).</param>
public sealed record ConsoleHost(string HostKey, int Number, string? ProcessId = null, bool Closed = false);

/// <summary>
/// What a CLI remembers about itself (<c>desktop_processes.console_json</c>): its machines in number order, the
/// machine the next command runs on, and the shell syntax it is typed in. Kept opaque to SQL, like placement.
/// </summary>
public sealed record ConsoleSettings(IReadOnlyList<ConsoleHost> Hosts, string? Target, string? Shell)
{
    /// <summary>The two shells the entry offers (Decision 1): PowerShell as typed, or bash syntax run by PsBash.</summary>
    public const string Pwsh = "pwsh";
    public const string PsBash = "ps-bash";

    /// <summary>The most machines a CLI may hold, retired numbers included: a bound, not a product limit.</summary>
    public const int MaxHosts = 64;

    public static bool IsShell(string? shell) => shell is Pwsh or PsBash;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>A row this build cannot read reads as "no settings" — never a failed load.</summary>
    public static ConsoleSettings? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<ConsoleSettings>(json, Json);
            if (s is null) return null;
            return s with { Hosts = s.Hosts?.Where(h => !string.IsNullOrEmpty(h.HostKey) && h.Number > 0).ToList() ?? [] };
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The open machine with this key, with or without the default port, or null. <paramref name="homeHostKey"/> is the
    /// key the window knows the home machine by now: once connected it has the port an ssh config gave it.
    /// </summary>
    public ConsoleHost? Open(string hostKey, string? homeHostKey = null) =>
        Hosts.FirstOrDefault(h => !h.Closed && h.HostKey == hostKey)
        ?? Hosts.FirstOrDefault(h => !h.Closed && IsSameMachine(h.HostKey, hostKey))
        ?? (homeHostKey is not null && IsSameMachine(homeHostKey, hostKey)
            ? Hosts.FirstOrDefault(h => !h.Closed && h.ProcessId is null) : null);

    /// <summary>
    /// Whether two connection keys name one machine: a process that has not connected is keyed by its URI, which
    /// leaves the default port out (<c>u@h</c>), and by <c>u@h:22</c> once it has.
    /// </summary>
    public static bool IsSameMachine(string a, string b) => WithPort(a) == WithPort(b);

    private static string WithPort(string key)
    {
        var host = key[(key.LastIndexOf('@') + 1)..];
        return host.Length == key.Length || host.Length == 0 || host.Contains(':') ? key : key + ":22";
    }
}

/// <summary>States of an accepted command (<c>console_queue.state</c>). <c>queued</c> is never one: it qualifies waiting.</summary>
public static class ConsoleQueueStates
{
    public const string Waiting = "waiting";
    /** Claimed by one window for running, until its lease ends. */
    public const string Dispatching = "dispatching";
    /** A dispatch lease that ended without word: it may or may not have run. Read-only; the user checks it. */
    public const string Unknown = "unknown";
    public const string Started = "started";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsKnown(string? s) => s is Waiting or Dispatching or Unknown or Started or Failed or Cancelled;

    /// <summary>
    /// The transitions a caller may ask for. <c>waiting → started</c> is the claim a dispatcher makes BEFORE it runs
    /// the command, so two windows dispatching the same waiting row run it once; <c>failed → waiting</c> is Retry.
    /// Nothing leaves <c>started</c> or <c>cancelled</c>: a command that ran is history, not a queue entry.
    /// </summary>
    public static bool CanMove(string from, string to) => (from, to) switch
    {
        (Waiting, Started) or (Waiting, Failed) or (Waiting, Cancelled) or (Waiting, Dispatching) => true,
        (Dispatching, Started) or (Dispatching, Failed) => true,
        (Failed, Waiting) or (Failed, Cancelled) => true,
        // An expired lease: the user said whether it ran (Dismiss), never the window by itself.
        (Unknown, Cancelled) => true,
        _ => false,
    };
}

/// <summary>Where an accepted command runs: inline in the console, or as a terminal in a new pane (<c>Ctrl+Enter</c>).</summary>
public static class ConsolePlaces
{
    public const string Inline = "inline";
    public const string PaneRight = "pane-right";
    public static bool IsKnown(string? p) => p is Inline or PaneRight;
}

/// <summary>One accepted command (<c>console_queue</c>).</summary>
public sealed record ConsoleQueueEntry(
    string ConsoleId, string RequestId, long Seq, string HostKey, string Command, string Place, string State,
    string? ExecutionId, string? Reason, DateTime CreatedAt, DateTime UpdatedAt, DateTime? LeaseUntil = null);

/// <summary>Where a moved item is (<c>console_moved.place_json</c>): a desktop and the kind of place on it.</summary>
public sealed record ConsoleMovePlace(string? DesktopId, string Kind);

/// <summary>
/// A live item a console started that was moved out of it (<c>console_moved</c>), keyed by its daemon process id:
/// what the stub in the console's list and the strip's chip read. Ended records stay until dismissed or aged out.
/// </summary>
public sealed record ConsoleMove(
    string DaemonProcessId, string ConsoleId, string? ExecutionId, string? HostKey, long? Seq, string? Name,
    ConsoleMovePlace Place, string? PendingJson, DateTime? EndedAt, string? EndedHow, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>
/// The CLI's durable order and trail (migration 22). Every write here is one statement or one transaction; the
/// acceptance number is allocated and its row stored in the SAME transaction, so a crash can never hand out a
/// number with no row, or store a row twice.
/// </summary>
public sealed partial class SessionStore
{
    /// <summary>Accepted commands kept per console past waiting: enough for retries to find their row.</summary>
    public const int MaxSettledQueueRowsPerConsole = 200;

    /// <summary>Ended move records kept per console (live, pending ones are never evicted).</summary>
    public const int MaxEndedMovesPerConsole = 200;

    private static readonly JsonSerializerOptions ConsoleJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Accepts a command for a console: allocates the next <c>seq</c> from the console row and stores the row, or —
    /// when (<paramref name="consoleId"/>, <paramref name="requestId"/>) was already accepted — answers the stored row
    /// unchanged (<c>Created: false</c>). Null when the console row does not exist.
    /// </summary>
    public (ConsoleQueueEntry Entry, bool Created)? AcceptConsoleCommand(string consoleId, string requestId, string hostKey,
        string command, string place, DateTime now)
    {
        return InWriteTransaction<(ConsoleQueueEntry, bool)?>(transaction =>
        {
            if (ReadQueueEntry(transaction, consoleId, requestId) is { } existing) return (existing, false);

            long seq;
            using (var bump = _connection.CreateCommand())
            {
                bump.Transaction = transaction;
                bump.CommandText = """
                    UPDATE desktop_processes SET console_next_seq = COALESCE(console_next_seq, 1) + 1
                    WHERE id = @id RETURNING console_next_seq - 1
                    """;
                bump.Parameters.AddWithValue("@id", consoleId);
                var allocated = bump.ExecuteScalar();
                if (allocated is null or DBNull) return null;
                seq = Convert.ToInt64(allocated);
            }

            var entry = new ConsoleQueueEntry(consoleId, requestId, seq, hostKey, command, place,
                ConsoleQueueStates.Waiting, null, null, now, now);
            using (var insert = _connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO console_queue (console_id, request_id, seq, host_key, command, place, state, execution_id, reason, created_at, updated_at)
                    VALUES (@c, @r, @seq, @h, @cmd, @place, @state, NULL, NULL, @now, @now)
                    """;
                insert.Parameters.AddWithValue("@c", consoleId);
                insert.Parameters.AddWithValue("@r", requestId);
                insert.Parameters.AddWithValue("@seq", seq);
                insert.Parameters.AddWithValue("@h", hostKey);
                insert.Parameters.AddWithValue("@cmd", command);
                insert.Parameters.AddWithValue("@place", place);
                insert.Parameters.AddWithValue("@state", ConsoleQueueStates.Waiting);
                insert.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                insert.ExecuteNonQuery();
            }
            PruneSettledQueueRows(transaction, consoleId);
            return (entry, true);
        });
    }

    /// <summary>
    /// Compare-and-set on an accepted command's state: moves it only when it is in <paramref name="from"/> and the
    /// transition is allowed (<see cref="ConsoleQueueStates.CanMove"/>). Answers the row as it is after the call and
    /// whether this call moved it; null when there is no such row.
    /// </summary>
    public (ConsoleQueueEntry Entry, bool Moved)? MoveConsoleCommand(string consoleId, string requestId, string from, string to,
        string? executionId, string? reason, DateTime now, TimeSpan? lease = null)
    {
        return InWriteTransaction<(ConsoleQueueEntry, bool)?>(transaction =>
        {
            if (ReadQueueEntry(transaction, consoleId, requestId) is not { } row) return null;
            // An expired lease is `unknown` from here on: stored, so it never flips back to dispatching. (The row as
            // read already says unknown; this makes the stored state agree before anything compares against it.)
            if (row.State == ConsoleQueueStates.Unknown)
            {
                using var expire = _connection.CreateCommand();
                expire.Transaction = transaction;
                expire.CommandText = "UPDATE console_queue SET state = 'unknown', updated_at = @now WHERE console_id = @c AND request_id = @r AND state = 'dispatching'";
                expire.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                expire.Parameters.AddWithValue("@c", consoleId);
                expire.Parameters.AddWithValue("@r", requestId);
                expire.ExecuteNonQuery();
            }
            if (row.State != from || !ConsoleQueueStates.CanMove(from, to)) return (row, false);
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    UPDATE console_queue SET state = @to, execution_id = COALESCE(@x, execution_id), reason = @why, updated_at = @now,
                        lease_until = @lease
                    WHERE console_id = @c AND request_id = @r AND state = @from
                    """;
                cmd.Parameters.AddWithValue("@lease", to == ConsoleQueueStates.Dispatching
                    ? (now + (lease ?? TimeSpan.FromSeconds(60))).ToUniversalTime().ToString("o") : DBNull.Value);
                cmd.Parameters.AddWithValue("@to", to);
                cmd.Parameters.AddWithValue("@x", (object?)executionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@why", (object?)reason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                cmd.Parameters.AddWithValue("@c", consoleId);
                cmd.Parameters.AddWithValue("@r", requestId);
                cmd.Parameters.AddWithValue("@from", from);
                if (cmd.ExecuteNonQuery() == 0) return (row, false);
            }
            return (ReadQueueEntry(transaction, consoleId, requestId)!, true);
        });
    }

    /// <summary>Every waiting row of a console for one machine moves to <paramref name="to"/> (a closed or failed machine).</summary>
    public IReadOnlyList<ConsoleQueueEntry> SettleWaitingConsoleCommands(string consoleId, string hostKey, string to, string reason, DateTime now)
    {
        return InWriteTransaction<IReadOnlyList<ConsoleQueueEntry>>(transaction =>
        {
            var waiting = ReadQueue(transaction, consoleId).Where(e => e.HostKey == hostKey && e.State == ConsoleQueueStates.Waiting).ToList();
            foreach (var e in waiting)
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "UPDATE console_queue SET state = @to, reason = @why, updated_at = @now WHERE console_id = @c AND request_id = @r AND state = @w";
                cmd.Parameters.AddWithValue("@to", to);
                cmd.Parameters.AddWithValue("@why", reason);
                cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                cmd.Parameters.AddWithValue("@c", consoleId);
                cmd.Parameters.AddWithValue("@r", e.RequestId);
                cmd.Parameters.AddWithValue("@w", ConsoleQueueStates.Waiting);
                cmd.ExecuteNonQuery();
            }
            return ReadQueue(transaction, consoleId).Where(e => waiting.Any(w => w.RequestId == e.RequestId)).ToList();
        });
    }

    /// <summary>A console's accepted commands in <c>seq</c> order.</summary>
    public IReadOnlyList<ConsoleQueueEntry> ReadConsoleQueue(string consoleId) =>
        InWriteTransaction<IReadOnlyList<ConsoleQueueEntry>>(transaction => ReadQueue(transaction, consoleId));

    /// <summary>Records (or replaces) where a moved item is; a re-record of an ended item revives it.</summary>
    public ConsoleMove PutConsoleMove(ConsoleMove move)
    {
        return InWriteTransaction(transaction =>
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO console_moved (daemon_process_id, console_id, execution_id, host_key, seq, name, place_json, pending_json, ended_at, ended_how, created_at, updated_at)
                    VALUES (@d, @c, @x, @h, @seq, @n, @place, @pending, NULL, NULL, @now, @now)
                    ON CONFLICT(daemon_process_id) DO UPDATE SET
                        console_id = excluded.console_id,
                        execution_id = COALESCE(excluded.execution_id, console_moved.execution_id),
                        host_key = COALESCE(excluded.host_key, console_moved.host_key),
                        seq = COALESCE(excluded.seq, console_moved.seq),
                        name = COALESCE(excluded.name, console_moved.name),
                        place_json = excluded.place_json,
                        pending_json = excluded.pending_json,
                        ended_at = NULL, ended_how = NULL,
                        updated_at = excluded.updated_at
                    """;
                cmd.Parameters.AddWithValue("@d", move.DaemonProcessId);
                cmd.Parameters.AddWithValue("@c", move.ConsoleId);
                cmd.Parameters.AddWithValue("@x", (object?)move.ExecutionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@h", (object?)move.HostKey ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@seq", (object?)move.Seq ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@n", (object?)move.Name ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@place", JsonSerializer.Serialize(move.Place, ConsoleJson));
                cmd.Parameters.AddWithValue("@pending", (object?)move.PendingJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@now", move.UpdatedAt.ToUniversalTime().ToString("o"));
                cmd.ExecuteNonQuery();
            }
            return ReadMove(transaction, move.DaemonProcessId)!;
        });
    }

    /// <summary>Marks a moved item ended (idempotent: the first end is kept). Null when nothing records it.</summary>
    public ConsoleMove? EndConsoleMove(string daemonProcessId, string how, DateTime now)
    {
        return InWriteTransaction(transaction =>
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "UPDATE console_moved SET ended_at = @now, ended_how = @how, updated_at = @now WHERE daemon_process_id = @d AND ended_at IS NULL";
                cmd.Parameters.AddWithValue("@d", daemonProcessId);
                cmd.Parameters.AddWithValue("@how", how);
                cmd.Parameters.AddWithValue("@now", now.ToUniversalTime().ToString("o"));
                cmd.ExecuteNonQuery();
            }
            var row = ReadMove(transaction, daemonProcessId);
            if (row is not null) PruneEndedMoves(transaction, row.ConsoleId);
            return row;
        });
    }

    /// <summary>Forgets a move record: the user's own act (Bring back, or dismissing an ended stub).</summary>
    public bool ForgetConsoleMove(string daemonProcessId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM console_moved WHERE daemon_process_id = @d";
            cmd.Parameters.AddWithValue("@d", daemonProcessId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>A console's move records, oldest first.</summary>
    public IReadOnlyList<ConsoleMove> ReadConsoleMoves(string consoleId)
    {
        return InWriteTransaction<IReadOnlyList<ConsoleMove>>(transaction =>
        {
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT * FROM console_moved WHERE console_id = @c ORDER BY created_at, daemon_process_id";
            cmd.Parameters.AddWithValue("@c", consoleId);
            using var reader = cmd.ExecuteReader();
            var list = new List<ConsoleMove>();
            while (reader.Read()) list.Add(ReadMoveRow(reader));
            return list;
        });
    }

    /// <summary>
    /// Gives one console's accepted commands and move records to another (a second command window carried into the
    /// desktop's one): each command keeps its state and gets the next place in the other's order, on the machine
    /// <paramref name="machineOf"/> names for its old key.
    /// </summary>
    public void HandOverConsole(string from, string to, Func<string, string> machineOf, DateTime now)
    {
        InWriteTransaction(transaction =>
        {
            var held = ReadQueue(transaction, to).Select(e => e.RequestId).ToHashSet(StringComparer.Ordinal);
            var stamp = now.ToUniversalTime().ToString("o");
            foreach (var e in ReadQueue(transaction, from))
            {
                using var cmd = _connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    UPDATE desktop_processes SET console_next_seq = COALESCE(console_next_seq, 1) + 1 WHERE id = @to;
                    UPDATE console_queue SET console_id = @to, request_id = @new, host_key = @h, updated_at = @now,
                        seq = (SELECT console_next_seq - 1 FROM desktop_processes WHERE id = @to)
                    WHERE console_id = @from AND request_id = @r;
                    """;
                cmd.Parameters.AddWithValue("@from", from);
                cmd.Parameters.AddWithValue("@to", to);
                cmd.Parameters.AddWithValue("@r", e.RequestId);
                cmd.Parameters.AddWithValue("@new", held.Contains(e.RequestId) ? $"{e.RequestId}~{from}" : e.RequestId);
                cmd.Parameters.AddWithValue("@h", machineOf(e.HostKey));
                cmd.Parameters.AddWithValue("@now", stamp);
                cmd.ExecuteNonQuery();
            }
            using var moves = _connection.CreateCommand();
            moves.Transaction = transaction;
            moves.CommandText = "UPDATE console_moved SET console_id = @to, seq = NULL, updated_at = @now WHERE console_id = @from";
            moves.Parameters.AddWithValue("@from", from);
            moves.Parameters.AddWithValue("@to", to);
            moves.Parameters.AddWithValue("@now", stamp);
            return moves.ExecuteNonQuery();
        });
    }

    /// <summary>Marks one row the CLI, or clears the mark (a second CLI found on load). Nothing else on the row changes.</summary>
    public void SetProcessIsCli(string processId, bool isCli)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE desktop_processes SET is_cli = @v WHERE id = @id";
            cmd.Parameters.AddWithValue("@v", isCli ? 1 : DBNull.Value);
            cmd.Parameters.AddWithValue("@id", processId);
            cmd.ExecuteNonQuery();
        }
    }

    private ConsoleQueueEntry? ReadQueueEntry(SqliteTransaction transaction, string consoleId, string requestId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM console_queue WHERE console_id = @c AND request_id = @r";
        cmd.Parameters.AddWithValue("@c", consoleId);
        cmd.Parameters.AddWithValue("@r", requestId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadQueueRow(reader) : null;
    }

    private List<ConsoleQueueEntry> ReadQueue(SqliteTransaction transaction, string consoleId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM console_queue WHERE console_id = @c ORDER BY seq";
        cmd.Parameters.AddWithValue("@c", consoleId);
        using var reader = cmd.ExecuteReader();
        var list = new List<ConsoleQueueEntry>();
        while (reader.Read()) list.Add(ReadQueueRow(reader));
        return list;
    }

    private static ConsoleQueueEntry ReadQueueRow(SqliteDataReader r)
    {
        var lease = GetNullableString(r, "lease_until");
        var leaseUntil = lease is null ? (DateTime?)null : ParseTimestamp(lease);
        var state = GetString(r, "state");
        // A lease past its end reads as unknown even before anything rewrites it.
        if (state == ConsoleQueueStates.Dispatching && leaseUntil is { } until && until < DateTime.UtcNow) state = ConsoleQueueStates.Unknown;
        return new(
            GetString(r, "console_id"), GetString(r, "request_id"), GetNullableLong(r, "seq") ?? 0, GetString(r, "host_key"),
            GetString(r, "command"), GetString(r, "place"), state, GetNullableString(r, "execution_id"),
            GetNullableString(r, "reason"), GetTimestamp(r, "created_at"), GetTimestamp(r, "updated_at"), leaseUntil);
    }

    private ConsoleMove? ReadMove(SqliteTransaction transaction, string daemonProcessId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM console_moved WHERE daemon_process_id = @d";
        cmd.Parameters.AddWithValue("@d", daemonProcessId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMoveRow(reader) : null;
    }

    private static ConsoleMove ReadMoveRow(SqliteDataReader r)
    {
        ConsoleMovePlace place;
        try { place = JsonSerializer.Deserialize<ConsoleMovePlace>(GetString(r, "place_json"), ConsoleJson) ?? new(null, "unknown"); }
        catch (JsonException) { place = new(null, "unknown"); }
        var ended = GetNullableString(r, "ended_at");
        return new ConsoleMove(
            GetString(r, "daemon_process_id"), GetString(r, "console_id"), GetNullableString(r, "execution_id"),
            GetNullableString(r, "host_key"), GetNullableLong(r, "seq"), GetNullableString(r, "name"), place,
            GetNullableString(r, "pending_json"), ended is null ? null : ParseTimestamp(ended), GetNullableString(r, "ended_how"),
            GetTimestamp(r, "created_at"), GetTimestamp(r, "updated_at"));
    }

    /// <summary>Only settled rows age out (oldest first); a waiting or failed row is the user's until they act on it.</summary>
    private void PruneSettledQueueRows(SqliteTransaction transaction, string consoleId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM console_queue WHERE console_id = @c AND state IN ('started', 'cancelled') AND request_id IN (
                SELECT request_id FROM console_queue WHERE console_id = @c AND state IN ('started', 'cancelled')
                ORDER BY seq DESC LIMIT -1 OFFSET @keep)
            """;
        cmd.Parameters.AddWithValue("@c", consoleId);
        cmd.Parameters.AddWithValue("@keep", MaxSettledQueueRowsPerConsole);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Only ENDED records age out, at most <see cref="MaxEndedMovesPerConsole"/> per console, oldest first.</summary>
    private void PruneEndedMoves(SqliteTransaction transaction, string consoleId)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            DELETE FROM console_moved WHERE console_id = @c AND ended_at IS NOT NULL AND daemon_process_id IN (
                SELECT daemon_process_id FROM console_moved WHERE console_id = @c AND ended_at IS NOT NULL
                ORDER BY ended_at DESC LIMIT -1 OFFSET @keep)
            """;
        cmd.Parameters.AddWithValue("@c", consoleId);
        cmd.Parameters.AddWithValue("@keep", MaxEndedMovesPerConsole);
        cmd.ExecuteNonQuery();
    }
}
