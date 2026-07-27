using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities;

internal sealed partial class DbRpcHandler
{
    private const int QueryTimeoutSeconds = 2;
    private const int MaxTextChars = 64 * 1024;

    private async Task Query(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (!TryParseQuery(request.Params, out var query, out var parameters)
            || !TryGetOwnedConnection(client.Id, query!.ConnectionId, out var connection))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Database connection or query parameters are unavailable.", cancellationToken);
            return;
        }

        if (!IsSingleReadOnlySelect(query.Sql))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Exactly one read-only SELECT statement is required.", cancellationToken);
            return;
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = query.Sql;
            command.CommandTimeout = QueryTimeoutSeconds;
            foreach (var parameter in parameters!) command.Parameters.Add(parameter);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(QueryTimeoutSeconds));
            // Microsoft.Data.Sqlite runs statements synchronously and only checks the token before
            // execution, so a runaway query (e.g. an unbounded recursive CTE) would never observe
            // the timeout. Interrupt the native handle when the deadline fires to abort the running
            // statement, which surfaces as a SqliteException handled below.
            await using var interrupt = timeout.Token.Register(static state =>
            {
                if (state is SqliteConnection c && c.Handle is { } handle)
                    SQLitePCL.raw.sqlite3_interrupt(handle);
            }, connection);
            await using var reader = await command.ExecuteReaderAsync(timeout.Token);
            if (reader.FieldCount > DbContractLimits.MaxColumns)
                throw new QueryLimitException();

            var columns = Enumerable.Range(0, reader.FieldCount)
                .Select(index => new DbColumn(reader.GetName(index), reader.GetDataTypeName(index)))
                .ToArray();
            var rows = new List<DbRow>(Math.Min(query.MaxRows, 128));
            while (rows.Count < query.MaxRows && await reader.ReadAsync(timeout.Token))
            {
                var values = new DbScalar[reader.FieldCount];
                for (var index = 0; index < values.Length; index++)
                    values[index] = ReadScalar(reader, index);
                rows.Add(new DbRow(values));
            }

            var truncated = rows.Count == query.MaxRows && await reader.ReadAsync(timeout.Token);
            await client.WriteResponseAsync(request.Id, new DbQueryResult(columns, rows, truncated), cancellationToken);
        }
        catch (Exception ex) when (ex is SqliteException or QueryLimitException or OperationCanceledException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "The database query was rejected or exceeded its limits.", cancellationToken);
        }
    }

    private bool TryGetOwnedConnection(string clientId, string connectionId, out SqliteConnection connection)
    {
        connection = null!;
        return _connections.TryGetValue(clientId, out var owned)
            && owned.TryGetValue(connectionId, out connection!);
    }

    private static bool TryParseQuery(JsonElement? raw, out DbQueryRequest? query,
        out IReadOnlyList<SqliteParameter>? parameters)
    {
        query = null;
        parameters = null;
        try
        {
            if (raw is not { ValueKind: JsonValueKind.Object } value) return false;
            query = JsonSerializer.Deserialize<DbQueryRequest>(value.GetRawText());
            if (query is null || query.MaxRows is < 1 or > DbContractLimits.MaxRows) return false;
            var list = new List<SqliteParameter>();
            if (value.TryGetProperty("parameters", out var typed))
            {
                if (typed.ValueKind != JsonValueKind.Object) return false;
                foreach (var property in typed.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(property.Name) || list.Count >= DbContractLimits.MaxColumns)
                        return false;
                    var scalar = JsonSerializer.Deserialize<DbScalar>(property.Value.GetRawText());
                    if (scalar is null) return false;
                    list.Add(new SqliteParameter(NormalizeParameterName(property.Name), ScalarValue(scalar)));
                }
            }
            parameters = list;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    private static string NormalizeParameterName(string name) =>
        name[0] is '@' or ':' or '$' ? name : "@" + name;

    private static object ScalarValue(DbScalar scalar) => scalar.Kind switch
    {
        DbScalarKind.Null => DBNull.Value,
        DbScalarKind.Text => scalar.TextValue!,
        DbScalarKind.Real => scalar.RealValue!.Value,
        DbScalarKind.Integer => long.Parse(scalar.IntegerValue!, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture),
        DbScalarKind.Blob when !scalar.BlobValue!.Truncated => Convert.FromBase64String(scalar.BlobValue.Base64),
        _ => throw new ArgumentException("Malformed query parameter.")
    };

    private static DbScalar ReadScalar(SqliteDataReader reader, int index)
    {
        if (reader.IsDBNull(index)) return DbScalar.Null();
        return reader.GetFieldType(index) switch
        {
            var type when type == typeof(long) => DbScalar.Integer(reader.GetInt64(index).ToString(CultureInfo.InvariantCulture)),
            var type when type == typeof(double) => DbScalar.Real(reader.GetDouble(index)),
            var type when type == typeof(byte[]) => ReadBlob(reader, index),
            _ => ReadText(reader.GetString(index))
        };
    }

    private static DbScalar ReadText(string value)
    {
        if (value.Length > MaxTextChars) throw new QueryLimitException();
        return DbScalar.Text(value);
    }

    private static DbScalar ReadBlob(SqliteDataReader reader, int index)
    {
        var length = reader.GetBytes(index, 0, null, 0, 0);
        if (length > int.MaxValue) throw new QueryLimitException();
        var captured = (int)Math.Min(length, DbContractLimits.MaxBlobBytes);
        var bytes = new byte[captured];
        if (captured > 0) reader.GetBytes(index, 0, bytes, 0, captured);
        return DbScalar.Blob(Convert.ToBase64String(bytes), (int)length, length > captured);
    }

    private static bool IsSingleReadOnlySelect(string sql)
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

    private static List<string>? Tokenize(string sql)
    {
        var tokens = new List<string>();
        var token = new StringBuilder();
        var semicolonSeen = false;
        for (var index = 0; index < sql.Length; index++)
        {
            var c = sql[index];
            if (c is '\'' or '"')
            {
                Flush();
                var quote = c;
                for (++index; index < sql.Length; index++)
                {
                    if (sql[index] != quote) continue;
                    if (index + 1 < sql.Length && sql[index + 1] == quote) { index++; continue; }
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
