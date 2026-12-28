using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>
/// <c>action.*</c> (docs/features/ui-actions.md): the commands scripts and agents add to the window, and their runs.
/// Whose an action is, whether it applies to a folder, what its command is given and what its result shows are decided
/// here and in <see cref="UiActionStore"/> / <see cref="UiActionRunner"/>; the window and bctl pass facts and render.
///
/// <list type="bullet">
/// <item><c>action.register</c> — a terminal (its <c>callerToken</c>, AGENTS.md security item 6) adds or replaces one.</item>
/// <item><c>action.remove</c> — the owner its own; any terminal or the user's local window an installed or bundled one.</item>
/// <item><c>action.list</c> — the list; <c>subscribe</c> also sends <c>action.changed</c> (the whole bounded list) on each change.</item>
/// <item><c>action.run</c> — a window (the user) or a terminal (the caller) runs one in a context.</item>
/// <item><c>action.get</c> — a run, waiting for its end with <c>waitMs</c>.</item>
/// <item><c>action.result</c> — the run's own command reports its toast and the terminal to open.</item>
/// </list>
/// </summary>
internal sealed class UiActionRpcHandler : CapabilityHandler
{
    private readonly ConcurrentDictionary<string, ServerClient> _subscribers = new();

    public override string CapabilityId => "uiactions";

    public UiActionStore Store { get; }
    public UiActionRunner Runner { get; }

    /// <summary>A terminal's name, for "from &lt;name&gt;"; wired.</summary>
    internal Func<string, string?> NameOf { get; init; } = _ => null;

    /// <summary>A connected client by id; wired.</summary>
    internal Func<string, ServerClient?> ClientById { get; init; } = _ => null;

    /// <summary>The window holding a terminal (it is attached there), or null; wired.</summary>
    internal Func<string, ServerClient?> WindowHolding { get; init; } = _ => null;

    /// <summary>The connected local windows; wired.</summary>
    internal Func<IEnumerable<ServerClient>> LocalWindows { get; init; } = () => [];

    /// <summary>Whether a terminal is still running; wired. An action registered as its owner ends goes at once.</summary>
    internal Func<string, bool> IsLive { get; init; } = _ => true;

    /// <summary>
    /// Asks the user, on the calling terminal (client id, process id, title, markdown), to allow something only the user
    /// may do: install an action, replace or remove an installed one, hide a bundled one. Only Allowed allows; wired to
    /// <see cref="UserConsent.AskOnceAsync"/>. Null: nobody can be asked, so it is refused.
    /// </summary>
    internal Func<string, string, string, string, CancellationToken, Task<UserConsent.Outcome>>? AskUser { get; init; }

    /// <summary>Whether there is a session manager to start a run's command in; wired.</summary>
    internal Func<bool> CanStart { get; init; } = () => true;

    public UiActionRpcHandler(UiActionStore store, UiActionRunner runner)
    {
        Store = store;
        Runner = runner;
        Store.Changed = () => Announcements.Say(Broadcast);
        Runner.Notify = NotifyRun;
        Register("action.register", RpcWork.Plumbing, HandleRegister);
        Register("action.remove", RpcWork.Plumbing, HandleRemove);
        Register("action.list", RpcWork.Plumbing, HandleList);
        Register("action.run", RpcWork.NewWork, HandleRun);
        Register("action.get", RpcWork.Plumbing, HandleGet);
        Register("action.result", RpcWork.NewWork, HandleResult);
    }

    internal int SubscriberCountForTest => _subscribers.Count;

    /// <summary>One list at a time: two read together could reach a window with the older one last.</summary>
    internal Announcements Announcements { get; } = new("actions");

    public void CleanupClient(string clientId) => _subscribers.TryRemove(clientId, out _);

    /// <summary>A terminal left: its own actions go. Wired from <see cref="ProcessRpcHandler.ProcessGone"/>.</summary>
    public void OnProcessGone(string processId) => Store.OwnerGone(processId);

    /// <summary>A terminal's change to the user's own actions waits for the user, so a live upgrade has it asked again rather than wait with it.</summary>
    internal override LiveUpgrade.HandoverRule? HandoverRuleOf(JsonRpcRequest request)
    {
        if (request.GetStringParam(ProcessTokens.Param) is null || request.Method is not ("action.register" or "action.remove")) return null;
        var asks = request.GetParam("install") is { ValueKind: JsonValueKind.True }
            || request.GetStringParam("id") is { } id && Store.Get(id) is { Source: not UiActionRules.SourceTerminal };
        return asks ? LiveUpgrade.HandoverRule.AskAgain : null;
    }

    private object ListPayload(IEnumerable<UiActionWire>? actions = null) => new
    {
        daemonInstanceId = SessionServer.InstanceId,
        actions = (actions ?? Store.List().Select(a => a.Wire())).ToArray(),
    };

    private void Broadcast()
    {
        if (_subscribers.IsEmpty) return;
        var line = JsonRpcProtocol.SerializeNotification(UiActionMethods.Changed, ListPayload());
        foreach (var c in _subscribers.Values) _ = c.WriteLineAsync(line, CancellationToken.None);
    }

    /// <summary>
    /// Tells the window a run belongs to: the one that started it, else (a terminal started it) the window holding that
    /// terminal, else the local window. Never every window: a result opens a terminal, and two windows would open it twice.
    /// </summary>
    private void NotifyRun(UiActionRunner.Run run, UiActionRunWire wire)
    {
        var target = run.WindowClientId is { } id ? ClientById(id)
            : run.Context.CallerProcessId is { } caller ? WindowHolding(caller) ?? LocalWindows().FirstOrDefault()
            : null;
        if (target is null) return;
        var line = JsonRpcProtocol.SerializeNotification(UiActionMethods.Resulted,
            new { daemonInstanceId = SessionServer.InstanceId, run = wire });
        _ = target.WriteLineAsync(line, CancellationToken.None);
    }

    private async Task<UserConsent.Outcome> AskUserAsync(ServerClient client, string processId, string title, string markdown, CancellationToken ct)
    {
        if (AskUser is not { } ask) return UserConsent.Outcome.NotAsked;
        try { return await ask(client.Id, processId, title, markdown, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"actions: consent question failed ({ex.GetType().Name})");
            return UserConsent.Outcome.NotAsked;
        }
    }

    private static Task Refuse(ServerClient client, JsonRpcRequest request, string message, string reason, CancellationToken ct,
        string? field = null)
        => client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message,
            field is null ? new { reason } : new { reason, field }, ct);

    private static readonly Dictionary<string, string> RegisterRefusals = new(StringComparer.Ordinal)
    {
        ["bundled"] = "That id is one BeagleTerm ships; choose another",
        ["taken"] = "Another terminal, or an installed action, holds that id",
        ["too-many"] = $"Too many actions: a terminal holds at most {UiActionRules.MaxPerTerminal}, a host {UiActionRules.MaxTerminalActions}, and {UiActionRules.MaxInstalled} may be installed",
        ["store-failed"] = "The action could not be saved on this host",
    };

    private async Task HandleRegister(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } owner)
        {
            await Refuse(client, request, CallerIdentity.NoIdentity.Message, CallerIdentity.NoIdentity.Reason, ct);
            return;
        }
        if (request.Params is not { ValueKind: JsonValueKind.Object } p)
        {
            await Refuse(client, request, "params must be an object", "bad-request", ct);
            return;
        }
        if (UiActionText.Parse(p, out var bad) is not { } spec)
        {
            await Refuse(client, request, bad!.Message, bad.Reason, ct, bad.Field);
            return;
        }
        var install = request.GetParam("install") is { ValueKind: JsonValueKind.True };
        // An installed action stays in the user's menus for good and runs as their own choice: it is theirs to add, so a
        // terminal asks them, naming exactly what would run. Replacing one is the same question.
        var replacing = Store.Get(spec.Id) is { Source: UiActionRules.SourceInstalled };
        if (install || replacing)
        {
            var md = $"**{UserConsent.Clean(NameOf(owner) ?? "This terminal")}** wants to {(replacing ? "replace" : "install")} the action " +
                     $"**{UserConsent.Clean(spec.Title)}** (`{UserConsent.Clean(spec.Id)}`) in your menus, kept after it ends. Choosing it runs:\n\n" +
                     UiActionText.CommandBlock(spec.Command) +
                     (UiActionText.IsFolderRelative(spec.Command[0])
                         ? "\n\nThe program is named relative to the folder you choose it on, so it runs that folder's own copy."
                         : "");
            var answer = await AskUserAsync(client, owner, "Add an action to your menus?", md, ct);
            if (answer != UserConsent.Outcome.Allowed)
            {
                await Refuse(client, request, "The action was not installed: " + UserConsent.Why(answer), UserConsent.ReasonOf(answer), ct);
                return;
            }
        }
        // A terminal's actions follow its process, not its connection: bctl's connection ends as soon as this answers.
        var refused = Store.Register(spec, owner, NameOf(owner), install, out var action);
        if (refused is not null)
        {
            await Refuse(client, request, RegisterRefusals[refused], refused, ct, refused is "too-many" or "store-failed" ? null : "id");
            return;
        }
        // The owner may have ended while this was registered: its ProcessGone has run already, so the sweep is ours.
        if (!install && !IsLive(owner)) Store.OwnerGone(owner);
        if (!request.IsNotification) await client.ReplyAsync(request, new { id = action!.Id, source = action.Source }, ct);
    }

    private async Task HandleRemove(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        client.TryDeclareWindow(request);
        var id = request.GetStringParam("id");
        if (!UiActionText.IsValidId(id))
        {
            await Refuse(client, request, "Name the action to remove", "bad-id", ct, "id");
            return;
        }
        var userApproved = client.IsLocalWindow;
        if (!userApproved && caller.ProcessId is { } asker && Store.Get(id!) is { Source: not UiActionRules.SourceTerminal } shared)
        {
            var md = $"**{UserConsent.Clean(NameOf(asker) ?? "This terminal")}** wants to " +
                     $"{(shared.Source == UiActionRules.SourceBundled ? "hide" : "remove")} the action **{UserConsent.Clean(shared.Title)}** " +
                     "from your menus, for good.";
            var answer = await AskUserAsync(client, asker, "Remove an action from your menus?", md, ct);
            userApproved = answer == UserConsent.Outcome.Allowed;
            if (!userApproved)
            {
                await Refuse(client, request, "The action was not removed: " + UserConsent.Why(answer), UserConsent.ReasonOf(answer), ct, "id");
                return;
            }
        }
        var refused = Store.Remove(id!, caller.ProcessId, userApproved, out var hidden);
        switch (refused)
        {
            case null:
                if (!request.IsNotification) await client.ReplyAsync(request, new { id, removed = true, hidden }, ct);
                return;
            case "not-found":
                await Refuse(client, request, "No such action on this host", refused, ct, "id");
                return;
            case "not-yours":
                await Refuse(client, request, caller.ProcessId is null
                    ? CallerIdentity.NoIdentity.Message
                    : "That action belongs to another terminal; it goes when that terminal ends", refused, ct, "id");
                return;
            default:
                await Refuse(client, request, "The action could not be removed on this host", refused, ct);
                return;
        }
    }

    private async Task HandleList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        var target = request.GetStringParam("target");
        if (target is not null && !UiActionRules.Targets.Contains(target))
        {
            await Refuse(client, request, "target must be palette, folder, project, worktree or host", "bad-target", ct, "target");
            return;
        }
        UiActionContext? ctx = null;
        if (request.GetParam("path") is { ValueKind: JsonValueKind.String })
        {
            ctx = Runner.ResolveContext(request.Params, "window", null, out var badPath);
            if (ctx is null)
            {
                await Refuse(client, request, badPath!.Message, badPath.Reason, ct, badPath.Field);
                return;
            }
        }
        if (request.GetParam("subscribe") is { ValueKind: JsonValueKind.True })
        {
            _subscribers[client.Id] = client;
            if (LateRegistration.UndoIfClientGone(client, () => _subscribers.TryRemove(client.Id, out _))) return;
        }
        if (request.IsNotification) return;
        var actions = Store.List().Where(a => target is null || a.Targets.Contains(target))
            .Select(a => ctx is null ? a.Wire() : UiActionRunner.NotApplicable(a, ctx) is { } why ? a.Wire(false, why) : a.Wire(true));
        await client.ReplyAsync(request, new
        {
            daemonInstanceId = SessionServer.InstanceId,
            actions = actions.ToArray(),
            context = ctx,
        }, ct);
    }

    private async Task HandleRun(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        client.TryDeclareWindow(request);
        string by;
        if (caller.ProcessId is not null) by = "terminal";
        else if (client.IsWindow) by = "window";
        else
        {
            await Refuse(client, request, CallerIdentity.NoIdentity.Message, CallerIdentity.NoIdentity.Reason, ct);
            return;
        }
        var id = request.GetStringParam("id");
        if (!UiActionText.IsValidId(id) || Store.List().FirstOrDefault(a => a.Id == id) is not { } action)
        {
            await Refuse(client, request, "No such action on this host", "not-found", ct, "id");
            return;
        }
        var ctx = Runner.ResolveContext(request.GetParam("context"), by, caller.ProcessId, out var bad);
        if (ctx is null)
        {
            await Refuse(client, request, bad!.Message, bad.Reason, ct, bad.Field);
            return;
        }
        if (!CanStart())
        {
            await Refuse(client, request, "Open BeagleTerm on your computer to run actions on this host", "no-session", ct);
            return;
        }
        var (run, refused) = await Runner.StartAsync(action, ctx, by == "window" ? client.Id : null, ct);
        if (run is null)
        {
            await Refuse(client, request, refused!.Message, refused.Reason, ct, refused.Field);
            return;
        }
        if (!request.IsNotification)
            await client.ReplyAsync(request, new { runId = run.RunId, processId = run.ProcessId, context = run.Context }, ct);
    }

    private async Task HandleGet(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        var runId = request.GetStringParam("runId");
        if (string.IsNullOrEmpty(runId) || Runner.Get(runId) is not { } run)
        {
            await Refuse(client, request, "No such run on this host (runs are kept for ten minutes after they end)", "not-found", ct, "runId");
            return;
        }
        if (request.GetParam("waitMs") is { ValueKind: JsonValueKind.Number } w && w.TryGetInt32(out var ms) && ms > 0)
        {
            try { await run.Ended.Task.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(ms, UiActionRules.MaxWaitMs)), ct); }
            catch (TimeoutException) { /* still running: answered as it is */ }
        }
        await client.ReplyAsync(request, new { run = run.Wire() }, ct);
    }

    private async Task HandleResult(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } pid)
        {
            await Refuse(client, request, CallerIdentity.NoIdentity.Message, CallerIdentity.NoIdentity.Reason, ct);
            return;
        }
        if (request.Params is not { ValueKind: JsonValueKind.Object } p)
        {
            await Refuse(client, request, "params must be an object", "bad-request", ct);
            return;
        }
        var (run, refused) = await Runner.ResultAsync(pid, p, ct);
        if (run is null)
        {
            await Refuse(client, request, refused!.Message, refused.Reason, ct, refused.Field);
            return;
        }
        if (!request.IsNotification) await client.ReplyAsync(request, new { runId = run.RunId, run = run.Wire() }, ct);
    }
}
