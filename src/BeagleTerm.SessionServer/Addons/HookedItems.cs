using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.UiActions;
using BeagleTerm.SessionServer.StatusItems;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>What kind of thing is hooked up to BeagleTerm on a host.</summary>
internal static class HookedKinds
{
    /// <summary>An add-on: a program that starts with the server (<see cref="AddonSupervisor"/>).</summary>
    public const string Program = "program";
    /// <summary>A status-bar command the window configured (<see cref="StatusCommandRunner"/>).</summary>
    public const string Status = "status";
    /// <summary>A status-bar item a terminal put there: gone with the terminal.</summary>
    public const string Live = "live";
    /// <summary>A command a script or an agent added to the window's menus and palette (docs/features/ui-actions.md).</summary>
    public const string Action = "action";
    /// <summary>An agent CLI that is given BeagleTerm's tools and skills.</summary>
    public const string Agent = "agent";
    /// <summary>A command BeagleTerm adds to the shells it starts (<see cref="PromptTable"/>).</summary>
    public const string Prompt = "prompt";
}

/// <summary>What the window may do with one: the daemon says, the page only shows the buttons.</summary>
internal sealed record HookedActions(bool Switch = false, bool Restart = false, bool Remove = false, bool Edit = false, bool Keep = false);

/// <summary>A program's raw command, for the form that changes it: only ever sent to the user's own window.</summary>
internal sealed record HookedCommand(string Command, IReadOnlyList<string> Args, IReadOnlyList<string> Secrets, string? Host, bool Service, double? Cores, int? Mem);

/// <summary>One thing hooked up to BeagleTerm on this host, whatever owns it (docs/features/addons.md, "One page").</summary>
internal sealed record HookedItem(
    string Id, string Kind, string Name, string? About, IReadOnlyList<string> Shows, string? Command,
    bool? On, string State, bool Trouble, string? Reason, string? Output, DateTimeOffset? OutputAt,
    string? ProcessId, DateTimeOffset? StartedAt, DateTimeOffset? RetryAt, string? AddedBy, IReadOnlyList<string> Secrets,
    HookedActions Can, HookedCommand? Edit = null)
{
    public object Wire() => new
    {
        id = Id, kind = Kind, name = Name, about = About, shows = Shows, command = Command, on = On, state = State, trouble = Trouble,
        reason = Reason, output = Output, outputAt = OutputAt, processId = ProcessId, startedAt = StartedAt, retryAt = RetryAt,
        addedBy = AddedBy, secrets = Secrets,
        can = new { @switch = Can.Switch, restart = Can.Restart, remove = Can.Remove, edit = Can.Edit, keep = Can.Keep },
        edit = Edit is null ? null : new { command = Edit.Command, args = Edit.Args, secrets = Edit.Secrets, host = Edit.Host, service = Edit.Service, cores = Edit.Cores, mem = Edit.Mem },
    };
}

/// <summary>
/// The one list of everything hooked up on this host: a view over the stores that own each kind, never a store of its own.
/// How each is doing, why, and what may be done with it are decided here, so the window, the phone and <c>bctl</c> say the
/// same.
/// </summary>
internal static partial class HookedItems
{
    internal const string AgentPrefix = "agent:", StatusPrefix = "status:", ActionPrefix = "action:", ProgramPrefix = "program:";

    /// <summary>Where a thing shows up, in the words the page uses.</summary>
    internal const string OnStatusBar = "Status bar", InAgents = "Agents' tools", InPowerShell = "PowerShell terminals";

    /// <summary>The switch of <c>tbl</c>, the one command BeagleTerm adds to a prompt.</summary>
    internal const string PromptTableId = "prompt:tbl";

    [GeneratedRegex(@"\A(agent|status|action|prompt):[A-Za-z0-9][A-Za-z0-9._\-]{0,79}\z")]
    private static partial Regex SwitchId();

    /// <summary>Whether an id names something that is switched on and off through the <c>off</c> line of addons.kdl.</summary>
    public static bool IsSwitchId(string? id) => id is not null && SwitchId().IsMatch(id);

    /// <param name="raw">The caller is the user's own window: it may be given the command as written, to edit it.</param>
    public static HookedItem Program(AddonView a, IReadOnlyList<StatusItem> items, bool raw, (string? Text, DateTimeOffset? At) now = default)
    {
        var shows = a.ProcessId is { } pid && items.Any(i => i.OwnerProcessId == pid) ? new[] { OnStatusBar } : [];
        var trouble = a.State is AddonStates.Backoff or AddonStates.CrashLoop or AddonStates.Missing or AddonStates.Unsure
            || (a.State == AddonStates.Waiting && a.Entry?.Secrets is { Count: > 0 });
        var reason = a.State switch
        {
            AddonStates.Backoff => a.LastError,
            AddonStates.CrashLoop => $"Stopped after {AddonRules.LoopCrashes} crashes in {AddonRules.CrashWindow.TotalMinutes:0} minutes. The last one {a.LastError}.",
            AddonStates.Missing or AddonStates.Unsure => a.LastError,
            AddonStates.Waiting => a.Entry?.Secrets is { Count: > 0 } && a.LastError is { } e ? e : "The session server is about to be replaced; it starts with the next one",
            AddonStates.Stopping => "Asked to end; it has not ended yet",
            AddonStates.OtherHost => $"Declared for {a.Host}",
            _ => null,
        };
        var here = a.State != AddonStates.OtherHost;
        return new HookedItem(ProgramPrefix + AddonRules.Key(a.Name), HookedKinds.Program, a.Name, a.Entry?.About, shows, a.Command,
            a.Enabled, a.State, trouble, reason, trouble ? a.LastOutput : AddonRules.LastLines(now.Text), trouble ? a.LastErrorAt : now.At, a.ProcessId, a.StartedAt, a.RetryAt,
            a.Entry?.AddedBy, a.Entry?.Secrets ?? [],
            new HookedActions(Switch: here, Restart: here && a.Enabled, Remove: true, Edit: raw),
            raw && a.Entry is { } entry
                ? new HookedCommand(entry.Command, entry.Args, entry.Secrets ?? [], entry.Host, entry.Service, entry.Cores, entry.MemoryMb) : null);
    }

    public static HookedItem Status(StatusCommandSpec spec, bool off, StatusItem? item)
    {
        var failing = !off && item?.Tone == "warn";
        var state = off ? "disabled" : item is null || (item.Running && item.Text.Length == 0) ? "pending"
            : failing ? "failing" : spec.IntervalSeconds is null && item.Text.Length == 0 ? "idle" : "running";
        return new HookedItem(StatusPrefix + spec.Id, HookedKinds.Status, spec.Label.Length > 0 ? spec.Label : FirstWord(spec.Command),
            spec.IntervalSeconds is { } s ? $"Shows the last line it prints, every {s} s" : "Shows the last line it prints, when you click it",
            [OnStatusBar], AddonRules.ShownLine(spec.Command), !off, state, failing,
            failing ? StateSummary.ScreenRedactor.Redact(item!.Text) : null,
            off || item is null ? null : AddonRules.LastLines(failing ? item.Title ?? item.Text : item.Text),
            item?.UpdatedAt, null, null, null, null, [],
            new HookedActions(Switch: true, Restart: !off));
    }

    /// <param name="owner">The terminal that put it there: its name, and the command it was started with when that is a program
    /// of its own (not a shell or an agent), which is what could be kept as an add-on.</param>
    public static HookedItem Live(StatusItem item, string? ownerName, (string Command, IReadOnlyList<string> Args)? owner, bool raw) =>
        new("live:" + item.OwnerProcessId + ":" + item.Key, HookedKinds.Live, item.Key ?? "item", null, [OnStatusBar],
            owner is { } o ? string.Join(' ', AddonRules.ShownArgs([o.Command, .. o.Args])) : null, null, "running", false,
            "Started by hand: it goes when its terminal ends, and does not come back after a restart",
            AddonRules.LastLines(item.Text), item.UpdatedAt, item.OwnerProcessId, null, null,
            ownerName is null ? null : "terminal " + AddonEntry.ShownText(ownerName, 60), [],
            new HookedActions(Keep: raw && owner is not null),
            raw && owner is { } k ? new HookedCommand(k.Command, k.Args, [], null, true, null, null) : null);

    private static string PlaceOf(string target) => target switch
    {
        UiActionRules.TargetPalette => "Palette",
        UiActionRules.TargetFolder => "Folder menus",
        UiActionRules.TargetProject => "Project menus",
        UiActionRules.TargetWorktree => "Worktree rows",
        UiActionRules.TargetHost => "Host menu",
        _ => target,
    };

    public static HookedItem Action(UiAction a, bool off)
    {
        var bundled = a.Source == UiActionRules.SourceBundled;
        var terminal = a.Source == UiActionRules.SourceTerminal;
        return new HookedItem(ActionPrefix + a.Id, HookedKinds.Action, a.Title, a.Description, a.Targets.Select(PlaceOf).ToArray(),
            string.Join(' ', AddonRules.ShownArgs(a.Command)), !off, off ? "disabled" : "ready", false,
            terminal ? "It goes when the terminal that added it ends" : null, null, null, a.OwnerProcessId, null, null,
            bundled ? "BeagleTerm" : AddonEntry.ShownText(terminal ? "terminal " + (a.OwnerName ?? "(unnamed)") : a.InstalledBy is { } by ? by + ", allowed by you" : null, 80), [],
            new HookedActions(Switch: true, Remove: a.Source == UiActionRules.SourceInstalled));
    }

    /// <param name="off">Switched off here: an agent that is given the tools per start gets none.</param>
    /// <param name="switchedOff">Off by the host's environment (<c>BEAGLE_AGENT_PLUGIN=off</c>): said, not switchable here.</param>
    public static HookedItem Agent(AgentIntegration a, bool off, bool switchedOff)
    {
        var sessionOnly = a.PerStart;
        var on = sessionOnly ? !off && !switchedOff : a.SetUp;
        return new HookedItem(AgentPrefix + a.Agent, HookedKinds.Agent, a.Title,
            sessionOnly
                ? "BeagleTerm's skills and tools, in every session started in a terminal here"
                : "BeagleTerm's skills and tools, registered in its own settings",
            [InAgents], null, on, on ? "set-up" : "disabled", a.Problem is not null,
            a.Problem ?? (sessionOnly && switchedOff ? "BEAGLE_AGENT_PLUGIN=off is set on this host"
                : sessionOnly && off && a.SetUp
                    ? a.Agent == AddonRpcHandler.ClaudeAgent ? "Also installed in Claude Code's own settings: /plugin there turns that copy off" : "Still in its own settings: switch it on and off again to take it out" : null), null, null, null, null, null,
            "BeagleTerm", [], new HookedActions(Switch: a.Problem is null && !(sessionOnly && switchedOff)));
    }

    public static HookedItem PromptTable(bool off) =>
        new(PromptTableId, HookedKinds.Prompt, "tbl", "Shows any command's output as a table: end the command with | tbl", [InPowerShell], null,
            !off, off ? "disabled" : "set-up", false, null, null, null, null, null, null, "BeagleTerm", [], new HookedActions(Switch: true));

    private static string FirstWord(string command) => AddonEntry.ShownText(command, 80)?.Split(' ')[0] is { Length: > 0 } w ? AddonRules.ShownArgs([w])[0] : "command";
}
