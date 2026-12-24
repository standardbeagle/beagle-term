using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Whether work is late: past its own date where it has one, else open longer than eight in ten of what the repository
/// merged before took (<see cref="FinishTimes.Usual"/>). Time it waited for the user counts in both, for this piece as for
/// the merged ones, and is said beside the verdict. Too little to compare with is an answer, not a guess.
/// </summary>
internal static class LateWork
{
    /// <summary>The pieces with their finish times (<see cref="FinishTimes.With"/>), each that has begun and is not merged with its <see cref="WorkPiece.Late"/>.</summary>
    /// <param name="startOf">When the work on a branch without a pull request began; null where that is not known.</param>
    /// <param name="zone">The reader's: a date is over when its day is over for them.</param>
    /// <param name="waited">How long a terminal has waited for the user on what it is on now; null where that is not known.</param>
    /// <param name="now">Epoch ms.</param>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, Func<string, long?> startOf, TimeZoneInfo zone,
        Func<string, long?> waited, long now)
    {
        var usual = FinishTimes.Usual(github);
        var closes = github.PullRequests.ToDictionary(p => p.Number, p => p.Closes);
        // Asked of the merged list itself: MergedBefore keeps quiet where not every open pull request was read.
        var merged = github.Merged.Where(m => !m.FromFork).Select(m => m.Branch).ToHashSet(StringComparer.Ordinal);
        return pieces.Select(p =>
        {
            if (p.PullRequests.Count == 0 && (IsNotBegun(p) || (p.Branch is { } branch && merged.Contains(branch)))) return p;
            var start = p.PullRequests.Count > 0 ? p.Finish?.StartedAt : p.Branch is { } own ? startOf(own) : null;
            // A clock that was off says nothing.
            if (start > now) start = null;
            var late = Of(p.PullRequests.SelectMany(x => closes.GetValueOrDefault(x.Number) ?? []), start, usual, zone, now);
            return p with { Late = late with { WaitedMs = Waited(p, waited, start, now) } };
        }).ToList();
    }

    private static bool IsNotBegun(WorkPiece piece) => piece.Terminals.Count == 0 && piece.Backlog.Count > 0 && piece.Backlog.All(i => i.State == BacklogStates.Queued);

    private static WorkLate Of(IEnumerable<GitHubIssueRef> closes, long? startedAt, UsualTime? usual, TimeZoneInfo zone, long now)
    {
        if (closes.Where(i => i.DueAt is not null).MinBy(i => i.DueAt) is { DueAt: { } due } issue)
        {
            var over = EndOfDay(due, zone);
            return new WorkLate(now >= over ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Date, over, Milestone: issue.Milestone);
        }
        if (usual is null) return new WorkLate(WorkLateStates.NoBasis, Missing: WorkLateGaps.TooFewMerged);
        if (startedAt is not { } start) return new WorkLate(WorkLateStates.NoBasis, Missing: WorkLateGaps.StartUnknown);
        var limit = start + usual.MostMs;
        return new WorkLate(now > limit ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Usual, limit, usual.Samples);
    }

    /// <summary>GitHub keeps a milestone's date as an instant early on that day, in UTC. The day itself is still in time.</summary>
    private static long EndOfDay(long dueAt, TimeZoneInfo zone)
    {
        // Midnight in the reader's zone, not in UTC: a time marked as UTC takes no other offset.
        var next = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(dueAt).UtcDateTime).AddDays(1).ToDateTime(TimeOnly.MinValue);
        // Where the clock skips midnight, the day begins with the first time there is.
        while (zone.IsInvalidTime(next)) next = next.AddMinutes(15);
        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUnixTimeMilliseconds();
    }

    /// <summary>The longest any one agent on it waited: two that waited at the same time held it up once.</summary>
    private static long? Waited(WorkPiece piece, Func<string, long?> waited, long? startedAt, long now)
    {
        var known = piece.Terminals.Where(t => t.Agent is not null).Select(t => waited(t.ProcessId)).OfType<long>().ToList();
        if (known.Count == 0) return null;
        return startedAt is { } start ? Math.Min(known.Max(), now - start) : known.Max();
    }
}
