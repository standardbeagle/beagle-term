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
    /// <summary>A folder of that name in a directory above the current one (<see cref="SmartCdFoldersAbove"/>).</summary>
    internal const string Above = "folder above";
}

/// <summary>Another host a directory is on, as the window reaches it (what its console would target).</summary>
/// <param name="Key">The window's connection key for the host.</param>
/// <param name="Kind">The transport kind (<c>wsl</c>, <c>workspace</c>, <c>local</c>).</param>
/// <param name="Uri">The URI the window connects it by.</param>
/// <param name="Label">What the user calls it.</param>
internal sealed record SmartCdHost(string Key, string Kind, string? Uri, string Label);

/// <summary>One directory a <c>cd</c> could mean.</summary>
/// <param name="Path">The directory, spelled as its host spells it.</param>
/// <param name="Source">See <see cref="SmartCdSources"/>.</param>
/// <param name="Score">Frecency score where one is known; 0 otherwise.</param>
/// <param name="Project">The project's name, for a project checkout.</param>
/// <param name="Host">The host the directory is on; null for this one.</param>
/// <param name="LastActive">When the checkout was last active, for a project checkout (orders near-equal ones).</param>
internal sealed record SmartCdCandidate(
    string Path,
    string Source,
    double Score,
    string? Project = null,
    SmartCdHost? Host = null,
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
/// (<see cref="ClearWinnerRatio"/>), is gone to; near-equal ones are offered to choose from. One checked out only on
/// other hosts comes after a folder of that name above: a <c>cd</c> leaves this host only when nothing here is meant;</item>
/// <item>a folder of exactly that name in a directory above the current one, the nearest: it is found by where the user
/// is, so it means the same however often anything was visited, and a visited folder of the same name elsewhere does not
/// take its place. One directly below the root (<c>/tmp</c>, <c>/bin</c>) is above every directory, so there alone the
/// best frecency match goes first when it has exactly that name, and so does another host's project;</item>
/// <item>the host's frecency matches (zoxide's, else the built-in record): the best one, as <c>z</c> does;</item>
/// <item>projects whose name or checkout path matches the words: one is gone to, several are offered;</item>
/// <item>other hosts' frecency matches (relayed by the window): one clearly ahead is gone to, else offered.</item>
/// </list>
/// Projects are every host's the window reaches (one repository checked out on two hosts is one project with
/// checkouts on both), each checkout scored by its own host's frecency: the same project on two hosts with neither
/// clearly more visited is offered, never guessed. A target on another host is gone to by retargeting the console.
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
    /// <param name="otherHostsFrecency">Other hosts' frecency matches, the last resort.</param>
    /// <param name="above">The folders the word names in the directories above, nearest first.</param>
    internal static SmartCdResolution Decide(
        IReadOnlyList<string> words,
        IReadOnlyList<SmartCdCandidate> frecency,
        Func<SmartCdCandidate, double> frecencyScoreOf,
        IReadOnlyList<(ProjectEntry Entry, SmartCdHost? Host)> projects,
        bool interactive,
        Func<SmartCdCandidate, bool>? usable = null,
        IReadOnlyList<SmartCdCandidate>? otherHostsFrecency = null,
        IReadOnlyList<SmartCdCandidate>? above = null)
    {
        above ??= [];
        otherHostsFrecency ??= [];
        usable ??= static _ => true;
        var exact = words.Count == 1 ? ExactProject(words[0], projects, frecencyScoreOf, usable) : [];
        var fuzzy = FuzzyProjects(words, projects, frecencyScoreOf, usable);

        var aboveFirst = AboveGoesFirst(above, exact);
        if (interactive)
        {
            var all = Dedupe((aboveFirst ? above.Concat(exact) : exact.Concat(above)).Concat(frecency).Concat(fuzzy).Concat(otherHostsFrecency.OrderByDescending(c => c.Score)))
                .Take(MaxChoices).ToList();
            return all.Count == 0 ? SmartCdResolution.Nothing : new SmartCdResolution(SmartCdVerdict.Pick, null, all);
        }

        if (exact.Count > 0 && !aboveFirst) return Choose(exact);
        if (above.Count > 0 && !YieldsToVisited(above[0], words[0], frecency)) return GoAbove(above);
        if (frecency.Count > 0) return new SmartCdResolution(SmartCdVerdict.Go, frecency[0], frecency.Take(MaxChoices).ToList());
        if (fuzzy.Count > 0) return Choose(fuzzy);
        if (otherHostsFrecency.Count > 0)
            return Choose(Dedupe(otherHostsFrecency).OrderByDescending(c => c.Score).ToList());
        return SmartCdResolution.Nothing;
    }

    /// <summary>
    /// The answer when the folders above settle it alone, whatever was visited and whatever other hosts have; else null.
    /// The same rule as <see cref="Decide"/>, asked before the slower facts are gathered.
    /// </summary>
    internal static SmartCdResolution? FolderAboveDecides(IReadOnlyList<string> words, IReadOnlyList<SmartCdCandidate> above,
        IReadOnlyList<(ProjectEntry Entry, SmartCdHost? Host)> localProjects, Func<SmartCdCandidate, bool> usable) =>
        words.Count == 1 && AboveGoesFirst(above, ExactProject(words[0], localProjects, static _ => 0, usable)) ? GoAbove(above) : null;

    /// <summary>Whether the nearest folder above goes ahead of the projects of that name: none is checked out here, and
    /// the folder is not one directly below the root.</summary>
    private static bool AboveGoesFirst(IReadOnlyList<SmartCdCandidate> above, IReadOnlyList<SmartCdCandidate> exact) =>
        above.Count > 0 && !SmartCdFoldersAbove.IsBelowRoot(above[0].Path) && !exact.Any(c => c.IsLocal);

    private static SmartCdResolution GoAbove(IReadOnlyList<SmartCdCandidate> above) =>
        new(SmartCdVerdict.Go, above[0], above.Take(MaxChoices).ToList());

    /// <summary>A folder directly below the root is above every directory: a visited one of exactly the name goes first.</summary>
    private static bool YieldsToVisited(SmartCdCandidate above, string word, IReadOnlyList<SmartCdCandidate> frecency) =>
        frecency.Count > 0 && SmartCdFoldersAbove.IsBelowRoot(above.Path)
        && Path.GetFileName(frecency[0].Path.TrimEnd('/', '\\')).Equals(word, StringComparison.OrdinalIgnoreCase);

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
        IReadOnlyList<(ProjectEntry Entry, SmartCdHost? Host)> projects, Func<SmartCdCandidate, double> scoreOf,
        Func<SmartCdCandidate, bool> usable)
    {
        var named = projects.Where(p => string.Equals(p.Entry.Name, word, StringComparison.OrdinalIgnoreCase)).ToList();
        // The same repository on several hosts is one project (an origin key is the same everywhere); two different
        // repositories that happen to share a name are offered side by side, which Choose does when neither leads.
        return Rank(named.SelectMany(p => CheckoutsOf(p.Entry, p.Host)).Where(usable), scoreOf);
    }

    /// <summary>Projects whose name contains every word, or one of whose checkouts matches them as zoxide would.</summary>
    private static List<SmartCdCandidate> FuzzyProjects(IReadOnlyList<string> words,
        IReadOnlyList<(ProjectEntry Entry, SmartCdHost? Host)> projects, Func<SmartCdCandidate, double> scoreOf,
        Func<SmartCdCandidate, bool> usable)
    {
        if (words.Count == 0) return Rank(projects.SelectMany(p => CheckoutsOf(p.Entry, p.Host)).Where(usable), scoreOf);
        var lowered = words.Select(w => w.ToLowerInvariant()).ToArray();
        var hits = new List<SmartCdCandidate>();
        foreach (var (entry, host) in projects)
        {
            var nameHit = lowered.All(w => entry.Name.Contains(w, StringComparison.OrdinalIgnoreCase));
            foreach (var c in CheckoutsOf(entry, host))
                if ((nameHit || FrecencyStore.Matches(c.Path, lowered)) && usable(c)) hits.Add(c);
        }
        return Rank(hits, scoreOf);
    }

    private static IEnumerable<SmartCdCandidate> CheckoutsOf(ProjectEntry e, SmartCdHost? host)
    {
        var roots = e.Checkouts.Select(c => (c.Root, (DateTime?)c.LastActive)).ToList();
        if (roots.Count == 0 && (e.Folder ?? e.MainRoot) is { } only) roots.Add((only, e.LastActive));
        return roots.Where(r => !string.IsNullOrEmpty(r.Root))
            .Select(r => new SmartCdCandidate(r.Root, SmartCdSources.Project, 0, e.Name, host, r.Item2));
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
        var here = new HashSet<string>(FrecencyStore.PathComparer); // this host's names, as its file system compares them
        var elsewhere = new HashSet<(string, string)>();
        foreach (var c in candidates)
        {
            var path = c.Path.TrimEnd('/', '\\');
            if (c.Host is { } host ? elsewhere.Add((host.Key, path)) : here.Add(path)) yield return c;
        }
    }
}
