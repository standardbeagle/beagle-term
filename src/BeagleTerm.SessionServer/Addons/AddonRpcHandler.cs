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
    public AgentIntegrations? Agents { get; init; }
    /// <summary>This install has the <c>tbl</c> command for its PowerShell terminals.</summary>
    public Func<bool> HasPromptTable { get; init; } = () => false;
    /// <summary><c>BEAGLE_AGENT_PLUGIN=off</c> on this host.</summary>
    public Func<bool> AgentPluginSwitchedOff { get; init; } = () => false;
    public Func<IReadOnlyList<AddonOffer>> Offers { get; init; } = () => [];
    /// <summary>
    /// Asks the user, on the calling terminal (client id, process id, title, markdown); true only on Allow. Null: nobody can
    /// be asked, so it is refused (<see cref="UserConsent.AskOnceAsync"/>).
    /// </summary>
    public Func<string, string, string, string, CancellationToken, Task<bool>>? AskUser { get; init; }
}

/// <summary>
/// <c>addon.*</c>: the wire of <see cref="AddonSupervisor"/> and of the one list of everything hooked up on this host
/// (<see cref="HookedItems"/>) — Settings > Add-ons and the phone (through the window's relay) and <c>bctl addon</c>.
///
/// <para>
/// <b>What runs with the server is the user's to choose.</b> An add-on is started again with every server and runs as the
/// user, so only the user's own window changes the list unasked. A terminal's add, replace, remove, on or off asks the user
/// first, on that terminal (<see cref="UserConsent"/>), showing every word that would run; a client with no identity is
/// refused. A remote window (the phone, whose device the web host's gate has judged) turns things on and off and restarts
/// them: it can name nothing that is not already there, and it edits no agent's own settings. A terminal may restart what is
/// on, which runs what the user already chose; running a status-bar command is a window's click. Anyone may list.
/// What the user approved is what is changed: every change carries the entry it was asked about (<see cref="AddonExpectation"/>).
/// </para>
/// </summary>
internal sealed class AddonRpcHandler : RpcHandlerBase
{
    private readonly AddonSupervisor? _addons;
    private readonly HookedSources _sources;

    /// <param name="addons">Null on a test daemon that runs none: every method says so.</param>
    public AddonRpcHandler(AddonSupervisor? addons, HookedSources? sources = null)
    {
        _addons = addons;
        _sources = sources ?? new HookedSources();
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

    // ---- who may change what -------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the change may be made: the user's own window always; a remote window only where <paramref name="remote"/>
    /// says so; a terminal when the user allows it now. Null when it may; else (reason, message).
    /// </summary>
    private async Task<(string Reason, string Message)?> MayChangeAsync(ServerClient client, JsonRpcRequest request, bool remote,
        string title, Func<string, string> markdown, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is not { } asker)
        {
            if (caller.IsLocalWindow || (remote && caller.IsWindow)) return null;
            return caller.IsWindow
                ? ("not-here", "Only the BeagleTerm window on your computer adds or removes these")
                : (CallerIdentity.NoIdentity.Reason, CallerIdentity.NoIdentity.Message);
        }
        var allowed = false;
        if (_sources.AskUser is { } ask)
            try { allowed = await ask(client.Id, asker, title, markdown($"The terminal **{UserConsent.Clean(_sources.NameOf(asker) ?? "(unnamed)")}**"), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"addons: consent question failed ({ex.GetType().Name})"); }
        return allowed ? null : ("user-declined", "The user did not allow this change");
    }

    /// <summary>
    /// The command exactly as it would run — every word, JSON-quoted, in a fence longer than any run of backticks in it — so
    /// nothing in it can be cut short or drawn as something else in what the user approves.
    /// </summary>
    internal static string CommandBlock(IEnumerable<string> argv)
    {
        var line = string.Join(' ', argv.Select(a => JsonSerializer.Serialize(a)));
        int longest = 0, run = 0;
        foreach (var c in line) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}\n{line}\n{fence}";
    }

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
                .Select(a => HookedItems.Agent(a, a.Agent == ClaudeAgent, off.Contains(HookedItems.AgentPrefix + a.Agent), switchedOff)));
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

    /// <summary>The one agent BeagleTerm gives its plugin per session (<see cref="AgentPluginEnvironment"/>).</summary>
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
                    if (agent is not null && agent != ClaudeAgent)
                    {
                        if (_sources.Agents is null) throw new AddonRefusal("unsupported", "This session server cannot set agents up");
                        if (await _sources.Agents.SetAsync(agent, on, ct).ConfigureAwait(false) is { } failed) throw new AddonRefusal("failed", failed);
                    }
                    else await _addons!.SetSwitchAsync(id, on, ct, Unchanged).ConfigureAwait(false);
                }
            }
            else throw new AddonRefusal("not-found", "No such thing on this host");
            await client.ReplyAsync(request, new { id, on, restarted = restart }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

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
                + "\n\n" + CommandBlock([AddonRules.ShownLine(spec.Command)]), false, AddonRules.ShownLine(spec.Command) != spec.Command);
        if (id.StartsWith(HookedItems.AgentPrefix, StringComparison.Ordinal) && _sources.Agents is { } agents
            && (await agents.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.Installed && HookedItems.AgentPrefix + a.Agent == id) is { } agent)
            return agent.Agent == ClaudeAgent
                ? ($"BeagleTerm's skills and tools for {UserConsent.Clean(agent.Title)} sessions started on this host.", false, false)
                : ($"BeagleTerm's tools for {UserConsent.Clean(agent.Title)}. This edits its settings file{(agent.File is { } f ? ":\n\n" + CommandBlock([f]) : ".")}", true, false);
        if (id == HookedItems.PromptTableId && _sources.HasPromptTable())
            return ("the `tbl` command in PowerShell terminals started on this host.", false, false);
        if (_sources.Actions().Where(a => HookedItems.ActionPrefix + a.Action.Id == id).Select(a => a.Action).FirstOrDefault() is { } action)
            return ($"the action **{UserConsent.Clean(action.Title)}** in your menus." + (on ? " Choosing it runs:\n\n" + CommandBlock(AddonRules.ShownArgs(action.Command)) : ""), false, !AddonRules.ShownArgs(action.Command).SequenceEqual(action.Command));
        throw new AddonRefusal("not-found", "No such thing on this host");
    }

    /// <summary>Whether it may be turned on or off, and the entry that was decided on.</summary>
    private async Task<((string Reason, string Message)? No, AddonExpectation Seen)> MayTurnAsync(ServerClient client, JsonRpcRequest request, string name, bool on, CancellationToken ct)
    {
        if (await _addons!.EntryOfAsync(name, ct).ConfigureAwait(false) is not { } entry)
            return (("not-found", $"No add-on named '{name}'"), default);
        string[] words = [entry.Command, .. entry.Args];
        // The user cannot approve for a terminal what the card cannot show them.
        if (on && AsksForATerminal(client, request) && !AddonRules.ShownArgs(words).SequenceEqual(words)) return (HiddenPart, default);
        var no = await MayChangeAsync(client, request, remote: true, on ? "Turn an add-on on?" : "Turn an add-on off?",
            who => $"{who} wants to turn the add-on **{UserConsent.Clean(name)}** {(on ? $"on: it runs as you on **{Where(entry)}**, now and every time BeagleTerm's session server starts there" : "off")}."
                + (on ? " It runs:\n\n" + CommandBlock(AddonRules.ShownArgs(words)) + ProgramLine(entry) + SecretsLine(entry.Secrets) : ""), ct).ConfigureAwait(false);
        return (no, new AddonExpectation(entry.Stamp));
    }

    private static readonly (string Reason, string Message) HiddenPart =
        ("literal-secret", "Its command line holds a credential, which cannot be shown to the user who is asked; turn it on in Settings > Add-ons");

    private static bool AsksForATerminal(ServerClient client, JsonRpcRequest request) => CallerIdentity.Of(client, request).ProcessId is not null;

    /// <summary>The host an add-on runs on: one file may be shared across machines, so it need not be this one.</summary>
    private string Where(AddonEntry entry) => UserConsent.Clean(_addons!.RunsHere(entry) ? _sources.HostName : entry.Host);

    /// <summary>Which file a command names on this host now, when the command does not say it itself.</summary>
    private string ProgramLine(AddonEntry entry) =>
        !_addons!.RunsHere(entry) ? "\n\nThat is another computer, where this session server cannot check the command."
        : _addons.ProgramOf(entry.Command) is not { } file ? "\n\nIts command is not on this host now."
        : file == entry.Command ? "" : "\n\nThat program is:\n\n" + CommandBlock([file]);

    private async Task<bool> UnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_addons is not null) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This session server runs no add-ons",
            new { reason = "unsupported" }, ct);
        return true;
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

    private static string SecretsLine(IReadOnlyList<string>? secrets) => secrets is { Count: > 0 }
        ? $"\n\nIt is given the secret{(secrets.Count == 1 ? "" : "s")} {string.Join(", ", secrets.Select(x => $"`{x}`"))}." : "";

    private async Task HandleAddAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var name = request.GetStringParam("name");
        var command = request.GetStringParam("command");
        if (!AddonEntry.IsValidName(name))
        {
            await RefuseAsync(client, request, "bad-name", "An add-on's name is 1-48 letters, digits, '.', '_' or '-'", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(command) || command.Length > 1024 || command.Any(char.IsControl))
        {
            await RefuseAsync(client, request, "bad-command", "An add-on needs a command (one line, at most 1024 characters)", ct);
            return;
        }
        var args = new List<string>();
        // Counted before any of it is read: nothing here is bounded by what comes after.
        if (request.GetParam("args") is { ValueKind: JsonValueKind.Array } all && all.GetArrayLength() > AddonEntry.MaxArgs)
        {
            await RefuseAsync(client, request, "bad-args", $"At most {AddonEntry.MaxArgs} arguments", ct);
            return;
        }
        if (request.GetParam("args") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var a in arr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.String || a.GetString() is not { Length: <= 1024 } s || s.Any(char.IsControl))
                {
                    await RefuseAsync(client, request, "bad-args", "Each argument is one line of at most 1024 characters", ct);
                    return;
                }
                args.Add(s);
            }
        var host = request.GetStringParam("host") is { Length: > 0 and <= 255 } h && !h.Any(char.IsControl) ? h : AddonEntry.LocalHost;
        var enabled = request.GetParam("enabled") is not { ValueKind: JsonValueKind.False };
        var service = request.GetParam("service") is not { ValueKind: JsonValueKind.False };
        // The booking's own bounds (LaunchBooking.Service): a floor it would drop is refused here, never stored and ignored.
        var cores = AddonEntry.DefaultCores;
        if (request.GetParam("cores") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } c)
        {
            if (c.ValueKind != JsonValueKind.Number || !c.TryGetDouble(out cores) || !AddonEntry.CoresInBounds(cores))
            {
                await RefuseAsync(client, request, "bad-booking", $"An add-on's cores is {AddonEntry.CoresBounds}", ct);
                return;
            }
        }
        var mem = AddonEntry.DefaultMemoryMb;
        if (request.GetParam("mem") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } m)
        {
            if (m.ValueKind != JsonValueKind.Number || !m.TryGetInt32(out mem) || !AddonEntry.MemoryInBounds(mem))
            {
                await RefuseAsync(client, request, "bad-booking", $"An add-on's mem is {AddonEntry.MemoryBounds}", ct);
                return;
            }
        }
        var secrets = new List<string>();
        if (request.GetParam("secrets") is { ValueKind: JsonValueKind.Array } named)
            foreach (var n in named.EnumerateArray())
            {
                if (named.GetArrayLength() > AddonEntry.MaxSecrets || n.ValueKind != JsonValueKind.String || !Secrets.SecretRules.IsValidName(n.GetString()))
                {
                    await RefuseAsync(client, request, "bad-secrets", $"Secrets are names from Settings > Secrets, at most {AddonEntry.MaxSecrets}", ct);
                    return;
                }
                if (!secrets.Contains(n.GetString()!)) secrets.Add(n.GetString()!);
            }
        var replace = request.GetParam("replace") is { ValueKind: JsonValueKind.True };
        client.TryDeclareWindow(request);
        var asker = CallerIdentity.Of(client, request).ProcessId;
        string[] words = [command, .. args];
        // A credential typed into a command line is shown to nobody afterwards, so a terminal's cannot be shown to the user who
        // is asked about it either: it names a stored secret instead.
        if (asker is not null && !AddonRules.ShownArgs(words).SequenceEqual(words))
        {
            await RefuseAsync(client, request, "literal-secret", "That command line holds a credential; store it in Settings > Secrets and name it with --secret", ct);
            return;
        }
        var by = asker is null ? "you, in Settings" : "terminal " + (AddonEntry.ShownText(_sources.NameOf(asker), 60) ?? "(unnamed)") + ", allowed by you";
        var entry = new AddonEntry(name!, command, args, host, enabled, service, cores, mem, secrets.Count > 0 ? secrets : null,
            AddonEntry.ShownText(request.GetStringParam("about"), AddonEntry.MaxAboutChars), by);
        var had = await _addons!.EntryOfAsync(name!, ct).ConfigureAwait(false);
        if (had is not null && !replace)
        {
            await RefuseAsync(client, request, "exists", $"Add-on '{name}' already exists (replace it, or remove it first)", ct);
            return;
        }
        // Changing what a turned-off add-on runs does not turn it on.
        if (had is not null && request.GetParam("enabled") is not { ValueKind: JsonValueKind.True or JsonValueKind.False })
            entry = entry with { Enabled = enabled = had.Enabled };
        if (await MayChangeAsync(client, request, remote: false, had is null ? "Add an add-on?" : "Replace an add-on?",
                who => $"{who} wants to {(had is null ? "add" : "replace")} the add-on **{UserConsent.Clean(name!)}**. "
                    + (enabled ? $"It runs as you on **{Where(entry)}**, {(had is null ? "now and " : "")}every time BeagleTerm's session server starts there, and is started again if it crashes:" : $"It is {(had is null ? "added turned" : "")} off. Turned on, it runs as you on **{Where(entry)}**:")
                    + "\n\n" + CommandBlock(words) + ProgramLine(entry)
                    + SecretsLine(secrets)
                    + (had is not null ? "\n\nNow it runs this, until it is restarted:\n\n" + CommandBlock(AddonRules.ShownArgs([had.Command, .. had.Args])) : ""), ct).ConfigureAwait(false) is { } no)
        {
            await RefuseAsync(client, request, no.Reason, no.Message, ct);
            return;
        }
        try
        {
            var view = await _addons!.AddAsync(entry, replace, ct, new AddonExpectation(had?.Stamp)).ConfigureAwait(false);
            // "Keep it running": the same program was started by hand in a terminal, and two of them would show everything twice.
            // The user's window says which; only a terminal that was started to run a program is ever ended.
            // It is ended only while it still runs this very command, and only once the add-on does.
            if (asker is null && view.State == AddonStates.Running && request.GetStringParam("takeOver") is { } from && from != view.ProcessId
                && _sources.OperationOf(from) is { } running && running.Command == entry.Command && running.Args.SequenceEqual(entry.Args))
                await _sources.EndTerminal(from).ConfigureAwait(false);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleRemoveAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        if (await _addons!.EntryOfAsync(name, ct).ConfigureAwait(false) is not { } entry)
        {
            await RefuseAsync(client, request, "not-found", $"No add-on named '{name}'", ct);
            return;
        }
        if (await MayChangeAsync(client, request, remote: false, "Remove an add-on?",
                who => $"{who} wants to remove the add-on **{UserConsent.Clean(name)}**: it is ended now and no longer starts on **{UserConsent.Clean(_sources.HostName)}**.", ct).ConfigureAwait(false) is { } no)
        { await RefuseAsync(client, request, no.Reason, no.Message, ct); return; }
        try
        {
            await _addons!.RemoveAsync(name, ct, new AddonExpectation(entry.Stamp)).ConfigureAwait(false);
            await client.ReplyAsync(request, new { removed = name }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleEnableAsync(ServerClient client, JsonRpcRequest request, bool enabled, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        var (refused, seen) = await MayTurnAsync(client, request, name, enabled, ct).ConfigureAwait(false);
        if (refused is { } no) { await RefuseAsync(client, request, no.Reason, no.Message, ct); return; }
        try
        {
            var view = await _addons!.SetEnabledAsync(name, enabled, ct, seen).ConfigureAwait(false);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleRestartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is null && !caller.IsWindow)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Reason, CallerIdentity.NoIdentity.Message, ct);
            return;
        }
        try
        {
            var view = await _addons!.RestartAsync(name, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private static async Task<string?> NameAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.GetStringParam("name");
        if (AddonEntry.IsValidName(name)) return name;
        await RefuseAsync(client, request, "bad-name", "Name the add-on (1-48 letters, digits, '.', '_' or '-')", ct);
        return null;
    }

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string reason, string message, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);
}
