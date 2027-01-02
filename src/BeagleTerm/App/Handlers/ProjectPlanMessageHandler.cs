using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// What the planning pages ask (<c>plan:*</c>), of every host this window is connected to (<see cref="ConnectedHosts"/>):
/// <c>plan:overview {refresh?}</c>, <c>plan:attention</c>, <c>plan:work {hostKey, project, refresh?}</c>, <c>plan:machines</c>, <c>plan:accounts</c>, <c>plan:tasks</c> and
/// <c>plan:backlog {hostKey?, move?}</c>, each answered <c>{hosts: [{hostKey, label, kind, result, error, unsupported}]}</c>.
/// A <c>move</c> is only looked at, and names its host. <c>plan:move {hostKey, …}</c> makes one there (<c>backlog.reorder</c>),
/// with the <c>order</c> it was looked at on; its answer's <c>undo</c> is sent back the same way to undo it.
/// <c>plan:talkOptions {hostKey, project}</c> and <c>plan:talkLaunch {hostKey, project, way, agent, model?, effort?}</c>: a talk with
/// an AI about a project ("Plan work"), of its own host.
/// </summary>
internal sealed class ProjectPlanMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 64;
    private const int MaxPriorityChars = 16;
    private const int MaxChoiceChars = 128;
    private const int MaxProjectKeyChars = 4200;

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    public ProjectPlanMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, nameof(ProjectPlanMessageHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("plan:overview", p => ReadAsync("plan:overview", p, HostKey(p), (proxy, ct) => proxy.OverviewAsync(Refresh(p), ct)));
        register("plan:attention", p => ReadAsync("plan:attention", p, HostKey(p), (proxy, ct) => proxy.AttentionAsync(ct)));
        register("plan:machines", p => ReadAsync("plan:machines", p, HostKey(p), (proxy, ct) => proxy.MachinesAsync(ct)));
        register("plan:accounts", p => ReadAsync("plan:accounts", p, HostKey(p), (proxy, ct) => proxy.AccountsAsync(ct)));
        register("plan:tasks", p => ReadAsync("plan:tasks", p, HostKey(p), (proxy, ct) => proxy.TasksAsync(ct)));
        register("plan:work", p => HostKey(p) is { } host && Str(p, "project", MaxProjectKeyChars) is { } project
            ? ReadAsync("plan:work", p, host, (proxy, ct) => proxy.WorkAsync(project, Refresh(p), ct))
            : BadRequest("plan:work", p));
        register("plan:talkOptions", p => HostKey(p) is { } host && Str(p, "project", MaxProjectKeyChars) is { } project
            ? ReadAsync("plan:talkOptions", p, host, (proxy, ct) => proxy.TalkOptionsAsync(project, ct))
            : BadRequest("plan:talkOptions", p));
        register("plan:talkLaunch", p => HostKey(p) is { } host && TalkChoice(p) is { } choice
            ? ReadAsync("plan:talkLaunch", p, host, (proxy, ct) => proxy.TalkLaunchAsync(choice, ct))
            : BadRequest("plan:talkLaunch", p));
        register("plan:backlog", BacklogAsync);
        register("plan:move", MoveAsync);
    }

    private Task BacklogAsync(JsonElement p)
    {
        if (Prop(p, "move") is not { } move)
            return ReadAsync("plan:backlog", p, HostKey(p), (proxy, ct) => proxy.BacklogAsync(null, ct));
        return HostKey(p) is { } host && PlaceArgs(move) is { } args
            ? ReadAsync("plan:backlog", p, host, (proxy, ct) => proxy.BacklogAsync(args, ct))
            : BadRequest("plan:backlog", p);
    }

    private async Task ReadAsync(string method, JsonElement payload, string? onlyHost,
        Func<PlanProxy, CancellationToken, Task<(object? Result, string? Error, bool Unsupported)>> ask)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, method, RequestIds.From(payload));
        // A host that was named wrongly is not every host.
        if (onlyHost is null && Prop(payload, "hostKey") is not null)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        try
        {
            var hosts = await _hosts.AskAsync(onlyHost, (bridge, ct) => ask(new PlanProxy(bridge), ct), nameAway: true).ConfigureAwait(false);
            scope.Result(new Dictionary<string, object?> { ["hosts"] = hosts });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectPlanMessageHandler] {method} failed: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task MoveAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        const string Method = "plan:move";
        var scope = ReplyScope.ForMethod(_sender, Method, RequestIds.From(payload));
        if (HostKey(payload) is not { } hostKey || (UndoArgs(payload) ?? PlaceArgs(payload)) is not { } args)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        // The page looked at the move first: one with no order could be made on a line nobody saw. An undo is held to `from` instead.
        if (Str(payload, "order", MaxIdChars) is { } order) args["order"] = order;
        else if (!args.ContainsKey("rank"))
        {
            scope.Error("Look at the move before you make it", "bad-request");
            return;
        }
        using var cts = new CancellationTokenSource(ConnectedHosts.PerHostBudget);
        var asked = false;
        try
        {
            var bridge = await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false);
            if (bridge is null)
            {
                scope.Error("Nothing was moved. This host is not connected.", "not-connected");
                return;
            }
            asked = true;
            var response = await bridge.SendRequestAsync("backlog.reorder", args, cts.Token).ConfigureAwait(false);
            if (response.Error is { } refusal)
            {
                var old = refusal.Code == JsonRpcProtocol.MethodNotFound;
                scope.Error(old ? "Nothing was moved. This host's session server is too old for that." : refusal.Message ?? "Nothing was moved.",
                    old ? "unsupported" : RefusalReason.Of(refusal));
                return;
            }
            var undo = response.Result is { ValueKind: JsonValueKind.Object } result && result.TryGetProperty("undo", out var u) ? u.Clone() : (JsonElement?)null;
            scope.Result(new Dictionary<string, object?> { ["hostKey"] = hostKey, ["undo"] = undo });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectPlanMessageHandler] {Method} on {hostKey}: {ex.GetType().Name}");
            // Once the host was asked, no word is not a refusal: the item may have been moved.
            scope.Error(asked ? "The host did not say whether the item was moved" : "Nothing was moved. The host could not be asked.",
                asked ? "no-word" : "not-connected");
        }
    }

    private Task BadRequest(string method, JsonElement payload)
    {
        ReplyScope.ForMethod(_sender, method, RequestIds.From(payload)).Error("Invalid request", "bad-request");
        return Task.CompletedTask;
    }

    /// <summary><c>{id, beforeId}</c>, or <c>{id, position: top|bottom, priority?}</c>; the daemon judges the rest.</summary>
    private static Dictionary<string, object?>? PlaceArgs(JsonElement p)
    {
        if (Str(p, "id", MaxIdChars) is not { } id) return null;
        var args = new Dictionary<string, object?> { ["id"] = id };
        if (Str(p, "beforeId", MaxIdChars) is { } before) args["beforeId"] = before;
        else if (Str(p, "position", 8) is { } position and ("top" or "bottom")) args["position"] = position;
        else return null;
        if (Str(p, "priority", MaxPriorityChars) is { } priority) args["priority"] = priority;
        return args;
    }

    /// <summary>The choice as it was made; the daemon judges it.</summary>
    private static Dictionary<string, object?>? TalkChoice(JsonElement p) =>
        Str(p, "project", MaxProjectKeyChars) is { } project && Str(p, "way", 16) is { } way && Str(p, "agent", MaxChoiceChars) is { } agent
            ? new() { ["project"] = project, ["way"] = way, ["agent"] = agent, ["model"] = Str(p, "model", MaxChoiceChars), ["effort"] = Str(p, "effort", MaxChoiceChars) }
            : null;

    /// <summary>What a move's answer gave to undo it: <c>{id, priority, rank, from: {priority, rank}}</c>.</summary>
    private static Dictionary<string, object?>? UndoArgs(JsonElement p) =>
        Str(p, "id", MaxIdChars) is { } id && Place(p) is { } to && Prop(p, "from") is { } was && Place(was) is { } from
            ? new() { ["id"] = id, ["priority"] = to.Priority, ["rank"] = to.Rank, ["from"] = new { priority = from.Priority, rank = from.Rank } }
            : null;

    private static (string Priority, double Rank)? Place(JsonElement p) =>
        Str(p, "priority", MaxPriorityChars) is { } priority && Prop(p, "rank") is { ValueKind: JsonValueKind.Number } r
            && r.TryGetDouble(out var rank) && double.IsFinite(rank) ? (priority, rank) : null;

    private static string? HostKey(JsonElement p) => Str(p, "hostKey", ConnectedHosts.MaxHostKeyChars);

    private static bool Refresh(JsonElement p) => Prop(p, "refresh") is { ValueKind: JsonValueKind.True };

    private static JsonElement? Prop(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string? Str(JsonElement p, string name, int max) =>
        Prop(p, name) is { ValueKind: JsonValueKind.String } v
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
