using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the project-summary capability.</summary>
public static class ProjectSummaryCapabilityMethods
{
    /// <summary>
    /// What this host's projects are doing, aggregated by the daemon from its own records: its terminals and
    /// their activity, the time each agent spent in each activity state, CPU, memory and ports of each
    /// terminal's process tree, operations, check runs (builds, tests, lint), unread notices, the working trees
    /// with live agents, and each agent's prompts with what its turn did. One host's daemon answers for that
    /// host's projects only; the window merges hosts.
    /// </summary>
    public const string Summary = "project.summary";

    /// <summary>
    /// An agent's own hook reporting a turn event (<c>prompt</c>, <c>tool</c>, <c>stop</c>) for ITS terminal: the
    /// caller is the terminal its token proves, never one it names. What <c>bctl turn hook</c> sends.
    /// </summary>
    public const string ReportTurn = "turn.report";
}

/// <summary>Request for <c>project.summary</c>.</summary>
/// <param name="Key">One project (the daemon's key) to answer for in detail; null lists every active project.</param>
/// <param name="Window">The caller declares itself the user's window (the GUI backend's relay), which is what shows prompt text.</param>
/// <param name="Remote">That window is on another of the user's devices (the web host).</param>
public sealed record ProjectSummaryRequest(
    [property: JsonPropertyName("key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonPropertyName("window"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Window = null,
    [property: JsonPropertyName("remote"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Remote = null);

/// <summary>
/// Response to <c>project.summary</c>. <see cref="PromptsShown"/> is false when the caller is not the user's window:
/// prompt text is then withheld (each turn keeps its times, outcome and links, never what was typed).
/// </summary>
public sealed record ProjectSummaryResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("projects")] IReadOnlyList<ProjectSummary> Projects,
    [property: JsonPropertyName("promptsShown")] bool PromptsShown,
    [property: JsonPropertyName("detail")] bool Detail);

/// <summary>
/// One project on this host. <see cref="State"/> is the daemon's activity vocabulary for the project as a whole
/// (<c>needs-input</c> outranks <c>working</c> outranks <c>idle</c>; <c>unknown</c> when nothing is classified) —
/// the window maps it onto its shared ring states. Lists are empty, never null; <see cref="Turns"/> and the
/// features' commits are filled only in a detail answer.
/// </summary>
public sealed record ProjectSummary(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("timing")] ProjectTiming Timing,
    [property: JsonPropertyName("counts")] ProjectCounts Counts,
    [property: JsonPropertyName("resources")] ProjectResources Resources,
    [property: JsonPropertyName("terminals")] IReadOnlyList<ProjectTerminal> Terminals,
    [property: JsonPropertyName("checks")] ProjectChecks Checks,
    [property: JsonPropertyName("features")] IReadOnlyList<ProjectFeature> Features,
    [property: JsonPropertyName("turns")] IReadOnlyList<ProjectTurn> Turns);

/// <summary>
/// Time, all in epoch milliseconds or durations in milliseconds. The state durations are summed over the
/// project's agent terminals, as the daemon observed them (its once-a-second activity tick) since each started
/// or since this daemon did, whichever is later. <see cref="NeedsInputSinceMs"/> is set while an agent waits on
/// the user: since when the longest-waiting one has.
/// </summary>
public sealed record ProjectTiming(
    [property: JsonPropertyName("activeSinceMs")] long? ActiveSinceMs,
    [property: JsonPropertyName("workingMs")] long WorkingMs,
    [property: JsonPropertyName("needsInputMs")] long NeedsInputMs,
    [property: JsonPropertyName("idleMs")] long IdleMs,
    [property: JsonPropertyName("lastNeedsInputAtMs")] long? LastNeedsInputAtMs,
    [property: JsonPropertyName("needsInputSinceMs")] long? NeedsInputSinceMs);

/// <summary>What there is: terminals, agents by state, unread notices, operations and running checks.</summary>
public sealed record ProjectCounts(
    [property: JsonPropertyName("terminals")] int Terminals,
    [property: JsonPropertyName("agents")] int Agents,
    [property: JsonPropertyName("agentsWorking")] int AgentsWorking,
    [property: JsonPropertyName("agentsNeedsInput")] int AgentsNeedsInput,
    [property: JsonPropertyName("agentsIdle")] int AgentsIdle,
    [property: JsonPropertyName("agentsUnknown")] int AgentsUnknown,
    [property: JsonPropertyName("unreadNotices")] int UnreadNotices,
    [property: JsonPropertyName("operationsRunning")] int OperationsRunning,
    [property: JsonPropertyName("operationsDone")] int OperationsDone,
    [property: JsonPropertyName("operationsFailed")] int OperationsFailed,
    [property: JsonPropertyName("operationsCancelled")] int OperationsCancelled,
    [property: JsonPropertyName("checksRunning")] int ChecksRunning,
    // Operations that ran and exited non-zero: a verdict about the work (failing tests, findings), not a failure.
    // operationsFailed counts only the machinery's faults (the daemon's RunOutcome).
    [property: JsonPropertyName("operationsWithFindings")] int OperationsWithFindings = 0);

/// <summary>
/// The project's terminals' process trees summed: CPU as percent of one core, resident memory, listening ports.
/// <see cref="Measured"/> is false when the host could not be read (no <c>/proc</c>): the figures are then null,
/// never zero.
/// </summary>
public sealed record ProjectResources(
    [property: JsonPropertyName("measured")] bool Measured,
    [property: JsonPropertyName("cpuPercent")] double? CpuPercent,
    [property: JsonPropertyName("rssBytes")] long? RssBytes,
    [property: JsonPropertyName("ports")] IReadOnlyList<int> Ports);

/// <summary>One live terminal of the project, with what it costs and how its time went.</summary>
public sealed record ProjectTerminal(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("agent")] string? Agent,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("root")] string? Root,
    [property: JsonPropertyName("startedAtMs")] long StartedAtMs,
    [property: JsonPropertyName("stateSinceMs")] long? StateSinceMs,
    [property: JsonPropertyName("cpuPercent")] double? CpuPercent,
    [property: JsonPropertyName("rssBytes")] long? RssBytes,
    [property: JsonPropertyName("procs")] int Procs,
    [property: JsonPropertyName("ports")] IReadOnlyList<int> Ports,
    [property: JsonPropertyName("workingMs")] long WorkingMs,
    [property: JsonPropertyName("needsInputMs")] long NeedsInputMs,
    [property: JsonPropertyName("idleMs")] long IdleMs,
    [property: JsonPropertyName("lastNeedsInputAtMs")] long? LastNeedsInputAtMs,
    // The daemon's why-line (ActivityWhy), as process.listActivity sends it: what it waits on, in the program's own
    // words. A client formats it and never works one out. Null when there is nothing to say.
    [property: JsonPropertyName("why")] object? Why = null,
    // The question on its screen with every choice the program offers, only when the daemon read all of it with certainty
    // (PromptReader). A press on a choice goes back as process.answerPrompt. Null: answer it in the terminal.
    [property: JsonPropertyName("prompt")] object? Prompt = null);

/// <summary>The project's builds, tests and lint: the last runs, a trend per check, and flaky-test suspects.</summary>
public sealed record ProjectChecks(
    [property: JsonPropertyName("recent")] IReadOnlyList<ProjectCheckRun> Recent,
    [property: JsonPropertyName("trends")] IReadOnlyList<ProjectCheckTrend> Trends,
    [property: JsonPropertyName("flaky")] IReadOnlyList<ProjectFlakyTest> Flaky);

/// <summary>One check run (the daemon's check store), newest first in <see cref="ProjectChecks.Recent"/>.</summary>
public sealed record ProjectCheckRun(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("startedAtMs")] long StartedAtMs,
    [property: JsonPropertyName("durationMs")] long? DurationMs,
    [property: JsonPropertyName("passed")] int Passed,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("errors")] int Errors,
    [property: JsonPropertyName("warnings")] int Warnings,
    [property: JsonPropertyName("processId")] string? ProcessId);

/// <summary>
/// One check (kind + tool) over its last finished runs: <see cref="Outcomes"/> oldest first (<c>passed</c> /
/// <c>failed</c> / <c>cancelled</c>), and <see cref="Direction"/> <c>improving</c>, <c>worsening</c>, <c>steady</c>
/// or <c>unknown</c> (fewer than two runs), comparing the pass rate of the newer half with the older half.
/// </summary>
public sealed record ProjectCheckTrend(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("runs")] int Runs,
    [property: JsonPropertyName("passedRuns")] int PassedRuns,
    [property: JsonPropertyName("failedRuns")] int FailedRuns,
    [property: JsonPropertyName("medianDurationMs")] long? MedianDurationMs,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("outcomes")] IReadOnlyList<string> Outcomes,
    [property: JsonPropertyName("durationsMs")] IReadOnlyList<long?> DurationsMs);

/// <summary>A test that failed in a run and passed in a later run of the same check: a flaky suspect.</summary>
public sealed record ProjectFlakyTest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("failures")] int Failures,
    [property: JsonPropertyName("runs")] int Runs,
    [property: JsonPropertyName("lastFailedAtMs")] long LastFailedAtMs);

/// <summary>A working tree of the project with live terminals: its branch, its agents, its last commit (detail only).</summary>
public sealed record ProjectFeature(
    [property: JsonPropertyName("root")] string Root,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("isLinkedWorktree")] bool IsLinkedWorktree,
    [property: JsonPropertyName("agents")] int Agents,
    [property: JsonPropertyName("terminals")] int Terminals,
    [property: JsonPropertyName("lastCommit")] ProjectCommit? LastCommit);

public sealed record ProjectCommit(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("atMs")] long AtMs);

/// <summary>
/// One agent turn: the user's prompt (null when withheld or not reported) and what followed it until the agent
/// stopped — the files its tools wrote, and the checks and operations that started in the project while it ran.
/// <see cref="Outcome"/> is <c>running</c>, <c>finished</c> (its Stop hook), <c>superseded</c> (a new prompt came
/// first) or <c>gone</c> (its terminal ended).
/// </summary>
public sealed record ProjectTurn(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("agent")] string? Agent,
    [property: JsonPropertyName("promptAtMs")] long PromptAtMs,
    [property: JsonPropertyName("prompt")] string? Prompt,
    [property: JsonPropertyName("endedAtMs")] long? EndedAtMs,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("files")] IReadOnlyList<string> Files,
    [property: JsonPropertyName("filesTotal")] int FilesTotal,
    [property: JsonPropertyName("checkIds")] IReadOnlyList<string> CheckIds,
    [property: JsonPropertyName("operationIds")] IReadOnlyList<string> OperationIds,
    [property: JsonPropertyName("live")] bool Live);
