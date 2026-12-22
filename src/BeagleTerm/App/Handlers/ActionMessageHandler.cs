using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Relays the frontend's <c>action:*</c> requests to a host daemon's <c>action.*</c> RPCs (docs/features/ui-actions.md).
/// A thin forwarder: which actions there are, whether one applies to a folder, the run, its context and its result are all
/// the daemon's. Its <c>action.changed</c> and <c>action.resulted</c> reach the frontend through <see cref="SmHandler"/>'s
/// router as <c>action:changed</c> / <c>action:resulted</c>.
///
/// <list type="bullet">
/// <item><c>action:list {sessionManagerId, target?, path?}</c> → <c>action.list {subscribe, window, target?, path?}</c>.</item>
/// <item><c>action:run {sessionManagerId, id, context}</c> → <c>action.run</c>: the user chose an action.</item>
/// <item><c>action:remove {sessionManagerId, id}</c> → <c>action.remove</c>.</item>
/// <item><c>action:get {sessionManagerId, runId}</c> → <c>action.get</c>.</item>
/// </list>
/// </summary>
internal sealed class ActionMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 80;
    private const int MaxPathChars = 4096;
    private const int MaxContextChars = 8 * 1024;
    private const int MaxTargetChars = 16;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public ActionMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    private static string? Str(JsonElement p, string name, int max) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s && s.Length <= max ? s : null;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("action:list", p => RelayAsync("action:list", "action.list", p, q =>
        {
            var args = new Dictionary<string, object?> { ["subscribe"] = true };
            if (Str(q, "target", MaxTargetChars) is { } t) args["target"] = t;
            if (Str(q, "path", MaxPathChars) is { } path) args["path"] = path;
            return Window.Into(args);
        }));
        register("action:run", p => RelayAsync("action:run", "action.run", p, q =>
        {
            if (Str(q, "id", MaxIdChars) is not { } id) return null;
            var args = new Dictionary<string, object?> { ["id"] = id };
            if (q.TryGetProperty("context", out var c))
            {
                if (c.ValueKind != JsonValueKind.Object || c.GetRawText().Length > MaxContextChars) return null;
                args["context"] = c.Clone();
            }
            return Window.Into(args);
        }));
        register("action:remove", p => RelayAsync("action:remove", "action.remove", p, q =>
            Str(q, "id", MaxIdChars) is { } id ? Window.Into(new Dictionary<string, object?> { ["id"] = id }) : null));
        register("action:get", p => RelayAsync("action:get", "action.get", p, q =>
            Str(q, "runId", MaxIdChars) is { } runId ? new Dictionary<string, object?> { ["runId"] = runId } : null));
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
                scope.Error("This host does not offer actions yet", "unsupported");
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
