using System.Text.Json;
using BeagleTerm.Acp;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// An <c>/acp</c> chat's permission level, from the desktop window's chat header and from a paired phone:
/// <c>acp:setPermission {sessionId, level, sessionManagerId?}</c> → the host's <c>acp.setPermission</c>, and
/// <c>acp:permissions {sessionManagerId?}</c> → its <c>acp.permissions</c> (every running chat and its level, for the
/// phone's list). Routed like every host request (<see cref="BridgeRequestPipeline"/>): the named session manager's or
/// route's host, else this computer's daemon — so the phone names a host by its route id, and the desktop by the chat's
/// own session manager.
///
/// <para>
/// Nothing is decided here. The host decides who may set what (<c>AcpPermissionAuthority</c>: Allow all is a window's
/// only), and every request carries this backend's window declaration so the host knows it is talking to the user — on
/// the web host, a REMOTE window, whose device gate has already required the Full terminal scope for Allow all
/// (<c>DeviceGate.Refuse</c>).
/// </para>
/// </summary>
internal sealed class AcpPermissionMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 128;

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public AcpPermissionMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("acp:setPermission", p => RelayAsync("acp:setPermission", "acp.setPermission", p, SetArgs));
        register("acp:permissions", p => RelayAsync("acp:permissions", "acp.permissions", p, _ => Window.Params()));
        // BeagleTerm's reviews: the user's standing answers, made in the chat and listed in Settings.
        register("acp:reviewRule", p => RelayAsync("acp:reviewRule", "acp.reviewRule", p, j => Args(j, "sessionId", "permissionId", "answer")));
        register("acp:reviewRules", p => RelayAsync("acp:reviewRules", "acp.reviewRules", p, _ => Window.Params()));
        register("acp:removeReviewRule", p => RelayAsync("acp:removeReviewRule", "acp.removeReviewRule", p, j => Args(j, "id")));
    }

    /// <summary>The named short strings, all of them, with the window declaration; null when one is missing.</summary>
    private Dictionary<string, object?>? Args(JsonElement p, params string[] names)
    {
        var args = new Dictionary<string, object?>();
        foreach (var name in names)
        {
            if (!p.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String || v.GetString() is not { Length: > 0 and <= MaxIdChars } text) return null;
            args[name] = text;
        }
        return Window.Into(args);
    }

    private Dictionary<string, object?>? SetArgs(JsonElement p)
    {
        if (!p.TryGetProperty("sessionId", out var sid) || sid.ValueKind != JsonValueKind.String
            || sid.GetString() is not { Length: > 0 and <= MaxIdChars } sessionId) return null;
        if (!p.TryGetProperty("level", out var lv) || lv.ValueKind != JsonValueKind.String
            || AcpPermissionPolicy.Parse(lv.GetString()) is not { } level) return null;
        return Window.Into(new Dictionary<string, object?> { ["sessionId"] = sessionId, ["level"] = AcpPermissionPolicy.Wire(level) });
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload,
        Func<JsonElement, Dictionary<string, object?>?> argsOf)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (argsOf(payload) is not { } args)
        {
            scope.Error($"{method} is missing something it needs, or has a value this host does not know", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == JsonRpcProtocol.MethodNotFound)
            {
                scope.Error("This host's session server is older than this feature; update it to use it", "unsupported");
                return;
            }
            scope.Error(refusal.Message ?? $"{rpcMethod} failed", BridgeRefusals.DataString(refusal, "reason"));
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionManagerId"] = sessionManagerId };
        foreach (var prop in result.EnumerateObject())
            if (prop.Name != "sessionManagerId") fields[prop.Name] = prop.Value.Clone();
        scope.Result(fields);
    }
}
