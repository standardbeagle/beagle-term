using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>check:*</c> requests to the owning daemon's <c>check.*</c> RPCs
/// (docs/features/checks.md). A thin forwarder: recognising a build, parsing its output and keeping the
/// record all happen on the daemon of the host that ran it. The daemon's <c>check.changed</c> broadcast
/// reaches the frontend through <see cref="SmHandler"/>'s notification router, stamped with the session
/// manager.
///
/// <list type="bullet">
/// <item><c>check:list {sessionManagerId, repoRoot?}</c> → <c>check.list {subscribe:true}</c>: what the host
/// holds now, and every later change for as long as this window is connected to it.</item>
/// <item><c>check:get {sessionManagerId, id}</c> → <c>check.get</c>: one run with its diagnostics.</item>
/// </list>
/// </summary>
internal sealed class CheckMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 64;
    private const int MaxPathChars = 1024;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public CheckMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("check:list", HandleListAsync);
        register("check:get", HandleGetAsync);
    }

    private (string? SessionManagerId, ReplyScope Scope) Begin(string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        return (sessionManagerId, scope);
    }

    private static string? Str(JsonElement payload, string name, int max)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && el.GetString() is { Length: > 0 } s && s.Length <= max ? s : null;

    private async Task HandleListAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("check:list", payload);
        var rpc = new Dictionary<string, object?> { ["subscribe"] = true };
        if (Str(payload, "repoRoot", MaxPathChars) is { } repo) rpc["repoRoot"] = repo;
        var reply = await _pipeline.SendAsync(sessionManagerId, "check.list", rpc, scope);
        if (Finish(reply, scope, "check.list") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["runs"] = result.TryGetProperty("runs", out var r) ? r.Clone() : null,
            ["daemonInstanceId"] = result.TryGetProperty("daemonInstanceId", out var d) ? d.Clone() : null,
        });
    }

    private async Task HandleGetAsync(JsonElement payload)
    {
        var (sessionManagerId, scope) = Begin("check:get", payload);
        if (Str(payload, "id", MaxIdChars) is not { } id)
        {
            scope.Error("Missing 'id'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, "check.get", new Dictionary<string, object?> { ["id"] = id }, scope);
        if (Finish(reply, scope, "check.get") is not { } result) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sessionManagerId"] = sessionManagerId,
            ["run"] = result.TryGetProperty("run", out var r) ? r.Clone() : null,
        });
    }

    /// <summary>The result, or null after answering a refusal or an empty reply on <paramref name="scope"/>.</summary>
    private static JsonElement? Finish(BridgeReply reply, ReplyScope scope, string rpcMethod)
    {
        if (reply.Answered) return null;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == -32601)
            {
                scope.Error("This host does not report checks yet", "unsupported");
                return null;
            }
            var reason = refusal.Data is { ValueKind: JsonValueKind.Object } data
                && data.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                && r.GetString() is { Length: > 0 and <= 32 } s ? s : null;
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", reason);
            return null;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return null;
        }
        return result;
    }
}
