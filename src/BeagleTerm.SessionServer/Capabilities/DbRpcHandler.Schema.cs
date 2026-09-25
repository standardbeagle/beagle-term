using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities;

internal sealed partial class DbRpcHandler
{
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

        using var held = lease;
        var connection = lease.Connection;
        try
        {
            var names = new List<string>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT name
                    FROM sqlite_schema
                    WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
                    ORDER BY name COLLATE BINARY
                    LIMIT $limit
                    """;
                command.Parameters.AddWithValue("$limit", DbContractLimits.MaxSchemaObjects + 1);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
            }

            var truncated = names.Count > DbContractLimits.MaxSchemaObjects;
            if (truncated) names.RemoveAt(names.Count - 1);
            var tables = new List<DbTable>(names.Count);
            foreach (var name in names)
                tables.Add(new DbTable(name, await ReadColumns(connection, name, cancellationToken)));

            await client.WriteResponseAsync(request.Id, new DbSchemaResult(tables, truncated), cancellationToken);
        }
        catch (Exception ex) when (ex is SqliteException or SchemaLimitException or OperationCanceledException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.SchemaRejected, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<DbSchemaColumn>> ReadColumns(
        SqliteConnection connection, string objectName, CancellationToken cancellationToken)
    {
        var columns = new List<DbSchemaColumn>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, type, "notnull", pk, dflt_value
            FROM pragma_table_xinfo($name)
            WHERE hidden = 0
            ORDER BY cid
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$name", objectName);
        command.Parameters.AddWithValue("$limit", DbContractLimits.MaxColumns + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (columns.Count == DbContractLimits.MaxColumns) throw new SchemaLimitException();
            columns.Add(new DbSchemaColumn(
                reader.GetString(0),
                reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? null : reader.GetString(1),
                reader.GetInt64(2) == 0,
                reader.GetInt64(3) > 0,
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return columns;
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

    private sealed class SchemaLimitException : Exception;
}
