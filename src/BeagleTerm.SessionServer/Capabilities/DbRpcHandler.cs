using BeagleTerm.Utilities;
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

    /// <summary>
    /// Process-wide ceiling on SQLite's heap (<c>sqlite3_hard_heap_limit64</c>), set once before
    /// the first db.* open. SQLite holds every value of the current row natively at once and
    /// <c>sqlite3_interrupt</c> cannot stop a single-row SELECT that is already building its
    /// values; the per-value limit (<c>SQLITE_LIMIT_LENGTH</c>) and the column cap bound one row,
    /// and this bounds everything SQLite holds at once — every row, sort and cache of every client.
    /// Past it an allocation fails with SQLITE_NOMEM and the query is refused; the daemon lives.
    ///
    /// <para>
    /// The ceiling scales with the machine: an eighth of the memory the runtime says is available
    /// (<see cref="GCMemoryInfo.TotalAvailableMemoryBytes"/> — physical RAM, or the container's
    /// limit), clamped to [<see cref="MinSqliteHeapLimitBytes"/>, <see cref="MaxSqliteHeapLimitBytes"/>].
    /// The floor is the most one row can legitimately pin — <see cref="DbContractLimits.MaxColumns"/>
    /// x <see cref="DbContractLimits.MaxValueBytes"/> = 256 MiB — plus the page caches
    /// (<see cref="PageCacheKiB"/> x <see cref="DbContractLimits.MaxConnectionsPerClient"/> = 8 MiB
    /// per client), reply budgets and sort space, so a single query the per-value and per-column
    /// limits allow is never refused for memory. What the ceiling bounds is the SUM: several
    /// browsers and clients querying at once share it, and on a 1 GiB remote host that sum is under a
    /// third of RAM, briefly, instead of an OOM kill that takes every PTY with it. The cap keeps a
    /// 64 GiB workstation from handing a hostile query 8 GiB. A fixed 128 MiB used to stand here; it
    /// was below one legal row, and a test that filled an in-memory table hit it in under a second.
    /// </para>
    /// <para>
    /// Process-wide is safe here because the daemon has no other SQLite user: the layout store
    /// (<c>SessionStore</c>) lives in the GUI process, and <c>TranscriptStore</c> is JSONL. If
    /// that changes, a second SQLite user shares this ceiling. The test host shares it too, which
    /// is why the tests that fill it run in a non-parallel collection.
    /// </para>
    /// </summary>
    internal static long SqliteHeapLimitBytes { get; } =
        HeapLimitFor(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>One maximal row (256 columns x 1 MiB) plus browsing overhead.</summary>
    internal const long MinSqliteHeapLimitBytes = 320L * 1024 * 1024;

    /// <summary>No single daemon hands SQLite more than this, however large the machine.</summary>
    internal const long MaxSqliteHeapLimitBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>An eighth of <paramref name="availableBytes"/>, clamped; unknown (≤ 0) gets the floor.</summary>
    internal static long HeapLimitFor(long availableBytes) =>
        availableBytes <= 0
            ? MinSqliteHeapLimitBytes
            : Math.Clamp(availableBytes / 8, MinSqliteHeapLimitBytes, MaxSqliteHeapLimitBytes);

    /// <summary>Page cache per db.* connection, in KiB (<c>PRAGMA cache_size = -N</c>): browsing is read-mostly.</summary>
    private const int PageCacheKiB = 512;

    private static int _heapLimitApplied;

    private readonly ConcurrentDictionary<string, ClientConnections> _connections = new();
    private readonly Func<string, SqliteConnection> _open;
    private readonly TimeProvider _time;
    // How long one query or schema read may run before it is interrupted. Production always uses
    // DefaultQueryTimeout; the size-budget tests widen it so a loaded machine cannot turn the
    // refusal they assert into a timeout (the deadline has its own tests, at the production value).
    private readonly TimeSpan _queryTimeout;
    private readonly QueryDeadlines _deadlines;
    private readonly ITimer _sweepTimer;
    private int _disposed;

    public DbRpcHandler(Func<string, SqliteConnection>? open = null, TimeProvider? time = null,
        TimeSpan? queryTimeout = null, QueryDeadlines? deadlines = null)
    {
        _open = open ?? OpenReadOnly;
        _time = time ?? TimeProvider.System;
        _queryTimeout = queryTimeout ?? DefaultQueryTimeout;
        _deadlines = deadlines ?? new QueryDeadlines();
        _sweepTimer = TimeProvider.System.CreateTimer(CallbackGuard.ForTimer("idle database sweep", m => ServerLog.Log(m), () => SweepIdleConnections()),
            null, SweepInterval, SweepInterval);
        Register(DbCapabilityMethods.Connect, RpcWork.Plumbing, Connect);
        Register(DbCapabilityMethods.Query, RpcWork.Plumbing, Query);
        Register(DbCapabilityMethods.Schema, RpcWork.Plumbing, Schema);
        Register(DbCapabilityMethods.Close, RpcWork.Plumbing, Close);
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
            if (HostFileClassifier.Classify(parameters.Path) != HostFileKind.Regular || !HasSqliteHeader(parameters.Path))
                throw new ArgumentException("Database file must be an existing regular SQLite file.");
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.ConnectInvalid, cancellationToken);
            return;
        }

        // The cap is claimed before opening, and after sweeping this client's idle connections
        // so a forgotten handle does not cost a slot. The claim is a RESERVATION taken under the
        // client's lock, not a count read now and acted on after the slow open: connects are
        // ordered on one chain (DispatchOrdering), but the cap must not depend on that — a
        // stray connectionId on db.connect once gave each connect its own chain, and N of them
        // passed the check together.
        SweepIdleConnections(client.Id);
        var owned = _connections.GetOrAdd(client.Id, _ => new ClientConnections());

        // The classify/sniff above is synchronous file I/O and can outlast the disconnect drain,
        // so this client's cleanup may already have removed its container — and GetOrAdd just
        // made a fresh one under a dead client id, which nothing would ever remove (the idle
        // sweep closes connections, never containers). Cleanup raises its flag before it walks,
        // so a container added after its walk is seen here and taken back out.
        if (client.DisconnectCleanupStarted)
        {
            CleanupClient(client.Id);
            await client.WriteErrorAsync(request.Id, DbErrorCodes.ConnectionUnavailable,
                DbErrorMessages.ConnectionUnavailable, cancellationToken);
            return;
        }

        if (!owned.TryReserve())
        {
            await client.WriteErrorAsync(request.Id, DbErrorCodes.ConnectionLimit,
                DbErrorMessages.ConnectionLimit, cancellationToken);
            return;
        }

        SqliteConnection connection;
        try
        {
            ApplyProcessHeapLimit();
            connection = _open(Path.GetFullPath(parameters.Path));
            ApplyConnectionLimits(connection);
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            owned.CancelReservation();
            await WriteUnavailable(client, request.Id, cancellationToken);
            return;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            owned.CancelReservation();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                DbErrorMessages.OpenFailed, cancellationToken);
            return;
        }
        catch
        {
            owned.CancelReservation();
            throw;
        }

        // The client may have gone while the file was opening: CleanupClient then closed this
        // container, and adding to it would orphan the connection — held open, and on Windows
        // holding the file's lock, until the daemon exits. A closed container refuses the add.
        var connectionId = Guid.NewGuid().ToString("N");
        if (!owned.TryCommit(connectionId, new DbConnectionEntry(connection, _time.GetUtcNow()))
            || Volatile.Read(ref _disposed) != 0)
        {
            if (owned.TryRemove(connectionId, out var orphan)) orphan!.Retire();
            else connection.Dispose();
            await client.WriteErrorAsync(request.Id, DbErrorCodes.ConnectionUnavailable,
                DbErrorMessages.ConnectionUnavailable, cancellationToken);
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
            && entry!.Retire();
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
            || !owned.TryGet(connectionId, out var entry)
            || !entry!.TryLease()) return false;
        lease = new DbConnectionLease(entry, _time);
        return true;
    }

    internal bool OwnsConnection(string clientId, string connectionId) =>
        _connections.TryGetValue(clientId, out var owned) && owned.TryGet(connectionId, out _);

    /// <summary>How many connections a client holds (committed, not reserved). For tests.</summary>
    internal int ConnectionCount(string clientId) =>
        _connections.TryGetValue(clientId, out var owned) ? owned.Count : 0;

    /// <summary>Clients holding a connection container (health, tests). Keyed by client id.</summary>
    internal int ClientContainerCount => _connections.Count;

    /// <summary>Closes every connection (of one client, or of all) unused for the idle window.</summary>
    internal void SweepIdleConnections(string? clientId = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var now = _time.GetUtcNow();
        foreach (var (owner, owned) in _connections)
        {
            if (clientId is not null && owner != clientId) continue;
            owned.SweepIdle(now, DbContractLimits.ConnectionIdleTimeout);
        }
    }

    internal void CleanupClient(string clientId)
    {
        if (!_connections.TryRemove(clientId, out var owned)) return;
        foreach (var entry in owned.Close()) entry.Retire();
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
    /// <c>SQLITE_LIMIT_LENGTH</c> makes SQLite refuse such a value with SQLITE_TOOBIG instead
    /// (<see cref="DbContractLimits.MaxValueBytes"/>). The page cache is kept small so that
    /// <see cref="DbContractLimits.MaxConnectionsPerClient"/> idle connections do not eat the
    /// process heap limit on their own.
    /// </summary>
    private static void ApplyConnectionLimits(SqliteConnection connection)
    {
        if (connection.Handle is not { } handle) return;
        SQLitePCL.raw.sqlite3_limit(handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, DbContractLimits.MaxValueBytes);
        SQLitePCL.raw.sqlite3_exec(handle, $"PRAGMA cache_size = -{PageCacheKiB}");
    }

    /// <summary>
    /// Sets <see cref="SqliteHeapLimitBytes"/> once per process, before the first open. Never
    /// raises a hard limit that is already lower (an argument of -1 reads it without changing it).
    /// </summary>
    internal static void ApplyProcessHeapLimit()
    {
        if (Volatile.Read(ref _heapLimitApplied) != 0) return;
        SQLitePCL.Batteries_V2.Init();
        var current = SQLitePCL.raw.sqlite3_hard_heap_limit64(-1);
        if (current <= 0 || current > SqliteHeapLimitBytes)
            SQLitePCL.raw.sqlite3_hard_heap_limit64(SqliteHeapLimitBytes);
        Volatile.Write(ref _heapLimitApplied, 1);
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

    /// <summary>
    /// One client's connections, plus the reservations of connects still opening, under one lock.
    /// Closing it (the client went) is final: a connect that finishes opening afterwards is
    /// refused its add and disposes what it opened.
    /// </summary>
    private sealed class ClientConnections
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, DbConnectionEntry> _entries = new(StringComparer.Ordinal);
        private int _reserved;
        private bool _closed;

        public int Count
        {
            get { lock (_gate) return _entries.Count; }
        }

        /// <summary>Claims a slot under the cap for a connect about to open. False when full or closed.</summary>
        public bool TryReserve()
        {
            lock (_gate)
            {
                if (_closed || _entries.Count + _reserved >= DbContractLimits.MaxConnectionsPerClient) return false;
                _reserved++;
                return true;
            }
        }

        public void CancelReservation()
        {
            lock (_gate) _reserved--;
        }

        /// <summary>Turns a reservation into a connection. False (the reservation is dropped) once closed.</summary>
        public bool TryCommit(string id, DbConnectionEntry entry)
        {
            lock (_gate)
            {
                _reserved--;
                if (_closed) return false;
                _entries.Add(id, entry);
                return true;
            }
        }

        public bool TryGet(string id, out DbConnectionEntry? entry)
        {
            lock (_gate) return _entries.TryGetValue(id, out entry);
        }

        public bool TryRemove(string id, out DbConnectionEntry? entry)
        {
            lock (_gate) return _entries.Remove(id, out entry);
        }

        /// <summary>Closes every connection unused for <paramref name="idle"/>; disposal happens outside the lock.</summary>
        public void SweepIdle(DateTimeOffset now, TimeSpan idle)
        {
            List<DbConnectionEntry> retired = [];
            lock (_gate)
            {
                foreach (var (id, entry) in _entries.ToArray())
                {
                    if (!entry.TryRetireIfIdle(now, idle)) continue;
                    _entries.Remove(id);
                    retired.Add(entry);
                }
            }
            foreach (var entry in retired) entry.DisposeRetired();
        }

        /// <summary>Marks the container closed and hands back every connection it held.</summary>
        public List<DbConnectionEntry> Close()
        {
            lock (_gate)
            {
                _closed = true;
                var all = _entries.Values.ToList();
                _entries.Clear();
                return all;
            }
        }
    }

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

        /// <summary>Retires the entry if idle and unleased; the caller then calls <see cref="DisposeRetired"/>.</summary>
        public bool TryRetireIfIdle(DateTimeOffset now, TimeSpan idle)
        {
            lock (_gate)
            {
                if (_retired || _leases > 0 || now - _lastUsed < idle) return false;
                _retired = true;
                return true;
            }
        }

        public void DisposeRetired() => connection.Dispose();
    }

    private readonly struct DbConnectionLease(DbConnectionEntry entry, TimeProvider time) : IDisposable
    {
        public SqliteConnection Connection => entry.Connection;
        public void Dispose() => entry?.Release(time.GetUtcNow());
    }
}
