namespace BeagleTerm.SessionServer;

/// <summary>
/// An agent's own statement of where it is in its turn, from its lifecycle hooks — the authority on a terminal's
/// activity, which the screen classifier only stands in for when an agent says nothing.
/// </summary>
/// <param name="State">idle, working or needs-input (<see cref="ActivityClassifier"/>'s vocabulary).</param>
/// <param name="Source">Which hook said it (<c>hook:Stop</c>, <c>hook:SessionStart</c>, <c>hook:beagle-state</c>…), for the log.</param>
/// <param name="InputMark">The terminal's input count (anyone's) when it was said: input since then is a new turn.</param>
/// <param name="AnswerMark">The terminal's count of keys that can answer a question (<see cref="UserDraft.AnswerSeq"/>) when it was said.</param>
/// <param name="Fired">When the hook fired, by the hook's own clock (<c>bctl activity hook</c>'s <c>at</c>), or null
/// from a sender that does not say: what orders two reports, never their arrival (<see cref="ManagedProcess.ReportLifecycle"/>).</param>
internal sealed record LifecycleReport(string State, string Source, string? Evidence, DateTime At, long InputMark, DateTime? Fired = null, long AnswerMark = 0);

/// <summary>
/// The one rule for a terminal whose agent reports its lifecycle (Claude Code's hooks through
/// <c>bctl activity hook</c>, and the <c>OSC 1337;BeagleState=</c> hooks of Codex and Gemini).
///
/// <para>
/// Idleness used to be guessed: from output silence (a Claude repaints its footer, so it is rarely quiet) and from
/// the conversation's last turn (which a cut leaves open). The hook report was believed only until the program next
/// printed, which for a TUI is a second later, so the guess was what ran. A lifecycle report now HOLDS until the
/// next one: <c>UserPromptSubmit</c> / <c>PreToolUse</c> / <c>PostToolUse</c> say working, <c>Stop</c> says idle,
/// <c>Notification</c> (a permission or input request) says needs-input, and <c>SessionStart</c> — a resume included
/// — says idle until the next prompt. That last one is the resumed agent that sat at its prompt "working" forever.
/// </para>
/// <para>
/// The screen still speaks where a hook cannot: a specific question on screen (a trust or permission prompt) is
/// needs-input whatever was reported; a needs-input report is answered by input (or by the busy marker of the tool it
/// asked about); input after an idle report, with the busy marker up, is a turn the agent's
/// own hook may not report (Codex has only a turn-complete hook); and a report that a turn is working
/// gives way to a settled idle prompt with its busy marker gone after <see cref="StaleAfter"/> — an interrupt (Esc)
/// ends a turn with no Stop. An idle report is never overridden by the busy marker alone: a resumed agent draws
/// it while it loads, and no turn starts without input.
/// </para>
/// </summary>
internal static class AgentLifecycle
{
    /// <summary>How long a working report holds against a settled idle prompt before the screen is believed.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long after a needs-input report the busy marker means it was answered (the tool runs).</summary>
    internal static readonly TimeSpan AnsweredAfter = TimeSpan.FromSeconds(1);

    /// <summary>The source of a verdict the screen decided under a lifecycle report (logged).</summary>
    internal const string HeuristicPrefix = "heuristic:";

    /// <summary>
    /// The verdict, and the source to log for it. <paramref name="screen"/> is the screen classifier's verdict now,
    /// <paramref name="inputSince"/> whether anyone wrote to the terminal since the report, <paramref name="answeredSince"/>
    /// whether any of that was a key that can answer a question (<see cref="UserDraft.AnswerSeq"/>).
    /// </summary>
    internal static (ActivityClassifier.Verdict Verdict, string Source) Decide(LifecycleReport report,
        ActivityClassifier.Verdict screen, TimeSpan? sinceOutput, bool inputSince, bool answeredSince, DateTime utcNow)
    {
        var age = utcNow - report.At;
        var settledIdlePrompt = screen is { State: ActivityClassifier.Idle, Marked: true, Busy: false }
            && sinceOutput is { } quiet && quiet >= ActivityClassifier.QuietBeforeIdle;

        if (screen is { State: ActivityClassifier.NeedsInput, Generic: false })
            return (screen with { Source = "screen:prompt" }, "screen:prompt");

        switch (report.State)
        {
            case ActivityClassifier.Idle:
                if (screen.Busy && inputSince)
                    return (screen with { Source = HeuristicPrefix + "busy-after-input" }, HeuristicPrefix + "busy-after-input");
                // The footer's reading of background work rides along: it is what holds the turn working when the
                // agent's Stop said nothing about its background (a Claude Code too old for background_tasks).
                return (new ActivityClassifier.Verdict(ActivityClassifier.Idle, report.Evidence ?? (screen.State == ActivityClassifier.Idle ? screen.Evidence : null),
                    Marked: true, Background: screen.Background, Source: report.Source, ReportedAt: report.At), report.Source);

            case ActivityClassifier.NeedsInput:
                // Answered: someone pressed a key that answers it, or the tool it asked about now runs. An arrow that only
                // moves its choice, a focus event or a terminal's reply leaves the question where it was.
                if (answeredSince || (screen.Busy && age >= AnsweredAfter))
                    return (screen with { Source = HeuristicPrefix + "answered" }, HeuristicPrefix + "answered");
                // Never aged out: a question the user has not answered is exactly what must not quietly turn idle.
                return (new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, report.Evidence,
                    Source: report.Source, ReportedAt: report.At), report.Source);

            default:
                if (settledIdlePrompt && age >= StaleAfter)
                    return (screen with { Source = HeuristicPrefix + "busy-marker-gone" }, HeuristicPrefix + "busy-marker-gone");
                return (new ActivityClassifier.Verdict(ActivityClassifier.Working, report.Evidence, Marked: true, Busy: true,
                    Source: report.Source, ReportedAt: report.At), report.Source);
        }
    }

    /// <summary>A state a lifecycle report may carry; null for anything else.</summary>
    internal static string? StateOf(string? state) => state switch
    {
        ActivityClassifier.Idle or ActivityClassifier.Working or ActivityClassifier.NeedsInput => state,
        _ => null,
    };

    /// <summary>A report's source as the wire may give it: <c>hook:&lt;event&gt;</c>, bounded, printable; null otherwise.</summary>
    internal static string? SourceOf(string? source) =>
        source is { Length: > 5 and <= 64 } s && s.StartsWith("hook:", StringComparison.Ordinal) && !s.Any(char.IsControl) ? s : null;
}

/// <summary>
/// Whose word a Claude Code plugin hook is. The beagleterm plugin's hooks (<c>bctl activity hook</c>, <c>msg hook</c>)
/// run in EVERY Claude that inherits a terminal's identity (<c>BEAGLE_PROCESS_ID</c>, its token,
/// <c>CLAUDE_CODE_PLUGIN_DIRS</c>) — including a <c>claude -p</c> that another agent runs as a tool. Under an agy
/// terminal such a Claude's SessionStart said "idle" in the middle of agy's turn and its Stop held "idle" until agy
/// next spoke (agy states only changes over OSC 7501, so for the rest of the turn), and its mail hook read — and acked —
/// the mail addressed to agy. A Claude hook therefore speaks for a terminal only when the terminal's own agent is
/// Claude (or no agent is found, which proves nothing); for a terminal running another agent it is that agent's
/// child talking, and is ignored (logged once per terminal).
/// </summary>
internal static class ClaudeHookScope
{
    internal const string Agent = "claude";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> s_logged = new(StringComparer.Ordinal);

    /// <summary>True when a Claude hook about <paramref name="process"/> is the terminal's own agent's word.</summary>
    internal static bool SpeaksFor(ManagedProcess process, string what)
    {
        if (!process.RunsAnotherAgentThan(Agent, DateTime.UtcNow)) return true;
        if (s_logged.Count < 4096 && s_logged.TryAdd(process.Id, 0))
            ServerLog.Log($"activity: {process.Id} runs {process.DetectedAgent}: a Claude it started reported {what}; ignored (it is not this terminal's agent)");
        return false;
    }
}
