using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>project:*</c> requests to the daemon of the host a session manager runs
/// on (docs/design/left-rail/SPEC.md §6.4). A thin forwarder: the registry, its key rule, its bounds
/// and the repository reads live on each host's daemon. The daemon's <c>project.changed</c> /
/// <c>project.removed</c> broadcasts reach the frontend through <see cref="SmHandler"/>'s router.
///
/// <list type="bullet">
/// <item><c>project:list</c> → <c>project.list {subscribe, window}</c>: the host's projects now, then every change.</item>
/// <item><c>project:identify</c> → <c>project.identify {paths}</c>: the repository each path is in.</item>
/// <item><c>project:pin</c> → <c>project.pin {key | path, pinned}</c>; <c>project:forget</c> → <c>project.forget {key}</c>.</item>
/// </list>
/// Every reply carries the request's ids; a daemon refusal passes on its allowlisted message and reason only.
/// </summary>
internal sealed class ProjectMessageHandler : IMessageHandler
{
    private const int MaxPaths = 64;
    private const int MaxPathChars = 4096;
    private const int MaxKeyChars = 4200;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public ProjectMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("project:list", p => RelayAsync("project:list", "project.list", p,
            _ => new Dictionary<string, object?> { ["subscribe"] = true, ["window"] = true }));
        register("project:identify", p => RelayAsync("project:identify", "project.identify", p, IdentifyArgs));
        register("project:pin", p => RelayAsync("project:pin", "project.pin", p, PinArgs));
        register("project:forget", p => RelayAsync("project:forget", "project.forget", p, ForgetArgs));
    }

    private static string? Str(JsonElement p, string name, int max) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;

    private static Dictionary<string, object?>? IdentifyArgs(JsonElement p)
    {
        if (!p.TryGetProperty("paths", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var paths = new List<string>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || el.GetString() is not { Length: > 0 and <= MaxPathChars } s || s.Contains('\0'))
                return null;
            paths.Add(s);
        }
        return paths.Count is 0 or > MaxPaths ? null : new() { ["paths"] = paths };
    }

    private static Dictionary<string, object?>? PinArgs(JsonElement p)
    {
        var key = Str(p, "key", MaxKeyChars);
        var path = Str(p, "path", MaxPathChars);
        if (key is null && path is null) return null;
        var pinned = !(p.TryGetProperty("pinned", out var v) && v.ValueKind == JsonValueKind.False);
        var args = new Dictionary<string, object?> { ["pinned"] = pinned };
        if (key is not null) args["key"] = key;
        else args["path"] = path;
        return args;
    }

    private static Dictionary<string, object?>? ForgetArgs(JsonElement p) =>
        Str(p, "key", MaxKeyChars) is { } key ? new() { ["key"] = key } : null;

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
                scope.Error("This host does not keep projects yet", "unsupported");
                return;
            }
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", ReasonOf(refusal));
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

    private static string? ReasonOf(JsonRpcError refusal)
        => refusal.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
            && r.GetString() is { Length: > 0 and <= 32 } reason ? reason : null;
}
