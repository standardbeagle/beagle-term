using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>status:*</c> requests to a host daemon's <c>status.*</c> RPCs (docs/features/status-items.md).
/// A thin forwarder: the items, their owners, the configured runs and what a run shows are all the daemon's. The daemon's
/// <c>status.changed</c> broadcast reaches the frontend through <see cref="SmHandler"/>'s router as <c>status:changed</c>.
///
/// <list type="bullet">
/// <item><c>status:list {sessionManagerId}</c> → <c>status.list {subscribe, window}</c>: the host's items now, then each change.</item>
/// <item><c>status:configure {sessionManagerId, items}</c> → <c>status.configure</c>: this window's configured commands for that host.</item>
/// <item><c>status:run {sessionManagerId, id}</c> → <c>status.run</c>: a configured item was clicked.</item>
/// </list>
/// </summary>
internal sealed class StatusMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 80;
    private const int MaxItemsChars = 64 * 1024;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public StatusMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("status:list", p => RelayAsync("status:list", "status.list", p,
            _ => Window.Into(new Dictionary<string, object?> { ["subscribe"] = true })));
        register("status:configure", p => RelayAsync("status:configure", "status.configure", p, q =>
            q.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                && items.GetRawText().Length <= MaxItemsChars
                ? Window.Into(new Dictionary<string, object?> { ["items"] = items.Clone() })
                : null));
        register("status:run", p => RelayAsync("status:run", "status.run", p, q =>
            q.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 and <= MaxIdChars } s
                ? Window.Into(new Dictionary<string, object?> { ["id"] = s })
                : null));
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload,
        Func<JsonElement, Dictionary<string, object?>?> argsOf)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (argsOf(payload) is not { } args)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == JsonRpcProtocol.MethodNotFound)
            {
                scope.Error("This host does not show status-bar items yet", "unsupported");
                return;
            }
            var reason = refusal.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                && r.GetString() is { Length: > 0 and <= 32 } s ? s : null;
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", reason);
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        var payloadOut = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        foreach (var prop in result.EnumerateObject())
            if (prop.Name != "sessionManagerId") payloadOut[prop.Name] = prop.Value.Clone();
        scope.Result(payloadOut);
    }
}
