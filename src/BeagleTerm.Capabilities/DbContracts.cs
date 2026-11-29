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
    /// The whole reply's budget, in bytes of the SERIALIZED JSON-RPC line the daemon writes — the
    /// production serializer's output (<c>JsonRpcProtocol</c>), envelope, column list and every
    /// cell's field names included. Raw payload is the wrong measure: the default encoder turns
    /// <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, quotes, control characters and every non-ASCII
    /// character into 6-byte <c>\uXXXX</c> escapes (an emoji is 12), base64 inflates a BLOB by a
    /// third, and a NULL cell that "costs 0" is still ~50 bytes of <c>{"kind":"Null",…}</c>.
    /// The row that would cross it is not returned; the reply stops there with
    /// <c>truncated = true</c>, exactly like hitting maxRows. A FIRST row that alone crosses it is
    /// refused (<see cref="DbErrorMessages.RowTooLarge"/>) rather than sent.
    ///
    /// <para>
    /// Why 4 MiB: the daemon's socket write has a 10 s send timeout, and a timeout marks the
    /// client faulted — which detaches EVERY session that client holds, not just this query. The
    /// reply shares that one write lock with live PTY output. 4 MiB is 32 Mbit: ~3 s on a 10 Mbit/s
    /// VPN uplink and still inside the timeout at ~4 Mbit/s, where the old 16 MiB needed a
    /// 13 Mbit/s link just to break even. A browser shows a screenful; 1000 rows x 256 small cells
    /// fits, which is the maxRows ceiling anyway.
    /// </para>
    /// </summary>
    public const int MaxResultBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Ceiling on any ONE value SQLite may materialize while running a query, set as the
    /// connection's <c>SQLITE_LIMIT_LENGTH</c>. SQLite loads a whole column value natively before
    /// a caller can look at it, so this is what stops a 1 GB cell (stored, or computed like
    /// <c>zeroblob(1e9)</c>) from being built at all. A query touching a larger value FAILS with
    /// <see cref="DbErrorMessages.ValueTooLarge"/>; <c>length(x)</c> and <c>substr(x, …)</c> still
    /// work on such a column.
    ///
    /// <para>
    /// Why 1 MiB: the browser shows at most 64 KiB of any cell (<see cref="MaxTextBytes"/>,
    /// <see cref="MaxBlobBytes"/>), so a larger value is loaded only to be cut. What matters is
    /// the ROW: SQLite holds every value of the current row at once, and
    /// <see cref="MaxColumns"/> x this limit is the most one row can pin — 256 MiB here, against
    /// 4 GiB at the old 16 MiB. The daemon's process-wide SQLite heap limit
    /// (<c>DbRpcHandler.SqliteHeapLimitBytes</c>) is the hard stop below that; this keeps a single
    /// value from ever being the thing that reaches it.
    /// </para>
    /// </summary>
    public const int MaxValueBytes = 1024 * 1024;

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

    /// <summary>The query ran past its time limit and was interrupted — not a syntax or size refusal.</summary>
    public const string QueryTimedOut = "The database query timed out.";

    /// <summary>Reading the schema ran past its time limit and was interrupted.</summary>
    public const string SchemaTimedOut = "Reading the database schema timed out.";

    /// <summary>More than <see cref="DbContractLimits.MaxColumns"/> result columns (pinned by a test).</summary>
    public const string TooManyColumns = "The query returns more than 256 columns; select at most 256 columns.";

    /// <summary>A single value past <see cref="DbContractLimits.MaxValueBytes"/> (pinned by a test).</summary>
    public const string ValueTooLarge =
        "A value in the result is larger than 1 MiB; select length() or substr() of that column instead.";

    /// <summary>
    /// One row is too big to return: it alone crosses <see cref="DbContractLimits.MaxResultBytes"/>
    /// once serialized, or holding it would pass the daemon's SQLite memory limit.
    /// </summary>
    public const string RowTooLarge = "A result row is too large to return; select fewer or narrower columns.";

    private static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        ConnectInvalid, OpenFailed, ConnectionUnavailable, ConnectionLimit, RequestInvalid,
        NotSingleSelect, QueryRejected, SchemaRejected, ConnectFailed, QueryTimedOut, SchemaTimedOut,
        TooManyColumns, ValueTooLarge, RowTooLarge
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
    /// <remarks>
    /// Each shape is judged by its own rules on every host. <c>Path.IsPathFullyQualified</c> answers
    /// with the RUNNING host's rules, so on a Linux daemon it called <c>/</c> and
    /// <c>/tmp\mixed.sqlite</c> fully qualified and the POSIX guards below never ran.
    /// </remarks>
    public static bool IsAbsoluteHostPath(string path)
        => !string.IsNullOrWhiteSpace(path)
           && (IsFullyQualifiedWindowsPath(path)
               || (path.Length > 1 && path[0] == '/' && !path.Contains('\\')));

    /// <summary>
    /// Windows' "fully qualified", on any host: drive-rooted (<c>C:\x</c>, <c>C:/x</c>) or UNC /
    /// device (<c>\\server\share</c>, <c>\\?\C:\x</c>). A single leading separator is rooted but
    /// drive-relative to Windows, so a POSIX path is never one.
    /// </summary>
    private static bool IsFullyQualifiedWindowsPath(string path)
    {
        static bool IsSep(char c) => c is '\\' or '/';
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSep(path[2]))
            return true;
        return path.Length >= 3 && path[0] == '\\' && IsSep(path[1]) && !IsSep(path[2]);
    }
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
            // Only a TEXT cell truncates this way, and only with its real length. The rule is the
            // daemon's own: a value is truncated exactly when its SOURCE bytes exceed MaxTextBytes,
            // and the prefix is at most MaxTextBytes of them. It is deliberately NOT "full >
            // UTF8.GetByteCount(prefix)": TEXT that is not valid UTF-8 (SQLite stores whatever it is
            // given) decodes with U+FFFD per bad byte, which re-encodes to 3 bytes, so the prefix
            // can re-encode LONGER than the source length it was cut from. That comparison turned
            // every such query into an internal error on the daemon and a malformed response in
            // the GUI proxy. A UTF-16 decode never yields more chars than source bytes, so the
            // prefix's char count is bounded by the cap either way.
            if (kind != DbScalarKind.Text || !textTruncated || textByteLength is not { } full
                || full <= DbContractLimits.MaxTextBytes || textValue!.Length > DbContractLimits.MaxTextBytes)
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

    /// <summary>
    /// A REAL. Finite values are JSON numbers; <c>+Infinity</c>, <c>-Infinity</c> and <c>NaN</c>
    /// (which SQLite stores — <c>1e999</c> overflows to Infinity) are the JSON STRINGS
    /// <c>"Infinity"</c>, <c>"-Infinity"</c> and <c>"NaN"</c>, since JSON has no literal for them
    /// and the default serializer throws on one, failing the whole query. Property-level for the
    /// same reason as <see cref="Kind"/>: it must hold under the daemon's and the GUI's options alike.
    /// </summary>
    [JsonPropertyName("realValue"), JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
    public double? RealValue { get; }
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

/// <summary>
/// One table or view. <see cref="ColumnsTruncated"/> means <see cref="Columns"/> holds only its
/// first <see cref="DbContractLimits.MaxColumns"/> columns; the schema is still returned whole
/// rather than failed because one table is wide.
/// </summary>
public sealed record DbTable(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("columns")] IReadOnlyList<DbSchemaColumn> Columns,
    [property: JsonPropertyName("columnsTruncated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool ColumnsTruncated = false);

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
