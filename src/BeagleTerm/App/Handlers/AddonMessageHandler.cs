using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Settings > Add-ons: <c>addon:hooked|offers|switch|list|add|remove|enable|disable|restart {sessionManagerId?, …}</c> → that host's daemon's
/// <c>addon.*</c>, routed like every host request (<see cref="BridgeRequestPipeline"/>): the named session manager's
/// host, else this computer's daemon. Add-ons belong to the host that runs them (docs/features/addons.md); nothing is
/// decided here, the page lists each connected host's answer. <c>service:list|add|remove|start|stop|restart</c> → <c>service.*</c>
/// goes the same way for its services (docs/features/services.md).
/// </summary>
internal sealed class AddonMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;

    public AddonMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId)
    {
        _sender = sender;
        _pipeline = pipeline;
        _defaultSessionManagerId = defaultSessionManagerId;
    }

    /// <summary>How this backend declares itself a window to a session server (local, or the web host's remote).</summary>
    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("addon:hooked", p => RelayAsync("addon:hooked", "addon.hooked", p, _ => new Dictionary<string, object?>()));
        register("addon:offers", p => RelayAsync("addon:offers", "addon.offers", p, _ => new Dictionary<string, object?>()));
        register("addon:switch", p => RelayAsync("addon:switch", "addon.switch", p, SwitchArgs));
        register("addon:list", p => RelayAsync("addon:list", "addon.list", p, _ => new Dictionary<string, object?>()));
        register("addon:add", p => RelayAsync("addon:add", "addon.add", p, AddArgs));
        register("addon:remove", p => RelayAsync("addon:remove", "addon.remove", p, NameArgs));
        register("addon:enable", p => RelayAsync("addon:enable", "addon.enable", p, NameArgs));
        register("addon:disable", p => RelayAsync("addon:disable", "addon.disable", p, NameArgs));
        register("addon:restart", p => RelayAsync("addon:restart", "addon.restart", p, NameArgs));
        register("service:list", p => RelayAsync("service:list", "service.list", p, _ => new Dictionary<string, object?>()));
        register("service:add", p => RelayAsync("service:add", "service.add", p, AddArgs));
        register("service:remove", p => RelayAsync("service:remove", "service.remove", p, NameArgs));
        register("service:start", p => RelayAsync("service:start", "service.start", p, NameArgs));
        register("service:stop", p => RelayAsync("service:stop", "service.stop", p, NameArgs));
        register("service:restart", p => RelayAsync("service:restart", "service.restart", p, NameArgs));
    }

    private static Dictionary<string, object?>? NameArgs(JsonElement p) =>
        JsonPayload.String(p, "name") is { Length: > 0 and <= 64 } name ? new Dictionary<string, object?> { ["name"] = name } : null;

    private static Dictionary<string, object?>? SwitchArgs(JsonElement p)
    {
        if (JsonPayload.String(p, "id") is not { Length: > 0 and <= 120 } id) return null;
        var args = new Dictionary<string, object?> { ["id"] = id };
        foreach (var key in new[] { "on", "restart" })
            if (p.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) args[key] = v.GetBoolean();
        return args.Count > 1 ? args : null;
    }

    /// <summary>The add's fields, passed as they are: the daemon validates every one.</summary>
    private static Dictionary<string, object?>? AddArgs(JsonElement p)
    {
        if (NameArgs(p) is not { } args || JsonPayload.String(p, "command") is not { Length: > 0 } command) return null;
        args["command"] = command;
        foreach (var key in new[] { "args", "host", "enabled", "service", "cores", "mem", "replace", "secrets", "about", "takeOver", "booking", "cwd", "restart", "supervisedBy", "recycle" })
            if (p.TryGetProperty(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                args[key] = v.Clone();
        return args;
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload,
        Func<JsonElement, Dictionary<string, object?>?> argsOf)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = JsonPayload.String(payload, "sessionManagerId") ?? _defaultSessionManagerId();
        var scope = ReplyScope.ForMethod(_sender, method, ids).WithErrorContext("sessionManagerId", sessionManagerId);
        if (argsOf(payload) is not { } args)
        {
            scope.Error($"{method} is missing something it needs", "bad-request");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionManagerId, rpcMethod, Window.Into(args), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            var refusal = reply.Refusal!;
            if (refusal.Code == JsonRpcProtocol.MethodNotFound)
            {
                scope.Error($"This host's session server is older than {(rpcMethod.StartsWith("service.", StringComparison.Ordinal) ? "services" : "add-ons")}; update it to use them", "unsupported");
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
