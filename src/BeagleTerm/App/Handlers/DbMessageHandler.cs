using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>Routes the GUI database surface through the selected session bridge.</summary>
internal sealed class DbMessageHandler : IMessageHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveSession;

    public DbMessageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, async sessionId =>
        {
            var resolved = sessionId is null
                ? sessionContextManager.GetLocalContext()
                : sessionContextManager.TryGetContext(sessionId);
            return resolved is BridgeSessionContext context
                ? await context.GetSessionBridgeAsync().ConfigureAwait(false)
                : null;
        })
    {
    }

    internal DbMessageHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveSession)
    {
        _sender = sender;
        _resolveSession = resolveSession;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("db:connect", payload => ForwardAsync<DbConnectRequest, DbConnectResult>(
            "db:connect", payload, (proxy, request) => proxy.ConnectAsync(request)));
        register("db:query", payload => ForwardAsync<DbQueryRequest, DbQueryResult>(
            "db:query", payload, (proxy, request) => proxy.QueryAsync(request)));
        register("db:schema", payload => ForwardAsync<DbSchemaRequest, DbSchemaResult>(
            "db:schema", payload, (proxy, request) => proxy.SchemaAsync(request)));
    }

    private async Task ForwardAsync<TRequest, TResult>(string route, JsonElement payload,
        Func<DbProxy, TRequest, Task<DbProxyResult<TResult>>> invoke)
        where TResult : class
    {
        var correlationId = GetString(payload, "correlationId");
        JsonElement sessionElement = default;
        var hasSessionId = payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("sessionId", out sessionElement);
        var sessionId = hasSessionId && sessionElement.ValueKind == JsonValueKind.String
            ? sessionElement.GetString()
            : null;
        DbProxyResult<TResult> outcome;

        if (hasSessionId && string.IsNullOrWhiteSpace(sessionId))
        {
            outcome = DbProxyResult<TResult>.Failure(new DbProxyError(
                DbProxyErrorKinds.InvalidSession, "Invalid sessionId"));
        }
        else
        {
            try
            {
                var bridge = await _resolveSession(sessionId).ConfigureAwait(false);
                if (bridge is null)
                {
                    outcome = DbProxyResult<TResult>.Failure(new DbProxyError(
                        DbProxyErrorKinds.InvalidSession,
                        sessionId is null ? "No session bridge available" : "Session not found"));
                }
                else
                {
                    var request = DeserializeRequest<TRequest>(payload);
                    outcome = await invoke(new DbProxy(bridge), request).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                outcome = DbProxyResult<TResult>.Failure(new DbProxyError(
                    DbProxyErrorKinds.RequestFailed, "Invalid database request",
                    JsonRpcProtocol.InvalidParams));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[DbMessageHandler] {route} failed: {ex.Message}");
                outcome = DbProxyResult<TResult>.Failure(new DbProxyError(
                    DbProxyErrorKinds.BridgeFailure, "Database bridge request failed"));
            }
        }

        _sender.Send($"{route}:result", new
        {
            result = outcome.Result,
            error = outcome.Error,
            sessionId,
            correlationId
        });
    }

    private static TRequest DeserializeRequest<TRequest>(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        return payload.Deserialize<TRequest>(JsonOptions) ?? throw new JsonException();
    }

    private static string? GetString(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
