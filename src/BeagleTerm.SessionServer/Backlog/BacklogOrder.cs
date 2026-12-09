namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What is paused: everything (<see cref="Global"/>) and/or named projects.</summary>
internal sealed record BacklogPause(bool Global, IReadOnlySet<string> Projects)
{
    public static readonly BacklogPause None = new(false, new HashSet<string>(StringComparer.Ordinal));

    public bool Blocks(string project) => Global || Projects.Contains(project);
}

/// <summary>
/// The backlog's ordering and fairness rule (DESIGN.md §3), pure so it is tested without a clock or a store.
///
/// <para>
/// Within a project: priority first (urgent, high, normal, low), then the user's order (<see cref="BacklogItem.Rank"/>),
/// then age. Across projects: the highest-priority head wins; among heads of equal priority, the project that started
/// something least recently goes next (round robin by last start), so one project with fifty items cannot starve
/// another with one.
/// </para>
/// </summary>
internal static class BacklogOrder
{
    public const double RankStep = 1024;

    public static IOrderedEnumerable<BacklogItem> WithinProject(IEnumerable<BacklogItem> items) => items
        .OrderByDescending(i => BacklogPriority.Weight(i.Priority))
        .ThenBy(i => i.Rank)
        .ThenBy(i => i.CreatedAt)
        .ThenBy(i => i.Id, StringComparer.Ordinal);

    /// <summary>A queued item that may start now: not paused, not held back after a failed start.</summary>
    public static bool IsEligible(BacklogItem i, BacklogPause pause, DateTime now) =>
        i.State == BacklogStates.Queued && !pause.Blocks(i.Project) && (i.NotBefore is null || i.NotBefore <= now);

    /// <summary>The next item to start, or null when nothing is eligible.</summary>
    public static BacklogItem? Next(IEnumerable<BacklogItem> items, BacklogPause pause,
        IReadOnlyDictionary<string, DateTime> lastStartByProject, DateTime now)
    {
        var heads = items.Where(i => IsEligible(i, pause, now))
            .GroupBy(i => i.Project, StringComparer.Ordinal)
            .Select(g => WithinProject(g).First())
            .ToList();
        if (heads.Count == 0) return null;
        return heads
            .OrderByDescending(h => BacklogPriority.Weight(h.Priority))
            .ThenBy(h => lastStartByProject.TryGetValue(h.Project, out var t) ? t : DateTime.MinValue)
            .ThenBy(h => h.CreatedAt)
            .ThenBy(h => h.Id, StringComparer.Ordinal)
            .First();
    }

    /// <summary>A new item's rank: after everything of its project and priority.</summary>
    public static double RankAtEnd(IEnumerable<BacklogItem> items, string project) =>
        items.Where(i => i.Project == project).Select(i => i.Rank).DefaultIfEmpty(0).Max() + RankStep;

    public static double RankAtTop(IEnumerable<BacklogItem> items, string project) =>
        items.Where(i => i.Project == project).Select(i => i.Rank).DefaultIfEmpty(0).Min() - RankStep;

    /// <summary>
    /// The rank that puts an item just above <paramref name="target"/> (in <paramref name="target"/>'s priority band):
    /// halfway to the item before it, or a step above when it is first. Null when the gap has run out and the band
    /// must be re-spaced first (<see cref="Respace"/>).
    /// </summary>
    public static double? RankBefore(IEnumerable<BacklogItem> items, BacklogItem target, string movingId)
    {
        var band = WithinProject(items.Where(i => i.Project == target.Project && i.Priority == target.Priority && i.Id != movingId)).ToList();
        var at = band.FindIndex(i => i.Id == target.Id);
        if (at <= 0) return target.Rank - RankStep;
        var prev = band[at - 1].Rank;
        var mid = (prev + target.Rank) / 2;
        return mid > prev && mid < target.Rank ? mid : null;
    }

    /// <summary>Even ranks for one project's band, in its current order.</summary>
    public static IReadOnlyList<BacklogItem> Respace(IEnumerable<BacklogItem> band) =>
        WithinProject(band).Select((i, n) => i with { Rank = (n + 1) * RankStep }).ToList();
}
