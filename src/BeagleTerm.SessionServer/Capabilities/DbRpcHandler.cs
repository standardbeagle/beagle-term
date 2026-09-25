using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The daemon side of db.*: read-only SQLite over connections owned by one client each.
///
/// <para>
/// Trust model is file.*'s, not git.*'s: any absolute path the daemon's uid can read may be
/// opened (see <see cref="DbConnectRequest"/>). What is enforced is shape and size — a regular
/// file with a SQLite header, opened read-only; one read-only SELECT per query; and every bound
/// in <see cref="DbContractLimits"/>, checked before the memory it guards is allocated.
/// </para>
///
/// <para>
/// Connections are DESTROYED, not released, when their client goes (the tmux rule's "watcher, db
/// connection, file watch" class): <see cref="CleanupClient"/> on disconnect, <c>db.close</c> on
/// request, and the idle sweep for whatever a client forgot — a page reload cannot send db.close,
/// and the daemon's client is the GUI's long-lived bridge, so without the sweep a stray handle
/// would hold its file (and, on Windows, its lock) until the GUI exited.
/// </para>
/// </summary>
internal sealed partial class DbRpcHandler : CapabilityHandler, IDisposable
{
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DbConnectionEntry>> _connections = new();
    private readonly Func<string, SqliteConnection> _open;
    private readonly TimeProvider _time;
    private readonly ITimer _sweepTimer;
    private int _disposed;

    public DbRpcHandler(Func<string, SqliteConnection>? open = null, TimeProvider? time = null)
    {
        _open = open ?? OpenReadOnly;
        _time = time ?? TimeProvider.System;
        _sweepTimer = TimeProvider.System.CreateTimer(static state => ((DbRpcHandler)state!).SweepIdleConnections(),
            this, SweepInterval, SweepInterval);
        Register(DbCapabilityMethods.Connect, Connect);
        Register(DbCapabilityMethods.Query, Query);
        Register(DbCapabilityMethods.Schema, Schema);
        Register(DbCapabilityMethods.Close, Close);
    }

    public override string CapabilityId => CapabilityIds.Database;

    public override CapabilityDetails Details { get; } = new([
        new DbDriverAdvertisement(DbDrivers.Sqlite, [DbAccessModes.ReadOnly])
    ]);

    public override Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            SQLitePCL.Batteries_V2.Init();
            return Task.FromResult(SQLitePCL.raw.sqlite3_libversion().utf8_to_string() is not null);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            return Task.FromResult(false);
        }
    }

    private async Task Connect(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        DbConnectRequest parameters;
        try
        {
            parameters = request.Params is { ValueKind: JsonValueKind.Object } value
                ? JsonSerializer.Deserialize<DbConnectRequest>(value.GetRawText())!
                : throw new ArgumentException("Database connection parameters are required.");
            // Type first, WITHOUT opening: a FIFO would block the header sniff forever.
            if (DbFileClassifier.Classify(parameters.Path) != DbFileKind.Regular || !HasSqliteHeader(parameters.Path))
                throw new ArgumentException("Database file must be an existing regular SQLite file.");
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.ConnectInvalid, cancellationToken);
            return;
        }

        // The cap is checked before opening, and after sweeping this client's idle connections
        // so a forgotten handle does not cost a slot. Connects from one client share its default
        // db.* chain (DispatchOrdering), so this check-then-add does not race another connect.
        SweepIdleConnections(client.Id);
        var owned = _connections.GetOrAdd(client.Id, _ => new ConcurrentDictionary<string, DbConnectionEntry>());
        if (owned.Count >= DbContractLimits.MaxConnectionsPerClient)
        {
            await client.WriteErrorAsync(request.Id, DbErrorCodes.ConnectionLimit,
                DbErrorMessages.ConnectionLimit, cancellationToken);
            return;
        }

        SqliteConnection connection;
        try
        {
            connection = _open(Path.GetFullPath(parameters.Path));
            LimitValueLength(connection);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            await WriteUnavailable(client, request.Id, cancellationToken);
            return;
        }
        catch (SqliteException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.OpenFailed, cancellationToken);
            return;
        }

        var connectionId = Guid.NewGuid().ToString("N");
        if (!owned.TryAdd(connectionId, new DbConnectionEntry(connection, _time.GetUtcNow())))
        {
            connection.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                DbErrorMessages.ConnectFailed, cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new DbConnectResult(connectionId), cancellationToken);
    }

    private async Task Close(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        DbCloseRequest? close;
        try
        {
            close = request.Params is { ValueKind: JsonValueKind.Object } value
                ? JsonSerializer.Deserialize<DbCloseRequest>(value.GetRawText())
                : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            close = null;
        }
        if (close is null)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.RequestInvalid, cancellationToken);
            return;
        }

        var closed = _connections.TryGetValue(client.Id, out var owned)
            && owned.TryRemove(close.ConnectionId, out var entry)
            && entry.Retire();
        await client.WriteResponseAsync(request.Id, new DbCloseResult(closed), cancellationToken);
    }

    /// <summary>
    /// Leases a connection this client owns for one request, or reports it gone. The lease keeps
    /// the idle sweep and a concurrent disconnect from disposing it mid-statement; whichever
    /// retires it while leased leaves the dispose to <see cref="DbConnectionLease.Dispose"/>.
    /// </summary>
    private bool TryLeaseConnection(string clientId, string connectionId, out DbConnectionLease lease)
    {
        lease = default;
        if (!_connections.TryGetValue(clientId, out var owned)
            || !owned.TryGetValue(connectionId, out var entry)
            || !entry.TryLease()) return false;
        lease = new DbConnectionLease(entry, _time);
        return true;
    }

    internal bool OwnsConnection(string clientId, string connectionId) =>
        _connections.TryGetValue(clientId, out var owned) && owned.ContainsKey(connectionId);

    /// <summary>Closes every connection (of one client, or of all) unused for the idle window.</summary>
    internal void SweepIdleConnections(string? clientId = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var now = _time.GetUtcNow();
        foreach (var (owner, owned) in _connections)
        {
            if (clientId is not null && owner != clientId) continue;
            foreach (var (id, entry) in owned)
            {
                if (entry.RetireIfIdle(now, DbContractLimits.ConnectionIdleTimeout))
                    owned.TryRemove(new KeyValuePair<string, DbConnectionEntry>(id, entry));
            }
        }
    }

    internal void CleanupClient(string clientId)
    {
        if (!_connections.TryRemove(clientId, out var owned)) return;
        foreach (var entry in owned.Values) entry.Retire();
        owned.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sweepTimer.Dispose();
        foreach (var clientId in _connections.Keys) CleanupClient(clientId);
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            // Opt out of the driver's connection pool: a pooled read-only handle would stay open
            // on the file after Dispose/CleanupClient, keeping a Windows lock that blocks callers
            // from re-opening or deleting the database once the client-scoped handle is released.
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>
    /// SQLite materializes a whole column value natively before any caller can measure it, so a
    /// 1 GB cell — stored, or computed by <c>zeroblob(1e9)</c> — would be built in full.
    /// <c>SQLITE_LIMIT_LENGTH</c> makes SQLite refuse such a value with SQLITE_TOOBIG instead.
    /// </summary>
    private static void LimitValueLength(SqliteConnection connection)
    {
        if (connection.Handle is { } handle)
            SQLitePCL.raw.sqlite3_limit(handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, DbContractLimits.MaxValueBytes);
    }

    private static bool HasSqliteHeader(string path)
    {
        Span<byte> header = stackalloc byte[16];
        // Share read+write: a live SQLite handle (e.g. another connection still open on the file)
        // holds the database with write access, so a FileShare.Read open would fail with a sharing
        // violation. The header sniff must tolerate a concurrently-open database.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // A zero-byte file is a valid, schema-less SQLite database (SQLite writes the 100-byte
        // header lazily on the first schema change), so accept it before the header is present.
        // Safe only because the caller has already established this is a REGULAR file: /dev/null
        // is zero bytes too.
        if (stream.Length == 0) return true;
        return stream.Read(header) == header.Length && header.SequenceEqual(SqliteHeader);
    }

    private static bool IsLoadFailure(Exception exception) =>
        exception is DllNotFoundException or TypeInitializationException or BadImageFormatException
        || exception.InnerException is not null && IsLoadFailure(exception.InnerException);

    private static Task WriteUnavailable(ServerClient client, object? id, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new
            {
                code = CapabilityErrors.CapabilityUnavailable,
                message = CapabilityErrors.UnavailableMessage(CapabilityIds.Database),
                data = new CapabilityUnavailable(CapabilityIds.Database,
                    CapabilityUnavailableReasons.PreconditionsNotMet)
            }
        });
        return client.WriteLineAsync(payload, cancellationToken);
    }

    private static Task WriteConnectionUnavailable(ServerClient client, object? id, CancellationToken cancellationToken) =>
        client.WriteErrorAsync(id, DbErrorCodes.ConnectionUnavailable,
            DbErrorMessages.ConnectionUnavailable, cancellationToken);

    /// <summary>One open connection and who may still touch it.</summary>
    private sealed class DbConnectionEntry(SqliteConnection connection, DateTimeOffset openedAt)
    {
        private readonly object _gate = new();
        private int _leases;
        private bool _retired;
        private DateTimeOffset _lastUsed = openedAt;

        public SqliteConnection Connection => connection;

        public bool TryLease()
        {
            lock (_gate)
            {
                if (_retired) return false;
                _leases++;
                return true;
            }
        }

        public void Release(DateTimeOffset now)
        {
            bool dispose;
            lock (_gate)
            {
                _leases--;
                _lastUsed = now;
                dispose = _retired && _leases == 0;
            }
            if (dispose) connection.Dispose();
        }

        /// <summary>Retires the entry; disposes now unless a request holds it. False if already retired.</summary>
        public bool Retire()
        {
            bool dispose;
            lock (_gate)
            {
                if (_retired) return false;
                _retired = true;
                dispose = _leases == 0;
            }
            if (dispose) connection.Dispose();
            return true;
        }

        public bool RetireIfIdle(DateTimeOffset now, TimeSpan idle)
        {
            lock (_gate)
            {
                if (_retired || _leases > 0 || now - _lastUsed < idle) return false;
                _retired = true;
            }
            connection.Dispose();
            return true;
        }
    }

    private readonly struct DbConnectionLease(DbConnectionEntry entry, TimeProvider time) : IDisposable
    {
        public SqliteConnection Connection => entry.Connection;
        public void Dispose() => entry?.Release(time.GetUtcNow());
    }
}
