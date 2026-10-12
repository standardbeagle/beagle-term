using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.PowerShell.Data;

/// <summary>
/// Manages named database connections and executes parameterized queries.
/// Phase 1 supports SQLite only. All methods return error info in results rather than throwing.
/// </summary>
public sealed class DbService : IDisposable
{
    private readonly ConcurrentDictionary<string, (DbSession Session, DbConnection Connection)> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeSession;

    /// <summary>Maximum rows buffered by <see cref="ExecuteQueryAsync"/>; the result reports truncation.</summary>
    internal int MaxResultRows { get; init; } = 10_000;

    /// <summary>Approximate cap on buffered cell data (strings count 2 bytes/char).</summary>
    internal long MaxResultBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>
    /// Creates a named connection, tests connectivity, and stores it in the registry.
    /// </summary>
    public async Task<DbSession> CreateConnectionAsync(
        string name, DbConnectionConfig config, CancellationToken ct = default)
    {
        if (config.Provider != DbProvider.SQLite)
            throw new NotSupportedException($"Provider {config.Provider} is not yet supported. Only SQLite is available.");

        var connection = new SqliteConnection(config.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var version = connection.ServerVersion;

        var session = new DbSession
        {
            Name = name,
            Config = config,
            Created = DateTime.UtcNow,
            IsConnected = true,
            ServerVersion = version,
        };

        // Close and dispose any existing session with the same name
        if (_sessions.TryRemove(name, out var existing))
            existing.Connection.Dispose();

        _sessions[name] = (session, connection);
        return session;
    }

    /// <summary>
    /// Retrieves a session by name, or null if not found.
    /// </summary>
    public DbSession? GetConnection(string name)
    {
        return _sessions.TryGetValue(name, out var entry) ? entry.Session : null;
    }

    /// <summary>
    /// Returns all stored sessions.
    /// </summary>
    public IReadOnlyList<DbSession> GetAllConnections()
    {
        return _sessions.Values.Select(e => e.Session).ToList();
    }

    /// <summary>
    /// Removes and disposes a session by name.
    /// </summary>
    public void RemoveConnection(string name)
    {
        if (_sessions.TryRemove(name, out var entry))
            entry.Connection.Dispose();

        if (string.Equals(_activeSession, name, StringComparison.OrdinalIgnoreCase))
            _activeSession = null;
    }

    /// <summary>
    /// Sets the active (default) connection by name. Returns false if the session does not exist.
    /// </summary>
    public bool SetActiveConnection(string name)
    {
        if (!_sessions.ContainsKey(name))
            return false;
        _activeSession = name;
        return true;
    }

    /// <summary>
    /// Returns the name of the currently active session, or null if none is set.
    /// </summary>
    public string? GetActiveConnection()
    {
        return _activeSession;
    }

    /// <summary>
    /// Executes a query and returns rows with column metadata.
    /// Returns an error result on failure rather than throwing.
    /// </summary>
    public async Task<DbQueryResult> ExecuteQueryAsync(
        string connectionName, string query, Dictionary<string, object?>? parameters = null, CancellationToken ct = default,
        int? timeoutSeconds = null)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(connectionName, out var entry))
        {
            return new DbQueryResult
            {
                Query = query,
                Error = $"Connection '{connectionName}' not found",
                ExecutionTime = stopwatch.Elapsed,
            };
        }

        // Explicit timeout wins, else the session's configured one; <= 0 means no deadline.
        var timeout = timeoutSeconds ?? entry.Session.Config.TimeoutSeconds;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));
        var token = timeoutCts.Token;

        try
        {
            await using var command = entry.Connection.CreateCommand();
            command.CommandText = query;
            if (timeout > 0)
                command.CommandTimeout = timeout;
            ApplyParameters(command, parameters);

            using var interrupt = InterruptOnCancel(entry.Connection, token);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

            var columns = new List<DbColumn>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                columns.Add(new DbColumn
                {
                    Name = reader.GetName(i),
                    DataType = reader.GetDataTypeName(i),
                    OrdinalPosition = i,
                });
            }

            var rows = new List<Dictionary<string, object?>>();
            string? truncationReason = null;
            long approxBytes = 0;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (rows.Count >= MaxResultRows)
                {
                    truncationReason = $"Result truncated at {MaxResultRows} rows";
                    break;
                }

                // A row that would cross the cap is never buffered — the first one included. The
                // old check exempted row zero, so one large BLOB went through whole and unreported.
                var row = new Dictionary<string, object?>(columns.Count);
                var fits = true;
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    // Sized BEFORE it is read: GetValue copies the whole value into a managed
                    // array, which is the allocation the cap exists to refuse.
                    var pending = PendingValueBytes(reader, i);
                    if (pending > MaxResultBytes - approxBytes)
                    {
                        fits = false;
                        break;
                    }

                    var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    approxBytes += pending >= 0 ? pending : EstimateValueBytes(value);
                    row[columns[i].Name] = value;
                }

                if (!fits || approxBytes > MaxResultBytes)
                {
                    truncationReason = rows.Count == 0
                        ? $"Result truncated: the first row alone exceeds the limit of about {MaxResultBytes} bytes"
                        : $"Result truncated at about {MaxResultBytes} bytes ({rows.Count} rows)";
                    break;
                }
                rows.Add(row);
            }

            stopwatch.Stop();

            return new DbQueryResult
            {
                Columns = columns,
                Rows = rows,
                RowCount = rows.Count,
                Query = query,
                ExecutionTime = stopwatch.Elapsed,
                Truncated = truncationReason is not null,
                TruncationReason = truncationReason,
            };
        }
        catch (Exception ex) when (IsCancellation(ex, token))
        {
            // The caller's own cancellation propagates; only the deadline becomes a result.
            ct.ThrowIfCancellationRequested();
            stopwatch.Stop();
            return new DbQueryResult
            {
                Query = query,
                Error = $"Query timed out after {timeout} seconds",
                ExecutionTime = stopwatch.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return new DbQueryResult
            {
                Query = query,
                Error = ex.Message,
                ExecutionTime = stopwatch.Elapsed,
            };
        }
    }

    /// <summary>
    /// Executes a non-query command (INSERT, UPDATE, DELETE, DDL) and returns the affected row count.
    /// Returns an error result on failure rather than throwing.
    /// </summary>
    public async Task<DbQueryResult> ExecuteNonQueryAsync(
        string connectionName, string query, Dictionary<string, object?>? parameters = null, CancellationToken ct = default,
        int? timeoutSeconds = null)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(connectionName, out var entry))
        {
            return new DbQueryResult
            {
                Query = query,
                IsNonQuery = true,
                Error = $"Connection '{connectionName}' not found",
                ExecutionTime = stopwatch.Elapsed,
            };
        }

        // The same deadline a query gets: explicit, else the session's; <= 0 means none.
        var timeout = timeoutSeconds ?? entry.Session.Config.TimeoutSeconds;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));
        var token = timeoutCts.Token;

        try
        {
            await using var command = entry.Connection.CreateCommand();
            command.CommandText = query;
            if (timeout > 0)
                command.CommandTimeout = timeout;
            ApplyParameters(command, parameters);

            using var interrupt = InterruptOnCancel(entry.Connection, token);
            var affected = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

            stopwatch.Stop();

            return new DbQueryResult
            {
                AffectedRows = affected,
                Query = query,
                IsNonQuery = true,
                ExecutionTime = stopwatch.Elapsed,
            };
        }
        catch (Exception ex) when (IsCancellation(ex, token))
        {
            ct.ThrowIfCancellationRequested();
            stopwatch.Stop();
            return new DbQueryResult
            {
                Query = query,
                IsNonQuery = true,
                Error = $"Statement timed out after {timeout} seconds",
                ExecutionTime = stopwatch.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return new DbQueryResult
            {
                Query = query,
                IsNonQuery = true,
                Error = ex.Message,
                ExecutionTime = stopwatch.Elapsed,
            };
        }
    }

    /// <summary>
    /// Queries sqlite_master for all tables and views with column details.
    /// </summary>
    public async Task<List<DbTable>> GetTablesAsync(
        string connectionName, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(connectionName, out var entry))
            return [];

        var tables = new List<DbTable>();

        // Query sqlite_master for tables and views
        await using var listCmd = entry.Connection.CreateCommand();
        listCmd.CommandText = "SELECT name, type FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite_%' ORDER BY name";

        await using var listReader = await listCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var tableNames = new List<(string Name, string Type)>();
        while (await listReader.ReadAsync(ct).ConfigureAwait(false))
        {
            tableNames.Add((listReader.GetString(0), listReader.GetString(1)));
        }

        foreach (var (tableName, tableType) in tableNames)
        {
            var columns = await GetSqliteColumnsAsync(entry.Connection, tableName, ct).ConfigureAwait(false);

            // Get row count for tables (not views)
            long? rowCount = null;
            if (string.Equals(tableType, "table", StringComparison.OrdinalIgnoreCase))
            {
                await using var countCmd = entry.Connection.CreateCommand();
                // Table name is from sqlite_master, not user input, so quoting is safe here
                countCmd.CommandText = $"SELECT COUNT(*) FROM \"{tableName.Replace("\"", "\"\"")}\"";
                var countResult = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (countResult is long count)
                    rowCount = count;
            }

            tables.Add(new DbTable
            {
                Name = tableName,
                TableType = tableType.ToUpperInvariant(),
                Columns = columns,
                RowCount = rowCount,
            });
        }

        return tables;
    }

    /// <summary>
    /// Returns detailed table metadata including columns, indexes, and foreign keys.
    /// </summary>
    public async Task<DbTable?> GetTableDetailAsync(
        string connectionName, string tableName, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(connectionName, out var entry))
            return null;

        // Verify table exists
        await using var existsCmd = entry.Connection.CreateCommand();
        existsCmd.CommandText = "SELECT type FROM sqlite_master WHERE name = @name AND type IN ('table', 'view')";
        existsCmd.Parameters.Add(new SqliteParameter("@name", tableName));
        var typeResult = await existsCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);

        if (typeResult is not string tableType)
            return null;

        var columns = await GetSqliteColumnsAsync(entry.Connection, tableName, ct).ConfigureAwait(false);

        long? rowCount = null;
        if (string.Equals(tableType, "table", StringComparison.OrdinalIgnoreCase))
        {
            await using var countCmd = entry.Connection.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM \"{tableName.Replace("\"", "\"\"")}\"";
            var countResult = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (countResult is long count)
                rowCount = count;
        }

        return new DbTable
        {
            Name = tableName,
            TableType = tableType.ToUpperInvariant(),
            Columns = columns,
            RowCount = rowCount,
        };
    }

    /// <summary>
    /// Returns indexes for a table.
    /// </summary>
    public async Task<List<DbIndex>> GetIndexesAsync(
        string connectionName, string tableName, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(connectionName, out var entry))
            return [];

        var indexes = new List<DbIndex>();

        await using var indexListCmd = entry.Connection.CreateCommand();
        indexListCmd.CommandText = "SELECT name, \"unique\" FROM pragma_index_list(@table)";
        indexListCmd.Parameters.Add(new SqliteParameter("@table", tableName));

        await using var indexReader = await indexListCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var indexMeta = new List<(string Name, bool IsUnique)>();
        while (await indexReader.ReadAsync(ct).ConfigureAwait(false))
        {
            indexMeta.Add((indexReader.GetString(0), indexReader.GetBoolean(1)));
        }

        // Determine primary key columns for IsPrimaryKey detection
        var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var pkCmd = entry.Connection.CreateCommand();
        pkCmd.CommandText = "SELECT name FROM pragma_table_info(@table) WHERE pk > 0";
        pkCmd.Parameters.Add(new SqliteParameter("@table", tableName));
        await using var pkReader = await pkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await pkReader.ReadAsync(ct).ConfigureAwait(false))
        {
            pkColumns.Add(pkReader.GetString(0));
        }

        foreach (var (indexName, isUnique) in indexMeta)
        {
            await using var infoCmd = entry.Connection.CreateCommand();
            infoCmd.CommandText = "SELECT name FROM pragma_index_info(@index)";
            infoCmd.Parameters.Add(new SqliteParameter("@index", indexName));

            var cols = new List<string>();
            await using var infoReader = await infoCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await infoReader.ReadAsync(ct).ConfigureAwait(false))
            {
                cols.Add(infoReader.GetString(0));
            }

            var isPk = isUnique && cols.Count > 0 && cols.All(c => pkColumns.Contains(c));

            indexes.Add(new DbIndex
            {
                Name = indexName,
                TableName = tableName,
                IsUnique = isUnique,
                IsPrimaryKey = isPk,
                Columns = cols,
            });
        }

        return indexes;
    }

    /// <summary>
    /// Returns foreign keys for a table.
    /// </summary>
    public async Task<List<DbForeignKey>> GetForeignKeysAsync(
        string connectionName, string tableName, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(connectionName, out var entry))
            return [];

        var keys = new List<DbForeignKey>();

        await using var fkCmd = entry.Connection.CreateCommand();
        fkCmd.CommandText = "SELECT id, \"table\", \"from\", \"to\" FROM pragma_foreign_key_list(@table)";
        fkCmd.Parameters.Add(new SqliteParameter("@table", tableName));

        await using var fkReader = await fkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await fkReader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = fkReader.GetInt64(0);
            var refTable = fkReader.GetString(1);
            var fromCol = fkReader.GetString(2);
            var toCol = fkReader.GetString(3);

            keys.Add(new DbForeignKey
            {
                Name = $"fk_{tableName}_{id}",
                TableName = tableName,
                ColumnName = fromCol,
                ReferencedTable = refTable,
                ReferencedColumn = toCol,
            });
        }

        return keys;
    }

    public void Dispose()
    {
        foreach (var (_, connection) in _sessions.Values)
            connection.Dispose();
        _sessions.Clear();
    }

    private const int SqliteInterrupt = 9; // SQLITE_INTERRUPT

    /// <summary>
    /// Interrupts the connection's running statement when <paramref name="token"/> fires.
    /// Microsoft.Data.Sqlite's async methods run synchronously and look at their token only
    /// between steps, so one long statement — a write, or a scan that yields no row — would
    /// otherwise outlive both the deadline and the caller's cancellation.
    /// </summary>
    private static CancellationTokenRegistration InterruptOnCancel(DbConnection connection, CancellationToken token)
        => connection is SqliteConnection { Handle: { } handle }
            ? token.Register(() => SQLitePCL.raw.sqlite3_interrupt(handle))
            : default;

    /// <summary>A cancelled token surfacing as itself, or as the interrupt it triggered.</summary>
    private static bool IsCancellation(Exception ex, CancellationToken token)
        => token.IsCancellationRequested
           && ex is OperationCanceledException or SqliteException { SqliteErrorCode: SqliteInterrupt };

    /// <summary>
    /// The buffered size of the value at <paramref name="ordinal"/> before it is read, or -1 when
    /// it cannot be known up front (not SQLite, or not a variable-length value).
    /// </summary>
    private static long PendingValueBytes(DbDataReader reader, int ordinal)
    {
        if (reader is not SqliteDataReader { Handle: { } statement })
            return -1;

        // Only TEXT and BLOB: asking the byte count of a numeric column converts it in place.
        return SQLitePCL.raw.sqlite3_column_type(statement, ordinal) switch
        {
            SQLitePCL.raw.SQLITE_TEXT => 2L * SQLitePCL.raw.sqlite3_column_bytes(statement, ordinal),
            SQLitePCL.raw.SQLITE_BLOB => SQLitePCL.raw.sqlite3_column_bytes(statement, ordinal),
            _ => -1,
        };
    }

    private static long EstimateValueBytes(object? value) => value switch
    {
        null => 0,
        string s => 2L * s.Length,
        byte[] b => b.Length,
        _ => 8,
    };

    private static void ApplyParameters(DbCommand command, Dictionary<string, object?>? parameters)
    {
        if (parameters is null)
            return;

        foreach (var (key, value) in parameters)
        {
            var param = command.CreateParameter();
            param.ParameterName = key.StartsWith('@') ? key : $"@{key}";
            param.Value = value ?? DBNull.Value;
            command.Parameters.Add(param);
        }
    }

    private static async Task<List<DbColumn>> GetSqliteColumnsAsync(
        DbConnection connection, string tableName, CancellationToken ct)
    {
        var columns = new List<DbColumn>();

        // Pre-fetch table CREATE SQL once for AUTOINCREMENT detection
        string? createSql = null;
        await using var sqlCmd = connection.CreateCommand();
        sqlCmd.CommandText = "SELECT sql FROM sqlite_master WHERE name = @tbl AND type = 'table'";
        var tblParam = sqlCmd.CreateParameter();
        tblParam.ParameterName = "@tbl";
        tblParam.Value = tableName;
        sqlCmd.Parameters.Add(tblParam);
        createSql = await sqlCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;

        var hasAutoIncrement = createSql?.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase) ?? false;

        await using var colCmd = connection.CreateCommand();
        colCmd.CommandText = "SELECT cid, name, type, \"notnull\", dflt_value, pk FROM pragma_table_info(@table) ORDER BY cid";
        var param = colCmd.CreateParameter();
        param.ParameterName = "@table";
        param.Value = tableName;
        colCmd.Parameters.Add(param);

        await using var colReader = await colCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await colReader.ReadAsync(ct).ConfigureAwait(false))
        {
            var cid = colReader.GetInt32(0);
            var colName = colReader.GetString(1);
            var colType = colReader.GetString(2);
            var notNull = colReader.GetBoolean(3);
            var defaultValue = colReader.IsDBNull(4) ? null : colReader.GetString(4);
            var pk = colReader.GetInt32(5);

            // AUTOINCREMENT only applies to single INTEGER PRIMARY KEY columns
            var isAutoIncrement = hasAutoIncrement && pk > 0
                && colType.Equals("INTEGER", StringComparison.OrdinalIgnoreCase);

            columns.Add(new DbColumn
            {
                Name = colName,
                DataType = colType,
                IsNullable = !notNull,
                IsPrimaryKey = pk > 0,
                IsAutoIncrement = isAutoIncrement,
                DefaultValue = defaultValue,
                OrdinalPosition = cid,
            });
        }

        return columns;
    }
}
