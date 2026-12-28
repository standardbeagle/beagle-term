using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The ONE rule for how far a piece of work is and what it is doing there (<see cref="WorkStage"/>). Pure. Several
/// things can be true of a piece at once; the first of these that is, is its state:
/// <list type="number">
/// <item>the user is asked: exactly when an entry of <see cref="NeedsYou"/> is about one of its terminals or its backlog item;</item>
/// <item>its pull request is in the merge queue: whatever its agent does now, the queue decides;</item>
/// <item>an agent works on it, or the backlog is starting one;</item>
/// <item>what keeps its pull request from landing, by the rule that puts it on the agents' list (<see cref="NeedsYou.Of(GitHubPullRequest)"/>);</item>
/// <item>its checks run; it is a draft;</item>
/// <item>its agent is there and does nothing;</item>
/// <item>its pull request is open; it waits in the backlog; nothing says that anybody is at it.</item>
/// </list>
/// Checks and a merge queue move on by themselves: read longer ago than <see cref="MovesOnFor"/>, what they were at then is
/// old, and nothing is said to run. Where the reads found them the same for longer than they can take (<see cref="StallsAfter"/>),
/// nothing runs either: the piece is stalled, since the first of those reads.
/// </summary>
internal static class WorkStages
{
    /// <summary>Untouched for this long, with nobody on it, a piece is unattended.</summary>
    internal static readonly TimeSpan UnattendedAfter = TimeSpan.FromDays(1);

    /// <summary>How long after its read a running check or a place in the merge queue still counts as such. A read is renewed far sooner while it can be.</summary>
    internal static readonly TimeSpan MovesOnFor = TimeSpan.FromMinutes(15);

    /// <summary>For how long reads find checks that all wait for their start the same before they count as standing still. A runner that is gone leaves them waiting for good.</summary>
    internal static readonly TimeSpan StalledAfter = TimeSpan.FromHours(1);

    /// <summary>The same where one has started: GitHub ends a job on its own machines after six hours, so a longer one is most likely lost.</summary>
    internal static readonly TimeSpan JobStalledAfter = TimeSpan.FromHours(6);

    /// <summary>Its checks or the merge queue go on without anybody touching the pull request.</summary>
    internal static bool MovesByItself(GitHubPullRequest pr) => pr.Checks.Running > 0 || pr.Checks.State == "running" || pr.MergeQueue is not null;

    /// <summary>A place in the merge queue stays the same while the checks of those ahead run, which the pull request does not tell of.</summary>
    private static TimeSpan StallsAfter(GitHubPullRequest pr) => pr.Checks.InProgress > 0 || pr.MergeQueue is not null ? JobStalledAfter : StalledAfter;

    /// <summary>They did not go on for <see cref="StallsAfter"/>, by the last read of them.</summary>
    internal static bool IsStalled(GitHubPullRequest pr, GitHubWork github) =>
        MovesByItself(pr) && (pr.ReadAt ?? github.ReadAt) - pr.StillSince >= StallsAfter(pr).TotalMilliseconds;

    /// <summary>The states of a piece somebody or something is at now.</summary>
    internal static bool IsUnderWay(string state) => state is WorkStageStates.Working or WorkStageStates.ChecksRunning or WorkStageStates.InMergeQueue;

    /// <param name="github">What <paramref name="pieces"/> were built from.</param>
    /// <param name="items">The backlog items the pieces were built from.</param>
    /// <param name="terminals">The live terminals of this host.</param>
    /// <param name="needsYou">What waits for the user on the whole host (<see cref="NeedsYou.Decide"/>).</param>
    /// <param name="now">Epoch ms.</param>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, IReadOnlyList<BacklogItem> items,
        IEnumerable<LiveTerminal> terminals, IReadOnlyList<AttentionItem> needsYou, long now)
    {
        var prs = github.PullRequests.ToDictionary(p => p.Number);
        var byId = items.DistinctBy(i => i.Id).ToDictionary(i => i.Id, StringComparer.Ordinal);
        var live = terminals.DistinctBy(t => t.ProcessId).ToDictionary(t => t.ProcessId, StringComparer.Ordinal);
        var waits = needsYou.Where(i => i.Owner is not null).ToLookup(i => i.Owner!.ProcessId, i => i.Since, StringComparer.Ordinal);
        var asks = needsYou.Where(i => i.ItemId is not null).ToLookup(i => i.ItemId!, i => i.Since, StringComparer.Ordinal);
        return pieces.Select(p => p with { Stage = Of(p, github, prs, byId, live, waits, asks, now) }).ToList();
    }

    private static WorkStage Of(WorkPiece piece, GitHubWork github, Dictionary<int, GitHubPullRequest> prs, Dictionary<string, BacklogItem> items,
        Dictionary<string, LiveTerminal> live, ILookup<string, long> waits, ILookup<string, long> asks, long now)
    {
        var mine = piece.PullRequests.Select(p => prs.GetValueOrDefault(p.Number)).OfType<GitHubPullRequest>().ToList();
        // A branch can have several, into different branches: the one that has most to say speaks for the piece.
        var pr = mine.MinBy(p => Array.IndexOf(MostToSay, StateOf(p, github, now)));
        var says = pr is null ? null : StateOf(pr, github, now);

        var backlog = piece.Backlog.Select(b => items.GetValueOrDefault(b.Id)).OfType<BacklogItem>().ToList();
        var active = backlog.Where(i => i.IsActive).ToList();
        // A terminal the backlog started is its agent's before the agent in it has been seen.
        var agents = piece.Terminals.Where(t => t.Agent is not null || active.Any(i => i.ProcessId == t.ProcessId)).ToList();
        var starting = active.Any(i => i.State == BacklogStates.Starting || agents.All(t => t.ProcessId != i.ProcessId));
        var asked = piece.Terminals.SelectMany(t => waits[t.ProcessId]).Concat(piece.Backlog.SelectMany(b => asks[b.Id])).ToList();
        // The user has put a wait aside that is not among those: its agent does nothing until they come back to it.
        var still = agents.Where(t => t.State is ActivityClassifier.Idle or ActivityClassifier.NeedsInput).ToList();

        (string State, long? Since) Decide()
        {
            if (asked.Count > 0) return (WorkStageStates.WaitsForUser, asked.Min());
            if (says == WorkStageStates.InMergeQueue) return (says, pr!.MergeQueue!.Since);
            if (starting || agents.Any(t => t.State == ActivityClassifier.Working)) return (WorkStageStates.Working, null);
            if (says is not null and not WorkStageStates.Open) return (says, says == WorkStageStates.Stalled ? pr!.StillSince : null);
            if (still.Count > 0) return (WorkStageStates.Idle, IdleSince(still, live));
            if (says is not null) return (says, null);
            // One that is back in line after a start was added long before it got back there.
            if (backlog.FirstOrDefault(i => i.IsWaiting) is { } queued)
                return (WorkStageStates.Queued, queued.Attempts == 0 && queued.StartedAt is null ? Known(queued.CreatedAt) : null);
            return (WorkStageStates.Resting, null);
        }
        var (state, since) = Decide();

        var at = says switch
        {
            WorkStageStates.InMergeQueue or WorkStageStates.Passed => WorkSteps.Merge,
            WorkStageStates.Stalled => pr!.MergeQueue is not null ? WorkSteps.Merge : WorkSteps.Checks,
            WorkStageStates.ChecksRunning or WorkStageStates.ChecksFailed => WorkSteps.Checks,
            not null => WorkSteps.PullRequest,
            null => piece.Branch is not null ? WorkSteps.Branch : WorkSteps.Task,
        };
        var done = new List<string>(4);
        if (at != WorkSteps.Task && (piece.Tasks.Count > 0 || piece.Backlog.Count > 0 || piece.Issues.Count > 0)) done.Add(WorkSteps.Task);
        if (pr is not null) done.Add(WorkSteps.Branch);
        if (at is WorkSteps.Checks or WorkSteps.Merge) done.Add(WorkSteps.PullRequest);
        if (at == WorkSteps.Merge && pr!.Checks.State == "passed") done.Add(WorkSteps.Checks);

        // In line is not left behind: the backlog starts it when its turn comes.
        var unattended = agents.Count == 0 && active.Count == 0 && !IsUnderWay(state) && state is not (WorkStageStates.WaitsForUser or WorkStageStates.Queued)
            // Where the last read is old, what ran then may still run.
            && !mine.Any(p => (p.MergeQueue is not null || p.Checks.State == "running") && !IsStalled(p, github)) && IsOld(piece, mine, backlog, github, now);
        return new WorkStage(at, state, done, since, unattended);
    }

    private static readonly string[] MostToSay =
    [
        WorkStageStates.ChecksFailed, WorkStageStates.ChangesRequested, WorkStageStates.Conflicts, WorkStageStates.InMergeQueue,
        WorkStageStates.ChecksRunning, WorkStageStates.Stalled, WorkStageStates.Passed, WorkStageStates.Draft, WorkStageStates.Open,
    ];

    private static string StateOf(GitHubPullRequest pr, GitHubWork github, long now) => NeedsYou.Of(pr) switch
    {
        AttentionKinds.ChecksFailed => WorkStageStates.ChecksFailed,
        AttentionKinds.ChangesRequested => WorkStageStates.ChangesRequested,
        AttentionKinds.Conflicts => WorkStageStates.Conflicts,
        AttentionKinds.NotMerged => WorkStageStates.Passed,
        _ => (pr.MergeQueue is not null || pr.Checks.State == "running") && IsStalled(pr, github) ? WorkStageStates.Stalled
            : pr.MergeQueue is not null && !IsOld(pr, github, now) ? WorkStageStates.InMergeQueue
            : pr.Checks.State == "running" && !IsOld(pr, github, now) ? WorkStageStates.ChecksRunning
            : pr.Draft ? WorkStageStates.Draft
            : WorkStageStates.Open,
    };

    /// <summary>Read too long ago to say what it is at now. A read dated ahead was made before the clock was set back: how old it is, is not known.</summary>
    private static bool IsOld(GitHubPullRequest pr, GitHubWork github, long now) =>
        (pr.ReadAt ?? github.ReadAt) is { } readAt && (now < readAt || now - readAt >= MovesOnFor.TotalMilliseconds);

    /// <summary>Since the last sign of life of any of them; null when one gave none that is known.</summary>
    private static long? IdleSince(List<WorkTerminal> still, Dictionary<string, LiveTerminal> live)
    {
        var last = still.Select(t => live.GetValueOrDefault(t.ProcessId)?.Why?.AgeFrom).ToList();
        return last.Contains(null) ? null : ProjectSummaryAggregator.Ms(last.Max()!.Value);
    }

    /// <summary>When something about it last changed that this host knows of, epoch ms; 0 when nothing says.</summary>
    internal static long ChangedAt(WorkPiece piece, IReadOnlyDictionary<int, GitHubPullRequest> prs) =>
        piece.PullRequests.Select(p => prs.GetValueOrDefault(p.Number)?.UpdatedAt ?? 0)
            .Concat(piece.Earlier.Select(e => e.LastSeenAt)).Concat(piece.Terminals.Select(t => t.StartedAt)).DefaultIfEmpty(0).Max();

    private static bool IsOld(WorkPiece piece, List<GitHubPullRequest> prs, List<BacklogItem> backlog, GitHubWork github, long now)
    {
        // GitHub's word is as old as its last read: what has changed there since is not known.
        var asOf = github.CheckedAt ?? github.ReadAt ?? now;
        var here = piece.Earlier.Select(e => e.LastSeenAt)
            .Concat(backlog.Select(i => Known(i.EndedAt ?? i.StartedAt ?? i.CreatedAt)).OfType<long>()).ToList();
        return prs.Count + here.Count > 0
            && prs.All(p => asOf - p.UpdatedAt >= UnattendedAfter.TotalMilliseconds) && here.All(at => now - at >= UnattendedAfter.TotalMilliseconds);
    }

    private static long? Known(DateTime at) => at == default ? null : ProjectSummaryAggregator.Ms(at);
}
