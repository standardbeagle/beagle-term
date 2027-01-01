namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// Where the work of one branch stands (statewalk model <c>branch-lifecycle</c>). There is no state for a branch that is gone with
/// its work: nothing in BeagleTerm may bring that about but a drop, which is on record (<see cref="BranchDrops"/>).
/// </summary>
internal enum BranchStanding
{
    /// <summary>Git or GitHub gave no answer to something that decides it. Never taken for merged, nor for nothing to lose.</summary>
    Untold,
    /// <summary>All of it is on main, or was merged by its pull request into whatever branch, and nothing is uncommitted.</summary>
    Merged,
    /// <summary>Somebody is at it, or was a short while ago.</summary>
    AtWork,
    /// <summary>A request is open, and moved a short while ago.</summary>
    Proposed,
    /// <summary>It has work that is not merged, and nobody sees to it.</summary>
    Leftover,
}

/// <summary>The request for a branch as the host of the repository tells it.</summary>
/// <param name="State"><c>open</c>, <c>merged</c> or <c>closed</c>.</param>
/// <param name="Draft">It is open, and its author does not offer it for merging yet.</param>
internal sealed record BranchRequest(int Number, string State, string? Url, DateTime? UpdatedAt, bool Draft = false);

/// <summary>What git says of one branch, or of a worktree without one. Null in a number: that could not be told.</summary>
/// <param name="Name">The branch, without <c>refs/heads/</c>; of a worktree on no branch: the commit it stands on.</param>
/// <param name="Local">It is a branch of this repository, not only one of the remote that was pushed from here.</param>
/// <param name="Remote">The remote it was pushed to from here; null: none.</param>
/// <param name="Worktree">Where it is checked out.</param>
/// <param name="Commits">Its commits whose work is not on the branch it ends on (<see cref="Target"/>).</param>
/// <param name="Uncommitted">Files changed or added in its worktree and not committed.</param>
/// <param name="ChangedAt">Its last commit, or a later change of a file in its worktree that is not committed.</param>
/// <param name="By">Who wrote its last commit.</param>
internal sealed record BranchFacts(string Name, string Tip, bool Local, string? Remote, string? Worktree, int? Commits, int? Uncommitted, DateTime ChangedAt, string By)
{
    public bool Detached { get; init; }
    /// <summary>When git was asked for <see cref="Uncommitted"/>; null: there is no worktree, or nobody asked.</summary>
    public DateTime? FilesAt { get; init; }
    /// <summary>The branch its work ends on, which <see cref="Commits"/> is counted against: its pull request's, else its item's; null: the repository's default.</summary>
    public string? Target { get; init; }
    /// <summary>The target as a sentence names it.</summary>
    public string TargetName => Target ?? "main";

    /// <summary>What the work of several lacks, in words: the one branch it is not on, or that it is not merged where they differ.</summary>
    public static string Lacking(IEnumerable<BranchFacts> branches) => branches.Select(b => b.TargetName).Distinct(StringComparer.Ordinal).Take(2).ToList() is [var one] ? "not on " + one : "not merged";
}

/// <summary>A branch, where its work stands, and what that was judged by.</summary>
/// <param name="Agent">Who was last seen on it, while or after its terminal ran; null: nobody BeagleTerm knows.</param>
internal sealed record BranchWork(BranchFacts Facts, BranchRequest? Request, bool RequestTold, string? Agent, BranchStanding Standing);

/// <summary>The one rule for where a branch stands. Pure.</summary>
internal static class BranchRule
{
    public static readonly TimeSpan DefaultQuiet = TimeSpan.FromHours(24);

    /// <param name="atWork">A running agent, or an item of the backlog that is about to start, is on it.</param>
    public static BranchStanding Weigh(BranchFacts facts, BranchRequest? request, bool atWork, DateTime now, TimeSpan quiet)
    {
        if (facts is { Commits: 0, Uncommitted: 0 }) return BranchStanding.Merged;
        if (atWork) return BranchStanding.AtWork;
        // Work that is known of settles it, whatever else could not be told.
        if (facts is not ({ Commits: > 0 } or { Uncommitted: > 0 })) return BranchStanding.Untold;
        if (now - facts.ChangedAt < quiet) return request is { State: "open" } ? BranchStanding.Proposed : BranchStanding.AtWork;
        // An open request nobody has touched for as long is no more on its way than a branch without one.
        return request is { State: "open", UpdatedAt: var moved } && (moved is null || now - moved < quiet) ? BranchStanding.Proposed : BranchStanding.Leftover;
    }
}
