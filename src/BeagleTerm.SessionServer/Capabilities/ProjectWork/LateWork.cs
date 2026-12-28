using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Whether work is late: past its goal's day or its milestone's where it has one, else open longer than eight in ten of what the repository
/// merged before took (<see cref="FinishTimes.Usual"/>). Time it waited for the user counts in both, for this piece as for
/// the merged ones, and is said beside the verdict. Too little to compare with is an answer, not a guess.
/// </summary>
internal static class LateWork
{
    /// <summary>The pieces with their finish times (<see cref="FinishTimes.With"/>), each that has begun and is not merged with its <see cref="WorkPiece.Late"/>.</summary>
    /// <param name="startOf">What is known of when the work on a branch without a pull request began, for a name that was merged before since that merge; null where nothing is.</param>
    /// <param name="merges">When each branch was last merged, as far as that is known (<see cref="WorkSightings.Merges"/>).</param>
    /// <param name="zone">The reader's: a date is over when its day is over for them.</param>
    /// <param name="waited">How long a terminal has waited for the user on the branch it is on now; null where that is not known.</param>
    /// <param name="now">Epoch ms.</param>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, Func<string, BranchStarts.Start?> startOf,
        IReadOnlyDictionary<string, long> merges, TimeZoneInfo zone, Func<string, long?> waited, long now)
    {
        var usual = FinishTimes.Usual(github);
        var closes = github.PullRequests.ToDictionary(p => p.Number, p => p.Closes);
        return pieces.Select(p =>
        {
            if (p.PullRequests.Count == 0 && IsNotBegun(p)) return p;
            var own = p.PullRequests.Count == 0 && p.Branch is { } branch ? startOf(branch) : null;
            // Merged, and nothing newer is on it. A name used again is other work, which began after the merge.
            if (own is { Known: true, At: null } && merges.ContainsKey(p.Branch!)) return p;
            var start = p.PullRequests.Count > 0 ? p.Finish?.StartedAt : own?.At;
            // A clock that was off says nothing.
            if (start > now) start = null;
            var late = Of(p.Goal, p.PullRequests.SelectMany(x => closes.GetValueOrDefault(x.Number) ?? []), start, own is { Unread: true }, usual, github.ReadAt is not null, zone, now);
            return p with { Late = late with { WaitedMs = Waited(p, waited, start, now), OfThoseRead = p.IssuesMore && late.Goal is null } };
        }).ToList();
    }

    /// <summary>The branches of the merged pull requests that were read, with when each was last merged. The list itself is asked: <see cref="WorkPiece.MergedBefore"/> keeps quiet where not every open one was read.</summary>
    internal static IReadOnlyDictionary<string, long> MergedBranches(GitHubWork github) =>
        github.Merged.Where(m => !m.FromFork).GroupBy(m => m.Branch, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(m => m.MergedAt), StringComparer.Ordinal);

    private static bool IsNotBegun(WorkPiece piece) => piece.Terminals.Count == 0 && piece.Backlog.Count > 0 && piece.Backlog.All(i => i.State is BacklogStates.Queued or BacklogStates.Entered or BacklogStates.Ready);

    private static WorkLate Of(WorkGoal? goal, IEnumerable<GitHubIssueRef> closes, long? startedAt, bool unread, UsualTime? usual, bool mergedRead, TimeZoneInfo zone, long now)
    {
        // The day the user set comes before the one GitHub has. A goal that is reached holds nothing to its day any more.
        if (goal is { State: GoalStates.Open } && GoalRules.Day(goal.DueOn) is { } day)
        {
            var over = EndOf(day, zone);
            return new WorkLate(now >= over ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Date, over, Goal: goal.Title);
        }
        if (closes.Where(i => i.DueAt is not null).MinBy(i => i.DueAt) is { DueAt: { } due } issue)
        {
            // GitHub keeps a milestone's date as an instant early on that day, in UTC.
            var over = EndOf(DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(due).UtcDateTime), zone);
            return new WorkLate(now >= over ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Date, over, Milestone: issue.Milestone);
        }
        if (usual is null) return new WorkLate(WorkLateStates.NoBasis, Missing: mergedRead ? WorkLateGaps.TooFewMerged : WorkLateGaps.MergedNotRead);
        if (startedAt is not { } start) return new WorkLate(WorkLateStates.NoBasis, Missing: unread ? WorkLateGaps.StartNotRead : WorkLateGaps.StartUnknown);
        var limit = start + usual.MostMs;
        return new WorkLate(now > limit ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Usual, limit, usual.Samples);
    }

    /// <summary>When a day is over in <paramref name="zone"/>, epoch ms. The day itself is still in time.</summary>
    internal static long EndOf(DateOnly day, TimeZoneInfo zone)
    {
        // The last day there is has no next one.
        if (day == DateOnly.MaxValue) return DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        var next = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        // Where the clock skips midnight, the day begins with the first time there is.
        while (zone.IsInvalidTime(next)) next = next.AddMinutes(15);
        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// The longest any one agent on it waited: two that waited at the same time held it up once. One that only its backlog item
    /// ties to the piece stands on another branch, and so does its waiting.
    /// </summary>
    private static long? Waited(WorkPiece piece, Func<string, long?> waited, long? startedAt, long now)
    {
        var known = piece.Terminals.Where(t => t.Agent is not null && t.By is not (WorkLinkProofs.Terminal or WorkLinkProofs.User)).Select(t => waited(t.ProcessId)).OfType<long>().ToList();
        if (known.Count == 0) return null;
        return startedAt is { } start ? Math.Min(known.Max(), now - start) : known.Max();
    }
}
