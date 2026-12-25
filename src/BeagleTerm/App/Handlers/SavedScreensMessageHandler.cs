using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Settings > Privacy: <c>savedScreens:get</c> and <c>savedScreens:set {on}</c> → this computer's daemon, which decides
/// (its <c>savedScreens.*</c>). The answer also says in <c>hosts</c> how far each connected host has it
/// (<see cref="SavedScreensOnHosts"/>). Not a paired phone's (<c>DeviceGate</c>).
/// </summary>
internal sealed class SavedScreensMessageHandler(MessageSender sender, BridgeRequestPipeline pipeline, SavedScreensOnHosts? onHosts = null) : IMessageHandler
{
    /// <summary>How long the answer to a change waits for the hosts. One that takes longer is named as waiting, and told all the same.</summary>
    private static readonly TimeSpan HostsWait = TimeSpan.FromSeconds(2);

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("savedScreens:get", p => RelayAsync("savedScreens:get", "savedScreens.get", p, new { }));
        register("savedScreens:set", p => p.TryGetProperty("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? RelayAsync("savedScreens:set", "savedScreens.set", p, new { on = on.GetBoolean() })
            : Refuse(p));
    }

    private Task Refuse(JsonElement payload)
    {
        ReplyScope.ForMethod(sender, "savedScreens:set", RequestIds.From(payload)).Error("on is true or false", "bad-request");
        return Task.CompletedTask;
    }

    private async Task RelayAsync(string method, string rpcMethod, JsonElement payload, object args)
    {
        var scope = ReplyScope.ForMethod(sender, method, RequestIds.From(payload));
        var reply = await pipeline.SendAsync(null, rpcMethod, args, scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error("This setting could not be read or changed", reply.Refusal!.Code == JsonRpcProtocol.MethodNotFound ? "unsupported" : null);
            return;
        }
        if (!reply.TryGetResult(out var result) || result.ValueKind != JsonValueKind.Object)
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        var answer = result.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
        if (onHosts is not null)
        {
            var changed = rpcMethod == "savedScreens.set";
            if (changed) onHosts.TellAll();
            var hosts = changed ? await onHosts.SettledAsync(HostsWait) : onHosts.Hosts;
            answer["hosts"] = hosts.Select(h => new { host = h.Host, state = h.State }).ToArray();
        }
        scope.Result(answer);
    }
}
