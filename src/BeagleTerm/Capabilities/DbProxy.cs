using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Capabilities;

/// <summary>Thin GUI-side proxy for database capability RPCs.</summary>
internal sealed class DbProxy
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ISessionBridge _bridge;

    public DbProxy(ISessionBridge bridge) => _bridge = bridge;

    public Task<DbProxyResult<DbConnectResult>> ConnectAsync(DbConnectRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<DbConnectRequest, DbConnectResult>(DbCapabilityMethods.Connect, request, cancellationToken);

    public Task<DbProxyResult<DbQueryResult>> QueryAsync(DbQueryRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<DbQueryRequest, DbQueryResult>(DbCapabilityMethods.Query, request, cancellationToken);

    public Task<DbProxyResult<DbSchemaResult>> SchemaAsync(DbSchemaRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<DbSchemaRequest, DbSchemaResult>(DbCapabilityMethods.Schema, request, cancellationToken);

    public Task<DbProxyResult<DbCloseResult>> CloseAsync(DbCloseRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<DbCloseRequest, DbCloseResult>(DbCapabilityMethods.Close, request, cancellationToken);

    private async Task<DbProxyResult<TResult>> InvokeAsync<TRequest, TResult>(
        string method, TRequest request, CancellationToken cancellationToken)
        where TResult : class
    {
        var response = await _bridge.SendRequestAsync(method, request, cancellationToken)
            .ConfigureAwait(false);
        if (response.Error is { } error)
        {
            if (error.Code == CapabilityErrors.CapabilityUnavailable)
            {
                return DbProxyResult<TResult>.Failure(new DbProxyError(
                    DbProxyErrorKinds.CapabilityUnavailable,
                    CapabilityErrors.UnavailableMessage(CapabilityIds.Database),
                    error.Code,
                    new CapabilityUnavailable(CapabilityIds.Database,
                        CapabilityUnavailableReasons.PreconditionsNotMet)));
            }

            // The daemon's text reaches the frontend only if it is one of the fixed db.* messages
            // (DbErrorMessages) — "exactly one read-only SELECT" is worth showing a user; anything
            // else collapses to the generic line. The kind tells a caller holding the path that a
            // reconnect will fix it (closed, idle-swept, or lost with a daemon restart).
            var kind = error.Code == DbErrorCodes.ConnectionUnavailable
                ? DbProxyErrorKinds.ConnectionUnavailable
                : DbProxyErrorKinds.RequestFailed;
            var message = DbErrorMessages.IsAllowlisted(error.Message) ? error.Message : "Database request failed";
            return DbProxyResult<TResult>.Failure(new DbProxyError(kind, message, error.Code));
        }

        try
        {
            if (response.Result is not { ValueKind: JsonValueKind.Object } result)
                throw new JsonException();
            var typed = result.Deserialize<TResult>(JsonOptions)
                ?? throw new JsonException();
            return DbProxyResult<TResult>.Success(typed);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return DbProxyResult<TResult>.Failure(new DbProxyError(
                DbProxyErrorKinds.MalformedResponse, "Malformed database response"));
        }
    }
}

internal static class DbProxyErrorKinds
{
    public const string CapabilityUnavailable = "capabilityUnavailable";
    public const string RequestFailed = "requestFailed";
    public const string ConnectionUnavailable = "connectionUnavailable";
    public const string MalformedResponse = "malformedResponse";
    public const string InvalidSession = "invalidSession";
    public const string BridgeFailure = "bridgeFailure";
}

internal sealed record DbProxyError(
    string Kind,
    string Message,
    int? RpcCode = null,
    CapabilityUnavailable? Details = null);

internal sealed record DbProxyResult<TResult>(TResult? Result, DbProxyError? Error)
    where TResult : class
{
    public static DbProxyResult<TResult> Success(TResult result) => new(result, null);
    public static DbProxyResult<TResult> Failure(DbProxyError error) => new(null, error);
}
