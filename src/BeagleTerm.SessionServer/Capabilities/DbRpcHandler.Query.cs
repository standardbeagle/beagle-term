using BeagleTerm.Utilities;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BeagleTerm.SessionServer.Capabilities;

/// <remarks>
/// Known and deliberately out of scope here (noted so they are not rediscovered as new):
/// <list type="bullet">
/// <item>The header sniff and <see cref="HostFileClassifier"/> vet the main database file only. A
/// WAL database's <c>-wal</c> / <c>-shm</c> siblings are opened by SQLite itself, so a FIFO planted
/// under one of those names could still block an open. The same uid can already do worse to its
/// own files; closing it needs a VFS-level check.</item>
/// <item>SQL containing a NUL: the tokenizer reads the whole .NET string while
/// <c>sqlite3_prepare_v2</c> stops at the NUL, so the two can disagree about what the "rest" of
/// the statement is. The prepare-side tail check plus <c>sqlite3_stmt_readonly</c> still decide
/// what runs; only the tokenizer's early, explicit rejection can be skipped.</item>
/// </list>
/// </remarks>
internal sealed partial class DbRpcHandler
{
    /// <summary>The production deadline for one query or schema read.</summary>
    internal static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(2);

    private async Task Query(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (!TryParseQuery(request.Params, out var query, out var parameters))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.RequestInvalid, cancellationToken);
            return;
        }

        if (!IsSingleReadOnlySelect(query!.Sql))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.NotSingleSelect, cancellationToken);
            return;
        }

        if (!TryLeaseConnection(client.Id, query.ConnectionId, out var lease))
        {
            await WriteConnectionUnavailable(client, request.Id, cancellationToken);
            return;
        }

        DbQueryResult result;
        using (lease)
        {
            var outcome = RunInterruptible(lease.Connection, cancellationToken,
                token => Execute(lease.Connection, query, parameters!, request.Id, token),
                DbErrorMessages.QueryTimedOut, DbErrorMessages.QueryRejected);
            if (outcome.Error is { } message)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, message, cancellationToken);
                return;
            }
            result = outcome.Value!;
        }

        await client.WriteResponseAsync(request.Id, result, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> under the query deadline. <c>sqlite3_step</c> runs
    /// synchronously, so only an interrupt of the native handle stops a runaway statement (an
    /// unbounded recursive CTE, a cross join of the schema) mid-step; it surfaces as
    /// SQLITE_INTERRUPT. Every failure maps to one allowlisted message — never an exception's text.
    /// The deadline is kept by <see cref="QueryDeadlines"/>, not by a pool timer: this method holds a
    /// pool thread, and a limit that needs another one is late when there is none.
    /// </summary>
    private (T? Value, string? Error) RunInterruptible<T>(SqliteConnection connection,
        CancellationToken cancellationToken, Func<CancellationToken, T> work, string timedOut, string rejected)
        where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Interrupt()
        {
            if (connection.Handle is { } handle) raw.sqlite3_interrupt(handle);
        }
        // The caller's cancel. The deadline interrupts by itself, again and again until the work has ended.
        using var interrupt = timeout.Token.Register(Interrupt);
        using var deadline = _deadlines.Start(_queryTimeout, () =>
        {
            timeout.Cancel();
            Interrupt();
        });

        try
        {
            return (work(timeout.Token), null);
        }
        catch (Exception ex) when (ex is QueryLimitException or OperationCanceledException or SqliteException)
        {
            // A deadline gets its own message so a user can tell "too slow" from "not allowed".
            var timedOutNow = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            return (null, timedOutNow ? timedOut : (ex as QueryLimitException)?.ClientMessage ?? rejected);
        }
    }

    /// <summary>
    /// Prepares and steps the statement on the connection's raw handle rather than through
    /// <see cref="SqliteDataReader"/>, because the reader has no way to ask a cell's size without
    /// copying it: <c>GetString</c> decodes the whole value, and <c>GetBytes(i, 0, null, 0, 0)</c>
    /// — which looks like a length query — materializes the entire BLOB into a managed array
    /// unless the table's rowid is also in the result set. Here every TEXT/BLOB cell's length
    /// comes from SQLite's own buffer, and only the capped prefix is copied out of it.
    ///
    /// <para>
    /// The reply is budgeted by its SERIALIZED size (<see cref="DbContractLimits.MaxResultBytes"/>),
    /// measured cell by cell with the production serializer as each cell is read, so a row is
    /// abandoned the moment it would not fit instead of being built and then measured.
    /// </para>
    /// </summary>
    private static DbQueryResult Execute(SqliteConnection connection, DbQueryRequest query,
        IReadOnlyList<(string Name, DbScalar Value)> parameters, object? requestId, CancellationToken cancellationToken)
    {
        var db = connection.Handle ?? throw new QueryLimitException();
        var rc = raw.sqlite3_prepare_v2(db, query.Sql, out var statement, out var tail);
        using (statement)
        {
            // Defense in depth behind the tokenizer: exactly one statement, and SQLite's own
            // verdict that it cannot write (the connection is read-only as well).
            if (rc != raw.SQLITE_OK || statement is null || statement.IsInvalid
                || !IsBlankTail(tail) || raw.sqlite3_stmt_readonly(statement) == 0)
                throw new QueryLimitException();

            Bind(statement, parameters);

            // Wider than the contract is refused, clearly, rather than silently cut: a result
            // whose columns were dropped reads as the whole row. The browser's own table click
            // names at most MaxColumns columns, so a wide table is still browsable.
            var fieldCount = raw.sqlite3_column_count(statement);
            if (fieldCount > DbContractLimits.MaxColumns) throw new QueryLimitException(DbErrorMessages.TooManyColumns);

            var budget = new ReplyBudget(requestId, new DbQueryResult([], [], truncated: false));
            var columns = new DbColumn[fieldCount];
            for (var index = 0; index < fieldCount; index++)
            {
                var declared = raw.sqlite3_column_decltype(statement, index).utf8_to_string();
                columns[index] = new DbColumn(raw.sqlite3_column_name(statement, index).utf8_to_string() ?? "",
                    string.IsNullOrEmpty(declared) ? null : declared);
                // Names count: a column named by a long expression is echoed in full.
                if (!budget.TryAddItem(columns[index])) throw new QueryLimitException(DbErrorMessages.RowTooLarge);
            }

            var rows = new List<DbRow>(Math.Min(query.MaxRows, 128));
            var truncated = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
#if STATEWALK_SEAMS
                StatewalkSeams.At("db.query.stepping");
#endif
                rc = raw.sqlite3_step(statement);
                if (rc == raw.SQLITE_DONE) break;
                if (rc != raw.SQLITE_ROW) throw new QueryLimitException(StepFailureMessage(rc));
                if (rows.Count == query.MaxRows) { truncated = true; break; }

                var values = new DbScalar[fieldCount];
                var row = budget.BeginRow();
                var fits = true;
                for (var index = 0; index < fieldCount && fits; index++)
                {
                    values[index] = ReadCell(db, statement, index);
                    fits = row.TryAddCell(values[index]);
                }

                if (!fits || !row.TryCommit())
                {
                    // The row that would cross the budget is not returned. A first row that
                    // cannot fit on its own is not "truncated to nothing" — it is refused.
                    if (rows.Count == 0) throw new QueryLimitException(DbErrorMessages.RowTooLarge);
                    truncated = true;
                    break;
                }
                rows.Add(new DbRow(values));
            }

            return new DbQueryResult(columns, rows, truncated);
        }
    }

    private static string StepFailureMessage(int rc) => (rc & 0xFF) switch
    {
        raw.SQLITE_TOOBIG => DbErrorMessages.ValueTooLarge,          // SQLITE_LIMIT_LENGTH
        raw.SQLITE_NOMEM => DbErrorMessages.RowTooLarge,             // the process heap limit
        _ => DbErrorMessages.QueryRejected                           // INTERRUPT is mapped by the caller
    };

    private static DbScalar ReadCell(sqlite3 db, sqlite3_stmt statement, int index)
    {
        switch (raw.sqlite3_column_type(statement, index))
        {
            case raw.SQLITE_NULL:
                return DbScalar.Null();
            case raw.SQLITE_INTEGER:
                return DbScalar.Integer(raw.sqlite3_column_int64(statement, index).ToString(CultureInfo.InvariantCulture));
            case raw.SQLITE_FLOAT:
                // Infinity and NaN are carried as named literals (see DbScalar.RealValue).
                return DbScalar.Real(raw.sqlite3_column_double(statement, index));
            case raw.SQLITE_TEXT:
            {
                // column_text first: it converts a UTF-16 database's value to UTF-8 in place, so
                // the span below is UTF-8 whatever the file's encoding. Neither call copies into
                // managed memory; the span is SQLite's own buffer.
                raw.sqlite3_column_text(statement, index);
                var bytes = MaterializedBytes(db, statement, index);
                if (bytes.Length <= DbContractLimits.MaxTextBytes)
                    return DbScalar.Text(Encoding.UTF8.GetString(bytes));
                // textByteLength is the SOURCE length: for TEXT that is not valid UTF-8 the decoded
                // prefix carries U+FFFD and re-encodes longer (see DbScalar's invariant).
                var cut = Utf8Boundary(bytes, DbContractLimits.MaxTextBytes);
                return DbScalar.TruncatedText(Encoding.UTF8.GetString(bytes[..cut]), bytes.Length);
            }
            default:
            {
                var bytes = MaterializedBytes(db, statement, index);
                var captured = Math.Min(bytes.Length, DbContractLimits.MaxBlobBytes);
                return DbScalar.Blob(Convert.ToBase64String(bytes[..captured]), bytes.Length,
                    bytes.Length > captured);
            }
        }
    }

    /// <summary>
    /// The cell's bytes, or a <see cref="QueryLimitException"/> if SQLite could not build them.
    /// A <c>zeroblob(n)</c> result is not allocated until a caller asks for its bytes, so this
    /// is where the process heap limit bites for it — and the failure is a NULL pointer (an
    /// empty span), which read naively is an empty value, not an error.
    /// </summary>
    private static ReadOnlySpan<byte> MaterializedBytes(sqlite3 db, sqlite3_stmt statement, int index)
    {
        var bytes = raw.sqlite3_column_blob(statement, index);
        if (bytes.Length != raw.sqlite3_column_bytes(statement, index)
            || (raw.sqlite3_errcode(db) & 0xFF) == raw.SQLITE_NOMEM)
            throw new QueryLimitException(DbErrorMessages.RowTooLarge);
        return bytes;
    }

    /// <summary>The largest prefix length ≤ <paramref name="max"/> that does not split a UTF-8 sequence.</summary>
    internal static int Utf8Boundary(ReadOnlySpan<byte> bytes, int max)
    {
        if (bytes.Length <= max) return bytes.Length;
        var cut = max;
        // Step back over continuation bytes (10xxxxxx) to the start of the character at `cut`.
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80) cut--;
        return cut;
    }

    private static bool IsBlankTail(string? tail) =>
        tail is null || Tokenize(tail) is { Count: 0 };

    private static void Bind(sqlite3_stmt statement, IReadOnlyList<(string Name, DbScalar Value)> parameters)
    {
        foreach (var (name, value) in parameters)
        {
            // Same resolution as Microsoft.Data.Sqlite: the name as given, else with each prefix.
            var index = raw.sqlite3_bind_parameter_index(statement, name);
            if (index == 0 && name[0] is not ('@' or ':' or '$'))
            {
                foreach (var prefix in "@:$")
                    if ((index = raw.sqlite3_bind_parameter_index(statement, prefix + name)) != 0) break;
            }
            if (index == 0) continue;

            var rc = value.Kind switch
            {
                DbScalarKind.Null => raw.sqlite3_bind_null(statement, index),
                DbScalarKind.Text => raw.sqlite3_bind_text(statement, index, value.TextValue!),
                DbScalarKind.Real => raw.sqlite3_bind_double(statement, index, value.RealValue!.Value),
                DbScalarKind.Integer => raw.sqlite3_bind_int64(statement, index, long.Parse(value.IntegerValue!,
                    NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)),
                DbScalarKind.Blob => raw.sqlite3_bind_blob(statement, index,
                    Convert.FromBase64String(value.BlobValue!.Base64)),
                _ => raw.SQLITE_MISUSE
            };
            if (rc != raw.SQLITE_OK) throw new QueryLimitException();
        }

        // Microsoft.Data.Sqlite refused a statement with an unbound parameter rather than read it
        // as NULL; keep that, so a typo in a parameter name fails loudly.
        var count = raw.sqlite3_bind_parameter_count(statement);
        for (var index = 1; index <= count; index++)
        {
            var parameterName = raw.sqlite3_bind_parameter_name(statement, index).utf8_to_string();
            if (parameterName is null || !parameters.Any(p => Matches(p.Name, parameterName)))
                throw new QueryLimitException();
        }

        static bool Matches(string supplied, string declared) =>
            supplied == declared || (supplied[0] is not ('@' or ':' or '$') && declared.Length > 1
                && declared.AsSpan(1).SequenceEqual(supplied));
    }

    private static bool TryParseQuery(JsonElement? json, out DbQueryRequest? query,
        out IReadOnlyList<(string Name, DbScalar Value)>? parameters)
    {
        query = null;
        parameters = null;
        try
        {
            if (json is not { ValueKind: JsonValueKind.Object } value) return false;
            query = JsonSerializer.Deserialize<DbQueryRequest>(value.GetRawText());
            if (query is null || query.MaxRows is < 1 or > DbContractLimits.MaxRows) return false;
            var list = new List<(string, DbScalar)>();
            if (value.TryGetProperty("parameters", out var typed))
            {
                if (typed.ValueKind != JsonValueKind.Object) return false;
                foreach (var property in typed.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(property.Name) || list.Count >= DbContractLimits.MaxColumns)
                        return false;
                    var scalar = JsonSerializer.Deserialize<DbScalar>(property.Value.GetRawText());
                    if (scalar is null || !IsBindable(scalar)) return false;
                    list.Add((property.Name, scalar));
                }
            }
            parameters = list;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException or FormatException)
        {
            return false;
        }
    }

    /// <summary>A parameter must be a whole value: a truncated BLOB or TEXT is a display artefact.</summary>
    private static bool IsBindable(DbScalar scalar) => scalar.Kind switch
    {
        DbScalarKind.Blob => !scalar.BlobValue!.Truncated,
        DbScalarKind.Text => !scalar.TextTruncated,
        DbScalarKind.Integer => long.TryParse(scalar.IntegerValue, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out _),
        _ => true
    };

    /// <summary>
    /// Words that are refused anywhere in a query unless used as a function call (<c>replace(</c>).
    ///
    /// <para>
    /// The real guarantees are elsewhere: the connection is opened read-only, <c>prepare</c> must
    /// consume the whole text as ONE statement, and <c>sqlite3_stmt_readonly</c> must agree it
    /// cannot write. Since the first token must be SELECT or WITH, that one statement is a query
    /// or a CTE-led INSERT/UPDATE/DELETE/REPLACE — SQLite's grammar puts every other statement
    /// kind's keyword FIRST. So transaction control (BEGIN, COMMIT, ROLLBACK, SAVEPOINT, RELEASE)
    /// and ANALYZE can only be identifiers here, and refusing them only broke columns named
    /// <c>begin</c> or <c>release</c>. Kept: the DML verbs (also caught by stmt_readonly, refused
    /// early for a clear message), and the statement kinds stmt_readonly would NOT catch or that
    /// act outside the file — ATTACH/DETACH (reported read-only by SQLite), PRAGMA, VACUUM
    /// (<c>VACUUM INTO</c> writes a new file even on a read-only connection), and DDL.
    /// </para>
    /// </summary>
    private static readonly HashSet<string> ForbiddenWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRAGMA", "ATTACH", "DETACH", "INSERT", "UPDATE", "DELETE", "REPLACE",
        "CREATE", "ALTER", "DROP", "VACUUM", "REINDEX"
    };

    /// <summary>
    /// The first gate: one statement, starting SELECT or WITH, naming no forbidden word except as
    /// a function call. See <see cref="ForbiddenWords"/> for what backs it up.
    /// </summary>
    internal static bool IsSingleReadOnlySelect(string sql)
    {
        var tokens = Tokenize(sql);
        if (tokens is null || tokens.Count == 0) return false;
        var first = tokens[0].Text;
        if (!first.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("WITH", StringComparison.OrdinalIgnoreCase)) return false;
        return !tokens.Any(token => !token.CallsFunction && ForbiddenWords.Contains(token.Text));
    }

    private readonly record struct SqlToken(string Text, bool CallsFunction);

    /// <summary>
    /// Bare words of <paramref name="sql"/>, with every quoted span skipped whole: <c>'…'</c>
    /// strings and <c>"…"</c> / <c>`…`</c> identifiers (each escapes its quote by doubling it),
    /// <c>[…]</c> identifiers (no escape; the first <c>]</c> ends it), and both comment forms.
    /// Skipping them is the point: a <c>'</c> inside <c>[it's]</c> must not open a string that
    /// swallows a following <c>; DELETE</c>. Null for anything unterminated, or for any token after
    /// a statement-ending semicolon. A word directly followed (whitespace aside) by <c>(</c> is
    /// flagged as a function call.
    /// </summary>
    private static List<SqlToken>? Tokenize(string sql)
    {
        var tokens = new List<SqlToken>();
        var token = new StringBuilder();
        var semicolonSeen = false;
        for (var index = 0; index < sql.Length; index++)
        {
            var c = sql[index];
            if (c is '\'' or '"' or '`' or '[')
            {
                Flush(index);
                if (semicolonSeen) return null;
                var close = c == '[' ? ']' : c;
                var doubled = c != '[';
                for (++index; index < sql.Length; index++)
                {
                    if (sql[index] != close) continue;
                    if (doubled && index + 1 < sql.Length && sql[index + 1] == close) { index++; continue; }
                    break;
                }
                if (index >= sql.Length) return null;
            }
            else if (c == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                Flush(index);
                index += 2;
                while (index < sql.Length && sql[index] is not '\r' and not '\n') index++;
            }
            else if (c == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                Flush(index);
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) return null;
                index = end + 1;
            }
            else if (c == ';')
            {
                Flush(index);
                if (semicolonSeen) return null;
                semicolonSeen = true;
            }
            else if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (semicolonSeen) return null;
                token.Append(c);
            }
            else
            {
                if (semicolonSeen && !char.IsWhiteSpace(c)) return null;
                Flush(index);
            }
        }
        Flush(sql.Length);
        return tokens;

        void Flush(int end)
        {
            if (token.Length == 0) return;
            var next = end;
            while (next < sql.Length && char.IsWhiteSpace(sql[next])) next++;
            tokens.Add(new SqlToken(token.ToString(), next < sql.Length && sql[next] == '('));
            token.Clear();
        }
    }

    /// <summary>
    /// Running size of one reply, in bytes of the line the daemon will write: the serialized
    /// empty envelope (<c>{"jsonrpc":"2.0","id":…,"result":{…,"columns":[],"rows":[]…}}</c> plus
    /// the newline) and then each item exactly as the production serializer emits it, plus its
    /// separating comma. Items are measured one by one so nothing is built past the budget.
    /// </summary>
    private sealed class ReplyBudget(object? requestId, object emptyResult)
    {
        private static readonly int RowEnvelopeBytes = JsonRpcProtocol.SerializedUtf8Length(new DbRow([]));
        private long _used = Encoding.UTF8.GetByteCount(JsonRpcProtocol.SerializeResponse(requestId, emptyResult)) + 1;
        // Every cell is measured; serializing each into its own byte[] just to read .Length
        // serialized the whole reply a second time and allocated it again cell by cell.
        private readonly JsonRpcProtocol.Utf8LengthMeter _meter = new();

        /// <summary>Adds one top-level list item (a column, a table) and its comma, if it fits.</summary>
        public bool TryAddItem<T>(T item) => TryReserve(_meter.Measure(item) + 1);

        public Row BeginRow() => new(this);

        private bool TryReserve(long bytes)
        {
            if (_used + bytes > DbContractLimits.MaxResultBytes) return false;
            _used += bytes;
            return true;
        }

        /// <summary>One row being read: cells are added as they come, the row is committed whole.</summary>
        public sealed class Row(ReplyBudget budget)
        {
            // Envelope plus the comma separating it from its neighbour (counted for every row).
            private long _bytes = RowEnvelopeBytes + 1;
            private int _cells;

            public bool TryAddCell(DbScalar cell)
            {
                _bytes += budget._meter.Measure(cell) + (_cells++ > 0 ? 1 : 0);
                return budget._used + _bytes <= DbContractLimits.MaxResultBytes;
            }

            public bool TryCommit() => budget.TryReserve(_bytes);
        }
    }

    /// <summary>A refusal carrying which allowlisted message explains it (never exception text).</summary>
    private sealed class QueryLimitException(string clientMessage = DbErrorMessages.QueryRejected) : Exception
    {
        public string ClientMessage { get; } = clientMessage;
    }
}
