using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>
/// Which unit of work a stamped preference write belongs to, and where it stands in it.
/// <c>Inc</c> is the incarnation (one execution, process or agent session), <c>Turn</c> the turn
/// inside it as counted by the work's owner, <c>Rev</c> the revision within that turn and <c>By</c>
/// the writing window. No timestamp: ordering is by these alone.
/// </summary>
public sealed record UiPreferenceStamp(string Inc, long Turn, long Rev, string By);

/// <summary>
/// A preference row as the stamped surface sees it. <c>Inc</c>/<c>Turn</c>/<c>Rev</c>/<c>By</c> are
/// null for a row the plain set wrote. A tombstone (<c>Deleted</c>) keeps the stamp it deleted; a
/// re-key source is a tombstone that also names where the row went (<c>MovedTo</c>).
/// </summary>
public sealed record UiPreferenceRow(
    string Key,
    string Value,
    string? Inc,
    long? Turn,
    long? Rev,
    string? By,
    bool Deleted,
    string? MovedTo,
    long? Seq);

/// <summary>
/// The outcome of a stamped write. <c>Current</c> is the row now stored under the key (the new one
/// when applied, the one that refused it otherwise; for a re-key, the row under <c>to</c>).
/// <c>Reason</c> names a refusal in fixed words: <c>moved</c>, <c>other-incarnation</c>,
/// <c>deleted</c>, <c>stale-turn</c>, <c>older-revision</c>.
/// </summary>
public sealed record UiPreferenceWriteResult(bool Applied, UiPreferenceRow? Current, string? Reason = null);

/// <summary>An incremental listing: rows changed after a sequence, and the counter's value, read together.</summary>
public sealed record UiPreferenceListing(IReadOnlyList<UiPreferenceRow> Rows, long MaxSeq);

/// <summary>
/// Stamped preference rows: the rail's durable thread marks (SPEC §3.7, backend item B8). One row
/// per thread under a key anyone can compute, and ONE conditional write decided by the stored row —
/// so two windows, a retry, a stale settle and a write for a deleted turn all land the same way
/// whichever arrives first. Every decision is read-decide-write inside one transaction under the
/// connection lock.
/// </summary>
public sealed partial class SessionStore
{
    /// <summary>
    /// The namespace of stamped rows. Tombstones exist only here, so the plain readers
    /// (<see cref="GetUiPreference"/>, <see cref="GetAllUiPreferences"/> — port forwarding,
    /// SmConnectHandler) never meet one, and the plain set may not write here.
    /// </summary>
    public const string StampedKeyPrefix = "inbox.";

    /// <summary>How long a tombstone refuses its turn before it is pruned at backend start.</summary>
    public static readonly TimeSpan UiPreferenceTombstoneRetention = TimeSpan.FromDays(7);

    public static bool IsStampedUiPreferenceKey(string key) =>
        key.StartsWith(StampedKeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The rule, as a pure function of the stored row and the incoming stamp: null when the write
    /// applies, else the refusal's reason. In this order — a re-key source refuses everything, a
    /// different incarnation is refused always (only a re-key changes it), a tombstone admits only
    /// a later turn, and a live row orders by turn, then revision, then writer.
    /// </summary>
    public static string? DecideUiPreferenceWrite(UiPreferenceRow? stored, UiPreferenceStamp incoming)
    {
        if (stored is null) return null;
        if (stored.MovedTo is not null) return "moved";
        if (!string.Equals(stored.Inc, incoming.Inc, StringComparison.Ordinal)) return "other-incarnation";
        var storedTurn = stored.Turn ?? -1;
        if (stored.Deleted) return incoming.Turn > storedTurn ? null : "deleted";
        if (incoming.Turn > storedTurn) return null;
        if (incoming.Turn < storedTurn) return "stale-turn";
        var storedRev = stored.Rev ?? -1;
        if (incoming.Rev > storedRev) return null;
        if (incoming.Rev == storedRev && string.CompareOrdinal(incoming.By, stored.By ?? "") > 0) return null;
        return "older-revision";
    }

    /// <summary>
    /// Writes <paramref name="value"/> under a stamped key, or with <paramref name="delete"/> leaves a
    /// tombstone that keeps the stamp it deleted (value empty). Both are decided by
    /// <see cref="DecideUiPreferenceWrite"/>; a refusal changes nothing.
    /// </summary>
    public UiPreferenceWriteResult WriteUiPreferenceRow(string key, string value, UiPreferenceStamp stamp, bool delete = false)
    {
        RequireStampedKey(key);
        return InWriteTransaction(transaction =>
        {
            var stored = ReadUiPreferenceRow(key, transaction);
            var reason = DecideUiPreferenceWrite(stored, stamp);
            if (reason is not null) return new UiPreferenceWriteResult(false, stored, reason);

            var seq = NextUiPreferenceSeq(transaction);
            var now = DateTime.UtcNow.ToString("o");
            UpsertUiPreferenceRow(transaction, key, delete ? "" : value, stamp.Inc, stamp.Turn, stamp.Rev, stamp.By,
                seq, delete ? now : null, movedTo: null, now);
            return new UiPreferenceWriteResult(true, ReadUiPreferenceRow(key, transaction));
        });
    }

    /// <summary>
    /// Moves a row to a new key and incarnation, in one transaction. If <paramref name="to"/> has no
    /// row, <paramref name="from"/>'s is stored there re-stamped <c>(toInc, 0)</c> with its content
    /// untouched; an existing destination wins and is not touched. Either way <paramref name="from"/>
    /// becomes a re-key source (a tombstone naming <paramref name="to"/>) that refuses every later
    /// write. Repeating the same re-key is a no-op; one whose source already points elsewhere is
    /// refused. <c>Current</c> is the row under <paramref name="to"/> (null when there was nothing to
    /// move and no destination).
    /// </summary>
    public UiPreferenceWriteResult RekeyUiPreferenceRow(string from, string to, string toInc)
    {
        RequireStampedKey(from);
        RequireStampedKey(to);
        if (string.Equals(from, to, StringComparison.Ordinal))
            throw new ArgumentException("A re-key needs two different keys.", nameof(to));

        return InWriteTransaction(transaction =>
        {
            var source = ReadUiPreferenceRow(from, transaction);
            var destination = ReadUiPreferenceRow(to, transaction);

            if (source?.MovedTo is { } movedTo)
            {
                return string.Equals(movedTo, to, StringComparison.Ordinal)
                    ? new UiPreferenceWriteResult(true, destination)    // a retry after a lost reply
                    : new UiPreferenceWriteResult(false, source, "moved");
            }

            var seq = NextUiPreferenceSeq(transaction);
            var now = DateTime.UtcNow.ToString("o");
            if (destination is null && source is not null)
            {
                // Turn 0: "carried over from the previous incarnation". The resumed conversation's
                // first turn is (toInc, 1), which replaces it by the ordinary rule.
                UpsertUiPreferenceRow(transaction, to, source.Value, toInc, 0, source.Rev ?? 0, source.By ?? "",
                    seq, source.Deleted ? now : null, movedTo: null, now);
            }

            // The source keeps the stamp it had (nothing compares against it again: a re-key
            // source refuses every write) and records where the row went.
            UpsertUiPreferenceRow(transaction, from, "", source?.Inc, source?.Turn, source?.Rev, source?.By,
                seq, now, movedTo: to, now);

            return new UiPreferenceWriteResult(true, ReadUiPreferenceRow(to, transaction));
        });
    }

    /// <summary>
    /// The rows under <paramref name="prefix"/> (tombstones included — a client must see a delete)
    /// changed after <paramref name="afterSeq"/>, and the counter's value, from one transaction: a
    /// write that commits after this read has a sequence above the returned <c>MaxSeq</c>, so the
    /// next listing returns it. The prefix is a key range, not LIKE (keys contain <c>_</c>).
    /// </summary>
    public UiPreferenceListing ListUiPreferenceRows(string prefix, long? afterSeq = null)
    {
        return InWriteTransaction(transaction =>
        {
            var rows = new List<UiPreferenceRow>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                var upper = PrefixUpperBound(prefix);
                cmd.CommandText = $"""
                    SELECT key, value, inc, turn, rev, writer, deleted_at, moved_to, seq
                    FROM ui_preferences
                    WHERE key >= @p {(upper is null ? "" : "AND key < @pEnd")}
                    {(afterSeq is null ? "" : "AND seq > @afterSeq")}
                    ORDER BY key
                    """;
                cmd.Parameters.AddWithValue("@p", prefix);
                if (upper is not null) cmd.Parameters.AddWithValue("@pEnd", upper);
                if (afterSeq is { } after) cmd.Parameters.AddWithValue("@afterSeq", after);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var row = ReadRow(reader);
                    // The range is exact for the keys this app writes; the check keeps it exact for any.
                    if (row.Key.StartsWith(prefix, StringComparison.Ordinal)) rows.Add(row);
                }
            }

            long maxSeq;
            using (var cmd = _connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT value FROM ui_preference_seq WHERE id = 1";
                maxSeq = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
            }
            return new UiPreferenceListing(rows, maxSeq);
        });
    }

    /// <summary>
    /// Removes tombstones (deletes and re-key sources) older than <paramref name="retention"/>.
    /// Run at backend start. A window asleep longer than this could write a deleted turn back;
    /// that is the stated limit. Returns how many rows went.
    /// </summary>
    public int PruneUiPreferenceTombstones(TimeSpan retention, DateTime? now = null)
    {
        var cutoff = ((now ?? DateTime.UtcNow).ToUniversalTime() - retention).ToString("o");
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ui_preferences WHERE deleted_at IS NOT NULL AND deleted_at < @cutoff";
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Removes one plain preference, as if it had never been set. A stamped one is deleted with its rule.</summary>
    public void DeleteUiPreference(string key)
    {
        if (IsStampedUiPreferenceKey(key))
            throw new InvalidOperationException("A stamped preference key is deleted with WriteUiPreferenceRow.");
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ui_preferences WHERE key = @key";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Removes the plain preferences under <paramref name="prefix"/> not written for <paramref name="retention"/>.</summary>
    public int PruneUiPreferences(string prefix, TimeSpan retention, DateTime? now = null)
    {
        if (prefix.Length == 0 || IsStampedUiPreferenceKey(prefix)) throw new ArgumentException("A plain, non-empty prefix is required.", nameof(prefix));
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ui_preferences WHERE substr(key, 1, length(@prefix)) = @prefix AND updated_at < @cutoff";
            cmd.Parameters.AddWithValue("@prefix", prefix);
            cmd.Parameters.AddWithValue("@cutoff", ((now ?? DateTime.UtcNow).ToUniversalTime() - retention).ToString("o"));
            return cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Removes every preference row, plain and stamped, tombstones included: the store as a fresh
    /// install has it. For a test instance only (<c>BEAGLE_E2E_RESET_UI_PREFS</c>, see
    /// <c>UiPreferencesHandler.ResetForE2eIfAsked</c>). Returns how many rows went.
    /// </summary>
    public int ClearUiPreferences()
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ui_preferences";
            return cmd.ExecuteNonQuery();
        }
    }

    // -- helpers --------------------------------------------------------------

    /// <summary>
    /// Runs <paramref name="body"/> in one transaction under the connection lock: the one
    /// <see cref="InTransaction"/> has open, or a new one committed when the body returns. Reads
    /// and the write they decide are therefore never split by another writer, in this process or
    /// another (BEGIN IMMEDIATE takes the database's write lock). A body that decides to write
    /// nothing simply returns; committing a read is harmless.
    /// </summary>
    private T InWriteTransaction<T>(Func<SqliteTransaction, T> body)
    {
        lock (_connectionLock)
        {
            if (_ambientTransaction is { } ambient) return body(ambient);
            using var transaction = _connection.BeginTransaction();
            var result = body(transaction);
            transaction.Commit();
            return result;
        }
    }

    private static void RequireStampedKey(string key)
    {
        if (!IsStampedUiPreferenceKey(key) || key.Length == StampedKeyPrefix.Length)
            throw new ArgumentException($"A stamped preference key starts with '{StampedKeyPrefix}'.", nameof(key));
    }

    /// <summary>The smallest string above every string that starts with <paramref name="prefix"/>; null for no bound.</summary>
    private static string? PrefixUpperBound(string prefix)
    {
        for (var i = prefix.Length - 1; i >= 0; i--)
        {
            var c = prefix[i];
            // Stay out of the surrogate range, whose UTF-16 order is not SQLite's (UTF-8) order.
            if (c < '퟿') return prefix[..i] + (char)(c + 1);
        }
        return null;
    }

    private long NextUiPreferenceSeq(SqliteTransaction transaction)
    {
        using (var bump = _connection.CreateCommand())
        {
            bump.Transaction = transaction;
            bump.CommandText = "UPDATE ui_preference_seq SET value = value + 1 WHERE id = 1";
            bump.ExecuteNonQuery();
        }
        using var read = _connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT value FROM ui_preference_seq WHERE id = 1";
        return Convert.ToInt64(read.ExecuteScalar());
    }

    private UiPreferenceRow? ReadUiPreferenceRow(string key, SqliteTransaction transaction)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT key, value, inc, turn, rev, writer, deleted_at, moved_to, seq
            FROM ui_preferences WHERE key = @key
            """;
        cmd.Parameters.AddWithValue("@key", key);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    private static UiPreferenceRow ReadRow(SqliteDataReader reader)
    {
        long? Long(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        string? Str(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new UiPreferenceRow(
            Key: reader.GetString(0),
            Value: reader.GetString(1),
            Inc: Str(2),
            Turn: Long(3),
            Rev: Long(4),
            By: Str(5),
            Deleted: !reader.IsDBNull(6),
            MovedTo: Str(7),
            Seq: Long(8));
    }

    private void UpsertUiPreferenceRow(SqliteTransaction transaction, string key, string value,
        string? inc, long? turn, long? rev, string? by, long seq, string? deletedAt, string? movedTo, string now)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO ui_preferences (key, value, updated_at, inc, turn, rev, writer, seq, deleted_at, moved_to)
            VALUES (@key, @value, @now, @inc, @turn, @rev, @by, @seq, @deletedAt, @movedTo)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                updated_at = excluded.updated_at,
                inc = excluded.inc,
                turn = excluded.turn,
                rev = excluded.rev,
                writer = excluded.writer,
                seq = excluded.seq,
                deleted_at = excluded.deleted_at,
                moved_to = excluded.moved_to
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@inc", (object?)inc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@turn", (object?)turn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rev", (object?)rev ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@by", (object?)by ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@seq", seq);
        cmd.Parameters.AddWithValue("@deletedAt", (object?)deletedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@movedTo", (object?)movedTo ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
