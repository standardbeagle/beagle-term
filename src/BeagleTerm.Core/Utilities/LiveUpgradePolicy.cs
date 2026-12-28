using System.Text.Json;

namespace BeagleTerm.Utilities;

/// <summary>
/// The one rule for "can this session server be upgraded without anyone noticing?", and the switch that turns
/// automatic upgrades off.
///
/// <para>
/// The product rule: an upgrade that impacts no agent and no task just happens, with a status indicator and no
/// message; one that would cut something off is a question. "Impacts nothing" is decided HERE, over the daemon's own
/// upgrade preview (<c>server.shutdownPreview {liveUpgrade: true}</c> — the daemon alone knows which terminals it can
/// hand over), and nowhere else: the daemon stamps the verdict onto its preview (<c>noImpact</c>), and the GUI reads
/// that stamp, falling back to this same rule over the preview's counts only for a daemon too old to stamp it.
/// </para>
/// <para>
/// What counts as impact: anything the upgrade would cut off or restart — a terminal that cannot move (a pipes process
/// such as <c>/claude</c>, a command's own terminal), a running PowerShell command, an agent chat (ACP), and
/// any of those working or waiting for the user. A PowerShell tab whose runspace is rebuilt is NOT impact: the tab and
/// its history stay, nothing is running in it, and counting it would make every upgrade a question for anyone with a
/// PowerShell tab open — the noise this rule exists to remove.
/// </para>
/// </summary>
public static class LiveUpgradePolicy
{
    /// <summary>
    /// The escape hatch: <c>BEAGLE_UPGRADE_ASK=always</c> makes every upgrade of a serving session server ask, as it did
    /// before automatic upgrades. Default (unset, or anything else) is automatic when nothing would be cut off.
    /// </summary>
    public const string AskEnvVar = "BEAGLE_UPGRADE_ASK";

    /// <summary>Whether an upgrade with no impact runs without asking (<see cref="AskEnvVar"/>).</summary>
    public static bool AutoUpgradeEnabled => AutoUpgradeEnabledFor(Environment.GetEnvironmentVariable(AskEnvVar));

    /// <summary><see cref="AutoUpgradeEnabled"/> for a given value of <see cref="AskEnvVar"/> (the seam the tests use).</summary>
    public static bool AutoUpgradeEnabledFor(string? askValue)
        => !string.Equals(askValue?.Trim(), "always", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// THE rule. True only for a live upgrade (the daemon said it can hand its terminals over) that cuts off nothing:
    /// no terminal, no running command, no agent chat, and nothing working or waiting for the user.
    /// </summary>
    public static bool IsNoImpact(bool live, int cutTerminals, int working, int needsInput, int commands, int chats)
        => live && cutTerminals == 0 && working == 0 && needsInput == 0 && commands == 0 && chats == 0;

    /// <summary>
    /// How long an upgrade deferred for working chats waits before it asks instead (<see cref="Defers"/>). The daemon holds
    /// the wait (<c>server.announceShutdown {untilIdle, askAfterSeconds}</c>) and says when it is over (<c>overdue</c>).
    /// </summary>
    public static readonly TimeSpan DeferAskAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// What a live upgrade does to one agent chat (<c>/acp</c>, <c>/claude</c>). The first class that applies wins:
    /// <list type="number">
    ///   <item><see cref="ChatUpgradeClass.Moves"/>: handed over still running (a <c>/claude</c> in the PTY host). Silent, even mid-turn.</item>
    ///   <item><see cref="ChatUpgradeClass.Defers"/>: working or waiting on the user, and does not move. The upgrade waits for its turn to end.</item>
    ///   <item><see cref="ChatUpgradeClass.Resumes"/>: idle, with a recorded resume identity (a <c>/claude</c> session id; an ACP agent session
    ///     whose agent advertised <c>loadSession</c>). Silent; it comes back ready.</item>
    ///   <item><see cref="ChatUpgradeClass.Asks"/>: idle with no way to resume: it would start a fresh conversation (its transcript is kept).</item>
    /// </list>
    /// A state the daemon could not read is not busy (an until-idle wait could not end on it): such a chat resumes or asks.
    /// </summary>
    public static ChatUpgradeClass ClassifyChat(bool moves, bool busy, bool resumable)
        => moves ? ChatUpgradeClass.Moves
            : busy ? ChatUpgradeClass.Defers
            : resumable ? ChatUpgradeClass.Resumes
            : ChatUpgradeClass.Asks;

    /// <summary>
    /// THE rule, with chats sorted (<see cref="ClassifyChat"/>) rather than counted: a chat that resumes is no impact; one
    /// that defers or asks is. <paramref name="cutTerminals"/>, <paramref name="working"/> and <paramref name="needsInput"/>
    /// are what is cut that is NOT a chat.
    /// </summary>
    public static bool IsNoImpact(bool live, int cutTerminals, int working, int needsInput, int commands, ChatClassCounts chats)
        => IsNoImpact(live, cutTerminals, working, needsInput, commands, chats.Defers + chats.Asks);

    /// <summary>
    /// The upgrade waits instead of asking: live, and the only thing it would cut short is chats in the middle of a turn
    /// (<see cref="ChatUpgradeClass.Defers"/>). It runs at the first moment none is working or waiting, and asks after
    /// <see cref="DeferAskAfter"/>. Anything else that would be cut off — a terminal that cannot move, a running command, a
    /// chat that would lose its conversation — is a question now, as before.
    /// </summary>
    public static bool Defers(bool live, int cutTerminals, int commands, ChatClassCounts chats)
        => live && cutTerminals == 0 && commands == 0 && chats.Asks == 0 && chats.Defers > 0;

    /// <summary>
    /// The question recommends "Later" when what would be cut off is busy: an agent working, a question waiting for the
    /// user, a command still running, or a chat mid-turn (<paramref name="busyChats"/>, the class that defers, for a
    /// preview that sorts its chats instead of counting them as working). Otherwise "Upgrade now".
    /// </summary>
    public static bool RecommendLater(int working, int needsInput, int commands, int busyChats = 0)
        => working > 0 || needsInput > 0 || commands > 0 || busyChats > 0;
}

/// <summary>What a live upgrade does to one agent chat (<see cref="LiveUpgradePolicy.ClassifyChat"/>).</summary>
public enum ChatUpgradeClass
{
    Moves,
    Defers,
    Resumes,
    Asks,
}

/// <summary>The chats a live upgrade cuts, by class (<c>chatClasses</c> in the daemon's preview). Chats that move are not cut.</summary>
public readonly record struct ChatClassCounts(int Defers, int Resumes, int Asks)
{
    public int Total => Defers + Resumes + Asks;
}

/// <summary>One kind of thing an upgrade would cut off, as the daemon counted it (<c>cuts</c> in its preview).</summary>
/// <param name="Kind"><c>agent</c> (a terminal running a known agent), <c>terminal</c>, <c>command</c> or <c>chat</c>.</param>
/// <param name="Agent">For <c>agent</c>: the agent program (<c>claude</c>, <c>codex</c>...).</param>
public sealed record UpgradeCut(string Kind, string? Agent, int Count, int Working = 0, int NeedsInput = 0);

/// <summary>
/// What an upgrade of one session server would do, read from the daemon's preview. Carries the verdict
/// (<see cref="NoImpact"/>) and the words for the question when there is impact.
/// </summary>
public sealed record UpgradeImpact(
    bool Live, string? LiveUnavailable, int Moving, int Terminals, int Working, int NeedsInput,
    int Commands, int Chats, int Shells, IReadOnlyList<UpgradeCut> Cuts, bool? StampedNoImpact = null)
{
    /// <summary>The chats cut, by class, when the daemon sorted them (<c>chatClasses</c>); null from a daemon that only counted.</summary>
    public ChatClassCounts? ChatClasses { get; init; }

    /// <summary>
    /// The daemon's verdict that the upgrade waits for working chats instead of asking (<see cref="LiveUpgradePolicy.Defers"/>,
    /// stamped as <c>defer</c>). Never derived here: a daemon that does not stamp it cannot hold the wait either.
    /// </summary>
    public bool Defer { get; init; }

    /// <summary>
    /// What the daemon could not save yet (<c>notSaved</c>): it would refuse the upgrade now, and take it once that is saved.
    /// Null from a daemon that has nothing unsaved, or that cannot say.
    /// </summary>
    public string? NotSaved { get; init; }

    /// <summary>
    /// Nothing is cut off. The daemon's own stamp when it gave one; else <see cref="LiveUpgradePolicy.IsNoImpact"/> over
    /// its counts (an older daemon) — the same rule either way.
    /// </summary>
    public bool NoImpact => StampedNoImpact ?? LiveUpgradePolicy.IsNoImpact(Live, Terminals, Working, NeedsInput, Commands, Chats);

    /// <summary>What the question should recommend: Later when something that would be cut is busy.</summary>
    public bool RecommendLater => LiveUpgradePolicy.RecommendLater(Working, NeedsInput, Commands, ChatClasses?.Defers ?? 0);

    /// <summary>Reads a <c>server.shutdownPreview</c> answer (or the legacy shape built for an older daemon). Null when it is not one.</summary>
    public static UpgradeImpact? FromPreview(JsonElement? preview)
    {
        if (preview is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("total", out var t) || !t.TryGetInt32(out _))
            return null;
        var cuts = new List<UpgradeCut>();
        if (p.TryGetProperty("cuts", out var c) && c.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in c.EnumerateArray().Take(32))
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var kind = Str(e, "kind");
                if (kind is null) continue;
                cuts.Add(new UpgradeCut(kind, Str(e, "agent"), Int(e, "count"), Int(e, "working"), Int(e, "needsInput")));
            }
        }
        bool? stamped = p.TryGetProperty("noImpact", out var ni) && ni.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? ni.ValueKind == JsonValueKind.True : null;
        ChatClassCounts? classes = p.TryGetProperty("chatClasses", out var cc) && cc.ValueKind == JsonValueKind.Object
            ? new ChatClassCounts(Int(cc, "defers"), Int(cc, "resumes"), Int(cc, "asks")) : null;
        return new UpgradeImpact(
            Live: p.TryGetProperty("liveUpgrade", out var l) && l.ValueKind == JsonValueKind.True,
            LiveUnavailable: Str(p, "liveUpgradeUnavailable"),
            Moving: Int(p, "moving"), Terminals: Int(p, "total"), Working: Int(p, "working"), NeedsInput: Int(p, "needsInput"),
            Commands: Int(p, "commands"), Chats: Int(p, "chats"), Shells: Int(p, "shells"), Cuts: cuts, StampedNoImpact: stamped)
        {
            ChatClasses = classes,
            NotSaved = Str(p, "notSaved") is { } ns ? ns.Length <= 200 ? ns : ns[..200] : null,
            Defer = p.TryGetProperty("defer", out var d) && d.ValueKind == JsonValueKind.True,
        };
    }

    /// <summary>
    /// One line per kind of thing that would be cut off, for the question: "2 /claude chats would restart with --resume",
    /// "1 terminal would restart", "1 running PowerShell command would stop", "1 agent chat would restart (its
    /// conversation resumes)". Busy ones say so. Empty when nothing is cut. <paramref name="past"/>: the same lines for
    /// an upgrade that has happened ("1 terminal was ended"), for the daemon's own note after it.
    /// </summary>
    public IReadOnlyList<string> Phrases(bool past = false)
    {
        var lines = new List<string>();
        var terminalsNamed = 0;
        foreach (var cut in Cuts.Where(x => x.Kind is "agent" or "terminal" && x.Count > 0))
        {
            terminalsNamed += cut.Count;
            lines.Add(cut.Kind == "agent"
                ? AgentLine(cut.Agent ?? "agent", cut.Count, past) + Busy(cut.Working, cut.NeedsInput)
                : TerminalLine(cut.Count, past) + Busy(cut.Working, cut.NeedsInput));
        }
        // A daemon that predates `cuts` still says how many terminals are cut.
        if (terminalsNamed < Terminals)
            lines.Add(TerminalLine(Terminals - terminalsNamed, past) + (terminalsNamed == 0 ? Busy(Working, NeedsInput) : string.Empty));
        if (Commands > 0)
            lines.Add($"{Plural(Commands, "running PowerShell command")} {(past ? Was(Commands) + " stopped" : "would stop")}");
        if (ChatClasses is { } classes)
        {
            // Sorted by the daemon: a chat that resumes is not news; one cut mid-turn or one that starts over is.
            if (classes.Defers > 0)
                lines.Add($"{Plural(classes.Defers, "working agent chat")} {(past ? Was(classes.Defers) + " cut off" : "would be cut off")} " +
                    "(the conversation resumes and continues)");
            if (classes.Asks > 0)
                lines.Add($"{Plural(classes.Asks, "agent chat")} {(past ? Was(classes.Asks) + " restarted" : "would restart")} " +
                    "with a fresh conversation (its transcript is kept)");
        }
        else if (Chats > 0)
            lines.Add($"{Plural(Chats, "agent chat")} {(past ? Was(Chats) + " restarted" : "would restart")} (the conversation resumes)");
        return lines;
    }

    private static string TerminalLine(int n, bool past)
        => $"{Plural(n, "terminal")} {(past ? Was(n) + " ended" : "would restart")}";

    private static string AgentLine(string agent, int n, bool past) => agent switch
    {
        "claude" => past
            ? $"{n} /claude {(n == 1 ? "chat was" : "chats were")} ended (Restart resumes with --resume)"
            : $"{n} /claude {(n == 1 ? "chat" : "chats")} would restart with --resume",
        _ => $"{n} {agent} {(n == 1 ? "session" : "sessions")} {(past ? Was(n) + " ended" : "would restart")}",
    };

    private static string Was(int n) => n == 1 ? "was" : "were";

    private static string Busy(int working, int needsInput)
    {
        var parts = new List<string>();
        if (working > 0) parts.Add($"{working} working");
        if (needsInput > 0) parts.Add($"{needsInput} waiting for you");
        return parts.Count == 0 ? string.Empty : $" ({string.Join(", ", parts)})";
    }

    private static string Plural(int n, string one) => $"{n} {(n == 1 ? one : one + "s")}";

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? Math.Max(0, n) : 0;
}
