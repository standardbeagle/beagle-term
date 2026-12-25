using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The user's goals (<c>goal:*</c>). <c>goal:list</c> and <c>goal:history {id | project, piece}</c> ask every connected host and answer
/// <c>{hosts: [{hostKey, label, kind, result, error, unsupported, away}]}</c>; the list also says which hosts have not got the last changes
/// yet (<c>behind: [{hostKey, label, connected}]</c>).
/// <para>
/// Each change names its host, is made there, and is answered with what it wrote; <see cref="GoalCarrier"/> brings that to the other hosts.
/// <c>dueOn</c> and <c>seen</c> always leave here, null too: the daemon refuses a request that does not say them.
/// </para>
/// <para>
/// <c>piece:correct {hostKey, project, piece, part, belongs, seen, again?}</c> is what the user says of a piece's parts. It is answered with
/// <c>{hostKey, set, removed}</c> and stays on its host, so it never goes to the carrier.
/// </para>
/// </summary>
internal sealed class ProjectGoalMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 100;
    private const int MaxTitleChars = 400;
    private const int MaxProjectKeyChars = 4200;
    private const int MaxPieceChars = 600;
    private const int MaxVersionChars = 200;
    private const int MaxAgain = 10;

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    /// <summary>Null in a backend that carries nothing (the web host, whose devices change no goals).</summary>
    public GoalCarrier? Carrier { get; init; }

    public WindowDeclaration Window { get; init; } = WindowDeclaration.Local;

    public ProjectGoalMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, nameof(ProjectGoalMessageHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("goal:list", p => ReadAsync("goal:list", p, (proxy, ct) => proxy.GoalsAsync(ct), withBehind: true));
        register("goal:history", p => (Of(p, "id") ?? Of(p, "project", "piece")) is { } of
            ? ReadAsync("goal:history", p, (proxy, ct) => proxy.GoalHistoryAsync(of, ct))
            : BadRequest("goal:history", p));
        Change("goal:create", ProjectGoalCapabilityMethods.Create, p => Of(p, "title", "dueOn?"));
        Change("goal:edit", ProjectGoalCapabilityMethods.Edit, p => Of(p, "id", "revision", "dueOn?") is not { } args ? null : With(args, p, "title", "state"));
        Change("goal:delete", ProjectGoalCapabilityMethods.Delete, p => Of(p, "id", "revision"));
        Change("goal:restore", ProjectGoalCapabilityMethods.Restore, p => Of(p, "id", "revision"));
        Change("goal:link", ProjectGoalCapabilityMethods.Link, p => Of(p, "id", "project", "piece", "seen?"));
        Change("goal:unlink", ProjectGoalCapabilityMethods.Unlink, p => Of(p, "project", "piece", "seen?"));
        Change("goal:take", ProjectGoalCapabilityMethods.Take, p => Of(p, "suggestion", "seen?"));
        Change("goal:refuse", ProjectGoalCapabilityMethods.Refuse, p => Of(p, "suggestion"));
        register("piece:correct", p => ChangeAsync("piece:correct", ProjectGoalCapabilityMethods.Correct, p, Correction(p), carried: false));

        void Change(string type, string method, Func<JsonElement, Dictionary<string, object?>?> argsOf) => register(type, p => ChangeAsync(type, method, p, argsOf(p), carried: true));
    }

    private async Task ReadAsync(string type, JsonElement payload, Func<PlanProxy, CancellationToken, Task<(object? Result, string? Error, bool Unsupported)>> ask,
        bool withBehind = false)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, type, RequestIds.From(payload));
        try
        {
            var hosts = await _hosts.AskAsync(null, (bridge, ct) => ask(new PlanProxy(bridge), ct), nameAway: true).ConfigureAwait(false);
            var answer = new Dictionary<string, object?> { ["hosts"] = hosts };
            if (withBehind) answer["behind"] = Carrier?.Behind() ?? [];
            scope.Result(answer);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectGoalMessageHandler] {type} failed: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task ChangeAsync(string type, string method, JsonElement payload, Dictionary<string, object?>? args, bool carried)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, type, RequestIds.From(payload));
        if (args is null || Text(payload, "hostKey", ConnectedHosts.MaxHostKeyChars) is not { } hostKey)
        {
            scope.Error("Invalid request", GoalRefusals.BadRequest);
            return;
        }
        using var cts = new CancellationTokenSource(ConnectedHosts.PerHostBudget);
        var asked = false;
        try
        {
            var bridge = await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false);
            if (bridge is null)
            {
                scope.Error("Nothing was changed. This computer is not connected.", "not-connected");
                return;
            }
            asked = true;
            var response = await bridge.SendRequestAsync(method, Window.Into(args), cts.Token).ConfigureAwait(false);
            if (response.Error is { } refusal)
            {
                Refused(scope, refusal, carried ? "goals" : "this");
                return;
            }
            if (!carried)
            {
                scope.Result(new Dictionary<string, object?> { ["hostKey"] = hostKey, ["set"] = Part(response.Result, "set"), ["removed"] = Part(response.Result, "removed") });
                return;
            }
            var (goals, links) = (GoalRecord.ListIn(response.Result, "goals"), GoalRecord.ListIn(response.Result, "links"));
            Carrier?.Changed(hostKey, goals, links);
            scope.Result(new Dictionary<string, object?> { ["hostKey"] = hostKey, ["goals"] = goals, ["links"] = links, ["behind"] = Carrier?.Behind() ?? [] });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProjectGoalMessageHandler] {type} on {hostKey}: {ex.GetType().Name}");
            // Once the host was asked, no word is not a refusal: it may have been made there, and the other hosts have to get it then.
            if (asked && carried) Carrier?.Unsure(hostKey);
            scope.Error(asked ? "The computer did not say whether this was changed" : "Nothing was changed. The computer could not be asked.",
                asked ? "no-word" : "not-connected");
        }
    }

    private static JsonElement? Part(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty(name, out var part) ? part.Clone() : null;

    private static void Refused(ReplyScope scope, JsonRpcError refusal, string what)
    {
        if (refusal.Code == JsonRpcProtocol.MethodNotFound)
        {
            scope.Error($"Nothing was changed. The BeagleTerm on this computer is too old for {what}.", "unsupported");
            return;
        }
        // Only a refusal with a reason is the daemon's own sentence for the user.
        var reason = RefusalReason.Of(refusal);
        var data = new Dictionary<string, object?>();
        foreach (var name in (string[])["goal", "link"])
            if (refusal.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty(name, out var now) && now.ValueKind == JsonValueKind.Object) data[name] = now.Clone();
        scope.Error(reason is not null && refusal.Message is { Length: > 0 } said ? said : "Nothing was changed. The computer could not do this.", reason ?? "failed", data);
    }

    /// <summary><c>again</c> goes on as it came: the daemon judges what is in it.</summary>
    private static Dictionary<string, object?>? Correction(JsonElement p)
    {
        if (Of(p, "project", "piece", "part", "belongs?", "seen?") is not { } args) return null;
        if (!p.TryGetProperty("again", out var again)) return args;
        if (again.ValueKind != JsonValueKind.Array || again.GetArrayLength() > MaxAgain) return null;
        args["again"] = again.Clone();
        return args;
    }

    private Task BadRequest(string type, JsonElement payload)
    {
        ReplyScope.ForMethod(_sender, type, RequestIds.From(payload)).Error("Invalid request", GoalRefusals.BadRequest);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The named fields of a request as they go to the daemon, or null when one is missing or is no such thing. A name with a question mark
    /// has to be there and may be null, which is said on: a page that forgot it must not take a day or a choice away.
    /// </summary>
    private static Dictionary<string, object?>? Of(JsonElement p, params string[] names)
    {
        var args = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var asked in names)
        {
            var name = asked.TrimEnd('?');
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(name, out var value)) return null;
            if (value.ValueKind == JsonValueKind.Null && asked.Length > name.Length) args[name] = null;
            else if (name == "revision")
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var revision)) return null;
                args[name] = revision;
            }
            else if (name == "belongs")
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                args[name] = value.GetBoolean();
            }
            else if (Text(p, name, LongestOf(name)) is { } text) args[name] = text;
            else return null;
        }
        return args;
    }

    private static Dictionary<string, object?>? With(Dictionary<string, object?> args, JsonElement p, params string[] ifGiven)
    {
        foreach (var name in ifGiven)
        {
            if (!p.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            if (Text(p, name, LongestOf(name)) is not { } text) return null;
            args[name] = text;
        }
        return args;
    }

    private static int LongestOf(string name) => name switch
    {
        "title" => MaxTitleChars,
        "project" => MaxProjectKeyChars,
        "piece" or "part" => MaxPieceChars,
        "seen" => MaxVersionChars,
        _ => MaxIdChars,
    };

    private static string? Text(JsonElement p, string name, int max) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
