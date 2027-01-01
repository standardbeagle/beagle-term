using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Checks;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>A project's identity as the daemon's registry spells it (<see cref="Projects.ProjectRegistry"/>).</summary>
/// <param name="ListedByRuns">Whether a check or operation is enough to list it (<see cref="Projects.ProjectOffer.ListedByRuns"/>);
/// false for a throwaway copy, which only a terminal lists.</param>
internal sealed record ProjectRef(string Key, string Name, string Kind, bool ListedByRuns = true);

/// <summary>One live terminal, with the project it stands in now and what its tree costs.</summary>
internal sealed record TerminalFact(
    string ProcessId,
    string Name,
    string? Agent,
    string State,
    DateTime StartedAt,
    ProjectRef Project,
    string? Root,
    string? Branch,
    bool IsLinkedWorktree,
    bool Measured,
    double? CpuPercent,
    long? RssBytes,
    int Procs,
    IReadOnlyList<int> Ports,
    ActivityLedger.Totals? Time,
    ActivityWhy.Why? Why = null,
    PromptView? Prompt = null);

/// <summary>One operation (<see cref="OperationStore"/>) with the project it was started in.</summary>
internal sealed record OperationFact(string Id, ProjectRef Project, string State, int? ExitCode, DateTime StartedAt, DateTime? FinishedAt,
    string? Command = null, bool NeverRan = false, bool Stopped = false, string? UnknownExit = null, bool LostWithHost = false, bool UnderTman = false)
{
    /// <summary>How it ended (<see cref="OperationStore.OutcomeOf"/>), null while it runs.</summary>
    public RunOutcome? Outcome => OperationStore.OutcomeOf(State, ExitCode, Command, NeverRan, Stopped, UnknownExit, lostWithHost: LostWithHost, underTman: UnderTman);
}

/// <summary>One check run (<see cref="CheckStore"/>) with the project of its repository root.</summary>
internal sealed record CheckFact(ProjectRef Project, CheckRun Run);

/// <summary>Everything one summary is made of, gathered by the handler. The aggregator reads nothing else.</summary>
internal sealed record SummaryFacts(
    DateTime Now,
    IReadOnlyList<TerminalFact> Terminals,
    IReadOnlyList<OperationFact> Operations,
    IReadOnlyList<CheckFact> Checks,
    Func<string, int> UnreadNotices,
    string? OnlyKey = null,
    Func<string, IReadOnlyList<TurnLedger.Turn>>? TurnsOf = null,
    Func<string, ProjectCommit?>? CommitOf = null,
    bool ShowPrompts = false);

/// <summary>
/// Facts → <see cref="ProjectSummary"/> per project. Pure: no clock, no files, no processes — the handler
/// gathers, this decides, and the tests feed it fixture records. Every rule that shapes what the window and the
/// mobile client show lives here once:
///
/// <list type="bullet">
/// <item>Which projects are listed: one with a live terminal, a running check or operation, or a check or
/// operation that finished within <see cref="ActiveWindow"/>. Runs alone do not list a throwaway copy
/// (<see cref="ProjectRef.ListedByRuns"/>). At most <see cref="MaxProjects"/>, the ones that
/// need the user first.</item>
/// <item>A project's state: needs-input if any terminal waits on the user, else working if any terminal works or a
/// check or operation runs, else idle if anything is classified, else unknown.</item>
/// <item>Check history: the last <see cref="RecentRuns"/> runs; per kind+tool the last <see cref="TrendRuns"/>
/// outcomes and durations, the median duration and a direction; flaky suspects (a test that failed in a run and
/// passed — its check passed — in a later one).</item>
/// <item>A turn's links: the project's checks and operations that STARTED between its prompt and its end (or now,
/// while it runs). Correlated by time and project, which is what "during the turn" means to the user; a check
/// another agent started in the same project in that window is linked too, and the panel says so.</item>
/// </list>
/// </summary>
internal static class ProjectSummaryAggregator
{
    internal static readonly TimeSpan ActiveWindow = TimeSpan.FromHours(6);
    internal const int MaxProjects = 50;
    internal const int RecentRuns = 10;
    internal const int TrendRuns = 12;
    internal const int MaxFlaky = 10;
    internal const int MaxTurns = 50;

    public static IReadOnlyList<ProjectSummary> Build(SummaryFacts f)
    {
        var refs = new Dictionary<string, ProjectRef>(StringComparer.Ordinal);
        // One real folder is enough, whichever of the project's folders was looked at first.
        void Note(ProjectRef p) { if (!refs.TryAdd(p.Key, p) && p.ListedByRuns) refs[p.Key] = p; }
        foreach (var t in f.Terminals) Note(t.Project);
        foreach (var o in f.Operations) Note(o.Project);
        foreach (var c in f.Checks) Note(c.Project);

        var summaries = new List<ProjectSummary>();
        foreach (var p in refs.Values)
        {
            if (f.OnlyKey is not null && p.Key != f.OnlyKey) continue;
            var terminals = f.Terminals.Where(t => t.Project.Key == p.Key).ToList();
            var ops = f.Operations.Where(o => o.Project.Key == p.Key).ToList();
            var runs = f.Checks.Where(c => c.Project.Key == p.Key).Select(c => c.Run).ToList();
            if (f.OnlyKey is null && terminals.Count == 0 && !(p.ListedByRuns && RecentlyActive(ops, runs, f.Now))) continue;
            summaries.Add(One(p, terminals, ops, runs, f));
        }
        return summaries
            .OrderBy(s => Rank(s.State))
            .ThenByDescending(s => s.Counts.Agents)
            .ThenByDescending(s => s.Counts.Terminals)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxProjects)
            .ToList();
    }

    private static bool RecentlyActive(List<OperationFact> ops, List<CheckRun> runs, DateTime now) =>
        ops.Any(o => o.State == OperationStore.States.Running || (o.FinishedAt is { } end && now - end <= ActiveWindow))
        || runs.Any(r => r.State == CheckStates.Running || (r.EndedAt is { } end && now - end <= ActiveWindow));

    /// <summary>needs-input first, then working, idle, unknown.</summary>
    internal static int Rank(string state) => state switch
    {
        ActivityClassifier.NeedsInput => 0,
        ActivityClassifier.Working => 1,
        ActivityClassifier.Idle => 2,
        _ => 3,
    };

    private static ProjectSummary One(ProjectRef p, List<TerminalFact> terminals, List<OperationFact> ops, List<CheckRun> runs, SummaryFacts f)
    {
        var agents = terminals.Where(t => t.Agent is not null).ToList();
        var opsRunning = ops.Count(o => o.State == OperationStore.States.Running);
        var checksRunning = runs.Count(r => r.State == CheckStates.Running);
        var counts = new ProjectCounts(
            Terminals: terminals.Count,
            Agents: agents.Count,
            AgentsWorking: agents.Count(a => a.State == ActivityClassifier.Working),
            AgentsNeedsInput: agents.Count(a => a.State == ActivityClassifier.NeedsInput),
            AgentsIdle: agents.Count(a => a.State == ActivityClassifier.Idle),
            AgentsUnknown: agents.Count(a => a.State is not (ActivityClassifier.Working or ActivityClassifier.NeedsInput or ActivityClassifier.Idle)),
            UnreadNotices: SafeUnread(f.UnreadNotices, p.Key),
            OperationsRunning: opsRunning,
            OperationsDone: ops.Count(o => o.State == OperationStore.States.Exited && o.ExitCode == 0),
            // Failed is the machinery's fault only (RunOutcome.Alerts). An operation that ran and exited non-zero
            // delivered a verdict: counted apart as findings, never as a failure of the project's work.
            OperationsFailed: ops.Count(o => o.Outcome?.Alerts == true),
            OperationsCancelled: ops.Count(o => o.State == OperationStore.States.Cancelled),
            ChecksRunning: checksRunning,
            OperationsWithFindings: ops.Count(o => o.Outcome?.Outcome == RunOutcome.FailedVerdict));

        var state = terminals.Any(t => t.State == ActivityClassifier.NeedsInput) ? ActivityClassifier.NeedsInput
            : terminals.Any(t => t.State == ActivityClassifier.Working) || opsRunning > 0 || checksRunning > 0 ? ActivityClassifier.Working
            : terminals.Any(t => t.State == ActivityClassifier.Idle) ? ActivityClassifier.Idle
            : ActivityClassifier.Unknown;

        var timed = agents.Where(a => a.Time is not null).Select(a => a.Time!).ToList();
        var waiting = terminals.Where(t => t.State == ActivityClassifier.NeedsInput && t.Time?.StateSince is not null).Select(t => t.Time!.StateSince!.Value).ToList();
        var timing = new ProjectTiming(
            ActiveSinceMs: terminals.Count == 0 ? null : Ms(terminals.Min(t => t.StartedAt)),
            WorkingMs: timed.Sum(t => t.WorkingMs),
            NeedsInputMs: timed.Sum(t => t.NeedsInputMs),
            IdleMs: timed.Sum(t => t.IdleMs),
            LastNeedsInputAtMs: terminals.Select(t => t.Time?.LastNeedsInputAt).Where(d => d is not null).Select(d => (long?)Ms(d!.Value)).Max(),
            NeedsInputSinceMs: waiting.Count == 0 ? null : Ms(waiting.Min()));

        var measured = terminals.Where(t => t.Measured).ToList();
        var resources = new ProjectResources(
            Measured: measured.Count > 0,
            CpuPercent: measured.Any(t => t.CpuPercent is not null) ? Math.Round(measured.Sum(t => t.CpuPercent ?? 0), 1) : null,
            RssBytes: measured.Any(t => t.RssBytes is not null) ? measured.Sum(t => t.RssBytes ?? 0) : null,
            Ports: [.. terminals.SelectMany(t => t.Ports).Distinct().Order()]);

        var terminalRows = terminals
            .OrderBy(t => Rank(t.State)).ThenBy(t => t.Agent is null).ThenBy(t => t.StartedAt)
            .Select(t => new ProjectTerminal(t.ProcessId, t.Name, t.Agent, t.State, t.Branch, t.Root, Ms(t.StartedAt),
                t.Time?.StateSince is { } since ? Ms(since) : null, t.CpuPercent, t.RssBytes, t.Procs, t.Ports,
                t.Time?.WorkingMs ?? 0, t.Time?.NeedsInputMs ?? 0, t.Time?.IdleMs ?? 0,
                t.Time?.LastNeedsInputAt is { } ln ? Ms(ln) : null, t.Why?.Wire(f.Now), t.Prompt))
            .ToList();

        var features = terminals
            .Where(t => t.Root is not null)
            .GroupBy(t => t.Root!, StringComparer.Ordinal)
            .Select(g => new ProjectFeature(g.Key, g.First().Branch, g.First().IsLinkedWorktree,
                g.Count(t => t.Agent is not null), g.Count(), SafeCommit(f.CommitOf, g.Key)))
            .OrderByDescending(x => x.Agents).ThenBy(x => x.Branch, StringComparer.Ordinal)
            .ToList();

        var turns = f.TurnsOf is null ? [] : Turns(p.Key, f, terminals, ops, runs);

        return new ProjectSummary(p.Key, p.Name, p.Kind, state, timing, counts, resources, terminalRows, Checks(runs),
            features, turns);
    }

    internal static ProjectChecks Checks(IReadOnlyList<CheckRun> runs)
    {
        var recent = runs.OrderByDescending(r => r.StartedAt).Take(RecentRuns)
            .Select(r => new ProjectCheckRun(r.Id, r.Kind, r.Tool, r.State, Ms(r.StartedAt), r.DurationMs,
                r.Counts.Passed, r.Counts.Failed, r.Counts.Skipped, r.Counts.Errors, r.Counts.Warnings, r.ProcessId))
            .ToList();
        var finished = runs.Where(r => CheckStates.IsTerminal(r.State)).OrderBy(r => r.EndedAt ?? r.StartedAt).ToList();
        var trends = finished
            .GroupBy(r => (r.Kind, r.Tool))
            .Select(g => Trend(g.Key.Kind, g.Key.Tool, g.TakeLast(TrendRuns).ToList()))
            .OrderBy(t => t.Kind, StringComparer.Ordinal).ThenBy(t => t.Tool, StringComparer.Ordinal)
            .ToList();
        return new ProjectChecks(recent, trends, Flaky(finished));
    }

    private static ProjectCheckTrend Trend(string kind, string tool, List<CheckRun> runs)
    {
        var passed = runs.Count(r => r.State == CheckStates.Passed);
        var failed = runs.Count(r => r.State == CheckStates.Failed);
        var durations = runs.Where(r => r.DurationMs is not null).Select(r => r.DurationMs!.Value).Order().ToList();
        long? median = durations.Count == 0 ? null : durations[durations.Count / 2];
        return new ProjectCheckTrend(kind, tool, runs.Count, passed, failed, median, Direction(runs),
            [.. runs.Select(r => r.State)], [.. runs.Select(r => r.DurationMs)]);
    }

    /// <summary>The pass rate of the newer half against the older half; cancelled runs say nothing.</summary>
    internal static string Direction(IReadOnlyList<CheckRun> runs)
    {
        var decided = runs.Where(r => r.State is CheckStates.Passed or CheckStates.Failed).ToList();
        if (decided.Count < 2) return "unknown";
        var half = decided.Count / 2;
        double Rate(IEnumerable<CheckRun> rs) { var l = rs.ToList(); return l.Count == 0 ? 0 : l.Count(r => r.State == CheckStates.Passed) / (double)l.Count; }
        var older = Rate(decided.Take(half));
        var newer = Rate(decided.Skip(half));
        return newer > older + 0.001 ? "improving" : newer < older - 0.001 ? "worsening" : "steady";
    }

    /// <summary>
    /// A test that failed in some run of a check and that check passed in a LATER run: it did not stay broken.
    /// Ordered by failures, then most recent failure. A run whose failed list was truncated still counts what it kept.
    /// </summary>
    internal static IReadOnlyList<ProjectFlakyTest> Flaky(IReadOnlyList<CheckRun> finishedOldestFirst)
    {
        var found = new List<ProjectFlakyTest>();
        foreach (var g in finishedOldestFirst.Where(r => r.Kind == CheckKinds.Test).GroupBy(r => r.Tool))
        {
            var list = g.ToList();
            var byName = new Dictionary<string, (int Failures, DateTime LastFailed, int LastIndex)>(StringComparer.Ordinal);
            for (var i = 0; i < list.Count; i++)
                foreach (var name in list[i].FailedTests.Select(t => t.Name).Distinct(StringComparer.Ordinal))
                {
                    var at = list[i].EndedAt ?? list[i].StartedAt;
                    byName[name] = byName.TryGetValue(name, out var prior) ? (prior.Failures + 1, at, i) : (1, at, i);
                }
            foreach (var (name, v) in byName)
            {
                var passedLater = list.Skip(v.LastIndex + 1).Any(r => r.State == CheckStates.Passed);
                // Or it failed, the check passed between failures, and it failed again: flaky all the same.
                var passedBetween = v.Failures > 1 && list.Take(v.LastIndex).Any(r => r.State == CheckStates.Passed);
                if (passedLater || passedBetween)
                    found.Add(new ProjectFlakyTest(name, g.Key, v.Failures, list.Count, Ms(v.LastFailed)));
            }
        }
        return found.OrderByDescending(x => x.Failures).ThenByDescending(x => x.LastFailedAtMs).Take(MaxFlaky).ToList();
    }

    private static IReadOnlyList<ProjectTurn> Turns(string key, SummaryFacts f, List<TerminalFact> terminals, List<OperationFact> ops,
        List<CheckRun> runs)
    {
        IReadOnlyList<TurnLedger.Turn> turns;
        try { turns = f.TurnsOf!(key); }
        catch (Exception) { return []; }
        var live = terminals.Select(t => t.ProcessId).ToHashSet(StringComparer.Ordinal);
        return turns.Take(MaxTurns).Select(t =>
        {
            var end = t.EndedAt ?? f.Now;
            bool During(DateTime started) => started >= t.PromptAt && started <= end;
            return new ProjectTurn(t.Id, t.ProcessId, t.Agent, Ms(t.PromptAt), f.ShowPrompts ? t.Prompt : null,
                t.EndedAt is { } e ? Ms(e) : null, t.Outcome, t.Files, t.FilesTotal,
                [.. runs.Where(r => During(r.StartedAt)).OrderBy(r => r.StartedAt).Select(r => r.Id)],
                [.. ops.Where(o => During(o.StartedAt)).OrderBy(o => o.StartedAt).Select(o => o.Id)],
                live.Contains(t.ProcessId));
        }).ToList();
    }

    private static int SafeUnread(Func<string, int> unread, string key)
    {
        try { return Math.Max(0, unread(key)); }
        catch (Exception) { return 0; }
    }

    private static ProjectCommit? SafeCommit(Func<string, ProjectCommit?>? commitOf, string root)
    {
        if (commitOf is null) return null;
        try { return commitOf(root); }
        catch (Exception) { return null; }
    }

    internal static long Ms(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
