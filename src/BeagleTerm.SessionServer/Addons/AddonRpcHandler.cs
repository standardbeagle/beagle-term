using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>What the page lists besides add-ons, and who asks the user; wired by the daemon, faked by tests.</summary>
internal sealed class HookedSources
{
    public Func<IReadOnlyList<StatusItems.StatusItem>> StatusItems { get; init; } = () => [];
    public Func<IReadOnlyList<(StatusItems.StatusCommandSpec Spec, bool Off)>> StatusCommands { get; init; } = () => [];
    /// <summary>Runs a configured status command again now (<c>started</c>, <c>running</c>, <c>not-found</c>).</summary>
    public Func<string, string> RunStatusCommand { get; init; } = _ => "not-found";
    /// <summary>The actions in the window's menus, those switched off included.</summary>
    public Func<IReadOnlyList<(Capabilities.UiActions.UiAction Action, bool Off)>> Actions { get; init; } = () => [];
    /// <summary>Puts a bundled action the user hid back in the menus; false when it could not be.</summary>
    public Func<string, bool> ShowAction { get; init; } = _ => true;
    /// <summary>A terminal's name.</summary>
    public Func<string, string?> NameOf { get; init; } = _ => null;
    /// <summary>The program a terminal was started to run (<c>bctl op start</c>), or null for a shell or an agent.</summary>
    public Func<string, (string Command, IReadOnlyList<string> Args)?> OperationOf { get; init; } = _ => null;
    /// <summary>What a running terminal last printed, and when.</summary>
    public Func<string, (string? Text, DateTimeOffset? At)> OutputOf { get; init; } = _ => (null, null);
    /// <summary>What this host is called, where the user is asked about it.</summary>
    public string HostName { get; init; } = "this host";
    /// <summary>Ends a terminal whose program is now an add-on.</summary>
    public Func<string, Task> EndTerminal { get; init; } = _ => Task.CompletedTask;
    /// <summary>Whether the first terminal was started by the second (a proven link, however many steps up).</summary>
    public Func<string, string, bool> IsStartedBy { get; init; } = (_, _) => false;
    /// <summary>The terminal a pane, process id or name means.</summary>
    public Func<string, TerminalReference.Answer> LocateTerminal { get; init; } = TerminalReference.Answer.Unknown;
    /// <summary>Puts an outside service's tag (<see cref="SupervisedKind.OutsideTag"/>) on a terminal; false when it cannot.</summary>
    public Func<string, string, bool> MarkOutside { get; init; } = (_, _) => false;
    /// <summary>The programs that stay on without a service's entry (<see cref="ManagedProcess.StaysOn"/>), and what each says of itself.</summary>
    public Func<IReadOnlyList<AddonView>> Undeclared { get; init; } = () => [];
    public AgentIntegrations? Agents { get; init; }
    /// <summary>The user set an agent up (true) or took it out again here, so nobody asks about it any more.</summary>
    public Action<string, bool> AgentAnswered { get; init; } = (_, _) => { };
    /// <summary>This install has the <c>tbl</c> command for its PowerShell terminals.</summary>
    public Func<bool> HasPromptTable { get; init; } = () => false;
    /// <summary><c>BEAGLE_AGENT_PLUGIN=off</c> on this host.</summary>
    public Func<bool> AgentPluginSwitchedOff { get; init; } = () => false;
    public Func<IReadOnlyList<AddonOffer>> Offers { get; init; } = () => [];
    /// <summary>
    /// Asks the user, on the calling terminal (client id, process id, title, markdown); only Allowed allows. Null: nobody can
    /// be asked, so it is refused (<see cref="UserConsent.AskOnceAsync"/>).
    /// </summary>
    public Func<string, string, string, string, CancellationToken, Task<UserConsent.Outcome>>? AskUser { get; init; }
}

/// <summary>
/// <c>addon.*</c>: the wire of <see cref="AddonSupervisor"/> and of the one list of everything hooked up on this host
/// (<see cref="HookedItems"/>) — Settings > Add-ons and the phone (through the window's relay) and <c>bctl addon</c>.
///
/// <para>
/// <b>What runs with the server is the user's to choose.</b> An add-on is started again with every server and runs as the
/// user, so only the user's own window changes the list unasked. A terminal's add, replace, remove, on or off asks the user
/// first, on that terminal (<see cref="SupervisedRpcHandler"/>, <see cref="UserConsent"/>), showing every word that would run; a client with no identity is
/// refused. A remote window (the phone, whose device the web host's gate has judged) turns things on and off and restarts
/// them: it can name nothing that is not already there, and it edits no agent's own settings. A terminal may restart what is
/// on, which runs what the user already chose; running a status-bar command is a window's click. Anyone may list.
/// What the user approved is what is changed: every change carries the entry it was asked about (<see cref="AddonExpectation"/>).
/// </para>
/// </summary>
internal sealed class AddonRpcHandler : SupervisedRpcHandler
{
    /// <param name="addons">Null on a test daemon that runs none: every method says so.</param>
    public AddonRpcHandler(AddonSupervisor? addons, HookedSources? sources = null)
        : base(addons, sources, SupervisedKind.Addon)
    {
        // Literal names: bctl's capability test reads the daemon's source for them.
        Register("addon.list", RpcWork.Plumbing, HandleListAsync);
        Register("addon.hooked", RpcWork.Plumbing, HandleHookedAsync);
        Register("addon.offers", RpcWork.Plumbing, HandleOffersAsync);
        Register("addon.switch", RpcWork.Plumbing, HandleSwitchAsync);
        Register("addon.add", RpcWork.Plumbing, HandleAddAsync);
        Register("addon.remove", RpcWork.Plumbing, HandleRemoveAsync);
        Register("addon.enable", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, true, ct));
        Register("addon.disable", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, false, ct));
        Register("addon.restart", RpcWork.Plumbing, HandleRestartAsync);
    }

    /// <summary>A terminal's change waits for the user, so a live upgrade has it asked again rather than wait with it.</summary>
    internal override LiveUpgrade.HandoverRule? HandoverRuleOf(JsonRpcRequest request) =>
        request.Method is "addon.add" or "addon.switch" or "addon.remove" or "addon.enable" or "addon.disable"
            && request.GetStringParam(ProcessTokens.Param) is not null ? LiveUpgrade.HandoverRule.AskAgain : null;

    // ---- the one list --------------------------------------------------------------------------------------------------

    private async Task HandleHookedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        client.TryDeclareWindow(request);
        var raw = EditsHere(client, request);
        var (addons, problems) = await _addons!.ListAsync(ct).ConfigureAwait(false);
        var items = _sources.StatusItems();
        var list = addons.Select(a => HookedItems.Program(a, items, raw, a.ProcessId is { } pid ? _sources.OutputOf(pid) : default)).ToList();
        list.AddRange(_sources.StatusCommands().Select(c =>
            HookedItems.Status(c.Spec, c.Off, items.FirstOrDefault(i => i.Id == StatusItems.StatusItemStore.ConfiguredId(c.Spec.Id)))));
        var addonPids = addons.Select(a => a.ProcessId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        list.AddRange(items.Where(i => i.Source == StatusItems.StatusItemSources.Pushed && i.OwnerProcessId is { } o && !addonPids.Contains(o))
            .Select(i => HookedItems.Live(i, _sources.NameOf(i.OwnerProcessId!), _sources.OperationOf(i.OwnerProcessId!), raw)));
        list.AddRange(_sources.Actions().Select(a => HookedItems.Action(a.Action, a.Off)));
        if (_sources.HasPromptTable()) list.Add(HookedItems.PromptTable(_addons.Off.Contains(HookedItems.PromptTableId)));
        var agentsReady = true;
        if (_sources.Agents is { } agents)
        {
            var switchedOff = _sources.AgentPluginSwitchedOff();
            var off = _addons.Off;
            var (known, ready) = await agents.ListForPageAsync(ct).ConfigureAwait(false);
            agentsReady = ready;
            list.AddRange(known.Where(a => a.Installed)
                .Select(a => HookedItems.Agent(a, off.Contains(HookedItems.AgentPrefix + a.Agent), switchedOff)));
        }
        await client.ReplyAsync(request, new
        {
            items = list.Select(i => i.Wire()).ToArray(),
            agentsReady,
            problems,
            path = _addons.ConfigPath,
            host = Posts.PostRpcHandler.HostName(),
        }, ct);
    }

    /// <summary>The one agent with a plugin of its own: a copy the user installed in it is theirs, and is not switched here.</summary>
    internal const string ClaudeAgent = "claude";

    private async Task HandleOffersAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        client.TryDeclareWindow(request);
        var offers = await Task.Run(_sources.Offers, ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new { offers = offers.Select(o => o.Wire()).ToArray(), secrets = EditsHere(client, request) ? HeldSecretNames() : [] }, ct);
    }

    /// <summary>The user's own window, whose form is given a command as written and the names of the secrets it may use.</summary>
    private static bool EditsHere(ServerClient client, JsonRpcRequest request) => CallerIdentity.Of(client, request) is { IsLocalWindow: true, ProcessId: null };

    /// <summary>The names (never values) of the secrets this host holds, for the form's list.</summary>
    private static string[] HeldSecretNames() =>
        Secrets.SecretLeaseCache.Process.ResolveAll().Found.Select(l => l.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary><c>addon.switch {id, on, restart?}</c>: anything on the page, by its id; <c>restart</c> runs it again instead.</summary>
    private async Task HandleSwitchAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var id = request.GetStringParam("id");
        var restart = request.GetParam("restart") is { ValueKind: JsonValueKind.True };
        if (!restart && request.GetParam("on") is not { ValueKind: JsonValueKind.True or JsonValueKind.False })
        {
            await RefuseAsync(client, request, "bad-request", "Say on or off", ct);
            return;
        }
        var on = request.GetParam("on") is { ValueKind: JsonValueKind.True };
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is null && !caller.IsWindow)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Reason, CallerIdentity.NoIdentity.Message, ct);
            return;
        }
        try
        {
            if (id is not null && id.StartsWith(HookedItems.ProgramPrefix, StringComparison.Ordinal) && AddonEntry.IsValidName(id[HookedItems.ProgramPrefix.Length..]))
            {
                var name = id[HookedItems.ProgramPrefix.Length..];
                if (restart) await _addons!.RestartAsync(name, ct).ConfigureAwait(false);
                else
                {
                    var (no, seen) = await MayTurnAsync(client, request, name, on, ct).ConfigureAwait(false);
                    if (no is { } refused) throw new AddonRefusal(refused.Reason, refused.Message);
                    await _addons!.SetEnabledAsync(name, on, ct, seen).ConfigureAwait(false);
                }
            }
            else if (HookedItems.IsSwitchId(id))
            {
                if (restart)
                {
                    if (caller.ProcessId is not null) throw new AddonRefusal("not-window", "Only a BeagleTerm window runs a status-bar command");
                    var state = id!.StartsWith(HookedItems.StatusPrefix, StringComparison.Ordinal) ? _sources.RunStatusCommand(id[HookedItems.StatusPrefix.Length..]) : "not-found";
                    if (state == "not-found") throw new AddonRefusal("not-found", "Nothing to run again there");
                }
                else
                {
                    var (what, here, hidden) = await DescribeSwitchAsync(id!, on, ct).ConfigureAwait(false);
                    if (on && hidden && caller.ProcessId is not null) throw new AddonRefusal(HiddenPart.Reason, HiddenPart.Message);
                    if (await MayChangeAsync(client, request, remote: !here, on ? "Turn this on?" : "Turn this off?",
                            who => $"{who} wants to turn {(on ? "on" : "off")} {what}", ct).ConfigureAwait(false) is { } no)
                    { await RefuseAsync(client, request, no.Reason, no.Message, ct); return; }
                    // The card stood open a while: what it described must still be what this id names.
                    async Task<bool> Unchanged() => caller.ProcessId is null || await DescribeSwitchAsync(id!, on, ct).ConfigureAwait(false) == (what, here, hidden);
                    if (!await Unchanged().ConfigureAwait(false))
                        throw new AddonRefusal("changed", "It changed while the user was asked; nothing was switched");
                    if (on && id!.StartsWith(HookedItems.ActionPrefix, StringComparison.Ordinal) && !_sources.ShowAction(id[HookedItems.ActionPrefix.Length..]))
                        throw new AddonRefusal("failed", "It could not be put back on this host");
                    var agent = id!.StartsWith(HookedItems.AgentPrefix, StringComparison.Ordinal) ? id[HookedItems.AgentPrefix.Length..] : null;
                    var integration = agent is null || _sources.Agents is null ? null
                        : (await _sources.Agents.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Agent == agent);
                    if (agent is not null and not ClaudeAgent && integration is null)
                        throw new AddonRefusal("failed", "This host's agents could not be read, so nothing was changed");
                    if (integration is not null && EditsSettings(integration, on)
                        && await _sources.Agents!.SetAsync(agent!, on, ct).ConfigureAwait(false) is { } failed) throw new AddonRefusal("failed", failed);
                    // Switching the per-start tools on says nothing about the agent's settings: its card may still come.
                    if (integration is not null && agent != ClaudeAgent && (!on || EditsSettings(integration, on))) _sources.AgentAnswered(agent!, on);
                    if (integration is not { PerStart: false }) await _addons!.SetSwitchAsync(id!, on, ct, Unchanged).ConfigureAwait(false);
                }
            }
            else throw new AddonRefusal("not-found", "No such thing on this host");
            await client.ReplyAsync(request, new { id, on, restarted = restart }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    /// <summary>
    /// Whether the switch changes the agent's own settings: always for one that has only those, and for one that is given the tools
    /// per start when it is switched off and is registered there too, so that one step takes them back.
    /// </summary>
    private static bool EditsSettings(AgentIntegration agent, bool on) =>
        agent.Agent != ClaudeAgent && (!agent.PerStart || (!on && agent.SetUp));

    /// <summary>
    /// What switching <paramref name="id"/> does, in words for the user who is asked, and whether it is only for the window on
    /// their computer (<c>Here</c>: it edits an agent's own settings file), and whether part of its command is
    /// <c>Hidden</c> as a credential. Refused when nothing on this host has that id.
    /// </summary>
    private async Task<(string What, bool Here, bool Hidden)> DescribeSwitchAsync(string id, bool on, CancellationToken ct)
    {
        if (id.StartsWith(HookedItems.StatusPrefix, StringComparison.Ordinal)
            && _sources.StatusCommands().Where(c => HookedItems.StatusPrefix + c.Spec.Id == id).Select(c => c.Spec).FirstOrDefault() is { } spec)
            return ("a status-bar command. " + (on
                ? $"It runs {(spec.IntervalSeconds is { } s ? $"every {s} s" : "when you click it")} on this host:" : "It no longer runs:")
                + "\n\n" + UserConsent.CommandBlock([AddonRules.ShownLine(spec.Command)]), false, AddonRules.ShownLine(spec.Command) != spec.Command);
        if (id.StartsWith(HookedItems.AgentPrefix, StringComparison.Ordinal) && _sources.Agents is { } agents
            && (await agents.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Installed && HookedItems.AgentPrefix + a.Agent == id) is { } agent)
            return EditsSettings(agent, on)
                ? ($"BeagleTerm's tools for {UserConsent.Clean(agent.Title)}. This edits its settings file{(agent.File is { } f ? ":\n\n" + UserConsent.CommandBlock([f]) : ".")}", true, false)
                : ($"BeagleTerm's skills and tools for {UserConsent.Clean(agent.Title)} sessions started on this host.", false, false);
        if (id == HookedItems.PromptTableId && _sources.HasPromptTable())
            return ("the `tbl` command in PowerShell terminals started on this host.", false, false);
        if (_sources.Actions().Where(a => HookedItems.ActionPrefix + a.Action.Id == id).Select(a => a.Action).FirstOrDefault() is { } action)
            return ($"the action **{UserConsent.Clean(action.Title)}** in your menus." + (on ? " Choosing it runs:\n\n" + UserConsent.CommandBlock(AddonRules.ShownArgs(action.Command)) : ""), false, !AddonRules.ShownArgs(action.Command).SequenceEqual(action.Command));
        throw new AddonRefusal("not-found", "No such thing on this host");
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var (addons, problems) = await _addons!.ListAsync(ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            addons = addons.Select(a => a.Wire()).ToArray(),
            problems,
            path = _addons.ConfigPath,
            host = Posts.PostRpcHandler.HostName(),
        }, ct);
    }
}
