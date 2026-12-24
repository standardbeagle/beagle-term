using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Whether work is late: past its own date where it has one, else open longer than eight in ten of what the repository
/// merged before took (<see cref="FinishTimes.Usual"/>). Time it waited for the user counts in both, for this piece as for
/// the merged ones, and is said beside the verdict. Too little to compare with is an answer, not a guess.
/// </summary>
internal static class LateWork
{
    /// <summary>The pieces with their finish times (<see cref="FinishTimes.With"/>), each with its <see cref="WorkPiece.Late"/> where there is something to judge it by.</summary>
    /// <param name="zone">The reader's: a date is over when its day is over for them.</param>
    /// <param name="waited">How long a terminal has waited for the user on what it is on now; null where that is not known.</param>
    /// <param name="now">Epoch ms.</param>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, TimeZoneInfo zone, Func<string, long?> waited, long now)
    {
        var usual = FinishTimes.Usual(github);
        var closes = github.PullRequests.ToDictionary(p => p.Number, p => p.Closes);
        return pieces.Select(p => p with
        {
            Late = Of(p, p.PullRequests.SelectMany(x => closes.GetValueOrDefault(x.Number) ?? []), usual, zone, now) is { } late
                ? late with { WaitedMs = Waited(p, waited, now) } : null,
        }).ToList();
    }

    private static WorkLate? Of(WorkPiece piece, IEnumerable<GitHubIssueRef> closes, UsualTime? usual, TimeZoneInfo zone, long now)
    {
        if (closes.Where(i => i.DueAt is not null).MinBy(i => i.DueAt) is { DueAt: { } due } issue)
        {
            var over = EndOfDay(due, zone);
            return new WorkLate(now >= over ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Date, over, Milestone: issue.Milestone);
        }
        // Without a pull request nothing measured applies, as for the finish time; work in line has not even begun.
        if (piece.Finish is not { } finish) return null;
        if (usual is null || finish.StartedAt is not { } start || start > now) return new WorkLate(WorkLateStates.NoBasis);
        var limit = start + usual.MostMs;
        return new WorkLate(now > limit ? WorkLateStates.Late : WorkLateStates.InTime, WorkLateBases.Usual, limit, usual.Samples);
    }

    /// <summary>GitHub keeps a milestone's date as an instant early on that day, in UTC. The day itself is still in time.</summary>
    private static long EndOfDay(long dueAt, TimeZoneInfo zone)
    {
        var next = DateTimeOffset.FromUnixTimeMilliseconds(dueAt).UtcDateTime.Date.AddDays(1);
        // Where the clock skips midnight, the day begins with the first time there is.
        while (zone.IsInvalidTime(next)) next = next.AddMinutes(15);
        return new DateTimeOffset(next, zone.GetUtcOffset(next)).ToUnixTimeMilliseconds();
    }

    /// <summary>The longest any one agent on it waited: two that waited at the same time held it up once.</summary>
    private static long? Waited(WorkPiece piece, Func<string, long?> waited, long now)
    {
        var known = piece.Terminals.Where(t => t.Agent is not null).Select(t => waited(t.ProcessId)).OfType<long>().ToList();
        if (known.Count == 0) return null;
        return piece.Finish?.StartedAt is { } start && start <= now ? Math.Min(known.Max(), now - start) : known.Max();
    }
}
