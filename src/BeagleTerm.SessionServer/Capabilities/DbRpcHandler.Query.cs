using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BeagleTerm.SessionServer.Capabilities;

internal sealed partial class DbRpcHandler
{
    private const int QueryTimeoutSeconds = 2;
    private const int FixedCellBytes = sizeof(long);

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
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(QueryTimeoutSeconds));
            // sqlite3_step runs synchronously; only an interrupt of the native handle stops a
            // runaway statement (an unbounded recursive CTE) mid-step. It surfaces as
            // SQLITE_INTERRUPT from the step below.
            await using var interrupt = timeout.Token.Register(static state =>
            {
                if (state is SqliteConnection c && c.Handle is { } handle)
                    raw.sqlite3_interrupt(handle);
            }, lease.Connection);

            try
            {
                result = Execute(lease.Connection, query, parameters!, timeout.Token);
            }
            catch (Exception ex) when (ex is QueryLimitException or OperationCanceledException)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    DbErrorMessages.QueryRejected, cancellationToken);
                return;
            }
        }

        await client.WriteResponseAsync(request.Id, result, cancellationToken);
    }

    /// <summary>
    /// Prepares and steps the statement on the connection's raw handle rather than through
    /// <see cref="SqliteDataReader"/>, because the reader has no way to ask a cell's size without
    /// copying it: <c>GetString</c> decodes the whole value, and <c>GetBytes(i, 0, null, 0, 0)</c>
    /// — which looks like a length query — materializes the entire BLOB into a managed array
    /// unless the table's rowid is also in the result set. Here every TEXT/BLOB cell's length
    /// comes from <c>sqlite3_column_bytes</c>, and only the capped prefix is copied out of
    /// SQLite's buffer.
    /// </summary>
    private static DbQueryResult Execute(SqliteConnection connection, DbQueryRequest query,
        IReadOnlyList<(string Name, DbScalar Value)> parameters, CancellationToken cancellationToken)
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

            var fieldCount = raw.sqlite3_column_count(statement);
            if (fieldCount > DbContractLimits.MaxColumns) throw new QueryLimitException();
            var columns = new DbColumn[fieldCount];
            for (var index = 0; index < fieldCount; index++)
            {
                var declared = raw.sqlite3_column_decltype(statement, index).utf8_to_string();
                columns[index] = new DbColumn(raw.sqlite3_column_name(statement, index).utf8_to_string() ?? "",
                    string.IsNullOrEmpty(declared) ? null : declared);
            }

            var rows = new List<DbRow>(Math.Min(query.MaxRows, 128));
            long budgetUsed = 0;
            var truncated = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                rc = raw.sqlite3_step(statement);
                if (rc == raw.SQLITE_DONE) break;
                if (rc != raw.SQLITE_ROW) throw new QueryLimitException();   // TOOBIG, INTERRUPT, ...
                if (rows.Count == query.MaxRows) { truncated = true; break; }

                var values = new DbScalar[fieldCount];
                long rowBytes = 0;
                for (var index = 0; index < fieldCount; index++)
                    values[index] = ReadCell(statement, index, ref rowBytes);

                // The row that would cross the budget is not returned. A first row always is —
                // it is itself bounded by MaxColumns x the per-cell caps.
                if (rows.Count > 0 && budgetUsed + rowBytes > DbContractLimits.MaxResultBytes)
                {
                    truncated = true;
                    break;
                }
                budgetUsed += rowBytes;
                rows.Add(new DbRow(values));
            }

            return new DbQueryResult(columns, rows, truncated);
        }
    }

    private static DbScalar ReadCell(sqlite3_stmt statement, int index, ref long rowBytes)
    {
        switch (raw.sqlite3_column_type(statement, index))
        {
            case raw.SQLITE_NULL:
                return DbScalar.Null();
            case raw.SQLITE_INTEGER:
                rowBytes += FixedCellBytes;
                return DbScalar.Integer(raw.sqlite3_column_int64(statement, index).ToString(CultureInfo.InvariantCulture));
            case raw.SQLITE_FLOAT:
                rowBytes += FixedCellBytes;
                return DbScalar.Real(raw.sqlite3_column_double(statement, index));
            case raw.SQLITE_TEXT:
            {
                // column_text first: it converts a UTF-16 database's value to UTF-8 in place, so
                // the span below is UTF-8 whatever the file's encoding. Neither call copies into
                // managed memory; the span is SQLite's own buffer.
                raw.sqlite3_column_text(statement, index);
                var bytes = raw.sqlite3_column_blob(statement, index);
                if (bytes.Length <= DbContractLimits.MaxTextBytes)
                {
                    rowBytes += bytes.Length;
                    return DbScalar.Text(Encoding.UTF8.GetString(bytes));
                }
                var cut = Utf8Boundary(bytes, DbContractLimits.MaxTextBytes);
                rowBytes += cut;
                return DbScalar.TruncatedText(Encoding.UTF8.GetString(bytes[..cut]), bytes.Length);
            }
            default:
            {
                var bytes = raw.sqlite3_column_blob(statement, index);
                var captured = Math.Min(bytes.Length, DbContractLimits.MaxBlobBytes);
                rowBytes += captured;
                return DbScalar.Blob(Convert.ToBase64String(bytes[..captured]), bytes.Length,
                    bytes.Length > captured);
            }
        }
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
    /// The first gate: one statement, starting SELECT or WITH, naming no writing or
    /// connection-altering keyword anywhere. SQLite's own <c>sqlite3_stmt_readonly</c> and the
    /// read-only open back it up; this one exists so a rejection is immediate and explicit.
    /// </summary>
    internal static bool IsSingleReadOnlySelect(string sql)
    {
        var tokens = Tokenize(sql);
        if (tokens is null || tokens.Count == 0) return false;
        var first = tokens[0];
        if (!first.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("WITH", StringComparison.OrdinalIgnoreCase)) return false;
        string[] forbidden = ["PRAGMA", "ATTACH", "DETACH", "INSERT", "UPDATE", "DELETE", "REPLACE",
            "CREATE", "ALTER", "DROP", "VACUUM", "REINDEX", "ANALYZE", "BEGIN", "COMMIT", "ROLLBACK",
            "SAVEPOINT", "RELEASE"];
        return !tokens.Any(token => forbidden.Contains(token, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Bare words of <paramref name="sql"/>, with every quoted span skipped whole: <c>'…'</c>
    /// strings and <c>"…"</c> / <c>`…`</c> identifiers (each escapes its quote by doubling it),
    /// <c>[…]</c> identifiers (no escape; the first <c>]</c> ends it), and both comment forms.
    /// Skipping them is the point: a <c>'</c> inside <c>[it's]</c> must not open a string that
    /// swallows a following <c>; DELETE</c>. Null for anything unterminated, or for any token after
    /// a statement-ending semicolon.
    /// </summary>
    private static List<string>? Tokenize(string sql)
    {
        var tokens = new List<string>();
        var token = new StringBuilder();
        var semicolonSeen = false;
        for (var index = 0; index < sql.Length; index++)
        {
            var c = sql[index];
            if (c is '\'' or '"' or '`' or '[')
            {
                Flush();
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
                Flush();
                index += 2;
                while (index < sql.Length && sql[index] is not '\r' and not '\n') index++;
            }
            else if (c == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                Flush();
                var end = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) return null;
                index = end + 1;
            }
            else if (c == ';')
            {
                Flush();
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
                Flush();
            }
        }
        Flush();
        return tokens;

        void Flush()
        {
            if (token.Length == 0) return;
            tokens.Add(token.ToString());
            token.Clear();
        }
    }

    private sealed class QueryLimitException : Exception;
}
