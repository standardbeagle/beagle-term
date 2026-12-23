using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities;

internal sealed partial class DbRpcHandler
{
    /// <summary>
    /// Tables and views with their columns, under the same three bounds as a query: the
    /// interrupting deadline, the serialized reply budget (<see cref="DbContractLimits.MaxResultBytes"/>,
    /// <c>truncated</c> when tables are left out), and <see cref="DbContractLimits.MaxColumns"/> per
    /// table — a wider table is listed with its first columns and <c>columnsTruncated</c>, instead
    /// of one wide table failing the whole schema.
    /// </summary>
    private async Task Schema(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (!TryParseSchema(request.Params, out var schema))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.RequestInvalid, cancellationToken);
            return;
        }

        if (!TryLeaseConnection(client.Id, schema!.ConnectionId, out var lease))
        {
            await WriteConnectionUnavailable(client, request.Id, cancellationToken);
            return;
        }

        DbSchemaResult result;
        using (lease)
        {
            var outcome = RunInterruptible(lease.Connection, cancellationToken,
                token => ReadSchema(lease.Connection, request.Id, token),
                DbErrorMessages.SchemaTimedOut, DbErrorMessages.SchemaRejected);
            if (outcome.Error is { } message)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, message, cancellationToken);
                return;
            }
            result = outcome.Value!;
        }

        await client.WriteResponseAsync(request.Id, result, cancellationToken);
    }

    private static DbSchemaResult ReadSchema(SqliteConnection connection, object? requestId, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT name
                FROM sqlite_schema
                WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
                ORDER BY name COLLATE BINARY
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$limit", DbContractLimits.MaxSchemaObjects + 1);
            using var reader = ExecuteReader(command, cancellationToken);
            while (reader.Read()) names.Add(reader.GetString(0));
        }

        var truncated = names.Count > DbContractLimits.MaxSchemaObjects;
        if (truncated) names.RemoveAt(names.Count - 1);

        var budget = new ReplyBudget(requestId, new DbSchemaResult([], truncated: false));
        var tables = new List<DbTable>(names.Count);
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DbTable table;
            try
            {
                table = ReadTable(connection, name, cancellationToken);
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF)
                is not (SQLitePCL.raw.SQLITE_INTERRUPT or SQLitePCL.raw.SQLITE_NOMEM))
            {
                // One object SQLite cannot describe (a view over a dropped table) is listed
                // without columns rather than failing every other table with it.
                table = new DbTable(name, []);
            }
            if (!budget.TryAddItem(table))
            {
                truncated = true;
                break;
            }
            tables.Add(table);
        }
        return new DbSchemaResult(tables, truncated);
    }

    /// <summary>
    /// The driver waits for another program's lock by itself, 30 s for each statement and asleep, so
    /// neither an interrupt nor the token ends it. Here it waits its shortest, 1 s, and the token is
    /// looked at between two waits.
    /// </summary>
    private static SqliteDataReader ExecuteReader(SqliteCommand command, CancellationToken cancellationToken)
    {
        command.CommandTimeout = 1;
        while (true)
        {
            try
            {
                return command.ExecuteReader();
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF)
                is SQLitePCL.raw.SQLITE_BUSY or SQLitePCL.raw.SQLITE_LOCKED)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static DbTable ReadTable(SqliteConnection connection, string objectName, CancellationToken cancellationToken)
    {
        var columns = new List<DbSchemaColumn>();
        var columnsTruncated = false;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, type, "notnull", pk, dflt_value
            FROM pragma_table_xinfo($name)
            WHERE hidden = 0
            ORDER BY cid
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$name", objectName);
        command.Parameters.AddWithValue("$limit", DbContractLimits.MaxColumns + 1);
        using var reader = ExecuteReader(command, cancellationToken);
        while (reader.Read())
        {
            if (columns.Count == DbContractLimits.MaxColumns)
            {
                columnsTruncated = true;
                break;
            }
            columns.Add(new DbSchemaColumn(
                reader.GetString(0),
                reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1),
                reader.GetInt64(2) == 0,
                reader.GetInt64(3) > 0,
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return new DbTable(objectName, columns, columnsTruncated);
    }

    private static bool TryParseSchema(JsonElement? raw, out DbSchemaRequest? schema)
    {
        schema = null;
        try
        {
            if (raw is not { ValueKind: JsonValueKind.Object } value) return false;
            schema = JsonSerializer.Deserialize<DbSchemaRequest>(value.GetRawText());
            return schema is not null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }
}
