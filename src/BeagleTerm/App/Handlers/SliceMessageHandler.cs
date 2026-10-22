using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>slice:*</c> — a host's slice of the user's workspaces, relayed to the daemon that owns it
/// (<c>workspace.*</c>). The host is named by a session manager on it; nothing here knows which
/// transport reaches it. The GUI keeps no copy that can disagree: every write carries the version
/// the caller read, and a stale one comes back as <c>version-conflict</c> with the current row.
/// </summary>
internal sealed class SliceMessageHandler : IMessageHandler
{
    private sealed record Route(string RpcMethod, string[] Fields);

    // Only these fields cross, so a caller cannot smuggle an unrelated parameter into a daemon method.
    private static readonly IReadOnlyDictionary<string, Route> Routes = new Dictionary<string, Route>(StringComparer.Ordinal)
    {
        ["slice:host"] = new("workspace.hostId", []),
        ["slice:workspaces"] = new("workspace.list", []),
        ["slice:rows"] = new("workspace.slice.list", ["workspaceId"]),
        ["slice:get"] = new("workspace.slice.get", ["workspaceId", "key"]),
        ["slice:put"] = new("workspace.slice.put", ["workspaceId", "key", "expectedVersion", "value"]),
        ["slice:delete"] = new("workspace.slice.delete", ["workspaceId", "key", "expectedVersion"]),
    };

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;

    public SliceMessageHandler(MessageSender sender, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        // No notification forwarding: slice calls are request/response only.
        _pipeline = new BridgeRequestPipeline(routes, (_, _) => { }, nameof(SliceMessageHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        foreach (var (message, route) in Routes)
            register(message, payload => RelayAsync(message, route, payload));
    }

    private async Task RelayAsync(string message, Route route, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId;
        var scope = ReplyScope.ForMethod(_sender, message, ids).WithErrorContext("sessionManagerId", sessionManagerId);

        var rpcParams = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in route.Fields)
            if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(field, out var value))
                rpcParams[field] = value.Clone();

        var reply = await _pipeline.SendAsync(sessionManagerId, route.RpcMethod, rpcParams, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            // The daemon's reasons (version-conflict with the current row, too-large, full) are its own
            // allowlisted text and data; they are what lets the caller merge and retry.
            var data = reply.Refusal!.Data is { ValueKind: JsonValueKind.Object } d ? Fields(d) : null;
            var code = data is not null && data.TryGetValue("reason", out var r) && r is JsonElement { ValueKind: JsonValueKind.String } re
                ? re.GetString() : null;
            scope.Error(reply.Refusal.Message ?? $"{route.RpcMethod} failed", code, data);
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult(route.RpcMethod));
            return;
        }
        var fields = Fields(result);
        fields["sessionManagerId"] = sessionManagerId;
        scope.Result(fields);
    }

    private static Dictionary<string, object?> Fields(JsonElement obj)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject()) fields[p.Name] = p.Value.Clone();
        return fields;
    }
}
