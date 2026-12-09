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
/// used to run a second reading over raw PTY bytes (the <c>builtin:stdin-prompt</c> watch rule, any
/// line containing "y/n") and raise attention from it; that is gone, and nothing should bring it back.
/// </para>
/// <para>
/// The rules are a table keyed by executable name, not logic: adding an agent CLI is one row. They
/// were written from each CLI's published prompt wording and are pinned by synthetic screens in
/// <c>ActivityClassifierTests</c>; a real capture should replace a synthetic one when a CLI changes.
/// </para>
/// </summary>
internal static class ActivityClassifier
{
    public const string NeedsInput = "needs-input";
    public const string Working = "working";
    public const string Idle = "idle";
    public const string Unknown = "unknown";

    /// <summary>Output must have been quiet this long before a prompt is believed.</summary>
    internal static readonly TimeSpan QuietBeforePrompt = TimeSpan.FromMilliseconds(1200);

    /// <summary>Quiet this long after output is "idle" for a program we have rules for.</summary>
    internal static readonly TimeSpan QuietBeforeIdle = TimeSpan.FromSeconds(4);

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
    /// The match came from <see cref="GenericPrompt"/> — a program this table knows nothing about. Such a
    /// program is never called working (its output proves nothing about what it is doing), so recent
    /// output turns a generic match into unknown, not working.
    /// </param>
    /// <param name="Marked">
    /// The program draws a busy marker (<see cref="BusyMarkers"/>), so an idle verdict is the screen's own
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
    /// <param name="Leftover">
    /// Work still running that nothing is waiting on: shells and monitors that subagents left behind when they
    /// finished (<see cref="BackgroundWork.Left"/>). It never holds a turn working — the verdict stays what it was
    /// decided (idle: the turn is done) — and is carried only so a "finished" row can say what is still running.
    /// </param>
    /// <param name="BackgroundSince">When the turn went into the background phase: how long it has waited on its work.</param>
    /// <param name="Stale">
    /// The background work has gone quiet: the agent has waited on it for <see cref="StaleBackgroundAfter"/> without a
    /// wake, and none of it has written output in that time (<see cref="IsStaleBackground"/>). Still the background
    /// phase — a long build is not finished for being quiet — but marked so a lingering watcher is obvious.
    /// </param>
    internal sealed record Verdict(string State, string? Evidence = null, bool Generic = false,
        bool Marked = false, BackgroundWork? Background = null, bool Busy = false, bool InBackground = false,
        string? Source = null, DateTime? ReportedAt = null, BackgroundWork? Leftover = null,
        DateTime? BackgroundSince = null, bool Stale = false)
    {
        public static readonly Verdict UnknownVerdict = new(Unknown);
    }

    /// <summary>
    /// Work an agent CLI started that outlives its turn: background agents, shells, monitors, and
    /// <paramref name="Other"/> tasks (a workflow, a teammate, an MCP task, or what a footer counts only as
    /// "N background tasks"). Each of them wakes the agent with a new turn when it ends — Claude Code says
    /// so of its Stop hook's <c>background_tasks</c>, which exist to tell "done" from "paused waiting for
    /// background work to wake it" — so any of them keeps the agent working (<see cref="HoldForBackground"/>).
    ///
    /// <para>
    /// Except what <see cref="Left"/> holds: shells and monitors that a subagent started and left running when it
    /// finished. A subagent that has delivered its report is finished work, whatever it left behind — Claude Code
    /// itself says so: its notification is <c>status: completed</c> with the report, "This agent stopped with
    /// background work of its own still running", it drops the agent from the next Stop's <c>background_tasks</c>
    /// (only the shells stay, owner unnamed), and it does not count "a session that only waits for a background
    /// shell command" as busy. Counting those shells as the main agent's work listed a session whose five
    /// subagents had all reported, and whose PRs had merged, as "working in background · waiting on 13 shells".
    /// </para>
    /// </summary>
    internal sealed record BackgroundWork(int Agents, int Shells, int Monitors, int Other = 0)
    {
        /// <summary>The agents it lists, top first; it may list fewer than <see cref="Agents"/>.</summary>
        public IReadOnlyList<Subagent> Subagents { get; init; } = [];

        /// <summary>
        /// Shells and monitors (and the panel rows of the subagents that own them) left running by subagents that
        /// have finished: running, but nothing waits on them. Never counted in <see cref="Any"/>.
        /// </summary>
        public BackgroundWork? Left { get; init; }

        /// <summary>
        /// The output files of the live shells, where the agent's transcript names them: how
        /// <see cref="IsStaleBackground"/> tells a quiet build from a silent watcher. Daemon-side only, never on the wire.
        /// </summary>
        public IReadOnlyList<string> OutputFiles { get; init; } = [];

        public bool Any => Agents > 0 || Shells > 0 || Monitors > 0 || Other > 0 || Subagents.Count > 0;

        public bool Equals(BackgroundWork? other) =>
            other is not null && Agents == other.Agents && Shells == other.Shells && Monitors == other.Monitors
            && Other == other.Other && Subagents.SequenceEqual(other.Subagents) && Equals(Left, other.Left)
            && OutputFiles.SequenceEqual(other.OutputFiles);

        public override int GetHashCode() => HashCode.Combine(Agents, Shells, Monitors, Other, Subagents.Count, Left?.GetHashCode() ?? 0);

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
    /// <param name="Id">The task's id (a subagent's agent id, a shell's task id).</param>
    /// <param name="LaunchedBy">
    /// Who started a shell or monitor, as the hook relay found it in the agent's transcripts: <c>main</c>, or the id
    /// of the subagent whose transcript launched it. Null when it could not tell (it is then the main agent's).
    /// </param>
    /// <param name="OutputFile">Where a shell writes its output, as its launch named it; null when unknown.</param>
    internal sealed record ReportedTask(string? Type, string? Status, string? Description, string? AgentType,
        string? Id = null, string? LaunchedBy = null, string? OutputFile = null);

    /// <summary>The <see cref="ReportedTask.LaunchedBy"/> of a task the main agent started.</summary>
    internal const string LaunchedByMain = "main";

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
    ///
    /// <para>
    /// A shell or monitor whose <see cref="ReportedTask.LaunchedBy"/> names a subagent that is not running in the same
    /// report is <see cref="BackgroundWork.Left"/>: that subagent has finished (Claude Code drops a reported agent from
    /// the list), and what it left running holds nothing. One launched by the main agent, or by nobody the relay could
    /// name, is the main agent's own work and holds the turn as before — a build it is waiting on is not "finished".
    /// </para>
    /// </summary>
    /// <param name="stoppingAgent">
    /// The subagent whose own SubagentStop this report is (Claude Code lists the stopping agent itself as running in
    /// it): its turn is over, so it is not running work, and what it launched is left.
    /// </param>
    internal static BackgroundWork? FromReportedTasks(IEnumerable<ReportedTask> tasks, string? stoppingAgent = null)
    {
        var all = tasks.ToList();
        bool Ended(ReportedTask t) => t.Status is { Length: > 0 } status && EndedStatuses.Contains(status.Trim());
        static bool IsAgent(ReportedTask t) => (t.Type ?? "").Trim().ToLowerInvariant() is "subagent" or "agent" or "local_agent";
        bool Stopping(ReportedTask t) => !string.IsNullOrEmpty(stoppingAgent) && t.Id == stoppingAgent;
        var runningAgents = all.Where(t => IsAgent(t) && !Ended(t) && !Stopping(t) && !string.IsNullOrEmpty(t.Id))
            .Select(t => t.Id!).ToHashSet(StringComparer.Ordinal);
        bool LeftBehind(ReportedTask t) =>
            t.LaunchedBy is { Length: > 0 } by && by != LaunchedByMain && !runningAgents.Contains(by);

        int agents = 0, shells = 0, monitors = 0, other = 0, leftShells = 0, leftMonitors = 0;
        var listed = new List<Subagent>();
        var outputs = new List<string>();
        foreach (var t in all)
        {
            if (Ended(t)) continue;
            switch ((t.Type ?? "").Trim().ToLowerInvariant())
            {
                case "subagent" or "agent" or "local_agent":
                    if (Stopping(t)) break;
                    agents++;
                    if (listed.Count < MaxSubagents)
                        listed.Add(new Subagent(
                            OscSignals.Clean(t.AgentType, 64) is { Length: > 0 } kind ? kind : "subagent",
                            OscSignals.Clean(t.Description, OscSignals.MaxTextChars) is { Length: > 0 } d ? d : null,
                            null));
                    break;
                case "shell" or "bash" or "local_bash":
                    if (LeftBehind(t)) { leftShells++; break; }
                    shells++;
                    if (t.OutputFile is { Length: > 0 } file && outputs.Count < MaxOutputFiles) outputs.Add(file);
                    break;
                case "monitor":
                    if (LeftBehind(t)) { leftMonitors++; break; }
                    monitors++;
                    break;
                default:
                    other++;
                    break;
            }
        }
        var left = new BackgroundWork(0, leftShells, leftMonitors);
        var work = new BackgroundWork(agents, shells, monitors, other)
        {
            Subagents = listed,
            Left = left.Any ? left : null,
            OutputFiles = outputs,
        };
        return work.Any || work.Left is not null ? work : null;
    }

    /// <summary>The most shell output files one report keeps for <see cref="IsStaleBackground"/>.</summary>
    internal const int MaxOutputFiles = 32;

    /// <summary>
    /// How long a turn may wait on its background work, with no wake and no output from that work, before the work is
    /// called stale. A CI watcher or a dev server left behind sits silent for hours; a build writes as it goes.
    /// </summary>
    internal static readonly TimeSpan StaleBackgroundAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// THE rule for stale background work: the agent has waited on it for <see cref="StaleBackgroundAfter"/> since the
    /// turn last ended (each piece of work that ends or reports wakes the agent, so no wake means none did), and none of
    /// its shells has written output in that time — when their output files are known; when none is, the wait alone.
    /// </summary>
    internal static bool IsStaleBackground(DateTime since, DateTime? lastWorkOutput, DateTime utcNow) =>
        utcNow - since >= StaleBackgroundAfter
        && (lastWorkOutput is not { } wrote || utcNow - wrote >= StaleBackgroundAfter);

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
    /// <remarks>
    /// Only live work holds. What finished subagents left running (<see cref="BackgroundWork.Left"/>) rides along
    /// as <see cref="Verdict.Leftover"/> and never turns an idle verdict working: the turn is done.
    /// </remarks>
    internal static Verdict HoldForBackground(Verdict decided, BackgroundWork? reported, BackgroundWork? ending = null)
    {
        var all = reported ?? decided.Background;
        var left = all?.Left is { Any: true } l ? l : null;
        var work = all is { Any: true } ? all : null;
        if (decided.State != Idle)
            return work == decided.Background && left == decided.Leftover ? decided : decided with { Background = work, Leftover = left };
        if (work is not null)
            return decided with { State = Working, Evidence = $"waiting on {work.Phrase()}", Background = work, InBackground = true, Leftover = left };
        if (ending is { Any: true })
            return decided with { State = Working, Evidence = "background work finished", InBackground = true, Background = null, Leftover = left };
        return decided.Background is null && left == decided.Leftover ? decided : decided with { Background = null, Leftover = left };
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
    private static readonly Regex SubagentRow = R(@"^\s*[◯○◌]\s+(\S+)(?:\s\(\+(\d+)\))?(?:\s{2,}(\S.*?))?\s*$");

    /// <summary>The gap before a panel row's right-aligned columns.</summary>
    private static readonly Regex WideGap = R(@"\s{3,}");

    private static readonly Regex WaitingOnPart = R(@"^waiting on (.+)$", RegexOptions.IgnoreCase);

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
    private sealed record Rule(Regex Question, Regex Choice, int Reach = InspectedLines);

    private static Regex R(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant | extra, TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// What an agent CLI draws while a turn is in progress, keyed like <see cref="Rules"/>. On the live
    /// end of the screen, below any question, it settles the matter: the agent is working, however long
    /// it has been since it last wrote. Quiet is not proof of a finished turn — Claude Code stops
    /// repainting its spinner for seconds at a time mid-turn (measured: 5.4s of silence under
    /// "✢ Puttering… (8m 35s)"), and the quiet-only reading called that idle, and a stale question on
    /// screen a prompt.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Regex> BusyMarkers =
        new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase)
        {
            // Claude Code: "esc to interrupt" in the footer ("⏵⏵ bypass permissions on · esc to interrupt")
            // or, in older builds, the spinner line ("✻ Cooking… (12s · esc to interrupt)").
            ["claude"] = R(@"\besc to interrupt\b", RegexOptions.IgnoreCase),
            // Codex CLI: "• Working (12s • Esc to interrupt)".
            ["codex"] = R(@"\besc to interrupt\b", RegexOptions.IgnoreCase),
            // Gemini CLI: "⠏ Thinking… (esc to cancel, 12s)".
            ["gemini"] = R(@"\(esc to cancel, \d+s\)", RegexOptions.IgnoreCase),
        };

    /// <summary>
    /// What an agent CLI draws in its chrome while work it started is still running in the background,
    /// keyed like <see cref="BusyMarkers"/>. This is the FALLBACK reading: an agent whose own hook reports its
    /// background work (<see cref="HoldForBackground"/>'s <c>reported</c>) is believed over its footer.
    ///
    /// <para>
    /// Matched only below the last horizontal rule — the footer and the agent panel under the input box —
    /// so a reply that says "2 agents" is not read as one. Claude Code's footer has said "· 7 shells,
    /// 2 monitors · ← 2 agents ·" and, since, "· 9 background tasks · /tasks to see subagents ·"; the
    /// second wording matched nothing here, so every turn that left work running read as finished.
    /// </para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Regex> BackgroundMarkers =
        new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = R(@"\b(\d+) (?:background )?agents?\b", RegexOptions.IgnoreCase),
        };

    /// <summary>
    /// The footer's shell, monitor and total task counts ("7 shells, 2 monitors", "9 background tasks"),
    /// keyed like <see cref="BackgroundMarkers"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, (Regex Shells, Regex Monitors, Regex Tasks)> BackgroundTasks =
        new Dictionary<string, (Regex, Regex, Regex)>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = (R(@"\b(\d+) (?:background )?shells?\b", RegexOptions.IgnoreCase),
                          R(@"\b(\d+) (?:background )?monitors?\b", RegexOptions.IgnoreCase),
                          R(@"\b(\d+) background tasks?\b", RegexOptions.IgnoreCase)),
        };

    /// <summary>
    /// The first line of what an agent CLI last said, for a finished turn — "what did it conclude" is
    /// the one thing a "finished" notice can say that the program's name cannot. Claude Code marks each
    /// message (and tool call) with a bullet at the start of the row.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, Regex> ReplyMarkers =
        new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = R(@"^\s*[●⏺]\s+(\S.*)$"),
        };

    /// <summary>A row that is only a horizontal rule: the edges of an agent CLI's input box.</summary>
    private static readonly Regex RuleLine = R(@"^\s*[─━]{8,}\s*$");

    /// <summary>
    /// A line-oriented program waiting for the user to type: the prompt is the END of the cursor's row,
    /// where the program left the cursor to read the answer. Only the cursor's row is ever tested, so the
    /// same words anywhere else — prose, a log line, a TUI's footer, a menu entry — are not a prompt, and
    /// an answer typed after the prompt ("[Y/n] y") ends the match before Enter is pressed.
    /// </summary>
    private static readonly Regex GenericPrompt = R(
        // apt, dnf, pip, npm init, rm -i, ssh's host-key question, a PowerShell Read-Host "…[Y/n]: "
        @"(?:\[(?:Y/n|y/N|y/n|Y/N|yes/no)\]|\((?:Y/n|y/N|y/n|Y/N|yes/no)(?:/\[fingerprint\])?\)|\byes/no\b|\by/n\b)\s*[:?]?$" +
        // sudo, su, ssh, ssh-keygen, gpg, a database client
        @"|\b(?:password|passphrase)(?: for [^:]{1,120})?\s*:$" +
        // pause, read -n1, an installer ("Press any key to continue . . .")
        @"|\bPress any key(?: to continue)?(?:\s*\.){0,3}$",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// A program asking for a secret on the cursor's row: a password, passphrase, PIN, one-time or verification
    /// code, token or key, where the program left the cursor to read it. Broader than the password half of
    /// <see cref="GenericPrompt"/> on purpose: this one only ever REFUSES (a paired phone never types into a
    /// terminal showing it, DESIGN.md "Approvals"), so a false match costs a refusal and a missed one could put
    /// a secret on a phone's screen and keyboard.
    /// </summary>
    private static readonly Regex SecretPromptLine = R(
        @"\b(?:password|passphrase|passcode|pin|otp|one[- ]time (?:code|password)|verification code|2fa code|" +
        @"authenticat(?:ion|or) code|security code|token|secret|api key|private key)\b[^\n]{0,160}?:\s*$",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Whether the cursor's row (<see cref="PtyScreen.TryCursorLine"/>) is a prompt for a secret. Null or a long
    /// row is not (a prompt is short; a long row is output that happens to end in the same words).
    /// </summary>
    internal static bool IsSecretPrompt(string? cursorLine)
    {
        if (string.IsNullOrWhiteSpace(cursorLine)) return false;
        var line = cursorLine.TrimEnd();
        if (line.Length > 400) return false;
        try { return SecretPromptLine.IsMatch(line); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    private static readonly IReadOnlyDictionary<string, Rule[]> Rules =
        new Dictionary<string, Rule[]>(StringComparer.OrdinalIgnoreCase)
        {
            // Claude Code: "Do you want to proceed?" / "Do you want to make this edit to x?" over a
            // numbered list whose first choice is "Yes".
            ["claude"] =
            [
                new(R(@"\bDo you want to\b[^\n]*\?"), R(@"^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
                // Plan mode's hand-back: "Would you like to proceed?" over "1. Yes, and auto-accept edits".
                new(R(@"\bWould you like to\b[^\n]*\?"), R(@"^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
                // A question Claude asks the user (AskUserQuestion): the question on a line of its own,
                // its options, and the dialog's own footer, "Enter to select · ↑/↓ to navigate · Esc to
                // cancel". The footer is Claude's chrome, never prose, and it is drawn only while the
                // dialog is up — which is what lets the question be any line ending in "?".
                new(R(@"(?m)^[ \t│|]*(?:☐|☒|✔|□|■)?[ \t]*([^\n?]{2,240}\?)[ \t│|]*$"),
                    R(@"\bEnter to (?:select|confirm)\b|\bto navigate\b[^\n]*\bEsc to cancel\b", RegexOptions.IgnoreCase),
                    Reach: 40),
            ],

            // Codex CLI: "Would you like to run the following command?" with "Yes, proceed (y)".
            ["codex"] =
            [
                new(R(@"\bWould you like to\b[^\n]*\?"), R(@"\bYes, proceed\b|\(y\)\s*$|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
            ],

            // Gemini CLI: "Allow execution of: 'x'?" / "Apply this change?" with Allow once/always.
            ["gemini"] =
            [
                new(R(@"\b(?:Allow execution|Apply this change|Do you want to)\b[^\n]*\?"),
                    R(@"\bAllow (?:once|always|for this session)\b|^\s*[│|]?\s*(?:[❯>›●]\s*)?1\.\s+Yes\b")),
            ],
        };

    /// <summary>
    /// Agent CLIs recognised in a pane even without prompt rules: they report working and idle from how
    /// recently they wrote, and never needs-input (a program with no rule cannot claim that). The ones with
    /// rules above are agents too.
    /// </summary>
    private static readonly HashSet<string> RulelessAgents = new(StringComparer.OrdinalIgnoreCase)
        // agy: Google Antigravity's CLI. It reports its own state over OSC 7501, which outranks any screen reading.
        { "opencode", "copilot", "kimi", "goose", "aider", "amp", "crush", "cursor-agent", "qwen", "agy" };

    /// <summary>Is this executable name an agent CLI this daemon can follow?</summary>
    internal static bool IsAgentProgram(string? name) =>
        !string.IsNullOrEmpty(name) && (Rules.ContainsKey(name) || RulelessAgents.Contains(name));

    /// <summary>
    /// Whether this agent CLI has prompt rules here, so its screen can tell idle from needs-input. A
    /// ruleless agent's idle is only "quiet for a while": a question on its screen reads the same.
    /// </summary>
    internal static bool HasPromptRules(string? name) => !string.IsNullOrEmpty(name) && Rules.ContainsKey(name);

    /// <summary>The names the table has rules for, for tests and diagnostics.</summary>
    internal static IEnumerable<string> KnownPrograms => Rules.Keys;

    /// <summary>The executable name a command line starts with, without directory or extension.</summary>
    internal static string? ProgramName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        string first;
        if (trimmed[0] is '"' or '\'' && trimmed.IndexOf(trimmed[0], 1) is var close and > 0)
            first = trimmed[1..close];
        else if (Regex.Match(trimmed, @"^.*?\.(?:exe|cmd|bat|com)(?=\s|$)", RegexOptions.IgnoreCase,
                     TimeSpan.FromMilliseconds(250)) is { Success: true } ext)
            first = ext.Value; // an unquoted path with spaces ends at its executable extension
        else
            first = trimmed.Split(' ', 2)[0];
        var name = Path.GetFileNameWithoutExtension(first.Replace('\\', '/'));
        return name.Length == 0 ? null : name;
    }

    /// <summary>
    /// Does the end of the screen show a prompt for this program? The text-only half of the decision,
    /// separable from the clock so it can be cached against the output that produced it.
    /// </summary>
    /// <param name="cursorLine">
    /// The row the cursor is on (<see cref="PtyScreen.TryCursorLine"/>), null when unknown or on the
    /// alternate screen. Only a program this table has no row for is judged by it: an agent CLI's own row
    /// decides for that CLI, so its prose and tool output can never be read as a stdin prompt.
    /// </param>
    internal static Verdict MatchPrompt(string? command, string? screenTail, string? cursorLine = null)
    {
        if (ProgramName(command) is not { } program) return Verdict.UnknownVerdict;
        if (!Rules.TryGetValue(program, out var rules))
        {
            if (RulelessAgents.Contains(program))
                return string.IsNullOrEmpty(screenTail) ? Verdict.UnknownVerdict : new Verdict(Idle);
            return MatchGenericPrompt(cursorLine);
        }
        if (string.IsNullOrEmpty(screenTail)) return Verdict.UnknownVerdict;

        var lines = screenTail.Split('\n');
        // The live end is the last InspectedLines rows ABOVE the agent's bottom rule plus everything
        // below it (footer, background panel): a long panel must not push the footer out of view.
        var bottomRule = LastIndex(lines, l => RuleLine.IsMatch(l));
        var liveFrom = bottomRule >= 0
            ? Math.Max(0, Math.Min(bottomRule - InspectedLines + 1, lines.Length - InspectedLines))
            : Math.Max(0, lines.Length - InspectedLines);
        var live = lines[liveFrom..];
        var text = string.Join('\n', live);

        try
        {
            // The LAST question wins (an old, answered prompt scrolled up does not count), and a busy
            // marker drawn below it means the agent has moved on and is working.
            Match? lastQuestion = null;
            foreach (var rule in rules)
            {
                var questions = rule.Question.Matches(text);
                if (questions.Count == 0) continue;
                var candidate = questions[^1];
                if (lastQuestion is null || candidate.Index > lastQuestion.Index) lastQuestion = candidate;
            }

            var chromeFrom = LastIndex(live, l => RuleLine.IsMatch(l));
            var background = BackgroundOf(program, live, chromeFrom);
            var marked = BusyMarkers.TryGetValue(program, out var busy);

            var busyFrom = lastQuestion is null ? 0 : lastQuestion.Index + lastQuestion.Length;
            if (marked && busy!.IsMatch(text[busyFrom..]))
                return new Verdict(Working, Marked: true, Background: background, Busy: true);

            // The question must be matched on the same live region as its OWN rule's choices. Each rule
            // is asked on its own, the latest question with its choices below it winning: a loose rule
            // (any line ending in "?", answered by a dialog footer) must not stand in front of a
            // permission prompt whose question another rule matched.
            Match? asked = null;
            var askedOffset = 0;
            foreach (var rule in rules)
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
                    }
                    break;
                }
            }
            if (asked is not null)
                return new Verdict(NeedsInput, QuestionText(asked), Marked: marked, Background: background);

            return new Verdict(Idle, LastReply(program, live, chromeFrom), Marked: marked, Background: background);
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological screen must cost a bounded 250ms and fall back to "unknown".
            return Verdict.UnknownVerdict;
        }
    }

    /// <summary>
    /// The counts in the chrome below the last horizontal rule — the footer and the agent panel under the
    /// input box — so a reply that says "2 agents" is not read as one. Null when it shows none.
    /// </summary>
    private static BackgroundWork? BackgroundOf(string program, string[] live, int chromeFrom)
    {
        if (chromeFrom < 0) return null;
        var rows = live[(chromeFrom + 1)..];
        // The counts are the footer's; a panel row's own "waiting on 2 shells" is that agent's, not more work.
        var chrome = string.Join('\n', rows.Where(r => !SubagentRow.IsMatch(r)));
        static int Count(Regex? r, string text) =>
            r?.Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
        BackgroundMarkers.TryGetValue(program, out var agentsMarker);
        var tasks = BackgroundTasks.TryGetValue(program, out var t) ? t : default;
        (List<Subagent> listed, int rowsCounted) = agentsMarker is null ? (new List<Subagent>(), 0) : SubagentsOf(rows);
        // The older footer counts its background agents, and its panel also lists ones that are not (it
        // drew three rows under "← 2 agents"): the footer's word wins. The newer footer gives no agent
        // count, and then the panel's rows are it.
        //
        // A row that says "waiting on 2 shells" is a subagent that has finished its own work and only waits on shells
        // it left running — Claude Code's own words for it are "is waiting on its own background work", and its report
        // has already been delivered. It is finished work (BackgroundWork.Left), not an agent still running, and the
        // footer's shells are its shells first: only what the parked rows do not account for is the main agent's.
        var parked = listed.Where(a => a.WaitingOn is not null).ToList();
        var running = listed.Where(a => a.WaitingOn is null).ToList();
        var (parkedShells, parkedMonitors) = (0, 0);
        foreach (var a in parked)
        {
            var (s, m) = WaitCounts(a.WaitingOn!);
            parkedShells += s;
            parkedMonitors += m;
        }
        var parkedRows = parked.Count;
        var footerAgents = Count(agentsMarker, chrome);
        // The older footer's "← 2 agents" counts parked rows too (its capture drew one running and one parked row
        // under "← 2 agents"), so they come off it — but never below the running rows the panel shows.
        var agents = footerAgents > 0
            ? Math.Max(running.Count, footerAgents - parkedRows)
            : Math.Max(0, rowsCounted - parkedRows);
        var footerShells = Count(tasks.Shells, chrome);
        var footerMonitors = Count(tasks.Monitors, chrome);
        var shells = Math.Max(0, footerShells - parkedShells);
        var monitors = Math.Max(0, footerMonitors - parkedMonitors);
        // "9 background tasks" is everything; what the agents, shells and monitors — and the parked rows' own shells
        // and monitors — do not account for is other. A parked agent itself is not subtracted: if the total counts it,
        // it stays as other work and holds, the old reading.
        var other = Math.Max(0, Count(tasks.Tasks, chrome) - agents - footerShells - footerMonitors
            - (footerShells + footerMonitors > 0 ? 0 : parkedShells + parkedMonitors));
        var left = parkedRows == 0 ? null
            : new BackgroundWork(parkedRows, parkedShells, parkedMonitors) { Subagents = parked };
        var work = new BackgroundWork(agents, shells, monitors, other) { Subagents = running, Left = left };
        return work.Any || left is not null ? work : null;
    }

    private static readonly Regex WaitShells = R(@"\b(\d+) shells?\b", RegexOptions.IgnoreCase);
    private static readonly Regex WaitMonitors = R(@"\b(\d+) monitors?\b", RegexOptions.IgnoreCase);

    /// <summary>The shells and monitors a panel row's "waiting on 2 shells, 1 monitor" names.</summary>
    private static (int Shells, int Monitors) WaitCounts(string waitingOn)
    {
        static int N(Regex r, string t) => r.Match(t) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
        return (N(WaitShells, waitingOn), N(WaitMonitors, waitingOn));
    }

    /// <summary>What was asked: the rule's captured question when it has one, the matched text otherwise.</summary>
    private static string QuestionText(Match m) =>
        (m.Groups.Count > 1 && m.Groups[1].Success ? m.Groups[1].Value : m.Value).Trim();

    /// <summary>
    /// What the agent's last message above its input box ended with: its closing question when the
    /// message ends on one ("Want me to commit it?" — the user's move, though no dialog is up), else
    /// its first line. Null when there is no message.
    /// </summary>
    private static string? LastReply(string program, string[] live, int chromeFrom)
    {
        if (!ReplyMarkers.TryGetValue(program, out var marker)) return null;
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
    private static readonly Regex TurnFooter = R(@"^[✻✽✶✳✢·※]\s");

    /// <summary>The most rows an input box may span before two rules are taken for something else.</summary>
    internal const int MaxInputBoxRows = 24;

    /// <summary>A prompt glyph at the start of an input box's first row.</summary>
    private static readonly Regex InputBoxPrompt = R(@"^[❯>›▌]\s?");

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
        try { return InputBoxOf(screenTail.Split('\n')); }
        catch (RegexMatchTimeoutException) { return null; }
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

    private static int LastIndex(string[] lines, Func<string, bool> predicate)
    {
        for (var i = lines.Length - 1; i >= 0; i--)
            if (predicate(lines[i])) return i;
        return -1;
    }

    /// <summary>
    /// The prompt a line-oriented program leaves on the cursor's row, or unknown. Never working and
    /// never idle: for a program with no row in the table, a prompt is the only thing the screen proves.
    /// </summary>
    private static Verdict MatchGenericPrompt(string? cursorLine)
    {
        if (string.IsNullOrWhiteSpace(cursorLine)) return Verdict.UnknownVerdict;
        // A prompt is short and sits at the end of the row; a long row is output that happens to end in
        // the same words, and it is not worth a regex over a 4K-column line to find out.
        var line = cursorLine.TrimEnd();
        if (line.Length > 400) return Verdict.UnknownVerdict;
        try
        {
            return GenericPrompt.IsMatch(line)
                ? new Verdict(NeedsInput, line.Trim(), Generic: true)
                : Verdict.UnknownVerdict;
        }
        catch (RegexMatchTimeoutException)
        {
            return Verdict.UnknownVerdict;
        }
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
        // Idle keeps what the match found (the agent's last words) for the "finished" notice.
        return quiet >= QuietBeforeIdle ? match : match with { State = Working, Evidence = null };
    }
}
