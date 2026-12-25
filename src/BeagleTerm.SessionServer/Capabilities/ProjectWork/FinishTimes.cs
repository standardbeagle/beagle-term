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
    /// <param name="merges">When each branch was last merged, as far as that is known (<see cref="WorkSightings.Merges"/>).</param>
    public static IReadOnlyList<WorkPiece> With(IReadOnlyList<WorkPiece> pieces, GitHubWork github, IReadOnlyDictionary<string, long> merges, long now)
    {
        var took = Took(github);
        var started = github.PullRequests.ToDictionary(p => p.Number, p => StartOf(p.FirstCommitAt, p.CreatedAt, p.FromFork ? null
            : Later(MergeBefore(github, p.Branch, p.CreatedAt), merges.TryGetValue(p.Branch, out var at) && at <= p.CreatedAt ? at : null)));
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
    /// Its first commit, or its opening where that was earlier: another commit can have become the first one since, and the work
    /// is no younger for it. Null where the first commit is not known.
    /// <para>
    /// After a squash merge the branch still has the commits it had, so a pull request from the same branch again begins with
    /// them. That work is done: this one began no earlier than that merge.
    /// </para>
    /// </summary>
    /// <param name="mergedBefore">When its branch was last merged before it was opened; null where it was not.</param>
    private static long? StartOf(long? firstCommitAt, long createdAt, long? mergedBefore) =>
        firstCommitAt is { } first ? Later(Math.Min(first, createdAt), mergedBefore) : null;

    private static long? Later(long? one, long? other) => one is null || other > one ? other : one;

    private static long? MergeBefore(GitHubWork github, string branch, long createdAt) =>
        github.Merged.Where(m => !m.FromFork && m.Branch == branch && m.MergedAt <= createdAt).Max(m => (long?)m.MergedAt);

    /// <summary>Shortest first. A merge dated before its start (a clock that was off) measures nothing.</summary>
    private static List<long> Took(GitHubWork github) =>
        github.Merged.Select(m => m.MergedAt - StartOf(m.FirstCommitAt, m.CreatedAt, m.FromFork ? null : MergeBefore(github, m.Branch, m.CreatedAt))).OfType<long>().Where(took => took >= 0).Order().ToList();

    /// <summary>The time within which this share of them was done: always one that was measured.</summary>
    private static long At(List<long> sorted, double share) => sorted[(int)Math.Ceiling(share * sorted.Count) - 1];
}
