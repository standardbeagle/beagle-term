using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// How much an <c>/acp</c> chat lets its agent do without asking: the chat header's one permission control, the
/// phone's, and Settings' default. Four levels, ordered by how much they allow.
/// </summary>
public enum AcpPermissionLevel
{
    /// <summary>Every permission request is shown to the user. The agent runs in its own default mode.</summary>
    Ask = 0,
    /// <summary>
    /// Edits to the project's own files go ahead: in the agent's own accept-edits mode where it has one that can be
    /// relied on (<see cref="AcpAgentDefinition.OwnAcceptEditsGoesTooFar"/>), and BeagleTerm answers an edit's request
    /// with the agent's allow option either way. A file outside the project, a secret, or one
    /// that steers git, an editor or an agent is still asked, and so are deletes, moves and commands.
    /// </summary>
    AcceptEdits = 1,
    /// <summary>
    /// BeagleTerm reviews each request (<see cref="BeagleTerm.Review.ActionReviewer"/>): what is clearly safe is
    /// allowed and recorded with its reason, the rest is put to the user with its reason. The agent runs in its own
    /// default mode, so that it asks as much as it ever does.
    /// </summary>
    Review = 2,
    /// <summary>BeagleTerm answers every permission request with the agent's allow option, and records each answer.</summary>
    AllowAll = 3,
}

/// <summary>
/// The rules behind <see cref="AcpPermissionLevel"/>, pure so every one is testable from the JSON an agent sends.
///
/// <para>
/// <b>Allow all is BeagleTerm answering, not the agent being told to stop asking.</b> Every ACP agent asks through
/// <c>session/request_permission</c>, and every one of those passes through the daemon (<see cref="AcpService"/>).
/// Answering there works the same for every agent, changes mid-session with no relaunch (lowering it takes effect on
/// the next request, because the answer is always <c>allow_once</c>), and leaves a record of each request it approved.
/// An agent's own launch flag (<c>agy --dangerously-skip-permissions</c>, <c>copilot --allow-all-tools</c>) does the
/// opposite on all three counts: it is fixed for the process's life, it differs per agent, and the requests it
/// suppresses never reach BeagleTerm, so nothing could record them. A typed flag is therefore TAKEN OFF the command
/// line (<see cref="TakeAllowAllFlags"/>) and becomes the chat's level instead.
/// </para>
/// <para>
/// <b>Accept edits maps to the agent's own mode where it has one</b> (Claude Code's <c>acceptEdits</c>), found by name
/// (<see cref="ModeFor"/>), and is backed by an auto-answer for edits to the project's own files, so an agent without such
/// a mode gets the same behaviour. agy is kept out of its own: it changes CI and start-up files there without asking
/// (<see cref="AcpAgentDefinition.OwnAcceptEditsGoesTooFar"/>), so it asks and the auto-answer does the whole job.
/// </para>
/// </summary>
public static class AcpPermissionPolicy
{
    public const string AskWire = "ask";
    public const string AcceptEditsWire = "accept-edits";
    public const string ReviewWire = "review";
    public const string AllowAllWire = "allow-all";

    /// <summary>The level as the wire, Settings and the CLI spell it.</summary>
    public static string Wire(AcpPermissionLevel level) => level switch
    {
        AcpPermissionLevel.AcceptEdits => AcceptEditsWire,
        AcpPermissionLevel.Review => ReviewWire,
        AcpPermissionLevel.AllowAll => AllowAllWire,
        _ => AskWire,
    };

    /// <summary>Levels at which commands can run with nobody looking: the user's to choose, never an agent's.</summary>
    public static bool UserOnly(AcpPermissionLevel level) => level is AcpPermissionLevel.Review or AcpPermissionLevel.AllowAll;

    /// <summary>A level from its wire spelling; null for anything else (never a guess).</summary>
    public static AcpPermissionLevel? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        AskWire => AcpPermissionLevel.Ask,
        AcceptEditsWire => AcpPermissionLevel.AcceptEdits,
        ReviewWire => AcpPermissionLevel.Review,
        AllowAllWire => AcpPermissionLevel.AllowAll,
        _ => null,
    };

    /// <summary>
    /// Allow-all flags every known agent's own spelling list is checked against as well: a user who types the
    /// habit of one CLI at another (<c>/acp copilot --yolo</c>) means the same thing, and the flag would at best be
    /// refused by an agent that does not take it.
    /// </summary>
    internal static readonly string[] CommonAllowAllFlags =
    [
        "--dangerously-skip-permissions", "--yolo", "--dangerously-bypass-approvals-and-sandbox",
        "--allow-all-tools", "--allow-all",
    ];

    /// <summary>
    /// The user's arguments for <paramref name="agent"/> with its allow-all flags removed, and whether there were any.
    /// Only for a KNOWN agent: an unknown command's flags mean what that command says they mean, and are passed as
    /// typed. A flag may carry a value (<c>--approval-mode=yolo</c> is listed whole).
    /// </summary>
    public static (string[] Args, bool AllowAll) TakeAllowAllFlags(AcpAgentDefinition? agent, IReadOnlyList<string> args)
    {
        if (agent is null || args.Count == 0) return ([.. args], false);
        var kept = new List<string>(args.Count);
        var found = false;
        foreach (var a in args)
        {
            if (IsAllowAllFlag(agent, a)) { found = true; continue; }
            kept.Add(a);
        }
        return ([.. kept], found);
    }

    private static bool IsAllowAllFlag(AcpAgentDefinition agent, string arg) =>
        agent.AllowAllFlags.Contains(arg, StringComparer.Ordinal)
        || CommonAllowAllFlags.Contains(arg, StringComparer.Ordinal);

    /// <summary>
    /// Whether Accept edits answers this request: an edit, every file of which is an ordinary one inside the project.
    /// The files are judged by the reviewer's own rules (<see cref="BeagleTerm.Review.ReviewPaths.WriteProblem"/>): there
    /// is no second list of risky files. An agent in its own accept-edits mode asks mostly about what those rules leave to
    /// the user, and answering that with a yes would undo it.
    /// </summary>
    private static bool IsProjectEdit(JsonElement request, string? cwd)
    {
        if (cwd is null) return false;
        var edit = AcpReviewAdapter.From(request, cwd);
        if (edit is not { Action: BeagleTerm.Review.ReviewAction.Edit, Unreadable: null, Paths.Count: > 0 }) return false;
        var paths = new BeagleTerm.Review.ReviewPaths(cwd, OperatingSystem.IsWindows() ? BeagleTerm.Review.ReviewShell.Windows : BeagleTerm.Review.ReviewShell.Posix);
        return edit.Paths.All(p => paths.WriteProblem(p, cwd) is null);
    }

    /// <summary>
    /// The option BeagleTerm answers a <c>session/request_permission</c> with at <paramref name="level"/>, or null when
    /// the user is asked. Always the agent's own ALLOW-ONCE option (an <c>allow_always</c> would have the agent stop
    /// asking, so lowering the level later would not take effect); a request that offers no allow option is asked.
    /// </summary>
    public static AcpPermissionOptionChoice? AutoAnswer(AcpPermissionLevel level, JsonElement? request, string? cwd = null, AcpAgentDefinition? agent = null)
    {
        // Review is decided by the reviewer (AcpService), which needs the project and not only the request.
        if (level is AcpPermissionLevel.Ask or AcpPermissionLevel.Review || request is not { ValueKind: JsonValueKind.Object } r) return null;
        if (level == AcpPermissionLevel.AcceptEdits && !IsProjectEdit(r, cwd)) return null;
        // This answer is all that stands between such an agent and the file: what it will execute must be readable.
        if (level == AcpPermissionLevel.AcceptEdits && agent is { OwnAcceptEditsGoesTooFar: true } && !HasReadableInput(r)) return null;
        return AllowOnceOption(r);
    }

    private static bool HasReadableInput(JsonElement request) =>
        request.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object
        && call.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object;

    /// <summary>The tool call's <c>kind</c>, or null.</summary>
    public static string? ToolKindOf(JsonElement request) =>
        request.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object
        && tc.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;

    /// <summary>
    /// Whether a permission request asks the user to DECIDE something rather than to permit it, so that no level may answer:
    /// a finished plan (<c>switch_mode</c>: Codex's), a message an MCP server has for the user (Codex passes it on as
    /// <c>elicitation:…</c>), or a question with a button per choice. The last is told by several allow-once options and no
    /// allow-always: a permission with two ways to allow it once (Codex's wider rights) can be given for good as well.
    /// </summary>
    private static bool IsDecision(JsonElement request, JsonElement options)
    {
        if (ToolKindOf(request) == "switch_mode") return true;
        if (request.TryGetProperty("toolCall", out var call) && call.ValueKind == JsonValueKind.Object
            && Str(call, "toolCallId")?.StartsWith("elicitation:", StringComparison.Ordinal) == true) return true;
        var kinds = options.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.Object).Select(o => Str(o, "kind")).ToList();
        return kinds.Count(k => k == "allow_once") > 1 && !kinds.Contains("allow_always");
    }

    /// <summary>
    /// The allow-once option: <c>kind: allow_once</c>, else <c>allow_always</c> only when it is the sole allow option an
    /// agent offers, else (an agent that sends no kinds) one whose id is <c>allow</c> / <c>allow_once</c>. Null when
    /// nothing reads as an allow, and for what only the user decides (<see cref="IsDecision"/>).
    /// </summary>
    internal static AcpPermissionOptionChoice? AllowOnceOption(JsonElement request)
    {
        if (!request.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Array || IsDecision(request, opts)) return null;
        var options = opts.EnumerateArray()
            .Where(o => o.ValueKind == JsonValueKind.Object)
            .Select(o => new AcpPermissionOptionChoice(Str(o, "optionId") ?? "", Str(o, "name"), Str(o, "kind")))
            .Where(o => o.OptionId.Length > 0)
            .ToList();
        return options.FirstOrDefault(o => o.Kind == "allow_once")
            ?? options.FirstOrDefault(o => o.Kind == "allow_always")
            ?? options.FirstOrDefault(o => o.Kind is null && Normal(o.OptionId) is "allow" or "allowonce" or "approve" or "yes");
    }

    /// <summary>
    /// The mode change <paramref name="level"/> asks of the agent, or null for none: its accept-edits mode for Accept
    /// edits (unless that mode goes too far, <see cref="AcpAgentDefinition.OwnAcceptEditsGoesTooFar"/>), and otherwise the
    /// mode in which it ASKS — but only out of a mode that skips questions, so a user's own <c>plan</c> is never undone.
    ///
    /// <para>
    /// Never a bypass mode, not even for Allow all: an agent in one sends no requests, so BeagleTerm could record
    /// nothing, and lowering the level would depend on the agent agreeing to leave it.
    /// </para>
    /// </summary>
    public static (string OptionId, string Value)? ModeFor(AcpPermissionLevel level, IReadOnlyList<AcpConfigOption> options, AcpAgentDefinition? agent = null)
    {
        if (ModeOf(options) is not { } mode) return null;
        var current = mode.Options.FirstOrDefault(c => c.Value == mode.CurrentValue);
        var acceptEdits = mode.Options.FirstOrDefault(IsAcceptEditsMode);
        AcpConfigOptionChoice? target;
        if (level == AcpPermissionLevel.AcceptEdits && acceptEdits is not null && agent is not { OwnAcceptEditsGoesTooFar: true } && (current is null || IsBypassMode(current) || IsAcceptEditsMode(current) || IsAskingMode(current)))
            target = acceptEdits;
        else if (current is not null && Skips(level, current, agent)) target = AskingModes.Select(n => mode.Options.FirstOrDefault(c => Is(c, n) && !Skips(level, c, agent))).FirstOrDefault(c => c is not null);
        else return null;
        return target is null || target.Value == mode.CurrentValue ? null : (mode.Id, target.Value);
    }

    /// <summary>
    /// Every setting <paramref name="level"/> changes: the mode (<see cref="ModeFor"/>), and the agent's own "allow all"
    /// switch, off at every level for the same reason as a bypass mode. Copilot's stays on when it leaves Autopilot.
    /// </summary>
    public static IReadOnlyList<(string OptionId, string Value)> SettingsFor(AcpPermissionLevel level, IReadOnlyList<AcpConfigOption> options, AcpAgentDefinition? agent = null)
    {
        var changes = new List<(string, string)>();
        if (ModeFor(level, options, agent) is { } mode) changes.Add(mode);
        if (OwnAllowAll(options) is { } own && own.CurrentValue != Off) changes.Add((own.Id, Off));
        return changes;
    }

    private const string Off = "off";

    /// <summary>The agent's own switch for asking less (Copilot's <c>allow_all</c>: off, auto, on), or null.</summary>
    private static AcpConfigOption? OwnAllowAll(IReadOnlyList<AcpConfigOption> options) =>
        options.FirstOrDefault(o => o.Category == "permissions" && o.Options.Any(c => c.Value == Off));

    /// <summary>
    /// The agent's mode, by the name it shows, when it is one in which the agent acts without asking what
    /// <paramref name="level"/> promises to ask: the chat says so, because the level alone would mislead.
    /// </summary>
    public static string? SkipsQuestions(AcpPermissionLevel level, IReadOnlyList<AcpConfigOption> options, AcpAgentDefinition? agent = null) =>
        ModeOf(options) is { } mode && mode.Options.FirstOrDefault(c => c.Value == mode.CurrentValue) is { } current && Skips(level, current, agent)
            ? current.Name ?? current.Value
            : OwnAllowAll(options) is { } own && own.CurrentValue is { } value && value != Off
                ? $"{own.Name ?? own.Id}: {own.Options.FirstOrDefault(c => c.Value == value)?.Name ?? value}" : null;

    /// <summary>Whether setting <paramref name="value"/> puts the agent in a mode that skips questions: the user's to choose,
    /// as the levels are. <paramref name="bypassOnly"/>: leave accept-edits modes out.</summary>
    public static bool IsSkippingMode(IReadOnlyList<AcpConfigOption> options, string optionId, string value, AcpAgentDefinition? agent = null, bool bypassOnly = false)
    {
        if (OwnAllowAll(options) is { } own && own.Id == optionId) return value != Off;
        if (ModeOf(options) is not { } mode || mode.Id != optionId) return false;
        var choice = mode.Options.FirstOrDefault(c => c.Value == value) ?? new AcpConfigOptionChoice { Value = value };
        return ActsUnasked(choice, agent) || (!bypassOnly && IsAcceptEditsMode(choice));
    }

    private static AcpConfigOption? ModeOf(IReadOnlyList<AcpConfigOption> options) => options.FirstOrDefault(o => o.Category == "mode" && o.Options.Count > 0);

    private static bool Skips(AcpPermissionLevel level, AcpConfigOptionChoice mode, AcpAgentDefinition? agent = null) =>
        (level == AcpPermissionLevel.AllowAll ? IsBypassMode(mode) : ActsUnasked(mode, agent)) || (IsAcceptEditsMode(mode) && level switch
        {
            AcpPermissionLevel.AllowAll => false,
            AcpPermissionLevel.AcceptEdits => agent is { OwnAcceptEditsGoesTooFar: true },
            _ => true,
        });

    /// <summary>Runs commands unasked: a bypass by its name, or a mode this agent is known to act in (<see cref="AcpAgentDefinition.ModesThatDoNotAsk"/>).</summary>
    private static bool ActsUnasked(AcpConfigOptionChoice mode, AcpAgentDefinition? agent) =>
        IsBypassMode(mode) || agent?.ModesThatDoNotAsk.Contains(mode.Value, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Modes in which an agent asks, best first. <c>read-only</c> is codex's; <c>agent</c> is Cursor's and Copilot's. A name
    /// alone does not settle it: codex has an <c>agent</c> too, in which it does not ask (<see cref="ActsUnasked"/>).
    /// </summary>
    private static readonly string[] AskingModes = ["default", "normal", "agent", "build", "readonly"];

    private static bool IsAskingMode(AcpConfigOptionChoice c) => AskingModes.Any(n => Is(c, n));

    private static bool Is(AcpConfigOptionChoice c, string name) => Normal(c.Value) == name || Normal(c.Name) == name
        || (c.Value.IndexOf('#') is >= 0 and var at && Normal(c.Value[(at + 1)..]) == name);      // Copilot's: an address

    private static bool IsAcceptEditsMode(AcpConfigOptionChoice c) =>
        new[] { "acceptedits", "autoedit", "autoedits", "acceptedit" }.Any(n => Is(c, n));

    /// <summary>Runs commands unasked: an outright bypass, or an "auto" mode that decides for itself.</summary>
    private static bool IsBypassMode(AcpConfigOptionChoice c) =>
        new[] { "bypasspermissions", "bypass", "yolo", "fullaccess", "agentfullaccess", "dangerfullaccess", "autopilot", "auto", "fullauto", "autoapprove", "allowall", "turbo", "alwaysproceed" }.Any(n => Is(c, n));

    private static string Normal(string? s) =>
        s is null ? "" : new string(s.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string? Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>One of a permission request's options, as an answer names it.</summary>
public sealed record AcpPermissionOptionChoice(string OptionId, string? Name, string? Kind);

/// <summary>
/// A permission request BeagleTerm approved itself, as the chat's transcript records it: which tool call, which option
/// was chosen, and at which level. Display fields only — never the tool's raw input, which can carry a file's contents.
/// </summary>
public sealed record AcpAutoApproval(
    string RequestId, string? ToolCallId, string? Title, string? ToolKind, string OptionId, string? OptionName,
    AcpPermissionLevel Level)
{
    /// <summary>At Review: why the reviewer allowed it ("runs the project's tests").</summary>
    public string? Reason { get; init; }
    /// <summary>At Review: exactly what was allowed, from the request itself rather than the agent's title.</summary>
    public string? Subject { get; init; }
    /// <summary>Titles are an agent's text: bounded so one approval cannot carry a page into the journal.</summary>
    internal const int MaxTitleChars = 300;

    public static AcpAutoApproval For(string requestId, JsonElement? request, AcpPermissionOptionChoice choice, AcpPermissionLevel level)
    {
        string? title = null, kind = null, toolCallId = null;
        if (request is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            title = tc.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            kind = tc.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            toolCallId = tc.TryGetProperty("toolCallId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        if (title is { Length: > MaxTitleChars }) title = title[..MaxTitleChars] + "…";
        return new AcpAutoApproval(requestId, toolCallId, title, kind, choice.OptionId, choice.Name, level);
    }

    /// <summary>The <c>acp.permissionAutoApproved</c> payload.</summary>
    public object Wire(string sessionId) => new
    {
        sessionId,
        requestId = RequestId,
        toolCallId = ToolCallId,
        title = Title,
        toolKind = ToolKind,
        optionId = OptionId,
        optionName = OptionName,
        level = AcpPermissionPolicy.Wire(Level),
        reason = Reason,
        subject = Subject is { Length: > MaxTitleChars } s ? s[..MaxTitleChars] + "…" : Subject,
    };
}
