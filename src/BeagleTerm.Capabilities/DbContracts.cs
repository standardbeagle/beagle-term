using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

public static class DbDrivers
{
    public const string Sqlite = "sqlite";
}

public static class DbAccessModes
{
    public const string ReadOnly = "readOnly";
}

public static class DbContractLimits
{
    public const int MaxRows = 1_000;
    public const int MaxColumns = 256;
    public const int MaxSchemaObjects = 1_000;
    public const int MaxBlobBytes = 64 * 1024;
}

public sealed record DbConnectRequest
{
    [JsonConstructor]
    public DbConnectRequest(string path, string driver = DbDrivers.Sqlite, string accessMode = DbAccessModes.ReadOnly)
    {
        // "Absolute on the HOST that runs the query", which this DTO cannot know: it is built on
        // the Windows GUI for a request bound for a Linux daemon as often as not. So both shapes
        // pass here — a fully qualified Windows path, or a POSIX-rooted one — and the daemon,
        // which does know its host, applies the real containment (DbRpcHandler). Checking with
        // Windows semantics alone rejected every WSL/SSH path before it left the GUI.
        if (!IsAbsoluteHostPath(path))
            throw new ArgumentException("Database path must be an absolute host path.", nameof(path));
        if (!string.Equals(driver, DbDrivers.Sqlite, StringComparison.Ordinal))
            throw new ArgumentException("Only the sqlite driver is supported.", nameof(driver));
        if (!string.Equals(accessMode, DbAccessModes.ReadOnly, StringComparison.Ordinal))
            throw new ArgumentException("Only read-only database access is supported.", nameof(accessMode));

        Path = path;
        Driver = driver;
        AccessMode = accessMode;
    }

    [JsonPropertyName("path")] public string Path { get; }
    [JsonPropertyName("driver")] public string Driver { get; }
    [JsonPropertyName("accessMode")] public string AccessMode { get; }

    /// <summary>A fully qualified Windows path, or a POSIX absolute path (rooted, no backslashes).</summary>
    public static bool IsAbsoluteHostPath(string path)
        => !string.IsNullOrWhiteSpace(path)
           && (System.IO.Path.IsPathFullyQualified(path)
               || (path.Length > 1 && path[0] == '/' && !path.Contains('\\')));
}

public sealed record DbConnectResult(
    [property: JsonPropertyName("connectionId")] string ConnectionId);

public sealed record DbQueryRequest
{
    [JsonConstructor]
    public DbQueryRequest(string connectionId, string sql, int maxRows = DbContractLimits.MaxRows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        if (maxRows is < 1 or > DbContractLimits.MaxRows)
            throw new ArgumentOutOfRangeException(nameof(maxRows));
        ConnectionId = connectionId;
        Sql = sql;
        MaxRows = maxRows;
    }

    [JsonPropertyName("connectionId")] public string ConnectionId { get; }
    [JsonPropertyName("sql")] public string Sql { get; }
    [JsonPropertyName("maxRows")] public int MaxRows { get; }
}

public sealed record DbSchemaRequest
{
    [JsonConstructor]
    public DbSchemaRequest(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ConnectionId = connectionId;
    }

    [JsonPropertyName("connectionId")] public string ConnectionId { get; }
}

public sealed record DbColumn(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("declaredType")] string? DeclaredType = null);

public sealed record DbRow(
    [property: JsonPropertyName("values")] IReadOnlyList<DbScalar> Values);

public sealed record DbQueryResult
{
    [JsonConstructor]
    public DbQueryResult(IReadOnlyList<DbColumn> columns, IReadOnlyList<DbRow> rows, bool truncated)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        if (columns.Count > DbContractLimits.MaxColumns) throw new ArgumentOutOfRangeException(nameof(columns));
        if (rows.Count > DbContractLimits.MaxRows) throw new ArgumentOutOfRangeException(nameof(rows));
        if (rows.Any(row => row.Values.Count != columns.Count))
            throw new ArgumentException("Every row must match the column count.", nameof(rows));
        Columns = columns.ToArray();
        Rows = rows.ToArray();
        Truncated = truncated;
    }

    [JsonPropertyName("columns")] public IReadOnlyList<DbColumn> Columns { get; }
    [JsonPropertyName("rows")] public IReadOnlyList<DbRow> Rows { get; }
    [JsonPropertyName("truncated")] public bool Truncated { get; }
}

[JsonConverter(typeof(JsonStringEnumConverter<DbScalarKind>))]
public enum DbScalarKind { Null, Text, Real, Integer, Blob }

public sealed record DbBlob
{
    [JsonConstructor]
    public DbBlob(string base64, int byteLength, bool truncated)
    {
        byte[] payload;
        try { payload = Convert.FromBase64String(base64); }
        catch (FormatException exception) { throw new ArgumentException("Blob payload must be base64.", nameof(base64), exception); }
        if (payload.Length > DbContractLimits.MaxBlobBytes) throw new ArgumentOutOfRangeException(nameof(base64));
        if (byteLength < payload.Length || (!truncated && byteLength != payload.Length))
            throw new ArgumentOutOfRangeException(nameof(byteLength));
        Base64 = base64;
        ByteLength = byteLength;
        Truncated = truncated;
    }

    [JsonPropertyName("base64")] public string Base64 { get; }
    [JsonPropertyName("byteLength")] public int ByteLength { get; }
    [JsonPropertyName("truncated")] public bool Truncated { get; }
}

public sealed record DbScalar
{
    [JsonConstructor]
    public DbScalar(DbScalarKind kind, string? textValue, double? realValue, string? integerValue, DbBlob? blobValue)
    {
        var populated = (textValue is not null ? 1 : 0) + (realValue.HasValue ? 1 : 0)
            + (integerValue is not null ? 1 : 0) + (blobValue is not null ? 1 : 0);
        var matchesKind = kind switch
        {
            DbScalarKind.Null => populated == 0,
            DbScalarKind.Text => textValue is not null && populated == 1,
            DbScalarKind.Real => realValue.HasValue && populated == 1,
            DbScalarKind.Integer => integerValue is not null && populated == 1,
            DbScalarKind.Blob => blobValue is not null && populated == 1,
            _ => false
        };
        if (!matchesKind)
            throw new ArgumentException("Scalar kind must match exactly one typed value.");
        if (kind == DbScalarKind.Integer && !long.TryParse(integerValue,
                System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            throw new ArgumentException("Integer values must be lossless signed 64-bit decimal strings.", nameof(integerValue));
        Kind = kind;
        TextValue = textValue;
        RealValue = realValue;
        IntegerValue = integerValue;
        BlobValue = blobValue;
    }

    // Property-level on purpose: a converter in JsonSerializerOptions.Converters outranks the
    // enum's type-level attribute, and the GUI dispatcher registers a camelCase enum converter,
    // so GUI replies sent "null"/"integer" against the declared "Null"/"Integer" contract (the
    // renderer's scalarKind() lowercases and hid it; the cross-channel E2E did not). Only a
    // property attribute outranks the options list.
    [JsonPropertyName("kind"), JsonConverter(typeof(JsonStringEnumConverter<DbScalarKind>))]
    public DbScalarKind Kind { get; }
    [JsonPropertyName("textValue")] public string? TextValue { get; }
    [JsonPropertyName("realValue")] public double? RealValue { get; }
    [JsonPropertyName("integerValue")] public string? IntegerValue { get; }
    [JsonPropertyName("blobValue")] public DbBlob? BlobValue { get; }

    public static DbScalar Null() => new(DbScalarKind.Null, null, null, null, null);
    public static DbScalar Text(string value) => new(DbScalarKind.Text, value, null, null, null);
    public static DbScalar Real(double value) => new(DbScalarKind.Real, null, value, null, null);
    public static DbScalar Integer(string value) => new(DbScalarKind.Integer, null, null, value, null);
    public static DbScalar Blob(string base64, int byteLength, bool truncated) =>
        new(DbScalarKind.Blob, null, null, null, new DbBlob(base64, byteLength, truncated));
}

public sealed record DbSchemaColumn(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("declaredType")] string? DeclaredType,
    [property: JsonPropertyName("nullable")] bool Nullable,
    [property: JsonPropertyName("primaryKey")] bool PrimaryKey,
    // Always emit defaultValue, even when null: the schema contract distinguishes "no default"
    // (explicit null) from a defaulted column, so it must not be dropped by the transport's
    // global WhenWritingNull policy.
    [property: JsonPropertyName("defaultValue")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? DefaultValue = null);

public sealed record DbTable(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("columns")] IReadOnlyList<DbSchemaColumn> Columns);

public sealed record DbSchemaResult
{
    [JsonConstructor]
    public DbSchemaResult(IReadOnlyList<DbTable> tables, bool truncated)
    {
        ArgumentNullException.ThrowIfNull(tables);
        if (tables.Count > DbContractLimits.MaxSchemaObjects) throw new ArgumentOutOfRangeException(nameof(tables));
        if (tables.Any(table => table.Columns.Count > DbContractLimits.MaxColumns))
            throw new ArgumentOutOfRangeException(nameof(tables));
        Tables = tables.ToArray();
        Truncated = truncated;
    }

    [JsonPropertyName("tables")] public IReadOnlyList<DbTable> Tables { get; }
    [JsonPropertyName("truncated")] public bool Truncated { get; }
}
