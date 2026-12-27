namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Another branch on one of the commits that change. It goes to the new version of its commit, or, when nothing is left
/// of that one, of the nearest commit below it.
/// </summary>
/// <param name="From">The commit it is on.</param>
/// <param name="At">The commit whose new version it goes to; null for the new base itself.</param>
/// <param name="Elsewhere">It is open in another worktree, so it stays: its files there would no longer fit.</param>
/// <param name="Moves">What Apply does unless the user chooses otherwise.</param>
/// <param name="Gains">Commits it does not have now.</param>
/// <param name="Loses">Commits it has now that would only be above it. Those that nothing is left of do not count.</param>
public sealed record HistoryStackBranch(string Name, string From, string? At, bool Elsewhere, bool Moves, int Gains, int Loses);

/// <summary>A branch to move along, and the commit where the user saw it.</summary>
public sealed record HistoryStackMove(string Name, string From);

/// <summary>What became of a branch that was to move along.</summary>
public sealed record HistoryStackMoved(string Name, string Before, string After);

/// <summary>A branch of this repository.</summary>
internal sealed record HistoryBranchAt(string Name, string Hash, bool Elsewhere);

internal static class HistoryStack
{
    /// <param name="range">The commits of the branch as they are, oldest first.</param>
    /// <param name="kept">How many of them, from the oldest, stay the same commits.</param>
    /// <param name="made">The commits above those, oldest first, each as the ones it is made of.</param>
    public static IReadOnlyList<HistoryStackBranch> Place(
        IReadOnlyList<string> range, int kept, IReadOnlyList<IReadOnlyList<string>> made, IEnumerable<HistoryBranchAt> branches)
    {
        var place = range.Select((hash, i) => (hash, i)).ToDictionary(c => c.hash, c => c.i, StringComparer.Ordinal);
        List<IReadOnlyList<string>> after = [.. range.Take(kept).Select(h => (IReadOnlyList<string>)[h]), .. made];
        var step = after.SelectMany((from, i) => from.Select(hash => (hash, i))).ToDictionary(c => c.hash, c => c.i, StringComparer.Ordinal);

        var stack = new List<HistoryStackBranch>();
        foreach (var branch in branches)
        {
            if (!place.TryGetValue(branch.Hash, out var at) || at < kept) continue;
            var to = at;
            while (to >= 0 && !step.ContainsKey(range[to])) to--;
            var now = range.Take(at + 1).ToHashSet(StringComparer.Ordinal);
            var then = after.Take(to < 0 ? 0 : step[range[to]] + 1).SelectMany(from => from).ToHashSet(StringComparer.Ordinal);
            // One on the last commit is as often a copy the user made to be safe as a part of the stack.
            stack.Add(new HistoryStackBranch(branch.Name, branch.Hash, to < 0 ? null : range[to], branch.Elsewhere,
                !branch.Elsewhere && at < range.Count - 1, then.Except(now).Count(), now.Count(h => step.ContainsKey(h) && !then.Contains(h))));
        }
        return [.. stack.OrderBy(b => place[b.From]).ThenBy(b => b.Name, StringComparer.Ordinal)];
    }
}
