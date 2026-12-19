using BeagleTerm.SessionServer.Projects;

namespace BeagleTerm.SessionServer.SmartCd;

/// <summary>Where a candidate came from.</summary>
internal static class SmartCdSources
{
    /// <summary>The host's own zoxide database.</summary>
    internal const string Zoxide = "zoxide";
    /// <summary>The daemon's built-in frecency record (<see cref="FrecencyStore"/>).</summary>
    internal const string Frecency = "frecency";
    /// <summary>A checkout of a project the daemon knows (<see cref="ProjectRegistry"/>).</summary>
    internal const string Project = "project";
}

/// <summary>One directory a <c>cd</c> could mean.</summary>
/// <param name="Path">The directory, spelled as its host spells it.</param>
/// <param name="Source">See <see cref="SmartCdSources"/>.</param>
/// <param name="Score">Frecency score where one is known; 0 otherwise.</param>
/// <param name="Project">The project's name, for a project checkout.</param>
/// <param name="Host">The host the directory is on; null for this one.</param>
/// <param name="HostLabel">What the user calls that host; null for this one.</param>
/// <param name="LastActive">When the checkout was last active, for a project checkout (orders near-equal ones).</param>
internal sealed record SmartCdCandidate(
    string Path,
    string Source,
    double Score,
    string? Project = null,
    string? Host = null,
    string? HostLabel = null,
    DateTime? LastActive = null)
{
    internal bool IsLocal => Host is null;
}

/// <summary>What a <c>cd</c> should do.</summary>
internal enum SmartCdVerdict
{
    /// <summary>One clear winner: go there (<see cref="SmartCdResolution.Target"/>).</summary>
    Go,
    /// <summary>Near-equal matches, or the user asked to choose: show <see cref="SmartCdResolution.Candidates"/>.</summary>
    Pick,
    /// <summary>Nothing matches: the plain <c>cd</c> error stands.</summary>
    None,
}

internal sealed record SmartCdResolution(SmartCdVerdict Verdict, SmartCdCandidate? Target, IReadOnlyList<SmartCdCandidate> Candidates)
{
    internal static readonly SmartCdResolution Nothing = new(SmartCdVerdict.None, null, []);
}

/// <summary>
/// What the words after <c>cd</c> mean, decided once, here (docs/features/smart-cd.md). The shell only runs the plain
/// <c>cd</c> first — an existing path is never redirected — and asks this when that failed. The order:
/// <list type="number">
/// <item>a project whose NAME is exactly the one word typed, when that names one project: its checkouts (every
/// worktree and the main tree). One checkout, or one the user visits clearly more than the rest
/// (<see cref="ClearWinnerRatio"/>), is gone to; near-equal ones are offered to choose from;</item>
/// <item>the host's frecency matches (zoxide's, else the built-in record): the best one, as <c>z</c> does;</item>
/// <item>projects whose name or checkout path matches the words: one is gone to, several are offered;</item>
/// </list>
/// <c>zi</c> / <c>cd -i</c> always offers everything that matched, best first.
/// </summary>
internal static class SmartCdResolver
{
    /// <summary>How many choices a picker shows.</summary>
    internal const int MaxChoices = 9;

    /// <summary>A checkout wins outright when its score is at least this many times every other one's.</summary>
    internal const double ClearWinnerRatio = 2.0;

    /// <summary>Decides from facts already gathered (pure: what the tests drive).</summary>
    /// <param name="words">The keywords typed (never empty for a lookup; empty lists everything for a picker).</param>
    /// <param name="frecency">The host's frecency matches for <paramref name="words"/>, best first.</param>
    /// <param name="frecencyScoreOf">The host's frecency score of a directory (0 when unknown), for ranking checkouts.</param>
    /// <param name="projects">The projects to consider, each with the host it is on (null for this one).</param>
    /// <param name="interactive">The user asked to choose (<c>zi</c>, <c>cd -i</c>).</param>
    /// <param name="usable">Whether a project checkout may be offered: one of this host that no longer exists, or the
    /// directory the user is already in, may not.</param>
    internal static SmartCdResolution Decide(
        IReadOnlyList<string> words,
        IReadOnlyList<SmartCdCandidate> frecency,
        Func<SmartCdCandidate, double> frecencyScoreOf,
        IReadOnlyList<(ProjectEntry Entry, string? Host, string? HostLabel)> projects,
        bool interactive,
        Func<SmartCdCandidate, bool>? usable = null)
    {
        usable ??= static _ => true;
        var exact = words.Count == 1 ? ExactProject(words[0], projects, frecencyScoreOf, usable) : [];
        var fuzzy = FuzzyProjects(words, projects, frecencyScoreOf, usable);

        if (interactive)
        {
            var all = Dedupe(exact.Concat(frecency).Concat(fuzzy)).Take(MaxChoices).ToList();
            return all.Count == 0 ? SmartCdResolution.Nothing : new SmartCdResolution(SmartCdVerdict.Pick, null, all);
        }

        if (exact.Count > 0) return Choose(exact);
        if (frecency.Count > 0) return new SmartCdResolution(SmartCdVerdict.Go, frecency[0], frecency.Take(MaxChoices).ToList());
        if (fuzzy.Count > 0) return Choose(fuzzy);
        return SmartCdResolution.Nothing;
    }

    /// <summary>One candidate, or one clearly ahead, is gone to; otherwise the user chooses.</summary>
    private static SmartCdResolution Choose(IReadOnlyList<SmartCdCandidate> ranked)
    {
        var shown = ranked.Take(MaxChoices).ToList();
        if (ranked.Count == 1) return new SmartCdResolution(SmartCdVerdict.Go, ranked[0], shown);
        var best = ranked[0];
        var runnerUp = ranked[1];
        if (best.Score > 0 && best.Score >= ClearWinnerRatio * runnerUp.Score)
            return new SmartCdResolution(SmartCdVerdict.Go, best, shown);
        return new SmartCdResolution(SmartCdVerdict.Pick, null, shown);
    }

    /// <summary>The checkouts of the one project named exactly <paramref name="word"/>, best first.</summary>
    private static List<SmartCdCandidate> ExactProject(string word,
        IReadOnlyList<(ProjectEntry Entry, string? Host, string? HostLabel)> projects, Func<SmartCdCandidate, double> scoreOf,
        Func<SmartCdCandidate, bool> usable)
    {
        var named = projects.Where(p => string.Equals(p.Entry.Name, word, StringComparison.OrdinalIgnoreCase)).ToList();
        // The same repository on several hosts is one project (an origin key is the same everywhere); two different
        // repositories that happen to share a name are offered side by side, which Choose does when neither leads.
        return Rank(named.SelectMany(p => CheckoutsOf(p.Entry, p.Host, p.HostLabel)).Where(usable), scoreOf);
    }

    /// <summary>Projects whose name contains every word, or one of whose checkouts matches them as zoxide would.</summary>
    private static List<SmartCdCandidate> FuzzyProjects(IReadOnlyList<string> words,
        IReadOnlyList<(ProjectEntry Entry, string? Host, string? HostLabel)> projects, Func<SmartCdCandidate, double> scoreOf,
        Func<SmartCdCandidate, bool> usable)
    {
        if (words.Count == 0) return Rank(projects.SelectMany(p => CheckoutsOf(p.Entry, p.Host, p.HostLabel)).Where(usable), scoreOf);
        var lowered = words.Select(w => w.ToLowerInvariant()).ToArray();
        var hits = new List<SmartCdCandidate>();
        foreach (var (entry, host, label) in projects)
        {
            var nameHit = lowered.All(w => entry.Name.Contains(w, StringComparison.OrdinalIgnoreCase));
            foreach (var c in CheckoutsOf(entry, host, label))
                if ((nameHit || FrecencyStore.Matches(c.Path, lowered)) && usable(c)) hits.Add(c);
        }
        return Rank(hits, scoreOf);
    }

    private static IEnumerable<SmartCdCandidate> CheckoutsOf(ProjectEntry e, string? host, string? label)
    {
        var roots = e.Checkouts.Select(c => (c.Root, (DateTime?)c.LastActive)).ToList();
        if (roots.Count == 0 && (e.Folder ?? e.MainRoot) is { } only) roots.Add((only, e.LastActive));
        return roots.Where(r => !string.IsNullOrEmpty(r.Root))
            .Select(r => new SmartCdCandidate(r.Root, SmartCdSources.Project, 0, e.Name, host, label, r.Item2));
    }

    private static List<SmartCdCandidate> Rank(IEnumerable<SmartCdCandidate> candidates, Func<SmartCdCandidate, double> scoreOf) =>
        Dedupe(candidates.Select(c => c with { Score = scoreOf(c) }))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.IsLocal ? 0 : 1)
            .ThenByDescending(c => c.LastActive ?? DateTime.MinValue)
            .ThenBy(c => c.Path, StringComparer.Ordinal)
            .ToList();

    private static IEnumerable<SmartCdCandidate> Dedupe(IEnumerable<SmartCdCandidate> candidates)
    {
        var seen = new HashSet<(string?, string)>();
        foreach (var c in candidates)
            if (seen.Add((c.Host, c.Path.TrimEnd('/', '\\')))) yield return c;
    }
}
