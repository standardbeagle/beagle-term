namespace BeagleTerm.PowerShell.Data;

/// <summary>
/// Supported database provider types
/// </summary>
public enum DbProvider
{
    SQLite,
    SqlServer,
    PostgreSQL,
    MySQL,
}

/// <summary>
/// Connection configuration for a database session
/// </summary>
public record DbConnectionConfig
{
    public required DbProvider Provider { get; init; }
    public required string ConnectionString { get; init; }
    public string? Server { get; init; }
    public string? Database { get; init; }
    public int? Port { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public bool Encrypt { get; init; }
    public int TimeoutSeconds { get; init; } = 30;
}

/// <summary>
/// A named database connection session with metadata
/// </summary>
public record DbSession
{
    public required string Name { get; init; }
    public required DbConnectionConfig Config { get; init; }
    public required DateTime Created { get; init; }
    public bool IsConnected { get; init; }
    public string? ServerVersion { get; init; }
}

/// <summary>
/// Column metadata from a database table
/// </summary>
public record DbColumn
{
    public required string Name { get; init; }
    public required string DataType { get; init; }
    public bool IsNullable { get; init; }
    public bool IsPrimaryKey { get; init; }
    public bool IsAutoIncrement { get; init; }
    public string? DefaultValue { get; init; }
    public int? MaxLength { get; init; }
    public int OrdinalPosition { get; init; }
}

/// <summary>
/// Table or view metadata including columns and row count
/// </summary>
public record DbTable
{
    public required string Name { get; init; }
    public string? Schema { get; init; }
    public required string TableType { get; init; }
    public List<DbColumn> Columns { get; init; } = new();
    public long? RowCount { get; init; }
}

/// <summary>
/// Index metadata for a database table
/// </summary>
public record DbIndex
{
    public required string Name { get; init; }
    public required string TableName { get; init; }
    public bool IsUnique { get; init; }
    public bool IsPrimaryKey { get; init; }
    public List<string> Columns { get; init; } = new();
}

/// <summary>
/// Foreign key relationship between tables
/// </summary>
public record DbForeignKey
{
    public required string Name { get; init; }
    public required string TableName { get; init; }
    public required string ColumnName { get; init; }
    public required string ReferencedTable { get; init; }
    public required string ReferencedColumn { get; init; }
}

/// <summary>
/// Result of executing a SQL query or non-query command
/// </summary>
public record DbQueryResult
{
    public List<DbColumn> Columns { get; init; } = new();
    public List<Dictionary<string, object?>> Rows { get; init; } = new();
    public int RowCount { get; init; }
    public int AffectedRows { get; init; }
    public TimeSpan ExecutionTime { get; init; }
    public string? Query { get; init; }
    public bool IsNonQuery { get; init; }
    public string? Error { get; init; }
    /// <summary>True when rows were dropped to stay within the buffered-result cap.</summary>
    public bool Truncated { get; init; }
    public string? TruncationReason { get; init; }
}
