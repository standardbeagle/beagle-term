using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.SessionServer.Capabilities;

internal sealed partial class DbRpcHandler : CapabilityHandler, IDisposable
{
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, SqliteConnection>> _connections = new();
    private readonly Func<string, SqliteConnection> _open;
    private int _disposed;

    public DbRpcHandler(Func<string, SqliteConnection>? open = null)
    {
        _open = open ?? OpenReadOnly;
        Register(DbCapabilityMethods.Connect, Connect);
        Register(DbCapabilityMethods.Query, Query);
        Register(DbCapabilityMethods.Schema, Schema);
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
            if (!File.Exists(parameters.Path) || !HasSqliteHeader(parameters.Path))
                throw new ArgumentException("Database file must already exist.");
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "An absolute path to an existing SQLite file and read-only mode are required.", cancellationToken);
            return;
        }

        SqliteConnection connection;
        try
        {
            connection = _open(Path.GetFullPath(parameters.Path));
        }
        catch (Exception ex) when (IsLoadFailure(ex))
        {
            await WriteUnavailable(client, request.Id, cancellationToken);
            return;
        }
        catch (SqliteException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "The database could not be opened as an existing read-only SQLite file.", cancellationToken);
            return;
        }

        var connectionId = Guid.NewGuid().ToString("N");
        var owned = _connections.GetOrAdd(client.Id, _ => new ConcurrentDictionary<string, SqliteConnection>());
        if (!owned.TryAdd(connectionId, connection))
        {
            connection.Dispose();
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, "Database connection failed.", cancellationToken);
            return;
        }

        await client.WriteResponseAsync(request.Id, new DbConnectResult(connectionId), cancellationToken);
    }

    private async Task ResolveConnection(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var connectionId = request.GetParam("connectionId") is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;
        if (connectionId is null || !_connections.TryGetValue(client.Id, out var owned)
            || !owned.ContainsKey(connectionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Database connection is unavailable.", cancellationToken);
            return;
        }

        await client.WriteErrorAsync(request.Id, JsonRpcProtocol.MethodNotFound,
            "Database operation is not implemented.", cancellationToken);
    }

    internal bool OwnsConnection(string clientId, string connectionId) =>
        _connections.TryGetValue(clientId, out var owned) && owned.ContainsKey(connectionId);

    internal void CleanupClient(string clientId)
    {
        if (!_connections.TryRemove(clientId, out var owned)) return;
        foreach (var connection in owned.Values) connection.Dispose();
        owned.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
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

    private static bool HasSqliteHeader(string path)
    {
        Span<byte> header = stackalloc byte[16];
        // Share read+write: a live SQLite handle (e.g. another connection still open on the file)
        // holds the database with write access, so a FileShare.Read open would fail with a sharing
        // violation. The header sniff must tolerate a concurrently-open database.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // A zero-byte file is a valid, schema-less SQLite database (SQLite writes the 100-byte
        // header lazily on the first schema change), so accept it before the header is present.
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
}
