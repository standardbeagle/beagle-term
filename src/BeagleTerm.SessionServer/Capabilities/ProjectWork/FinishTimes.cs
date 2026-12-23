using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// When work is likely to merge, measured on what the repository merged: how long each of its last pull requests took from
/// its start to its merge, waiting for people included. Work that is open is compared with those that took longer than it
/// has been open already, since the others say nothing about it any more. Too few to compare with is an answer, not a guess.
/// </summary>
internal static class FinishTimes
{
    internal const int MinSamples = 3;

    /// <summary>The repository's usual time; null below <see cref="MinSamples"/> merged pull requests.</summary>
    public static UsualTime? Usual(GitHubWork github)
    {
        var took = Took(github);
        return took.Count < MinSamples ? null : new UsualTime(took.Count, At(took, 0.5), At(took, 0.8));
    }

    /// <summary>The pieces, those with an open pull request with their <see cref="WorkPiece.Finish"/>.</summary>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, long now)
    {
        var took = Took(github);
        var started = github.PullRequests.ToDictionary(p => p.Number, p => StartOf(p.FirstCommitAt, p.CreatedAt));
        return pieces.Select(p => p.PullRequests.Count == 0 ? p
            : p with { Finish = Of(took, p.PullRequests.Select(x => started.GetValueOrDefault(x.Number)).Min(), now) }).ToList();
    }

    private static WorkFinish Of(List<long> took, long? startedAt, long now)
    {
        if (startedAt is not { } start || start > now || took.Count < MinSamples) return new WorkFinish(WorkFinishStates.NoBasis, startedAt);
        var longer = took.Where(t => t > now - start).ToList();
        return longer.Count < MinSamples ? new WorkFinish(WorkFinishStates.LongerThanUsual, start, longer.Count)
            : new WorkFinish(WorkFinishStates.Estimated, start, longer.Count, start + At(longer, 0.5), start + At(longer, 0.8));
    }

    /// <summary>
    /// Its first commit, or its opening where that was earlier: a rebase or an amend dates the commit anew, and the work
    /// is no younger for it. Null where the first commit is not known.
    /// </summary>
    private static long? StartOf(long? firstCommitAt, long createdAt) => firstCommitAt is { } first ? Math.Min(first, createdAt) : null;

    /// <summary>Shortest first. A merge dated before its start (a clock that was off) measures nothing.</summary>
    private static List<long> Took(GitHubWork github) =>
        github.Merged.Select(m => m.MergedAt - StartOf(m.FirstCommitAt, m.CreatedAt)).OfType<long>().Where(took => took >= 0).Order().ToList();

    /// <summary>The time within which this share of them was done: always one that was measured.</summary>
    private static long At(List<long> sorted, double share) => sorted[(int)Math.Ceiling(share * sorted.Count) - 1];
}
