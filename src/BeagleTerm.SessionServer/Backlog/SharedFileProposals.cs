namespace BeagleTerm.SessionServer.Backlog;

/// <summary>A document that could be named as shared. <paramref name="Changes"/>: how many of main's commits within <see cref="SharedFileProposals.Within"/> changed it.</summary>
internal sealed record SharedFileProposal(SharedPath File, int Changes);

/// <summary>
/// Which documents main's history says should be shared files (<see cref="SharedFiles"/>). Pure, and only a proposal: what is shared no longer
/// makes a plan wrong, so the user decides. It counts changes over time and not the share of commits: a plan that names a document is out of
/// date after its next change, however many other commits there are. Only documents: two changes of one code file have to be compared.
/// </summary>
internal static class SharedFileProposals
{
    internal static readonly TimeSpan Within = TimeSpan.FromDays(7);
    /// <summary>
    /// Twice a day. The two design documents that held up nine items on 27 December 2026 had 25 and 36 changes in a week. One of them was
    /// in 6 of main's last 100 commits, so a share of the commits would not have found it.
    /// </summary>
    internal const int Least = 14;
    internal const int Most = 10;
    internal const string Merge = "Keep both changes.";

    /// <param name="commits">The paths each of main's commits within <see cref="Within"/> changed.</param>
    public static IReadOnlyList<SharedFileProposal> From(IEnumerable<IReadOnlyList<string>> commits, SharedFiles shared) =>
        [.. commits.SelectMany(paths => paths.Distinct(StringComparer.Ordinal)).Where(IsDocument)
            .GroupBy(p => p, StringComparer.Ordinal).Where(g => g.Count() >= Least && shared.Of(g.Key) is null)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(Most)
            .Select(g => new SharedFileProposal(new SharedPath(g.Key, Merge), g.Count()))];

    /// <summary>A .txt counts only under docs/: elsewhere it is as often a build's input (requirements.txt, CMakeLists.txt).</summary>
    private static bool IsDocument(string path) =>
        path.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).ToLowerInvariant() is ".md" or ".mdx" or ".rst" or ".adoc";
}
