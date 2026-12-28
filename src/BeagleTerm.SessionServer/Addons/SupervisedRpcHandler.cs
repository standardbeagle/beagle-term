using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// What <c>addon.*</c> and <c>service.*</c> share: who may change a list of programs that run by themselves, what the user is
/// asked, and the add, remove, turn on or off and restart of an entry. The rules are said at <see cref="AddonRpcHandler"/>.
/// </summary>
internal abstract class SupervisedRpcHandler(AddonSupervisor? addons, HookedSources? sources, SupervisedKind kind) : RpcHandlerBase
{
    protected readonly AddonSupervisor? _addons = addons;
    protected readonly HookedSources _sources = sources ?? new HookedSources();
    protected SupervisedKind Kind { get; } = kind;

    /// <summary>One entry as this method family's answers carry it.</summary>
    protected virtual object Reply(AddonView view) => new { addon = view.Wire() };

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string WhenItRuns(AddonEntry entry, bool now = true) => entry.Restart == RestartRules.Never
        ? "once each time it is started" : $"{(now ? "now and " : "")}every time BeagleTerm's session server starts there";

    private static string AgainText(AddonEntry entry) => entry.Restart switch
    {
        RestartRules.Never => "",
        RestartRules.OnFailure => ", and is started again if it fails",
        _ => ", and is started again if it crashes",
    };

    private static string RecycleLine(AddonEntry entry) => entry.Recycle is not { } r ? ""
        : "\n\nWhere tman can, it is ended and started anew by these rules: " + string.Join(", ", r.Shown().Where(w => w.Key != "health").Select(w => $"`{w.Key} {w.Value}`"))
            + (r.Health is { } health ? (r.Shown().Count > 1 ? ", and " : "") + "when this shell line, which also runs as you, keeps failing:\n\n" + CommandBlock([AddonRules.ShownLine(health)]) : ".");

    private static string FolderLine(AddonEntry entry) => entry.Cwd is { } cwd ? "\n\nIn the folder:\n\n" + CommandBlock([cwd]) : "";

    /// <summary>
    /// Whether the change may be made: the user's own window always; a remote window only where <paramref name="remote"/>
    /// says so; a terminal when the user allows it now. Null when it may; else (reason, message).
    /// </summary>
    protected async Task<(string Reason, string Message)?> MayChangeAsync(ServerClient client, JsonRpcRequest request, bool remote,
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
        var outcome = UserConsent.Outcome.NotAsked;
        if (_sources.AskUser is { } ask)
            try { outcome = await ask(client.Id, asker, title, markdown($"The terminal **{UserConsent.Clean(_sources.NameOf(asker) ?? "(unnamed)")}**"), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { ServerLog.Log($"{Kind.Log}: consent question failed ({ex.GetType().Name})"); }
        return outcome == UserConsent.Outcome.Allowed ? null : (UserConsent.ReasonOf(outcome), "Nothing was changed: " + UserConsent.Why(outcome));
    }

    /// <summary>What JSON for a web page escapes and a shell line is full of (' &amp; &lt; &gt; +). A backslash of the text itself is passed over whole.</summary>
    private static readonly System.Text.RegularExpressions.Regex ReadableEscapes = new(@"\\\\|\\u(0027|0026|003C|003E|002B)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The command exactly as it would run — every word, JSON-quoted, in a fence longer than any run of backticks in it — so
    /// nothing in it can be cut short or drawn as something else in what the user approves.
    /// </summary>
    internal static string CommandBlock(IEnumerable<string> argv)
    {
        var line = string.Join(' ', argv.Select(a => ReadableEscapes.Replace(JsonSerializer.Serialize(a), m => m.Groups[1].Success
            ? ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString() : m.Value)));
        int longest = 0, run = 0;
        foreach (var c in line) longest = Math.Max(longest, run = c == '`' ? run + 1 : 0);
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}\n{line}\n{fence}";
    }

    /// <summary>Whether it may be turned on or off, and the entry that was decided on.</summary>
    protected async Task<((string Reason, string Message)? No, AddonExpectation Seen)> MayTurnAsync(ServerClient client, JsonRpcRequest request, string name, bool on, CancellationToken ct)
    {
        if (await _addons!.EntryOfAsync(name, ct).ConfigureAwait(false) is not { } entry)
            return (("not-found", $"No {Kind.Name} named '{name}'"), default);
        string[] words = [entry.Command, .. entry.Args];
        if (entry.Outside) return (("outside", $"{Kind.Title} '{name}' is started and stopped by its own supervisor, not by BeagleTerm"), default);
        // The user cannot approve for a terminal what the card cannot show them.
        if (on && AsksForATerminal(client, request) && (!AddonRules.ShownArgs(words).SequenceEqual(words) || entry.Recycle?.Hides == true)) return (HiddenPart, default);
        var no = await MayChangeAsync(client, request, remote: true, on ? $"Turn {Kind.One} on?" : $"Turn {Kind.One} off?",
            who => $"{who} wants to turn the {Kind.Name} **{UserConsent.Clean(name)}** {(on ? $"on: it runs as you on **{Where(entry)}**, {WhenItRuns(entry)}" : "off")}."
                + (on ? " It runs:\n\n" + CommandBlock(AddonRules.ShownArgs(words)) + ProgramLine(entry) + FolderLine(entry) + RecycleLine(entry) + SecretsLine(entry.Secrets) : ""), ct).ConfigureAwait(false);
        return (no, new AddonExpectation(entry.Stamp));
    }

    protected static readonly (string Reason, string Message) HiddenPart =
        ("literal-secret", "Its command line holds a credential, which cannot be shown to the user who is asked; turn it on yourself");

    protected static bool AsksForATerminal(ServerClient client, JsonRpcRequest request) => CallerIdentity.Of(client, request).ProcessId is not null;

    /// <summary>The host an add-on runs on: one file may be shared across machines, so it need not be this one.</summary>
    private string Where(AddonEntry entry) => UserConsent.Clean(_addons!.RunsHere(entry) ? _sources.HostName : entry.Host);

    /// <summary>Which file a command names on this host now, when the command does not say it itself.</summary>
    private string ProgramLine(AddonEntry entry) =>
        !_addons!.RunsHere(entry) ? "\n\nThat is another computer, where this session server cannot check the command."
        : _addons.ProgramOf(entry.Command) is not { } file ? "\n\nIts command is not on this host now."
        : file == entry.Command ? "" : "\n\nThat program is:\n\n" + CommandBlock([file]);

    protected async Task<bool> UnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_addons is not null) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"This session server runs no {Kind.Name}s",
            new { reason = "unsupported" }, ct);
        return true;
    }

    private static string SecretsLine(IReadOnlyList<string>? secrets) => secrets is { Count: > 0 }
        ? $"\n\nIt is given the secret{(secrets.Count == 1 ? "" : "s")} {string.Join(", ", secrets.Select(x => $"`{x}`"))}." : "";

    protected async Task HandleAddAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var name = request.GetStringParam("name");
        var command = request.GetStringParam("command");
        if (!Kind.IsValidName(name))
        {
            await RefuseAsync(client, request, "bad-name", $"{Capital(Kind.One)}'s name is {Kind.NameRule}", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(command) || command.Length > 1024 || command.Any(char.IsControl))
        {
            await RefuseAsync(client, request, "bad-command", $"{Capital(Kind.One)} needs a command (one line, at most 1024 characters)", ct);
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
        var service = request.GetParam(Kind.BookingNode) is not { ValueKind: JsonValueKind.False };
        // The booking's own bounds (LaunchBooking.Service): a floor it would drop is refused here, never stored and ignored.
        var cores = AddonEntry.DefaultCores;
        if (request.GetParam("cores") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } c)
        {
            if (c.ValueKind != JsonValueKind.Number || !c.TryGetDouble(out cores) || !AddonEntry.CoresInBounds(cores))
            {
                await RefuseAsync(client, request, "bad-booking", $"{Capital(Kind.One)}'s cores is {AddonEntry.CoresBounds}", ct);
                return;
            }
        }
        var mem = AddonEntry.DefaultMemoryMb;
        if (request.GetParam("mem") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } m)
        {
            if (m.ValueKind != JsonValueKind.Number || !m.TryGetInt32(out mem) || !AddonEntry.MemoryInBounds(mem))
            {
                await RefuseAsync(client, request, "bad-booking", $"{Capital(Kind.One)}'s mem is {AddonEntry.MemoryBounds}", ct);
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
        string? cwd = null;
        var rule = RestartRules.Always;
        var outside = false;
        RecycleRules? recycle = null;
        if (Kind.HasRules)
        {
            cwd = request.GetStringParam("cwd") is { Length: > 0 } dir ? dir : null;
            if (cwd is not null && !AddonRules.IsCwd(cwd))
            {
                await RefuseAsync(client, request, "bad-cwd", "A service's cwd is a full path, or one under ~", ct);
                return;
            }
            rule = request.GetStringParam("restart") ?? RestartRules.Always;
            if (!RestartRules.IsValid(rule))
            {
                await RefuseAsync(client, request, "bad-restart", "restart is always, on-failure or never", ct);
                return;
            }
            var supervisor = request.GetStringParam("supervisedBy");
            outside = supervisor == AddonConfigFile.OutsideWord;
            if (supervisor is not null && !outside && supervisor != "beagleterm")
            {
                await RefuseAsync(client, request, "bad-supervisor", "supervisedBy is beagleterm or outside", ct);
                return;
            }
            (recycle, var wrong) = RecycleRules.Read(request.GetParam("recycle"));
            if (recycle is not null) wrong ??= AddonConfigFile.RecycleProblem(outside, service);
            if (wrong is not null)
            {
                await RefuseAsync(client, request, "bad-recycle", wrong, ct);
                return;
            }
        }
        var replace = request.GetParam("replace") is { ValueKind: JsonValueKind.True };
        client.TryDeclareWindow(request);
        var asker = CallerIdentity.Of(client, request).ProcessId;
        string[] words = [command, .. args];
        // A credential typed into a command line is shown to nobody afterwards, so a terminal's cannot be shown to the user who
        // is asked about it either: it names a stored secret instead.
        if (asker is not null && (!AddonRules.ShownArgs(words).SequenceEqual(words) || recycle?.Hides == true))
        {
            await RefuseAsync(client, request, "literal-secret", "That command line holds a credential; store it in Settings > Secrets and name it with --secret", ct);
            return;
        }
        var by = asker is null ? "you, in Settings" : "terminal " + (AddonEntry.ShownText(_sources.NameOf(asker), 60) ?? "(unnamed)") + ", allowed by you";
        var entry = new AddonEntry(name!, command, args, host, enabled, service, cores, mem, secrets.Count > 0 ? secrets : null,
            AddonEntry.ShownText(request.GetStringParam("about"), AddonEntry.MaxAboutChars), by, cwd, rule, outside, recycle);
        var had = await _addons!.EntryOfAsync(name!, ct).ConfigureAwait(false);
        if (had is not null && !replace)
        {
            await RefuseAsync(client, request, "exists", $"{Kind.Title} '{name}' already exists (replace it, or remove it first)", ct);
            return;
        }
        // Changing what a turned-off add-on runs does not turn it on.
        if (had is not null && request.GetParam("enabled") is not { ValueKind: JsonValueKind.True or JsonValueKind.False })
            entry = entry with { Enabled = enabled = had.Enabled };
        // One that somebody else supervises runs nothing from here, so naming it needs an identity and no question.
        var harmless = outside && had is null or { Outside: true } && asker is not null;
        if (!harmless && await MayChangeAsync(client, request, remote: false, $"{(had is null ? "Add" : "Replace")} {Kind.One}?",
                who => $"{who} wants to {(had is null ? "add" : "replace")} the {Kind.Name} **{UserConsent.Clean(name!)}**. "
                    + (outside ? "BeagleTerm then only shows it, and ends a copy of its own; its supervisor runs:"
                        : enabled ? $"It runs as you on **{Where(entry)}**, {WhenItRuns(entry, now: had is null)}{AgainText(entry)}:" : $"It is {(had is null ? "added turned" : "")} off. Turned on, it runs as you on **{Where(entry)}**:")
                    + "\n\n" + CommandBlock(words) + ProgramLine(entry) + FolderLine(entry) + RecycleLine(entry)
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
            await client.ReplyAsync(request, Reply(view), ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    protected async Task HandleRemoveAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        if (await _addons!.EntryOfAsync(name, ct).ConfigureAwait(false) is not { } entry)
        {
            await RefuseAsync(client, request, "not-found", $"No {Kind.Name} named '{name}'", ct);
            return;
        }
        if (await MayChangeAsync(client, request, remote: false, $"Remove {Kind.One}?",
                who => $"{who} wants to remove the {Kind.Name} **{UserConsent.Clean(name)}**: {(entry.Outside ? "it is no longer shown" : "it is ended now and no longer starts")} on **{UserConsent.Clean(_sources.HostName)}**.", ct).ConfigureAwait(false) is { } no)
        { await RefuseAsync(client, request, no.Reason, no.Message, ct); return; }
        try
        {
            await _addons!.RemoveAsync(name, ct, new AddonExpectation(entry.Stamp)).ConfigureAwait(false);
            await client.ReplyAsync(request, new { removed = name }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    protected async Task HandleEnableAsync(ServerClient client, JsonRpcRequest request, bool enabled, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        var (refused, seen) = await MayTurnAsync(client, request, name, enabled, ct).ConfigureAwait(false);
        if (refused is { } no) { await RefuseAsync(client, request, no.Reason, no.Message, ct); return; }
        try
        {
            var view = await _addons!.SetEnabledAsync(name, enabled, ct, seen).ConfigureAwait(false);
            await client.ReplyAsync(request, Reply(view), ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    protected async Task HandleRestartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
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
            await client.ReplyAsync(request, Reply(view), ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    protected async Task<string?> NameAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.GetStringParam("name");
        if (Kind.IsValidName(name)) return name;
        await RefuseAsync(client, request, "bad-name", $"Name the {Kind.Name} ({Kind.NameRule})", ct);
        return null;
    }

    protected static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string reason, string message, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);
}
