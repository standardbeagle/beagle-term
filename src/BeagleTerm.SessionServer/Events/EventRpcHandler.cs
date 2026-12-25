using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Events;

/// <summary>
/// <c>events.*</c> (docs/design/process-model §4.9, docs/features/events.md): subscribe to the
/// daemon's event stream, emit a custom event, and query the recent past. Any authenticated client
/// may subscribe and query — the stream carries facts about processes the client could already list
/// (<c>process.list</c>), never their output or their environment.
///
/// <para>
/// Stateless per request, so no method takes an ordering key: a subscription is a registration, and
/// the events reach the client through the subscription's own writer task.
/// </para>
/// </summary>
internal sealed class EventRpcHandler : RpcHandlerBase
{
    internal const int MaxCustomPayloadBytes = 4096;
    internal const int MaxQueryLimit = 1000;
    private static readonly Regex CustomName = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,63}$", RegexOptions.CultureInvariant);

    private readonly EventBus _bus;
    private readonly Func<string, bool> _isLiveProcess;

    /// <summary>The event log, for queries reaching past the ring. Null when the log is off.</summary>
    internal EventLog? Log { get; set; }

    public EventRpcHandler(EventBus bus, Func<string, bool> isLiveProcess)
    {
        _bus = bus;
        _isLiveProcess = isLiveProcess;
        Register("events.subscribe", RpcWork.Plumbing, HandleSubscribe);
        Register("events.unsubscribe", RpcWork.Plumbing, HandleUnsubscribe);
        Register("events.emit", RpcWork.Plumbing, HandleEmit);
        Register("events.query", RpcWork.Plumbing, HandleQuery);
    }

    public void CleanupClient(string clientId) => _bus.CleanupClient(clientId);

    private static IReadOnlyList<string> Strings(JsonRpcRequest request, string name)
    {
        if (request.GetParam(name) is not { ValueKind: JsonValueKind.Array } arr) return [];
        var list = new List<string>();
        foreach (var el in arr.EnumerateArray())
            if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } s) list.Add(s);
        return list;
    }

    private async Task<EventFilter?> FilterAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var (filter, error) = EventFilter.Parse(Strings(request, "selectors"), Strings(request, "types"));
        if (filter is null)
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, error!, new { reason = "bad-filter" }, ct);
        return filter;
    }

    private async Task HandleSubscribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await FilterAsync(client, request, ct) is not { } filter) return;
        var subscriptionId = request.GetStringParam("subscriptionId") is { Length: > 0 and <= 64 } id ? id : "s-" + Guid.NewGuid().ToString("N")[..12];

        var sinceId = request.GetStringParam("sinceId");
        var (verdict, afterSeq) = _bus.ReadSince(sinceId);
        // A gap is said FIRST on the subscription's own queue, ahead of the replay it explains.
        var gap = verdict == EventBus.SinceVerdict.Gap
            ? JsonRpcProtocol.SerializeNotification("events.gap", new { subscriptionId, fromId = sinceId, reason = "evicted-or-restarted" })
            : null;

        var result = _bus.Subscribe(client.Id, subscriptionId, filter, afterSeq,
            line => client.WriteLineAsync(line, CancellationToken.None), gap);
        if (result != EventBus.SubscribeResult.Ok)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                result == EventBus.SubscribeResult.ClientLimit ? "Too many event subscriptions on this connection" : "The daemon has too many event subscriptions",
                new { reason = "limit" }, ct);
            return;
        }
#if STATEWALK_SEAMS
        StatewalkSeams.At("events.subscribed");
#endif
        if (LateRegistration.UndoIfClientGone(client, () => _bus.CleanupClient(client.Id))) return;
        await client.ReplyAsync(request, new
        {
            subscriptionId,
            gap = verdict == EventBus.SinceVerdict.Gap,
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }

    private async Task HandleUnsubscribe(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var id = request.GetStringParam("subscriptionId");
        var removed = !string.IsNullOrEmpty(id) && _bus.Unsubscribe(client.Id, id);
        await client.ReplyAsync(request, new { unsubscribed = removed }, ct);
    }

    /// <summary>
    /// A <c>custom</c> event. Its subject is the caller's own terminal when its token proves one, and
    /// nobody otherwise: a client cannot make an event look as if another process raised it.
    /// </summary>
    private async Task HandleEmit(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.GetStringParam("name");
        if (name is null || !CustomName.IsMatch(name))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams,
                "An event name is 1-64 letters, digits, '.', '_', ':' or '-'", new { reason = "bad-name" }, ct);
            return;
        }
        JsonElement? payload = null;
        if (request.GetParam("payload") is { } p && p.ValueKind != JsonValueKind.Null && p.ValueKind != JsonValueKind.Undefined)
        {
            if (p.ValueKind != JsonValueKind.Object)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The payload must be a JSON object",
                    new { reason = "bad-payload" }, ct);
                return;
            }
            if (p.GetRawText().Length > MaxCustomPayloadBytes)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"The payload is over {MaxCustomPayloadBytes} bytes",
                    new { reason = "too-large", maxBytes = MaxCustomPayloadBytes }, ct);
                return;
            }
            payload = p.Clone();
        }

        var self = CallerIdentity.Of(client, request).ProcessId is { } pid && _isLiveProcess(pid) ? pid : null;
        var e = _bus.Emit(EventTypes.Custom, new EventSubject(ProcessId: self), new { name, payload });
        await client.ReplyAsync(request, new { id = e?.Id, emitted = e is not null }, ct);
    }

    private async Task HandleQuery(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        if (await FilterAsync(client, request, ct) is not { } filter) return;
        long? since = request.GetParam("since") is { ValueKind: JsonValueKind.Number } s && s.TryGetInt64(out var sv) ? sv : null;
        long? until = request.GetParam("until") is { ValueKind: JsonValueKind.Number } u && u.TryGetInt64(out var uv) ? uv : null;
        var limit = Math.Clamp(GetIntParam(request, "limit") ?? 200, 1, MaxQueryLimit);

        var recent = _bus.Recent(filter, 0, since, until, limit);
        // The ring holds the last few thousand events; an older window is read from the log.
        IReadOnlyList<object> events;
        var fromLog = false;
        var oldestHeld = recent.Count > 0 ? recent[0].At : long.MaxValue;
        if (Log is not null && since is { } from && (recent.Count == 0 || from < oldestHeld) && recent.Count < limit)
        {
            var logged = await Log.QueryAsync(filter, from, Math.Min(until ?? long.MaxValue, oldestHeld - 1), limit - recent.Count, ct);
            events = logged.Select(j => (object)j).Concat(recent.Select(e => e.Wire())).ToList();
            fromLog = logged.Count > 0;
        }
        else events = recent.Select(e => (object)e.Wire()).ToList();

        await client.WriteResponseAsync(request.Id, new
        {
            events,
            fromLog,
            daemonInstanceId = SessionServer.InstanceId,
        }, ct);
    }
}
