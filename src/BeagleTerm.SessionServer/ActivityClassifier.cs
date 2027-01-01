using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What a terminal program is doing, decided in the daemon so it holds with the GUI closed and for a
/// pane whose xterm was never created. The vocabulary matches the GUI's activity states
/// (<c>activity-state.ts</c>): <see cref="NeedsInput"/> is "I am blocked on you".
///
/// <para>
/// Deliberately conservative. A false <see cref="NeedsInput"/> trains a user to ignore the indicator,
/// and a missed one costs one glance at the pane, so anything uncertain answers
/// <see cref="Unknown"/>. An agent CLI's prompt needs BOTH a question and its answer choices on the
/// live end of the screen, with the output quiet and no busy marker below it — a streaming reply that
/// happens to quote "Do you want to proceed?" is still moving. Any other program can be reported as
/// needing input only by the generic stdin prompt (<see cref="GenericPrompt"/>: <c>[Y/n]</c>, a
/// password, "Press any key") at the END of the cursor's row, on the normal screen.
/// </para>
/// <para>
/// This is the ONE place a terminal's own output is read for "is it blocked on the user?". The GUI
/// used to run a second reading over raw PTY bytes (any line containing
/// "y/n") and raise attention from it; that is gone, and nothing should bring it back.
/// </para>
/// <para>
/// The rules are data, one <see cref="ScreenReading"/> per agent CLI (<see cref="AgentCatalog"/>), not logic. They
/// were written from each CLI's published prompt wording and are pinned by synthetic screens in
/// <c>ActivityClassifierTests</c>; a real capture should replace a synthetic one when a CLI changes.
/// </para>
/// </summary>
internal static partial class ActivityClassifier
{
    public const string NeedsInput = "needs-input";
    public const string Working = "working";
    public const string Idle = "idle";
    public const string Unknown = "unknown";

    /// <summary>
    /// What Claude Code's review of its auto mode setup is said to ask: the review has no question of its own, and what saving
    /// does stands in none of its rows.
    /// </summary>
    internal const string SetupReview = "Review auto mode setup: saving applies to every Claude session on its machine";

    /// <summary>Output must have been quiet this long before a prompt is believed.</summary>
    internal static readonly TimeSpan QuietBeforePrompt = TimeSpan.FromMilliseconds(1200);

    /// <summary>Quiet this long after output is "idle" for a program we have rules for.</summary>
    internal static readonly TimeSpan QuietBeforeIdle = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Quiet this long before a WORKING agent that draws no busy marker is called idle — a ruleless one (opencode, goose,
    /// aider …) whose state is only its silence. At <see cref="QuietBeforeIdle"/> every pause between two bursts of output
    /// (a model thinking between tool calls) flipped it working → idle → working: a frame to every window and a
    /// process.state event each way, and a "finished" Inbox row raised and retracted every few seconds. Entering working
    /// stays immediate; leaving it waits for a real pause. An agent that says where it is (hooks, OSC 7501) is not read
    /// this way at all.
    /// </summary>
    internal static readonly TimeSpan QuietBeforeIdleUnmarked = TimeSpan.FromSeconds(12);

    /// <summary>How much of the end of the screen is inspected. A prompt sits at the cursor.</summary>
    internal const int InspectedLines = 14;

    /// <summary>
    /// How many rows the daemon hands the classifier (<see cref="InspectedLines"/> is how many of them are
    /// the live end). An agent CLI draws its background-agent panel BELOW its footer, one row per agent, so
    /// with a handful of agents the last 14 rows were all panel: the input box's rule, the footer and its
    /// busy marker fell out of the window, and an agent mid-turn read as idle with nothing behind it.
    /// </summary>
    internal const int ScreenLinesRead = 48;

    /// <summary>The character budget for <see cref="ScreenLinesRead"/> rows: panel rows are padded to the full width.</summary>
    internal const int ScreenCharsRead = 16384;

    /// <param name="Generic">
    /// The match came from <see cref="GenericPrompt"/> — a program that is no agent CLI. Such a
    /// program is never called working (its output proves nothing about what it is doing), so recent
    /// output turns a generic match into unknown, not working.
    /// </param>
    /// <param name="Marked">
    /// The program draws a busy marker (<see cref="ScreenReading.Busy"/>), so an idle verdict is the screen's own
    /// word, not a guess from silence: the marker is gone, the turn is over. Its repaints at the idle
    /// prompt (a footer clock, a resize, the user's typing) are then not a new turn.
    /// </param>
    /// <param name="Background">What the agent still has running behind its turn — read on every verdict.</param>
    /// <param name="Busy">
    /// The agent's own busy marker is on screen: a turn is in progress. Distinct from <see cref="Working"/>,
    /// which <see cref="Decide"/> also gives a just-quiet screen, and from <see cref="InBackground"/>.
    /// </param>
    /// <param name="InBackground">
    /// The turn is over, but work the agent started is still running and will wake it with a new turn
    /// (<see cref="HoldForBackground"/>). <see cref="Working"/>, never "finished": nothing is owed by the
    /// user, and the ball is not in their court yet.
    /// </param>
    /// <param name="Source">
    /// Who decided it, when not the screen: the agent's lifecycle hook (<c>hook:Stop</c> …, see <see cref="AgentLifecycle"/>)
    /// or a screen reading under one (<c>heuristic:…</c>, <c>screen:prompt</c>). Null for the screen classifier alone.
    /// </param>
    /// <param name="ReportedAt">When the lifecycle report behind it was made: how long it has held.</param>
    internal sealed record Verdict(string State, string? Evidence = null, bool Generic = false,
        bool Marked = false, BackgroundWork? Background = null, bool Busy = false, bool InBackground = false,
        string? Source = null, DateTime? ReportedAt = null)
    {
        public static readonly Verdict UnknownVerdict = new(Unknown);
    }

    /// <summary>
    /// Work an agent CLI started that outlives its turn: background agents, shells, monitors, and
    /// <paramref name="Other"/> tasks (a workflow, a teammate, an MCP task, or what a footer counts only as
    /// "N background tasks"). Each of them wakes the agent with a new turn when it ends — Claude Code says
    /// so of its Stop hook's <c>background_tasks</c>, which exist to tell "done" from "paused waiting for
    /// background work to wake it" — so any of them keeps the agent working (<see cref="HoldForBackground"/>).
    /// </summary>
    internal sealed record BackgroundWork(int Agents, int Shells, int Monitors, int Other = 0)
    {
        /// <summary>The agents it lists, top first; it may list fewer than <see cref="Agents"/>.</summary>
        public IReadOnlyList<Subagent> Subagents { get; init; } = [];

        /// <summary>Those among <see cref="Other"/> that are no agent at work on this host: cloud sessions and MCP tasks.</summary>
        public int Apart { get; init; }

        /// <summary>What the agent called its first job that is no agent, quoted, and how many more there are; null when it did not say.</summary>
        public string? Waits { get; init; }

        public bool Any => Agents > 0 || Shells > 0 || Monitors > 0 || Other > 0 || Subagents.Count > 0;

        public bool Equals(BackgroundWork? other) =>
            other is not null && Agents == other.Agents && Shells == other.Shells && Monitors == other.Monitors
            && Other == other.Other && Apart == other.Apart && Waits == other.Waits && Subagents.SequenceEqual(other.Subagents);

        public override int GetHashCode() => HashCode.Combine(Agents, Shells, Monitors, Other, Subagents.Count);

        /// <summary>"2 subagents, 1 shell" — what is still running, for the evidence line.</summary>
        public string Phrase()
        {
            var parts = new List<string>();
            void Say(int n, string one) { if (n > 0) parts.Add($"{n} {one}{(n == 1 ? "" : "s")}"); }
            Say(Agents > 0 ? Agents : Subagents.Count, "subagent");
            Say(Shells, "shell");
            Say(Monitors, "monitor");
            Say(Other, parts.Count > 0 ? "other task" : "background task");
            return string.Join(", ", parts);
        }
    }

    /// <summary>One task as an agent's hook reports it (Claude Code's <c>background_tasks</c> entry).</summary>
    /// <param name="Id">The task's id as the agent names it (Claude Code's shell / agent ids), or null: what closes the
    /// child status record the agent opened for it (<see cref="ProgramStatusSet.CloseEndedTasks"/>).</param>
    internal sealed record ReportedTask(string? Type, string? Status, string? Description, string? AgentType, string? Id = null);

    /// <summary>Whether a reported task's status says it is over (<see cref="EndedStatuses"/>).</summary>
    internal static bool IsEndedStatus(string? status) => status is { Length: > 0 } s && EndedStatuses.Contains(s.Trim());

    /// <summary>Whether a reported task's type is a subagent's (Claude Code's <c>subagent</c>, and older spellings): its id is
    /// the agent_id that subagent's own hooks carry.</summary>
    internal static bool IsSubagentTask(string? type) =>
        (type ?? "").Trim().ToLowerInvariant() is "subagent" or "agent" or "local_agent";

    /// <summary>The most tasks one report is read for; the rest are counted as other.</summary>
    internal const int MaxReportedTasks = 256;

    /// <summary>
    /// Statuses that mean a task is over. Anything else — running, pending, a status this build has never
    /// seen — is still going: wrongly holding a turn shows "working in background" until the agent's next
    /// Stop, while wrongly releasing it is the false "finished" this exists to stop.
    /// </summary>
    private static readonly HashSet<string> EndedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "completed", "complete", "done", "finished", "succeeded", "success", "failed", "failure", "error", "errored",
        "killed", "stopped", "cancelled", "canceled", "aborted", "timed_out", "timeout", "exited",
    };

    /// <summary>
    /// The work an agent reported still running at the end of its turn, from its hook's task list. Types are
    /// Claude Code's (<c>shell</c>, <c>subagent</c>, <c>monitor</c>, <c>workflow</c>, <c>teammate</c>,
    /// <c>cloud session</c>, <c>MCP task</c>); a type this build does not name is other work, still counted.
    /// Null when nothing is running.
    /// </summary>
    internal static BackgroundWork? FromReportedTasks(IEnumerable<ReportedTask> tasks)
    {
        int agents = 0, shells = 0, monitors = 0, other = 0, apart = 0;
        var listed = new List<Subagent>();
        string? waits = null;
        foreach (var t in tasks)
        {
            if (IsEndedStatus(t.Status)) continue;
            if (IsSubagentTask(t.Type))
            {
                agents++;
                if (listed.Count < MaxSubagents)
                    listed.Add(new Subagent(
                        OscSignals.Clean(t.AgentType, 64) is { Length: > 0 } kind ? kind : "subagent",
                        OscSignals.Clean(t.Description, OscSignals.MaxTextChars) is { Length: > 0 } d ? d : null,
                        null));
                continue;
            }
            switch ((t.Type ?? "").Trim().ToLowerInvariant())
            {
                case "shell" or "bash" or "local_bash":
                    shells++;
                    waits ??= JobName(t.Description);
                    break;
                case "monitor":
                    monitors++;
                    waits ??= JobName(t.Description);
                    break;
                case "cloud session" or "cloud_session" or "mcp task" or "mcp_task":
                    other++;
                    apart++;
                    waits ??= JobName(t.Description);
                    break;
                default:
                    other++;
                    break;
            }
        }
        var more = shells + monitors + apart - 1;
        var work = new BackgroundWork(agents, shells, monitors, other)
        {
            Subagents = listed,
            Apart = apart,
            Waits = waits is not null && more > 0 ? $"“{waits}” and {more} more job{(more == 1 ? "" : "s")}" : waits is null ? null : $"“{waits}”",
        };
        return work.Any ? work : null;
    }

    /// <summary>
    /// The ids of the subagents that run, when the agent's list (<paramref name="work"/> is its count) accounts for all of them; null
    /// when it may leave one out: it was cut short, one it lists has no usable id, or work runs that can have subagents of its
    /// own, which Claude Code does not list (a workflow's).
    /// </summary>
    internal static IReadOnlyCollection<string>? RunningSubagents(IReadOnlyCollection<ReportedTask> tasks, BackgroundWork? work)
    {
        if (tasks.Count > MaxReportedTasks || work is not null && work.Other > work.Apart) return null;
        var running = new List<string>();
        foreach (var t in tasks)
        {
            if (!IsSubagentTask(t.Type) || IsEndedStatus(t.Status)) continue;
            if (string.IsNullOrEmpty(t.Id)) return null;
            running.Add(t.Id);
        }
        return running;
    }

    private const int MaxJobNameChars = 80;

    /// <summary>What an agent called a job of its, on one short line. It may be a command line, so what has the shape of a credential is masked.</summary>
    private static string? JobName(string? description) =>
        OscSignals.Clean(StateSummary.ScreenRedactor.Redact(description ?? ""), MaxJobNameChars) is { Length: > 0 } name ? name : null;

    /// <summary>
    /// How long a turn whose background work has just ended is still held working: the agent wakes to read
    /// what the work left it, and the moment between the last task ending and its spinner appearing is not
    /// "finished" — reporting it as such raised the Inbox's row and retracted it a second later.
    /// </summary>
    internal static readonly TimeSpan BackgroundEndGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The ONE rule for a turn that ended with work still running behind it: an idle verdict becomes
    /// <see cref="Working"/> <see cref="Verdict.InBackground"/>, saying what it is waiting on. A busy, asking or
    /// unknown verdict is left as it is, with the background attached.
    /// </summary>
    /// <param name="decided">The screen's verdict (<see cref="Decide"/>), or the program's own report.</param>
    /// <param name="reported">
    /// What the agent itself said it has running at the end of its last turn (its Stop hook), which outranks
    /// the screen's reading of its footer: the footer's wording is the agent's to change, and has changed.
    /// </param>
    /// <param name="ending">Work seen within <see cref="BackgroundEndGrace"/>, now gone: the wake is coming.</param>
    internal static Verdict HoldForBackground(Verdict decided, BackgroundWork? reported, BackgroundWork? ending = null)
    {
        var work = reported ?? decided.Background;
        if (work is { Any: false }) work = null;
        if (decided.State != Idle) return work == decided.Background ? decided : decided with { Background = work };
        if (work is not null)
            return decided with { State = Working, Evidence = $"waiting on {work.Phrase()}", Background = work, InBackground = true };
        if (ending is { Any: true })
            return decided with { State = Working, Evidence = "background work finished", InBackground = true };
        return decided;
    }

    /// <summary>
    /// The ONE rule for a question the daemon holds open on a terminal (its program waits on a surface or a notice
    /// the user has not answered yet, <c>ManagedProcess.BeginUserWait</c>), laid over what everything else decided:
    /// needs-input. Questions waiting on the user outrank everything else the terminal is doing — background work
    /// the agent has running does not hide one, it is only named beside it in the evidence. A needs-input decided by
    /// anything else (a permission prompt, a question on screen, the agent's own blocked report) stands as it is.
    /// A question that has been answered, withdrawn or closed never reaches here: the daemon ends its wait when it
    /// records that (<c>ManagedProcess.SettleUserWait</c>), however long the caller's long-poll lingers.
    /// </summary>
    internal static Verdict OverUserWait(Verdict decided, string? waitEvidence)
    {
        if (decided.State == NeedsInput) return decided;
        var work = decided.Background is { Any: true } w ? w : null;
        var evidence = work is null ? waitEvidence
            : string.IsNullOrEmpty(waitEvidence) ? $"{work.Phrase()} running"
            : $"{waitEvidence} · {work.Phrase()} running";
        return new Verdict(NeedsInput, evidence, Background: work);
    }

    /// <summary>
    /// One background agent as Claude Code's panel draws it: "◯ general-purpose  waiting on 2 shells ·
    /// Core correctness leftovers · since 11:09 AM". <paramref name="WaitingOn"/> is the wait ("2 shells"),
    /// <paramref name="Doing"/> what it is about; either may be absent.
    /// </summary>
    internal sealed record Subagent(string Kind, string? Doing, string? WaitingOn);

    /// <summary>
    /// A background agent's row in Claude Code's panel: a hollow marker, its type, an optional "(+N)" for N
    /// more of the same type folded into the row, two spaces, its line — and, right-aligned after a wide
    /// gap, its running time and tokens ("32m 19s · ↓ 291.6k tokens"), which is not what it is doing.
    /// </summary>
    [GeneratedRegex(@"^\s*[◯○◌]\s+(\S+)(?:\s\(\+(\d+)\))?(?:\s{2,}(\S(?:.*\S)?))?\s*$", Exact)]
    private static partial Regex SubagentRow { get; }

    /// <summary>The gap before a panel row's right-aligned columns.</summary>
    [GeneratedRegex(@"\s{3,}", Exact)]
    private static partial Regex WideGap { get; }

    [GeneratedRegex(@"^waiting on (.+)$", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex WaitingOnPart { get; }

    private const int MaxSubagents = 8;

    /// <summary>The agents the panel lists (at most <see cref="MaxSubagents"/>) and how many rows say there are, folded ones included.</summary>
    private static (List<Subagent> Listed, int Counted) SubagentsOf(string[] chrome)
    {
        var found = new List<Subagent>();
        var counted = 0;
        foreach (var line in chrome)
        {
            if (SubagentRow.Match(line) is not { Success: true } m) continue;
            counted += 1 + (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var more) ? more : 0);
            if (found.Count == MaxSubagents) continue;
            string? doing = null, waiting = null;
            var said = m.Groups[3].Success ? WideGap.Split(m.Groups[3].Value, 2)[0] : "";
            foreach (var raw in said.Split(" · "))
            {
                var part = raw.Trim();
                if (part.Length == 0 || part.StartsWith("since ", StringComparison.OrdinalIgnoreCase)) continue;
                if (WaitingOnPart.Match(part) is { Success: true } w) waiting ??= w.Groups[1].Value.Trim();
                else doing ??= part;
            }
            found.Add(new Subagent(m.Groups[1].Value,
                OscSignals.Clean(doing, OscSignals.MaxTextChars) is { Length: > 0 } d ? d : null, waiting));
        }
        return (found, counted);
    }

    /// <summary>
    /// A prompt is recognised by a question line AND a choice line. Requiring both is what keeps a
    /// quoted question in streamed prose from matching.
    /// </summary>
    /// <param name="Reach">
    /// How many rows above the end of the screen the question may sit. Most prompts fit the default
    /// window; a dialog listing described options is taller, and its own footer (which the choice
    /// regex then requires) is what makes reading further up safe.
    /// </param>
    /// <param name="Says">What it asks, for a dialog whose own rows do not say it; null: the question as matched.</param>
    internal sealed record Rule(Regex Question, Regex Choice, int Reach = InspectedLines, string? Says = null);

    /// <summary>
    /// Every pattern here is compiled at build time and has no time limit. A limit is the clock's: it also runs out for a
    /// thread a busy machine does not schedule, or while code is first compiled, and a question waiting on the user then
    /// read as unknown. What bounds a match is the pattern: a run is given back to nothing that could take it another way
    /// (an atomic group where two runs of blanks meet) and a gap between two words has a limit or ends with its row, so
    /// a hostile screen is never gone over again and again. <c>ScreenPatternTests</c> holds each one to that and to the
    /// answers of the linear-time engine.
    /// <para>They ran on that engine itself. It keeps tables of 0.1 to 2.5 MB per pattern for the daemon's life, 22 MB
    /// for the ones here, most of it for <c>\b</c> and for ignoring case.</para>
    /// </summary>
    private const RegexOptions Exact = RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\besc to interrupt\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex EscToInterrupt { get; }

    [GeneratedRegex(@"\(esc to cancel, \d+s\)", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex EscToCancelClock { get; }

    [GeneratedRegex(@"\b(\d+) (?:background )?agents?\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex AgentCount { get; }

    [GeneratedRegex(@"\b(\d+) (?:background )?shells?\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex ShellCount { get; }

    [GeneratedRegex(@"\b(\d+) (?:background )?monitors?\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex MonitorCount { get; }

    [GeneratedRegex(@"\b(\d+) background tasks?\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex TaskCount { get; }

    [GeneratedRegex(@"^\s*[●⏺]\s+(\S.*)$", Exact)]
    private static partial Regex ReplyBullet { get; }

    [GeneratedRegex(@"\bDo you want to\b[^\n]*\?", Exact)]
    private static partial Regex DoYouWantTo { get; }

    [GeneratedRegex(@"\bWould you like to\b[^\n]*\?", Exact)]
    private static partial Regex WouldYouLikeTo { get; }

    [GeneratedRegex(@"\b(?:Allow execution|Apply this change|Do you want to)\b[^\n]*\?", Exact)]
    private static partial Regex GeminiQuestion { get; }

    [GeneratedRegex(@"^(?>\s*)(?:[│|](?>\s*))?(?:[❯>›●](?>\s*))?1\.\s+Yes\b", Exact)]
    private static partial Regex FirstChoiceYes { get; }

    [GeneratedRegex(@"\bYes, proceed\b|\(y\)\s*$|^(?>\s*)(?:[│|](?>\s*))?(?:[❯>›●](?>\s*))?1\.\s+Yes\b", Exact)]
    private static partial Regex CodexChoice { get; }

    [GeneratedRegex(@"\bAllow (?:once|always|for this session)\b|^(?>\s*)(?:[│|](?>\s*))?(?:[❯>›●](?>\s*))?1\.\s+Yes\b", Exact)]
    private static partial Regex GeminiChoice { get; }

    [GeneratedRegex(@"(?m)^(?>[ \t│|]*)(?:☐|☒|✔|□|■)?(?>[ \t]*)([^ \t│|\n?][^\n?]{1,239}\?)[ \t│|]*$", Exact)]
    private static partial Regex QuestionRow { get; }

    // A footer's words are a few characters apart ("to navigate · Esc to cancel"). Without a limit a row that repeats
    // "to navigate" is read to its end each time, and that once more for each question above it.
    [GeneratedRegex(@"\bEnter to (?:select|confirm)\b|\bto navigate\b[^\n]{0,80}\bEsc to cancel\b", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex DialogFooter { get; }

    [GeneratedRegex(@"(?m)^[ \t]*(?:❯[ \t]*)?Looks good — save it[ \t]*$", Exact)]
    private static partial Regex SetupReviewSave { get; }

    // To the end of the screen: the same rows in a reply have the input box below them.
    [GeneratedRegex(@"\bDiscard and exit[ \t]*\n(?:[ \t]*[↑↓] ?\d+ more lines?[ \t]*\n)?\s*enter to confirm\b[^\n]{0,80}(?>\s*)\z", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex SetupReviewEnd { get; }

    /// <summary>What Claude Code's dialog about a session of another account says first (<see cref="PromptReader"/> reads its choices).</summary>
    internal const string AccountQuestion = "This session belongs to another account";

    [GeneratedRegex(@"(?m)^[ \t]*(" + AccountQuestion + @")[ \t]*$", Exact)]
    private static partial Regex AccountQuestionRow { get; }

    // To the end of the screen, as the one above.
    [GeneratedRegex(@"(?m)^[ \t]*enter to confirm\b[^\n]{0,80}(?>\s*)\z", Exact | RegexOptions.IgnoreCase)]
    private static partial Regex AccountQuestionEnd { get; }

    [GeneratedRegex(@"\besc[ \t]{1,3}interrupt\b", Exact)]
    private static partial Regex EscInterrupt { get; }

    // Its dialogs over a turn: the sign, then the title ("Permission required"), and a footer of their own.
    [GeneratedRegex(@"△[ \t]{1,3}([^ \t\n][^\n]{0,79})", Exact)]
    private static partial Regex OpencodeDialog { get; }

    [GeneratedRegex(@"\benter[ \t]{1,3}confirm\b", Exact)]
    private static partial Regex OpencodeDialogFooter { get; }

    [GeneratedRegex(@"(?m)^[ \t]*┃[ \t]*([^ \t┃\n?][^\n?]{1,239}\?)[ \t┃]*$", Exact)]
    private static partial Regex OpencodeQuestion { get; }

    [GeneratedRegex(@"\benter[ \t]{1,3}(?:submit|toggle|confirm)\b[^\n]{0,40}\besc[ \t]{1,3}dismiss\b", Exact)]
    private static partial Regex OpencodeQuestionFooter { get; }

    /// <summary>How an agent CLI's screen is read (<see cref="AgentCatalog.Agent.Screen"/>).</summary>
    /// <param name="Rules">The prompts it asks the user with.</param>
    /// <param name="Busy">
    /// What it draws while a turn is in progress. On the live
    /// end of the screen, below any question, it settles the matter: the agent is working, however long
    /// it has been since it last wrote. Quiet is not proof of a finished turn — Claude Code stops
    /// repainting its spinner for seconds at a time mid-turn (measured: 5.4s of silence under
    /// "✢ Puttering… (8m 35s)"), and the quiet-only reading called that idle, and a stale question on
    /// screen a prompt.
    /// </param>
    internal sealed record ScreenReading(IReadOnlyList<Rule> Rules, Regex Busy)
    {
        /// <summary>What it draws in its chrome while work it started is still running in the background; null: nothing we read.</summary>
        public BackgroundMarkers? Background { get; init; }

        /// <summary>
        /// The first line of what it last said, for a finished turn — "what did it conclude" is
        /// the one thing a "finished" notice can say that the program's name cannot.
        /// </summary>
        public Regex? Reply { get; init; }

        /// <summary>
        /// The rules know every question it asks, so a screen without one is the agent at its prompt and may be typed into.
        /// False: they know some, and another of its dialogs still reads as idle.
        /// </summary>
        public bool KnowsEveryQuestion { get; init; } = true;
    }

    /// <summary>
    /// The footer's counts of background work ("7 shells, 2 monitors", "9 background tasks").
    /// This is the FALLBACK reading: an agent whose own hook reports its
    /// background work (<see cref="HoldForBackground"/>'s <c>reported</c>) is believed over its footer.
    ///
    /// <para>
    /// Matched only below the last horizontal rule — the footer and the agent panel under the input box —
    /// so a reply that says "2 agents" is not read as one. Claude Code's footer has said "· 7 shells,
    /// 2 monitors · ← 2 agents ·" and, since, "· 9 background tasks · /tasks to see subagents ·"; the
    /// second wording matched nothing here, so every turn that left work running read as finished.
    /// </para>
    /// </summary>
    internal sealed record BackgroundMarkers(Regex Agents, Regex Shells, Regex Monitors, Regex Tasks);

    /// <summary>A row that is only a horizontal rule: the edges of an agent CLI's input box.</summary>
    internal static bool IsRule(string line) => RuleLine.IsMatch(line);

    [GeneratedRegex(@"^\s*[─━]{8,}\s*$", Exact)]
    private static partial Regex RuleLine { get; }

    /// <summary>
    /// A line-oriented program waiting for the user to type: the prompt is the END of the cursor's row,
    /// where the program left the cursor to read the answer. Only the cursor's row is ever tested, so the
    /// same words anywhere else — prose, a log line, a TUI's footer, a menu entry — are not a prompt, and
    /// an answer typed after the prompt ("[Y/n] y") ends the match before Enter is pressed.
    /// </summary>
    [GeneratedRegex(
        // apt, dnf, pip, npm init, rm -i, ssh's host-key question, a PowerShell Read-Host "…[Y/n]: "
        @"(?:\[(?:Y/n|y/N|y/n|Y/N|yes/no)\]|\((?:Y/n|y/N|y/n|Y/N|yes/no)(?:/\[fingerprint\])?\)|\byes/no\b|\by/n\b)\s*[:?]?$" +
        // sudo, su, ssh, ssh-keygen, gpg, a database client
        @"|\b(?:password|passphrase)(?: for [^:]{1,120})?\s*:$" +
        // pause, read -n1, an installer ("Press any key to continue . . .")
        @"|\bPress any key(?: to continue)?(?:\s*\.){0,3}$",
        Exact | RegexOptions.IgnoreCase)]
    private static partial Regex GenericPrompt { get; }

    /// <summary>
    /// A program asking for a secret on the cursor's row: a password, passphrase, PIN, one-time or verification
    /// code, token or key, where the program left the cursor to read it. Broader than the password half of
    /// <see cref="GenericPrompt"/> on purpose: this one only ever REFUSES (a paired phone never types into a
    /// terminal showing it, DESIGN.md "Approvals"), so a false match costs a refusal and a missed one could put
    /// a secret on a phone's screen and keyboard. It is still that prompt once it shows a sign for each letter given.
    /// </summary>
    [GeneratedRegex(
        @"\b(?:password|passphrase|passcode|pin|otp|one[- ]time (?:code|password)|verification code|2fa code|" +
        @"authenticat(?:ion|or) code|security code|token|secret|api key|private key)\b[^\n]{0,160}?:[\s*#•●○◦·▪■]*$",
        Exact | RegexOptions.IgnoreCase)]
    private static partial Regex SecretPromptLine { get; }

    /// <summary>
    /// Whether the cursor's row (<see cref="PtyScreen.TryCursorLine"/>) is a prompt for a secret. Null or a long
    /// row is not (a prompt is short; a long row is output that happens to end in the same words).
    /// </summary>
    internal static bool IsSecretPrompt(string? cursorLine)
    {
        if (string.IsNullOrWhiteSpace(cursorLine)) return false;
        var line = cursorLine.TrimEnd();
        if (line.Length > 400) return false;
        return SecretPromptLine.IsMatch(line);
    }

    /// <summary>
    /// Whether the cursor's row waits for an answer: a secret, a [Y/n], "Press any key". Unlike a needs-input verdict it does
    /// not wait for the program to go quiet: it is for input that must not be the answer (<see cref="ShellPromptProbe"/>).
    /// </summary>
    internal static bool IsQuestion(string? cursorLine) =>
        IsSecretPrompt(cursorLine) || MatchGenericPrompt(cursorLine).State == NeedsInput;

    internal static readonly ScreenReading ClaudeScreen = new(
        [
            // "Do you want to proceed?" / "Do you want to make this edit to x?" over a
            // numbered list whose first choice is "Yes".
            new(DoYouWantTo, FirstChoiceYes),
            // Plan mode's hand-back: "Would you like to proceed?" over "1. Yes, and auto-accept edits".
            new(WouldYouLikeTo, FirstChoiceYes),
            // A question Claude asks the user (AskUserQuestion): the question on a line of its own,
            // its options, and the dialog's own footer, "Enter to select · ↑/↓ to navigate · Esc to
            // cancel". The footer is Claude's chrome, never prose, and it is drawn only while the
            // dialog is up — which is what lets the question be any line ending in "?".
            // The question starts at its first character that is neither blank nor border: right-aligned
            // chrome (a status line padded across a wide terminal) is no question made of its own padding.
            new(QuestionRow, DialogFooter, Reach: 40),
            // The review at the end of its auto mode setup: a text longer than the screen, over two choices, that asks
            // no question. Its hook speaks only some seconds later.
            new(SetupReviewSave, SetupReviewEnd, Says: SetupReview),
            // Another account is logged in than the one the session was started with: exit, log in again, or go on with a copy.
            // It asks no question, and the choice it stands on first is "Exit Claude Code".
            new(AccountQuestionRow, AccountQuestionEnd, Reach: 40),
        ],
        // "esc to interrupt" in the footer ("⏵⏵ bypass permissions on · esc to interrupt")
        // or, in older builds, the spinner line ("✻ Cooking… (12s · esc to interrupt)").
        Busy: EscToInterrupt)
    {
        Background = new(AgentCount, ShellCount, MonitorCount, TaskCount),
        // Each message (and tool call) has a bullet at the start of the row.
        Reply = ReplyBullet,
    };

    /// <summary>"Would you like to run the following command?" with "Yes, proceed (y)"; busy: "• Working (12s • Esc to interrupt)".</summary>
    internal static readonly ScreenReading CodexScreen = new([new(WouldYouLikeTo, CodexChoice)], EscToInterrupt);

    /// <summary>"Allow execution of: 'x'?" / "Apply this change?" with Allow once/always; busy: "⠏ Thinking… (esc to cancel, 12s)".</summary>
    internal static readonly ScreenReading GeminiScreen = new([new(GeminiQuestion, GeminiChoice)], EscToCancelClock);

    /// <summary>
    /// opencode 1.x, which reports nothing (1.19.6): "△ Permission required" over "Allow once … enter confirm"; its question tool's
    /// "tea or coffee?" over "↑↓ select  enter submit  esc dismiss"; busy: "⬝⬝■■ esc interrupt".
    /// </summary>
    internal static readonly ScreenReading OpencodeScreen = new(
        [
            new(OpencodeDialog, OpencodeDialogFooter),
            // A question need not end in a question mark. The footer is there only while one is open.
            new(OpencodeQuestionFooter, OpencodeQuestionFooter, Says: "a question"),
            new(OpencodeQuestion, OpencodeQuestionFooter, Reach: 40),
        ],
        EscInterrupt)
    {
        // Its permission and its question. Not its pickers, its sign-in or its update notice: an Enter typed there would choose.
        KnowsEveryQuestion = false,
    };

    /// <summary>The <see cref="Verdict.Source"/> of a verdict the program stated itself over OSC 7501 (or an alias).</summary>
    internal const string OwnWordOsc = "osc";

    /// <summary>
    /// Whether <paramref name="verdict"/> is the agent's own statement — a lifecycle hook (<c>hook:…</c>) or its program
    /// status (OSC 7501) — rather than a reading of its screen. Such an idle is the agent at its prompt even when this
    /// daemon has no prompt rules for it (agy reports its state only this way): only a screen reading of a ruleless agent
    /// is "merely quiet".
    /// </summary>
    internal static bool IsOwnWord(Verdict verdict) =>
        verdict is { ReportedAt: not null, Source: { } source }
        && (source == OwnWordOsc || source.StartsWith("hook:", StringComparison.Ordinal));

    /// <summary>Is this executable name an agent CLI this daemon can follow?</summary>
    internal static bool IsAgentProgram(string? name) =>
        AgentCatalog.Find(name) is not null;

    /// <summary>
    /// Whether the prompt rules for this agent CLI can tell its idle from its needs-input, so that it may be typed into. The
    /// idle of an agent without rules, or with rules for some of its questions (<see cref="ScreenReading.KnowsEveryQuestion"/>),
    /// is only "quiet for a while": a question on its screen reads the same.
    /// </summary>
    internal static bool HasPromptRules(string? name) => AgentCatalog.Find(name)?.Screen is { KnowsEveryQuestion: true };

    /// <summary>The agents with prompt rules, for tests and diagnostics.</summary>
    internal static IEnumerable<string> KnownPrograms => AgentCatalog.All.Where(a => a.Screen is not null).Select(a => a.Program);

    /// <summary>The executable name a command line starts with, without directory or extension.</summary>
    internal static string? ProgramName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        string first;
        if (trimmed[0] is '"' or '\'' && trimmed.IndexOf(trimmed[0], 1) is var close and > 0)
            first = trimmed[1..close];
        else if (ExecutableEnd(trimmed) is var end and > 0)
            first = trimmed[..end]; // an unquoted path with spaces ends at its executable extension
        else
            first = trimmed.Split(' ', 2)[0];
        var name = Path.GetFileNameWithoutExtension(first.Replace('\\', '/'));
        return name.Length == 0 ? null : name;
    }

    private static readonly string[] ExecutableExtensions = [".exe", ".cmd", ".bat", ".com"];

    /// <summary>
    /// Where the first word ending in an executable extension ends, on the first line; -1 for none. A plain
    /// scan: it needs no pattern.
    /// </summary>
    private static int ExecutableEnd(string line)
    {
        var stop = line.IndexOf('\n') is var newline and >= 0 ? newline : line.Length;
        for (var dot = line.IndexOf('.', 0, stop); dot >= 0; dot = line.IndexOf('.', dot + 1, stop - dot - 1))
        {
            var end = dot + 4;
            if (end > stop) return -1;
            if (end < line.Length && !char.IsWhiteSpace(line[end])) continue;
            foreach (var ext in ExecutableExtensions)
                if (string.Compare(line, dot, ext, 0, ext.Length, StringComparison.OrdinalIgnoreCase) == 0) return end;
        }
        return -1;
    }

    /// <summary>
    /// Does the end of the screen show a prompt for this program? The text-only half of the decision,
    /// separable from the clock so it can be cached against the output that produced it.
    /// </summary>
    /// <param name="cursorLine">
    /// The row the cursor is on (<see cref="PtyScreen.TryCursorLine"/>), null when unknown or on the
    /// alternate screen. Only a program that is no agent CLI is judged by it: an agent CLI's own reading
    /// decides for that CLI, so its prose and tool output can never be read as a stdin prompt.
    /// </param>
    internal static Verdict MatchPrompt(string? command, string? screenTail, string? cursorLine = null)
    {
        if (ProgramName(command) is not { } program) return Verdict.UnknownVerdict;
        if (AgentCatalog.Find(program) is not { } agent) return MatchGenericPrompt(cursorLine);
        if (string.IsNullOrEmpty(screenTail)) return Verdict.UnknownVerdict;
        if (agent.Screen is not { } reading) return new Verdict(Idle);

        var lines = screenTail.Split('\n');
        // The live end is the last InspectedLines rows ABOVE the agent's bottom rule plus everything
        // below it (footer, background panel): a long panel must not push the footer out of view.
        var bottomRule = LastIndex(lines, l => RuleLine.IsMatch(l));
        var liveFrom = bottomRule >= 0
            ? Math.Max(0, Math.Min(bottomRule - InspectedLines + 1, lines.Length - InspectedLines))
            : Math.Max(0, lines.Length - InspectedLines);
        var live = lines[liveFrom..];
        var text = string.Join('\n', live);

        // The LAST question wins (an old, answered prompt scrolled up does not count), and a busy
        // marker drawn below it means the agent has moved on and is working.
        Match? lastQuestion = null;
        foreach (var rule in reading.Rules)
        {
            var questions = rule.Question.Matches(text);
            if (questions.Count == 0) continue;
            var candidate = questions[^1];
            if (lastQuestion is null || candidate.Index > lastQuestion.Index) lastQuestion = candidate;
        }

        var chromeFrom = LastIndex(live, l => RuleLine.IsMatch(l));
        var background = BackgroundOf(reading.Background, live, chromeFrom);

        var busyFrom = lastQuestion is null ? 0 : lastQuestion.Index + lastQuestion.Length;
        if (reading.Busy.IsMatch(text[busyFrom..]))
            return new Verdict(Working, Marked: true, Background: background, Busy: true);

        // The question must be matched on the same live region as its OWN rule's choices. Each rule
        // is asked on its own, the latest question with its choices below it winning: a loose rule
        // (any line ending in "?", answered by a dialog footer) must not stand in front of a
        // permission prompt whose question another rule matched.
        Match? asked = null;
        var askedOffset = 0;
        string? says = null;
        foreach (var rule in reading.Rules)
        {
            // A rule that reaches further reads a longer tail; its choices must still be on the live end.
            var region = rule.Reach <= live.Length ? text : string.Join('\n', lines.Length > rule.Reach ? lines[^rule.Reach..] : lines);
            var offset = region.Length - text.Length;
            if (offset > 0 && !rule.Choice.IsMatch(text) && !ChoiceOnAnyLine(rule.Choice, text)) continue;
            var questions = rule.Question.Matches(region);
            for (var i = questions.Count - 1; i >= 0; i--)
            {
                var q = questions[i];
                var after = region[q.Index..];
                if (!rule.Choice.IsMatch(after) && !ChoiceOnAnyLine(rule.Choice, after)) continue;
                if (asked is null || q.Index - offset > asked.Index - askedOffset)
                {
                    asked = q;
                    askedOffset = offset;
                    says = rule.Says;
                }
                break;
            }
        }
        if (asked is not null)
            return new Verdict(NeedsInput, says ?? QuestionText(asked), Marked: true, Background: background);

        return new Verdict(Idle, LastReply(reading.Reply, live, chromeFrom), Marked: true, Background: background);
    }

    /// <summary>
    /// The counts in the chrome below the last horizontal rule — the footer and the agent panel under the
    /// input box — so a reply that says "2 agents" is not read as one. Null when it shows none.
    /// </summary>
    private static BackgroundWork? BackgroundOf(BackgroundMarkers? markers, string[] live, int chromeFrom)
    {
        if (markers is null || chromeFrom < 0) return null;
        var rows = live[(chromeFrom + 1)..];
        // The counts are the footer's; a panel row's own "waiting on 2 shells" is that agent's, not more work.
        var chrome = string.Join('\n', rows.Where(r => !SubagentRow.IsMatch(r)));
        static int Count(Regex r, string text) =>
            r.Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
        var (listed, rowsCounted) = SubagentsOf(rows);
        // The older footer counts its background agents, and its panel also lists ones that are not (it
        // drew three rows under "← 2 agents"): the footer's word wins. The newer footer gives no agent
        // count, and then the panel's rows are it.
        var footerAgents = Count(markers.Agents, chrome);
        var agents = footerAgents > 0 ? footerAgents : rowsCounted;
        var shells = Count(markers.Shells, chrome);
        var monitors = Count(markers.Monitors, chrome);
        // "9 background tasks" is everything; what the agents, shells and monitors do not account for is other.
        var other = Math.Max(0, Count(markers.Tasks, chrome) - agents - shells - monitors);
        var work = new BackgroundWork(agents, shells, monitors, other) { Subagents = listed };
        return work.Any ? work : null;
    }

    /// <summary>What was asked: the rule's captured question when it has one, the matched text otherwise.</summary>
    private static string QuestionText(Match m) =>
        (m.Groups.Count > 1 && m.Groups[1].Success ? m.Groups[1].Value : m.Value).Trim();

    /// <summary>
    /// What the agent's last message above its input box ended with: its closing question when the
    /// message ends on one ("Want me to commit it?" — the user's move, though no dialog is up), else
    /// its first line. Null when there is no message.
    /// </summary>
    private static string? LastReply(Regex? marker, string[] live, int chromeFrom)
    {
        if (marker is null) return null;
        // Above the input box: its top rule is the last rule before the chrome's.
        var end = chromeFrom >= 0 ? LastIndex(live[..chromeFrom], l => RuleLine.IsMatch(l)) : -1;
        if (end < 0) end = live.Length;
        for (var i = end - 1; i >= 0; i--)
        {
            if (marker.Match(live[i]) is not { Success: true } m) continue;
            var closing = ClosingQuestion(live, i + 1, end);
            return OscSignals.Clean(closing ?? m.Groups[1].Value, OscSignals.MaxTextChars) is { Length: > 0 } said ? said : null;
        }
        return null;
    }

    /// <summary>
    /// The message's last line of text (rows <paramref name="from"/>..<paramref name="end"/>, after its
    /// bullet) when it is a question. The turn's own footer ("✻ Worked for 2m") is not the message.
    /// </summary>
    private static string? ClosingQuestion(string[] live, int from, int end)
    {
        for (var j = end - 1; j >= from; j--)
        {
            var line = live[j].Trim();
            if (line.Length == 0 || TurnFooter.IsMatch(line)) continue;
            return line.EndsWith('?') ? line : null;
        }
        return null;
    }

    /// <summary>Claude Code's line under a finished turn: "✻ Cooked for 2m 51s", "※ recap: …".</summary>
    [GeneratedRegex(@"^[✻✽✶✳✢·※]\s", Exact)]
    private static partial Regex TurnFooter { get; }

    /// <summary>The most rows an input box may span before two rules are taken for something else.</summary>
    internal const int MaxInputBoxRows = 24;

    /// <summary>
    /// Words that stand near a field for a secret, in names such as <c>ANTHROPIC_API_KEY</c> too. Not in a path
    /// (<c>~/code/app</c>), and not "Claude Code" or a count of tokens ("1.2k tokens"), which an agent's own status line shows.
    /// English only. A match only ever takes letters off the window.
    /// </summary>
    [GeneratedRegex(
        @"pass[ _-]?(?:word|phrase|code|key|wd)|token|secret|credential|(?:api|access)[ _-]?key|(?:^|[^a-z0-9])(?:pin|t?otp|pwd|2fa|mfa|key|code)s?(?:$|[^a-z0-9])",
        Exact | RegexOptions.IgnoreCase)]
    private static partial Regex SecretWord { get; }

    [GeneratedRegex(
        @"\b(?-i:Claude Code)\b|\d[km]? tokens(?:$|[^\w:])|(?:^|[\s(\[:])(?:(?:~|\.{1,2}|[a-z]:)[/\\]|[/\\][^\s/\\]+[/\\])\S*",
        Exact | RegexOptions.IgnoreCase)]
    private static partial Regex NoSecretWord { get; }

    internal static bool MentionsSecret(string? text) =>
        !string.IsNullOrEmpty(text) && SecretWord.IsMatch(text) && SecretWord.IsMatch(NoSecretWord.Replace(text, " "));

    /// <summary>
    /// The agents whose message box is known well enough to show typed letters in the window before the agent does, with the
    /// sign in front of it. Any other agent's box gets a count only.
    /// </summary>
    internal static bool IsMessageSign(string? agent, string sign) => sign == "❯" && string.Equals(agent, "claude", StringComparison.OrdinalIgnoreCase);

    /// <summary>A prompt glyph at the start of an input box's first row.</summary>
    [GeneratedRegex(@"^[❯>›▌]\s?", Exact)]
    private static partial Regex InputBoxPrompt { get; }

    /// <summary>
    /// The text in an agent CLI's input box: the rows between the last two horizontal rules (the box's top
    /// and bottom edges — Claude Code draws <c>────</c> / <c>❯ text</c> / <c>────</c> with its footer below),
    /// side borders and the prompt glyph removed, rows joined by newlines. Empty for an empty box; null when
    /// the screen shows no box (fewer than two rules, or more than <see cref="MaxInputBoxRows"/> rows between
    /// them). What a typed message's Enter is confirmed by: a box that still holds the message was not
    /// submitted.
    /// </summary>
    internal static string? InputBoxText(string? screenTail)
    {
        if (string.IsNullOrEmpty(screenTail)) return null;
        return InputBoxOf(screenTail.Split('\n'));
    }

    private static string? InputBoxOf(string[] lines)
    {
        var bottom = LastIndex(lines, l => RuleLine.IsMatch(l));
        if (bottom <= 0) return null;
        var top = LastIndex(lines[..bottom], l => RuleLine.IsMatch(l));
        if (top < 0 || bottom - top - 1 > MaxInputBoxRows) return null;
        var rows = new List<string>(bottom - top - 1);
        for (var i = top + 1; i < bottom; i++)
        {
            var row = lines[i].Trim().Trim('│', '|').Trim();
            if (rows.Count == 0) row = InputBoxPrompt.Replace(row, "", 1);
            rows.Add(row);
        }
        return string.Join('\n', rows).Trim();
    }

    /// <summary>The first row of an input box that takes a prompt: the glyph, and not the <c>!</c> that runs the line as a command.</summary>
    /// <remarks>Claude Code puts a no-break space after its glyph.</remarks>
    [GeneratedRegex(@"^[ \t]*[❯>](?:[ \t\u00a0]|$)", Exact)]
    private static partial Regex ReadyBoxRow { get; }

    /// <summary>A row under the input box that says something else has the keys: a choice stood on, or the top edge of a dialog.</summary>
    [GeneratedRegex(@"^[ \t]*(?:❯|▔{8})", Exact)]
    private static partial Regex DialogRow { get; }

    /// <summary>
    /// Whether the screen shows an input box that takes a line: its two rules, the prompt glyph on the first row between them,
    /// and no dialog below. Stricter than <see cref="InputBoxText"/>, which reads what stands between two rules whatever it
    /// is: some dialogs draw rules too, and between those an Enter chooses.
    /// </summary>
    internal static bool ShowsInputBox(string? screenTail)
    {
        if (string.IsNullOrEmpty(screenTail)) return false;
        var lines = screenTail.Split('\n');
        var bottom = LastIndex(lines, l => RuleLine.IsMatch(l));
        if (bottom <= 0) return false;
        var top = LastIndex(lines[..bottom], l => RuleLine.IsMatch(l));
        return top >= 0 && bottom - top > 1 // of any height: a long line is in it
            && ReadyBoxRow.IsMatch(lines[top + 1]) && !lines[(bottom + 1)..].Any(l => DialogRow.IsMatch(l));
    }

    private static int LastIndex(string[] lines, Func<string, bool> predicate)
    {
        for (var i = lines.Length - 1; i >= 0; i--)
            if (predicate(lines[i])) return i;
        return -1;
    }

    /// <summary>
    /// The prompt a line-oriented program leaves on the cursor's row, or unknown. Never working and
    /// never idle: for a program with no entry in the catalog, a prompt is the only thing the screen proves.
    /// </summary>
    private static Verdict MatchGenericPrompt(string? cursorLine)
    {
        if (string.IsNullOrWhiteSpace(cursorLine)) return Verdict.UnknownVerdict;
        // A prompt is short and sits at the end of the row; a long row is output that happens to end in
        // the same words, and it is not worth a regex over a 4K-column line to find out.
        var line = cursorLine.TrimEnd();
        if (line.Length > 400) return Verdict.UnknownVerdict;
        return GenericPrompt.IsMatch(line)
            ? new Verdict(NeedsInput, line.Trim(), Generic: true)
            : Verdict.UnknownVerdict;
    }

    private static bool ChoiceOnAnyLine(Regex choice, string text) =>
        text.Split('\n').Any(l => choice.IsMatch(l));

    /// <summary>
    /// Combines the prompt match with how long the program has been quiet. <paramref name="sinceOutput"/>
    /// is null when it has never written anything.
    /// </summary>
    /// <param name="previous">
    /// The verdict this process was last given. A prompt that is still on screen with the same question
    /// stays <see cref="NeedsInput"/> through its own repaints (a blinking choice marker, a dialog with a
    /// clock): without this, every repaint read as fresh output, flipped it to working and back, and each
    /// flip raised the user's attention again — the tab, the taskbar and the chime once per frame.
    /// </param>
    internal static Verdict Decide(Verdict match, TimeSpan? sinceOutput, Verdict? previous = null)
    {
        if (match.State == Unknown) return match;
        if (sinceOutput is not { } quiet) return Verdict.UnknownVerdict;
        // The agent's own busy marker: working until it is gone, however quiet.
        if (match.State == Working) return match;
        // No marker on a program that draws one: the turn is over. Settled once quiet briefly (the
        // reply's last rows land as the marker goes), and an idle prompt's own repaints keep it idle.
        // Reading every repaint as "output, so working" for QuietBeforeIdle flipped an idle Claude to
        // working and back all day, and each flip retracted the "finished" row it had earned.
        if (match is { State: Idle, Marked: true })
            return previous is { State: Idle } || quiet >= QuietBeforePrompt ? match : match with { State = Working, Evidence = null };
        if (match.State == NeedsInput && previous is { State: NeedsInput } held && held.Evidence == match.Evidence)
            return match;

        if (quiet < QuietBeforePrompt) return match.Generic ? Verdict.UnknownVerdict : match with { State = Working, Evidence = null };
        if (match.State == NeedsInput) return match;
        // Idle keeps what the match found (the agent's last words) for the "finished" notice. A working agent with no busy
        // marker to settle it needs a real pause before it is idle (QuietBeforeIdleUnmarked): hysteresis, so it does not flap.
        var settle = match is { State: Idle, Marked: false } && previous is { State: Working } ? QuietBeforeIdleUnmarked : QuietBeforeIdle;
        return quiet >= settle ? match : match with { State = Working, Evidence = null };
    }
}
