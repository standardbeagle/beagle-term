using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>shutdown:announce</c>, <c>shutdown:cancel</c>, <c>shutdown:status</c>: the window's three choices on a pending
/// shutdown (Replace now / Replace when idle / Keep older server), relayed to the host's daemon as
/// <c>server.announceShutdown</c> / <c>server.cancelShutdown</c> / <c>server.shutdownStatus</c>, and <c>shutdown:goOn</c>, the answer
/// to a plan that asks about unsaved text, as <c>server.replaceWithoutText</c>. The daemon owns the plan,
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
        register("shutdown:goOn", p => RelayAsync("shutdown:goOn", "server.replaceWithoutText", p, GoOn));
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

    /// <summary>The terminals the page showed the user, not the ones the daemon would name now.</summary>
    private static Dictionary<string, object?> GoOn(JsonElement payload) => new()
    {
        ["id"] = Str(payload, "id"),
        ["processIds"] = payload.TryGetProperty("processIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()).ToArray() : [],
    };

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
        // A plan belongs to ONE daemon. An id this backend does not know, or retired with its daemon, must never fall
        // through to the local route the way an unregistered id does elsewhere: "Replace now" on a stale banner for a
        // remote host whose daemon had already been replaced reached the LOCAL daemon as an immediate replace — a plan
        // nobody carries out, shown as "Replacing the session server on <this computer> now" — and a Stop would have
        // stopped this computer's daemon and every terminal on it.
        var route = _pipeline.RouteFor(sessionId);
        if (route.RetiredWithDaemon is not null)
        {
            scope.Error("That host's session server was replaced; the plan ended with it", BridgeRefusals.DaemonRestartedCode);
            return;
        }
        if (!route.IsKnown)
        {
            scope.Error("Unknown session server; nothing was sent", "unknown-session-manager");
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
