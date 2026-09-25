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

/// <summary>
/// Every bound the SQLite capability enforces, in one place. They are checked on the daemon
/// BEFORE the memory they guard is allocated (security requirement 2): a cell's length is read
/// from SQLite's own record, not by materializing the value and measuring it.
/// </summary>
public static class DbContractLimits
{
    public const int MaxRows = 1_000;
    public const int MaxColumns = 256;
    public const int MaxSchemaObjects = 1_000;

    /// <summary>Bytes of a BLOB cell returned inline; the rest is reported via <see cref="DbBlob.ByteLength"/>.</summary>
    public const int MaxBlobBytes = 64 * 1024;

    /// <summary>
    /// UTF-8 bytes of a TEXT cell returned inline. A longer value is TRUNCATED on a character
    /// boundary and flagged (<see cref="DbScalar.TextTruncated"/> + <see cref="DbScalar.TextByteLength"/>),
    /// the same shape as a truncated BLOB, rather than failing the whole query.
    /// </summary>
    public const int MaxTextBytes = 64 * 1024;

    /// <summary>
    /// The whole reply's budget: the sum over every returned cell of its captured payload (text
    /// UTF-8 bytes, captured BLOB bytes, 8 per INTEGER/REAL, 0 per NULL). The row that would cross
    /// it is not returned; the reply stops there with <c>truncated = true</c>, exactly like hitting
    /// maxRows. (One row alone is bounded by MaxColumns x the per-cell caps, and a first row is
    /// always returned.)
    /// </summary>
    public const int MaxResultBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Ceiling on any ONE value SQLite may materialize while running a query, set as the
    /// connection's <c>SQLITE_LIMIT_LENGTH</c>. SQLite loads a whole column value natively before
    /// a caller can look at it, so this is the only thing that stops a 1 GB cell (stored, or
    /// computed like <c>zeroblob(1e9)</c>) from being built at all. A query touching a larger
    /// value FAILS; <c>length(x)</c> and <c>substr(x, …)</c> still work on such a column.
    /// </summary>
    public const int MaxValueBytes = 16 * 1024 * 1024;

    /// <summary>
    /// Open connections per daemon client. The daemon's client is the GUI backend's bridge — one
    /// multiplexer for every window of that GUI — not a browser tab, so this is sized for a few
    /// windows each holding a couple of browsers, plus stragglers a reload left for the idle sweep.
    /// </summary>
    public const int MaxConnectionsPerClient = 16;

    /// <summary>A connection unused for this long is closed by the daemon (swept on a timer and on connect).</summary>
    public static readonly TimeSpan ConnectionIdleTimeout = TimeSpan.FromMinutes(10);
}

/// <summary>JSON-RPC error codes specific to db.*; every other db.* failure is InvalidParams.</summary>
public static class DbErrorCodes
{
    /// <summary>
    /// The connectionId is not (or no longer) one this client holds: closed, idle-swept, lost with
    /// a daemon restart, or never this client's. Deliberately one code for all of them — a client
    /// must not be able to tell "someone else's" from "unknown". A caller that still has the path
    /// reconnects.
    /// </summary>
    public const int ConnectionUnavailable = -32020;

    /// <summary>The client already holds <see cref="DbContractLimits.MaxConnectionsPerClient"/> connections.</summary>
    public const int ConnectionLimit = -32021;
}

/// <summary>
/// The complete, fixed set of messages a db.* error may carry. The daemon writes only these; the
/// GUI proxy passes a daemon message through only if it is one of these, so no exception text or
/// path can ride an error to the frontend.
/// </summary>
public static class DbErrorMessages
{
    public const string ConnectInvalid = "An absolute path to an existing regular SQLite file and read-only mode are required.";
    public const string OpenFailed = "The database could not be opened as an existing read-only SQLite file.";
    public const string ConnectionUnavailable = "Database connection is unavailable.";
    public const string ConnectionLimit = "Too many open database connections; close one and retry.";
    public const string RequestInvalid = "Database request parameters are invalid.";
    public const string NotSingleSelect = "Exactly one read-only SELECT statement is required.";
    public const string QueryRejected = "The database query was rejected or exceeded its limits.";
    public const string SchemaRejected = "The database schema was rejected or exceeded its limits.";
    public const string ConnectFailed = "Database connection failed.";

    private static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        ConnectInvalid, OpenFailed, ConnectionUnavailable, ConnectionLimit, RequestInvalid,
        NotSingleSelect, QueryRejected, SchemaRejected, ConnectFailed
    };

    public static bool IsAllowlisted(string? message) => message is not null && All.Contains(message);
}

public sealed record DbConnectRequest
{
    [JsonConstructor]
    public DbConnectRequest(string path, string driver = DbDrivers.Sqlite, string accessMode = DbAccessModes.ReadOnly)
    {
        // "Absolute on the HOST that runs the query", which this DTO cannot know: it is built on
        // the Windows GUI for a request bound for a Linux daemon as often as not. So both shapes
        // pass here — a fully qualified Windows path, or a POSIX-rooted one. Checking with
        // Windows semantics alone rejected every WSL/SSH path before it left the GUI.
        //
        // There is NO containment, here or on the daemon, and none is claimed: db.* has the
        // file.* trust model (AGENTS.md, security requirement 1) — any absolute path the daemon's
        // uid can read is allowed. What the daemon does check (DbRpcHandler.Connect) is that the
        // path names an existing REGULAR file with a SQLite header — not a directory, device or
        // FIFO — and it opens it read-only, never creating it.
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

public sealed record DbCloseRequest
{
    [JsonConstructor]
    public DbCloseRequest(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ConnectionId = connectionId;
    }

    [JsonPropertyName("connectionId")] public string ConnectionId { get; }
}

/// <summary>
/// <c>closed</c> is false for an id this client does not hold — unknown and someone else's answer
/// identically, and closing twice is harmless.
/// </summary>
public sealed record DbCloseResult(
    [property: JsonPropertyName("closed")] bool Closed);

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
    public DbScalar(DbScalarKind kind, string? textValue, double? realValue, string? integerValue, DbBlob? blobValue,
        bool textTruncated = false, int? textByteLength = null)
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
        if (textTruncated || textByteLength is not null)
        {
            // Only a TEXT cell truncates this way, and only with its real length, which must
            // exceed what was returned (the BLOB rule, in UTF-8 bytes).
            if (kind != DbScalarKind.Text || !textTruncated || textByteLength is not { } full
                || full <= System.Text.Encoding.UTF8.GetByteCount(textValue!))
                throw new ArgumentException("Text truncation must carry the value's real byte length.", nameof(textByteLength));
        }
        Kind = kind;
        TextValue = textValue;
        RealValue = realValue;
        IntegerValue = integerValue;
        BlobValue = blobValue;
        TextTruncated = textTruncated;
        TextByteLength = textByteLength;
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

    /// <summary>True when <see cref="TextValue"/> is a prefix of a longer value (see <see cref="DbContractLimits.MaxTextBytes"/>).</summary>
    [JsonPropertyName("textTruncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TextTruncated { get; }

    /// <summary>The full value's UTF-8 byte length; present only when <see cref="TextTruncated"/>.</summary>
    [JsonPropertyName("textByteLength"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TextByteLength { get; }

    public static DbScalar Null() => new(DbScalarKind.Null, null, null, null, null);
    public static DbScalar Text(string value) => new(DbScalarKind.Text, value, null, null, null);
    public static DbScalar TruncatedText(string prefix, int byteLength) =>
        new(DbScalarKind.Text, prefix, null, null, null, textTruncated: true, textByteLength: byteLength);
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
