using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>shutdown:announce</c>, <c>shutdown:cancel</c>, <c>shutdown:status</c>: the window's three choices on a pending
/// shutdown (Replace now / Replace when idle / Keep older server), relayed to the host's daemon as
/// <c>server.announceShutdown</c> / <c>server.cancelShutdown</c> / <c>server.shutdownStatus</c>. The daemon owns the plan,
/// its deadline and its verdict; this passes the user's choice and the facts the user chose it on, and decides nothing.
///
/// <para>
/// A request addresses its host by the session manager id it names (<c>sessionId</c>), which is what the
/// <c>sm:shutdown-pending</c> broadcast carries — the same id every other host-wide notice is attributed by.
/// Each answers <c>{method}:result</c> or <c>{method}:error</c>, the <c>rpc.ts</c> contract.
/// </para>
/// </summary>
internal sealed class ShutdownRelay
{
    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;

    public ShutdownRelay(MessageSender sender, BridgeRequestPipeline pipeline)
    {
        _sender = sender;
        _pipeline = pipeline;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("shutdown:announce", p => RelayAsync("shutdown:announce", "server.announceShutdown", p, Announce));
        register("shutdown:cancel", p => RelayAsync("shutdown:cancel", "server.cancelShutdown", p, Cancel));
        register("shutdown:status", p => RelayAsync("shutdown:status", "server.shutdownStatus", p, _ => new Dictionary<string, object?>()));
    }

    private static Dictionary<string, object?> Announce(JsonElement payload)
    {
        var p = new Dictionary<string, object?>
        {
            ["action"] = Str(payload, "action") ?? "stop",
            ["reason"] = Str(payload, "reason") ?? "requested from the window",
        };
        if (Flag(payload, "whenIdle")) p["whenIdle"] = true;
        if (Flag(payload, "untilIdle")) p["untilIdle"] = true;
        if (Flag(payload, "immediately")) p["immediately"] = true;
        if (payload.TryGetProperty("graceSeconds", out var g) && g.ValueKind == JsonValueKind.Number) p["graceSeconds"] = g.GetDouble();
        return p;
    }

    private static Dictionary<string, object?> Cancel(JsonElement payload)
    {
        var p = new Dictionary<string, object?>();
        if (Str(payload, "id") is { } id) p["id"] = id;
        p["reason"] = "cancelled from the window";
        return p;
    }

    private async Task RelayAsync(string message, string rpcMethod, JsonElement payload,
        Func<JsonElement, Dictionary<string, object?>> build)
    {
        var ids = RequestIds.From(payload);
        var scope = ReplyScope.ForMethod(_sender, message, ids);
        var sessionId = ids.RoutingSessionId;
        if (string.IsNullOrEmpty(sessionId))
        {
            scope.Error($"{message} needs the sessionId of a session on the host");
            return;
        }
        var reply = await _pipeline.SendAsync(sessionId, rpcMethod, build(payload), scope);
        if (reply.Answered) return;
        if (reply.IsRefused)
        {
            scope.Error(reply.Refusal!.Message ?? "The session server refused it");
            return;
        }
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(rpcMethod));
            return;
        }
        var fields = MessageSenderReplyExtensions.Flatten(result);
        fields["sessionId"] = sessionId;
        scope.Result(fields);
    }

    private static string? Str(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static bool Flag(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
