using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Which host an item of the backlog runs on. <c>plan:fit {project, agent?, hostKey?}</c> asks every connected host how well it could
/// take one more agent for a project, and answers <c>{hosts, suggested}</c>; <c>hostKey</c> is the host chosen now
/// (<see cref="BacklogFitRule"/>). <c>plan:rehost {hostKey, id, to}</c> gives an item that has not begun to another host.
///
/// The two hosts know nothing of each other, so the item is held back on both while it changes hands (statewalk model
/// <c>backlog-rehost</c>): held here, the other host asked whether it can take it, added there held back, removed here if it still has not begun, let go on there. Cut
/// short anywhere, it is still listed on one of them and runs on neither until the user lets it go on.
/// </summary>
internal sealed class BacklogHostMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 64, MaxAgentChars = 16, MaxProjectKeyChars = 4200;

    private readonly MessageSender _sender;
    private readonly ConnectedHosts _hosts;

    public BacklogHostMessageHandler(MessageSender sender, Func<CancellationToken, Task<ISessionBridge>> localBridge, SessionManagerBridgeResolver routes)
    {
        _sender = sender;
        _hosts = new ConnectedHosts(localBridge, routes, nameof(BacklogHostMessageHandler));
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("plan:fit", FitAsync);
        register("plan:rehost", RehostAsync);
    }

    private async Task FitAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, "plan:fit", RequestIds.From(payload));
        if (Str(payload, "project", MaxProjectKeyChars) is not { } project)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        var agent = Str(payload, "agent", MaxAgentChars);
        try
        {
            var hosts = await _hosts.AskAsync(null, (bridge, ct) => new PlanProxy(bridge).FitAsync(project, agent, ct)).ConfigureAwait(false);
            var suggested = BacklogFitRule.Best(hosts.Where(h => h.Result is not null).Select(h => (h.HostKey, h.Result!)),
                Str(payload, "hostKey", ConnectedHosts.MaxHostKeyChars));
            scope.Result(new Dictionary<string, object?> { ["hosts"] = hosts, ["suggested"] = suggested });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BacklogHostMessageHandler] plan:fit failed: {ex.GetType().Name}");
            scope.Error(ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task RehostAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var scope = ReplyScope.ForMethod(_sender, "plan:rehost", RequestIds.From(payload));
        if (Str(payload, "hostKey", ConnectedHosts.MaxHostKeyChars) is not { } from || Str(payload, "to", ConnectedHosts.MaxHostKeyChars) is not { } to
            || Str(payload, "id", MaxIdChars) is not { } id || from == to)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        var (here, there) = (await BridgeAsync(from).ConfigureAwait(false), await BridgeAsync(to).ConfigureAwait(false));
        if (here is null || there is null)
        {
            scope.Error("Nothing was changed. One of the two hosts is not connected.", "not-connected");
            return;
        }
        var (newId, error, code) = await MoveAsync(here, there, id).ConfigureAwait(false);
        if (error is not null) scope.Error(error, code);
        else scope.Result(new Dictionary<string, object?> { ["hostKey"] = to, ["id"] = newId });
    }

    /// <summary>What a host said to one step. Neither a result nor a refusal: no word, so it may have been done.</summary>
    private sealed record Said(JsonElement? Result, string? Refusal, string? Reason)
    {
        public bool Refused => Refusal is not null;
        public bool Done => Result is not null;
    }

    private static async Task<(string? Id, string? Error, string? Code)> MoveAsync(ISessionBridge here, ISessionBridge there, string id)
    {
        var held = await AskAsync(here, "backlog.hold", new { id, held = true, moving = true }).ConfigureAwait(false);
        if (held.Refused) return (null, $"Nothing was changed. {held.Refusal}", held.Reason);
        if (held.Result is not { } answer || !answer.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return (null, "Its host did not answer. The item stays there, and may be held back now.", "no-word");
        var wasHeld = answer.TryGetProperty("wasHeld", out var was) && was.ValueKind == JsonValueKind.True;

        if (OnlyHere(item) is { } why) return (null, await PutBackAsync(why).ConfigureAwait(false), "only-here");

        // A session server from before this call would add it as one that may start at once.
        var fit = await AskAsync(there, "backlog.fit", new { project = Prop(item, "project"), agent = Prop(item, "agent") }).ConfigureAwait(false);
        if (fit.Refused)
            return (null, await PutBackAsync(fit.Reason == "unsupported" ? "The other host's session server is too old to take it" : fit.Refusal!).ConfigureAwait(false), fit.Reason);
        if (fit.Result is not { } able) return (null, await PutBackAsync("The other host did not answer").ConfigureAwait(false), "no-word");
        // Paused there, it waits there.
        if (Str(able, "refusal", MaxIdChars) is { } cant and not BacklogFitRefusals.Paused)
            return (null, await PutBackAsync(Str(able, "text", 500) ?? "The other host can't take it").ConfigureAwait(false), cant);

        var added = await AskAsync(there, "backlog.add", AddArgs(item)).ConfigureAwait(false);
        if (added.Refused) return (null, await PutBackAsync(added.Refusal!).ConfigureAwait(false), added.Reason);
        if (added.Result is not { } got || !got.TryGetProperty("item", out var copy) || Str(copy, "id", MaxIdChars) is not { } newId)
            return (null, "The other host did not say whether it has the item now. It is held back here and there, so it can't start twice: let one go on, and remove the other.", "no-word");

        // Somebody may have let it go on, removed it or moved it meanwhile: then the copy is one too many.
        var removed = await AskAsync(here, "backlog.remove", new { id, ifWaiting = true }).ConfigureAwait(false);
        if (removed.Refused)
        {
            var gone = await AskAsync(there, "backlog.remove", new { id = newId, ifWaiting = true }).ConfigureAwait(false);
            var text = $"It was not moved. {removed.Refusal}.";
            // Not written down there: it is still in line, held back by the first step.
            if (removed.Reason == "not-saved") text = await PutBackAsync("Its host could not save the change").ConfigureAwait(false);
            return (null, gone.Done ? text : text + " A copy is held back on the other host: remove it there.", removed.Reason);
        }
        if (!removed.Done)
            return (null, "Its host did not say whether the item is gone. A copy is held back on the other host: let it go on once the first is removed.", "no-word");

        if (wasHeld) return (newId, null, null);
        var goesOn = await AskAsync(there, "backlog.hold", new { id = newId, held = false }).ConfigureAwait(false);
        // Somebody there was quicker to let it go on, and it has begun.
        return goesOn.Done || goesOn.Reason == "not-queued" ? (newId, null, null) : (null, "The item is on the other host now, but it is still held back there: let it go on.", goesOn.Reason ?? "no-word");

        async Task<string> PutBackAsync(string reason)
        {
            var text = $"It stays on its host. {reason.TrimEnd('.')}.";
            if (wasHeld) return text;
            var free = await AskAsync(here, "backlog.hold", new { id, held = false }).ConfigureAwait(false);
            return free.Done ? text : text + " It is held back there now: let it go on.";
        }
    }

    /// <summary>Why an item can only run where it is; null when it can go.</summary>
    private static string? OnlyHere(JsonElement item) =>
        Prop(item, "cwd") is not null ? "It names a folder of this host"
        : Prop(item, "source") is { } source && Prop(source, "sourceId") is not null ? "It was imported by a source of this host, which keeps its claim on the task"
        // An earlier attempt's: its agent there would look for them.
        : Prop(item, "keptWorktrees") is { ValueKind: JsonValueKind.Array } kept && kept.GetArrayLength() > 0
            || (Prop(item, "worktree") is { } folder && Str(folder, "state", 500) != "removed") ? "An earlier attempt left work in a folder of this host"
        : null;

    private static Dictionary<string, object?> AddArgs(JsonElement item)
    {
        var args = new Dictionary<string, object?> { ["held"] = true };
        foreach (var name in new[] { "project", "agent", "prompt", "title", "priority", "estimate", "source" })
            if (Prop(item, name) is { } v) args[name] = v;
        if (Prop(item, "planning") is { } planning && Prop(planning, "answers") is { ValueKind: JsonValueKind.Array } answers && answers.GetArrayLength() > 0)
            args["answers"] = answers;
        return args;
    }

    private static async Task<Said> AskAsync(ISessionBridge bridge, string method, object args)
    {
        using var cts = new CancellationTokenSource(ConnectedHosts.PerHostBudget);
        try
        {
            var response = await bridge.SendRequestAsync(method, args, cts.Token).ConfigureAwait(false);
            if (response.Error is { } no)
                return no.Code == JsonRpcProtocol.MethodNotFound ? new(null, "A host's session server is too old for that", "unsupported")
                    : new(null, no.Message is { Length: > 0 } text ? text.TrimEnd('.') : "The host refused", RefusalReason.Of(no));
            return new(response.Result?.Clone(), null, null);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BacklogHostMessageHandler] {method}: {ex.GetType().Name}");
            return new(null, null, null);
        }
    }

    private async Task<ISessionBridge?> BridgeAsync(string hostKey)
    {
        using var cts = new CancellationTokenSource(ConnectedHosts.PerHostBudget);
        try { return await _hosts.BridgeOfAsync(hostKey, cts.Token).ConfigureAwait(false); }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BacklogHostMessageHandler] {hostKey}: {ex.GetType().Name}");
            return null;
        }
    }

    private static JsonElement? Prop(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private static string? Str(JsonElement p, string name, int max) =>
        Prop(p, name) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
