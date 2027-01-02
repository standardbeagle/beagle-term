using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.App.Transfers;
using BeagleTerm.Capabilities;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Which host an item of the backlog runs on. <c>plan:fit {project, agent?, hostKey?}</c> asks every connected host how well it could
/// take one more agent for a project, and answers <c>{hosts, suggested}</c>; <c>hostKey</c> is the host chosen now
/// (<see cref="BacklogFitRule"/>). <c>plan:rehost {hostKey, id, to}</c> gives an item that has not begun to another host;
/// with <c>to</c> the host it waits on, that one takes an item no host was chosen for. Those that nobody gives to a host are given by
/// <see cref="BacklogHostAssigner"/>.
///
/// The two hosts know nothing of each other, so the item is held back on both while it changes hands (statewalk model
/// <c>backlog-rehost</c>): held here, the other host asked whether it can take it, added there held back, removed here if it is still this move's, let go on there. Cut
/// short anywhere, it is still listed on one of them and runs on neither until the user lets it go on, or moves it again. A step that is
/// done late, after this side gave up, changes nothing: each host takes the move's word for a short time only, and keeps the copy that long.
/// What is attached to it goes ahead of all this (<see cref="BacklogFileMove"/>).
/// The desktop it was to open on is its host's, and "Start now" was for the plan it had there, so neither goes along.
/// </summary>
internal sealed class BacklogHostMessageHandler : IMessageHandler
{
    private const int MaxIdChars = 64, MaxAgentChars = 16, MaxModelChars = 64, MaxBranchChars = 200, MaxProjectKeyChars = 4200;

    /// <summary>For the whole move, however slow the hosts: the page waits a little longer than this (work-acts, REHOST_TIMEOUT_MS).</summary>
    private static readonly TimeSpan MoveBudget = TimeSpan.FromSeconds(70);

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
            || Str(payload, "id", MaxIdChars) is not { } id)
        {
            scope.Error("Invalid request", "bad-request");
            return;
        }
        var asked = BridgeAsync(from);
        // One and the same bridge for one host: a move of an item to its own host would lose it.
        var (here, there) = (await asked.ConfigureAwait(false), await (to == from ? asked : BridgeAsync(to)).ConfigureAwait(false));
        if (here is null || there is null)
        {
            scope.Error("Nothing was changed. One of the two hosts is not connected.", "not-connected");
            return;
        }
        var (newId, error, code) = await GiveAsync(here, there, id).ConfigureAwait(false);
        if (newId is null) scope.Error(error!, code);
        // Moved, and with an error still held back there.
        else scope.Result(new Dictionary<string, object?> { ["hostKey"] = to, ["id"] = newId, ["heldThere"] = error is not null });
    }

    /// <summary>What a host said to one step. Neither a result nor a refusal: no word, so it may have been done.</summary>
    internal sealed record Said(JsonElement? Result, string? Refusal, string? Reason)
    {
        public bool Refused => Refusal is not null;
        public bool Done => Result is not null;
    }

    /// <summary>Gives the item to a host: the one it waits on takes it in place, another one by a move. No <c>Id</c>: it was not given, and why. With both, it is held back there.</summary>
    /// <param name="ifUnassigned">Nobody asked for this: not when somebody has chosen a host for it, moves it or holds it back meanwhile.</param>
    internal static async Task<(string? Id, string? Error, string? Code)> GiveAsync(ISessionBridge here, ISessionBridge there, string id, bool ifUnassigned = false)
    {
        // Never cut short from outside: a move that stops halfway leaves the item held back.
        if (!ReferenceEquals(here, there))
        {
            await using var files = new BacklogFileMove();
            // As long as it takes: nothing is held back yet, and the page hears that this goes on.
            if (await BringFilesAsync(here, there, id, files).ConfigureAwait(false) is (var why, var code)) return (null, why, code);
            using var moving = new CancellationTokenSource(MoveBudget);
            return await MoveAsync(here, there, id, ifUnassigned, files, moving.Token).ConfigureAwait(false);
        }
        using var budget = new CancellationTokenSource(MoveBudget);
        var taken = await AskAsync(here, "backlog.takeHere", new { id }, budget.Token).ConfigureAwait(false);
        return taken.Done ? (id, null, null)
            : taken.Refused ? (null, $"Nothing was changed. {taken.Refusal}.", taken.Reason)
            : (null, "Its host did not answer. Look whether it has the item now.", "no-word");
    }

    /// <summary>Uploads what is attached to the item to the other host, once that can take it. Null: done, or there is nothing; else why not.</summary>
    private static async Task<(string Error, string? Code)?> BringFilesAsync(ISessionBridge here, ISessionBridge there, string id, BacklogFileMove files)
    {
        var said = await AskAsync(here, "backlog.files", new { id }, CancellationToken.None).ConfigureAwait(false);
        // A session server from before files has none. Why the item can't go is for the move to say: it is refused the same.
        if (said.Refused) return null;
        if (said.Result is not { } answer || Prop(answer, "item") is not { ValueKind: JsonValueKind.Object } item)
            return ("Nothing was changed. Its host did not answer.", "no-word");
        if (Prop(item, "files") is not { ValueKind: JsonValueKind.Array } attached || attached.GetArrayLength() == 0) return null;
        if (OnlyHere(item) is { } stays) return ($"Nothing was changed. {stays}.", "only-here");
        // Before anything is sent; asked again once it is held back.
        var fit = await AskAsync(there, "backlog.fit", new { project = Prop(item, "project"), agent = Prop(item, "agent") }, CancellationToken.None).ConfigureAwait(false);
        if (fit is { Refused: false, Done: false }) return ("Nothing was changed. The other host did not answer.", "no-word");
        if (fit.Result is { } able && Str(able, "refusal", MaxIdChars) is { } cant and not BacklogFitRefusals.Paused)
            return ($"Nothing was changed. {(Str(able, "text", 500) ?? "The other host can't take it").TrimEnd('.')}.", cant);
        if (fit.Refused && fit.Reason != "unsupported") return ($"Nothing was changed. {fit.Refusal}.", fit.Reason);
        if (fit.Result is not { } host || Prop(host, "takesFiles") is not { ValueKind: JsonValueKind.True })
            return ($"Nothing was changed. {BacklogFileMove.TooOld}.", "unsupported");
        try
        {
            await files.CopyAsync(here, there, attached, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[BacklogHostMessageHandler] the attached files were not copied: {ex.GetType().Name}");
            return ($"Nothing was changed. The attached files did not get to the other host. {(ex is FileUploadException or FileDownloadException ? ex.Message : "Try again.")}", "files");
        }
    }

    private static async Task<(string? Id, string? Error, string? Code)> MoveAsync(ISessionBridge here, ISessionBridge there, string id, bool ifUnassigned, BacklogFileMove files, CancellationToken ct)
    {
        // Its name on the item: what another window or a second move does to it meanwhile ends this one's say.
        var move = Guid.NewGuid().ToString("N");
        var held = await AskAsync(here, "backlog.hold", new { id, held = true, move, ifUnassigned, files = true, baseBranch = true }, ct).ConfigureAwait(false);
        if (held.Refused) return (null, $"Nothing was changed. {held.Refusal}", held.Reason);
        if (held.Result is not { } answer || !answer.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return (null, "Its host did not answer. The item stays there, and may be held back now.", "no-word");
        // One from before a move had a name takes the last step's "let it go on" for the user's, whoever held it.
        if (!answer.TryGetProperty("wasHeld", out var was) || !answer.TryGetProperty("heldByUser", out var who))
            return (null, "Its host's session server is too old for that. The item stays there, held back: let it go on.", "unsupported");
        var wasHeld = was.ValueKind == JsonValueKind.True;
        var agentsHold = wasHeld && who.ValueKind == JsonValueKind.False;

        if (OnlyHere(item) is { } why) return (null, await PutBackAsync(why).ConfigureAwait(false), "only-here");

        // A session server from before this call would add it as one that may start at once.
        var fit = await AskAsync(there, "backlog.fit", new { project = Prop(item, "project"), agent = Prop(item, "agent") }, ct).ConfigureAwait(false);
        if (fit.Refused)
            return (null, await PutBackAsync(fit.Reason == "unsupported" ? "The other host's session server is too old to take it" : fit.Refusal!).ConfigureAwait(false), fit.Reason);
        if (fit.Result is not { } able) return (null, await PutBackAsync("The other host did not answer").ConfigureAwait(false), "no-word");
        // Paused there, it waits there.
        if (Str(able, "refusal", MaxIdChars) is { } cant and not BacklogFitRefusals.Paused)
            return (null, await PutBackAsync(Str(able, "text", 500) ?? "The other host can't take it").ConfigureAwait(false), cant);

        // Its project's too: the other host may have none for it, and would start the work from the repository's default.
        var baseBranch = Str(answer, "baseBranch", MaxBranchChars);
        var attached = Prop(item, "files") is { ValueKind: JsonValueKind.Array } list ? list.GetArrayLength() : 0;
        if (attached != files.Count) return (null, await PutBackAsync("Its attached files could not be read").ConfigureAwait(false), "files");

        var added = await AskAsync(there, "backlog.add", AddArgs(item, baseBranch, agentsHold, move, files), ct).ConfigureAwait(false);
        if (added.Refused) return (null, await PutBackAsync(added.Refusal!).ConfigureAwait(false), added.Reason);
        if (added.Result is not { } got || !got.TryGetProperty("item", out var copy) || Str(copy, "id", MaxIdChars) is not { } newId)
            return (null, "The other host did not say whether it has the item now. It is held back here and there, so it can't start twice: let one go on, and remove the other.", "no-word");

        // A session server from before models adds it without a word, and its agent would start on another one than was chosen. One from before
        // items without an agent makes it Claude's.
        var picks = Str(item, "agent", MaxAgentChars) is null && Str(copy, "agent", MaxAgentChars) is not null;
        // One from before base branches would start its work from the repository's default.
        var otherModel = new[] { "model", "effort" }.Any(name => Str(item, name, MaxModelChars) is { } chosen && Str(copy, name, MaxModelChars) != chosen);
        var unable = picks ? "pick an agent for it" : otherModel ? "start its agent on the model chosen for it"
            : baseBranch is not null && Str(copy, "baseBranch", MaxBranchChars) != baseBranch ? "start its work from another branch than the default"
            // One from before proof would ask its agent for none.
            : Str(item, "proof", 200) is not null && Str(copy, "proof", 200) is null ? "keep what proof was chosen for it" : null;
        if (unable is not null)
        {
            var back = await AskAsync(there, "backlog.remove", new { id = newId, ifHeld = true, move }, ct).ConfigureAwait(false);
            return back.Done || back.Reason == "not-found"
                ? (null, await PutBackAsync($"The other host's session server is too old to {unable}").ConfigureAwait(false), "unsupported")
                : (null, $"The other host can't {unable}, and still lists a copy, held back. Remove that one, then let the item here go on.", "unsupported");
        }

        // Somebody may have changed it, let it go on, removed it or moved it meanwhile: then the copy is one too many.
        var removed = await AskAsync(here, "backlog.remove", new { id, move }, ct).ConfigureAwait(false);
        if (removed.Refused)
        {
            // Only while it is held back: let go on, it may be the last one, where a second move and the user took the others out.
            var gone = await AskAsync(there, "backlog.remove", new { id = newId, ifHeld = true, move }, ct).ConfigureAwait(false);
            if (gone.Done || gone.Reason == "not-found")
                return (null, removed.Reason switch
                {
                    "not-saved" => await PutBackAsync("Its host could not save the change").ConfigureAwait(false),
                    "edited" or "late" or "linked" or "moving" => await PutBackAsync(removed.Refusal!).ConfigureAwait(false),
                    "not-found" => "It was not moved. It was taken out of the backlog meanwhile.",
                    _ => $"It was not moved. {removed.Refusal}.",
                }, removed.Reason);
            // Somebody let the copy go on. The item here must not go on beside it.
            if (gone.Reason is "not-queued" or "starting")
                return removed.Reason == "not-found" ? (newId, null, null)
                    : (null, "It goes on at the other host, and it is still listed on its own host too: remove it there.", removed.Reason);
            if (removed.Reason == "not-found")
                return (null, "It was taken out of the backlog of its host meanwhile. The other host may still have a copy, held back.", "no-word");
            return (null, $"It was not moved. {removed.Refusal}. It may be listed on both hosts now. Wait a minute, then let one go on, and remove the other.", removed.Reason);
        }
        if (!removed.Done)
            return (null, "Its host did not say whether the item is gone. A copy is held back on the other host. If the item is still listed on its own host, compare the two first: a change made during the move is only there. Then let one go on, and remove the other.", "no-word");

        if (wasHeld) return (newId, null, null);
        var goesOn = await AskAsync(there, "backlog.hold", new { id = newId, held = false }, ct).ConfigureAwait(false);
        // Somebody there was quicker: it has begun, or was taken out.
        return goesOn.Done || goesOn.Reason is "not-queued" or "not-found" ? (newId, null, null) : (newId, "held", null);

        async Task<string> PutBackAsync(string reason)
        {
            var text = $"It stays on its host. {reason.TrimEnd('.')}.";
            var free = await AskAsync(here, "backlog.hold", new { id, held = false, move }, ct).ConfigureAwait(false);
            // Not this move's any more: whoever changed it said what becomes of it.
            return free.Done || (wasHeld && !agentsHold) || free.Reason is "not-moving" or "not-queued" or "not-found" ? text : text + " It is held back there now: let it go on.";
        }
    }

    /// <summary>Why an item can only run where it is; null when it can go.</summary>
    private static string? OnlyHere(JsonElement item) =>
        Prop(item, "cwd") is not null ? "It names a folder of this host"
        : Prop(item, "settlesBranches") is { ValueKind: JsonValueKind.True } ? "It settles the old branches of the project on this host"
        : Prop(item, "source") is { } source && Prop(source, "sourceId") is not null ? "It was imported by a source of this host, which keeps its claim on the task"
        // An earlier attempt's: its agent there would look for them.
        : Prop(item, "keptWorktrees") is { ValueKind: JsonValueKind.Array } kept && kept.GetArrayLength() > 0
            || (Prop(item, "worktree") is { } folder && Str(folder, "state", 500) != "removed") ? "An earlier attempt left work in a folder of this host"
        : null;

    private static Dictionary<string, object?> AddArgs(JsonElement item, string? baseBranch, bool agentsHold, string move, BacklogFileMove files)
    {
        var args = new Dictionary<string, object?> { ["held"] = true, ["moved"] = true, ["move"] = move, ["heldByUser"] = !agentsHold };
        foreach (var name in new[] { "project", "agent", "model", "effort", "prompt", "title", "priority", "estimate", "source", "proof" })
            if (Prop(item, name) is { } v) args[name] = v;
        if (baseBranch is not null) args["baseBranch"] = baseBranch;
        if (Prop(item, "planning") is { } planning && Prop(planning, "answers") is { ValueKind: JsonValueKind.Array } answers && answers.GetArrayLength() > 0)
            args["answers"] = answers;
        if (Prop(item, "asksPermissions") is { ValueKind: JsonValueKind.True }) args["skipPermissions"] = false;
        else if (Prop(item, "permissions") is { ValueKind: JsonValueKind.Object }) args["skipPermissions"] = true;
        foreach (var name in new[] { "planNow", "notifyOnPlan" })
            if (Prop(item, name) is { ValueKind: JsonValueKind.True }) args[name] = true;
        if (files.Count > 0) args["files"] = files.References;
        return args;
    }

    internal static async Task<Said> AskAsync(ISessionBridge bridge, string method, object args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConnectedHosts.PerHostBudget);
        try
        {
            var response = await bridge.SendRequestAsync(method, args, cts.Token).ConfigureAwait(false);
            // A daemon says why it refuses. An error without a reason came from somewhere on the way, and the step may have been done.
            if (response.Error is { Code: not JsonRpcProtocol.MethodNotFound } fault && RefusalReason.Of(fault) is null)
                return new(null, null, null);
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

    internal static string? Str(JsonElement p, string name, int max) =>
        Prop(p, name) is { ValueKind: JsonValueKind.String } v && v.GetString() is { Length: > 0 } s && s.Length <= max && !s.Contains('\0') ? s : null;
}
