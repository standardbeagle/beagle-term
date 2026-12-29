using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>What is paused: everything (<see cref="Global"/>) and/or named projects.</summary>
/// <param name="Leftovers">
/// Projects with work that is not on main and that nobody brings there: only the items that settle it start. Never saved; it follows from
/// the branches (<see cref="Branches.BranchLedger"/>).
/// </param>
internal sealed record BacklogPause(bool Global, IReadOnlySet<string> Projects, IReadOnlySet<string>? Leftovers = null)
{
    public static readonly BacklogPause None = new(false, new HashSet<string>(StringComparer.Ordinal));

    public bool Blocks(string project) => Global || Projects.Contains(project);

    public bool Blocks(BacklogItem item) => Blocks(item.Project) || !item.IsBranchSettler && Leftovers?.Contains(item.Project) == true;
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

    /// <summary>An item that may start now: not paused, not held back after a failed start.</summary>
    public static bool IsEligible(BacklogItem i, BacklogPause pause, DateTime now) =>
        i.MayStart && !pause.Blocks(i) && (i.NotBefore is null || i.NotBefore <= now);

    /// <summary>The next item to start, or null when nothing is eligible.</summary>
    public static BacklogItem? Next(IEnumerable<BacklogItem> items, BacklogPause pause,
        IReadOnlyDictionary<string, DateTime> lastStartByProject, DateTime now)
    {
        var eligible = items.Where(i => IsEligible(i, pause, now)).ToList();
        if (AskedFirst(eligible).FirstOrDefault() is { } asked) return asked;
        var heads = eligible
            .GroupBy(i => i.Project, StringComparer.Ordinal)
            .Select(g => WithinProject(g).First())
            .ToList();
        return heads.Count == 0 ? null : FirstHead(heads, lastStartByProject);
    }

    /// <summary>Those the user wants started now ("Start now"), before any order.</summary>
    private static IEnumerable<BacklogItem> AskedFirst(IEnumerable<BacklogItem> items) =>
        items.Where(i => i.StartAskedAt is not null).OrderBy(i => i.StartAskedAt).ThenBy(i => i.Id, StringComparer.Ordinal);

    /// <summary>Which project's head goes first.</summary>
    private static BacklogItem FirstHead(IEnumerable<BacklogItem> heads, IReadOnlyDictionary<string, DateTime> lastStartByProject) => heads
        .OrderByDescending(h => BacklogPriority.Weight(h.Priority))
        .ThenBy(h => lastStartByProject.TryGetValue(h.Project, out var t) ? t : DateTime.MinValue)
        .ThenBy(h => h.CreatedAt)
        .ThenBy(h => h.Id, StringComparer.Ordinal)
        .First();

    /// <summary>
    /// The order in which every queued item that is not paused would start if nothing else were queued: <see cref="Next"/>
    /// over and over. How long items run does not change it. The first <paramref name="free"/> start now, so an item held
    /// back after a failed start is not among them; by the next free place its short wait is over.
    /// </summary>
    public static IReadOnlyList<BacklogItem> Sequence(IEnumerable<BacklogItem> items, BacklogPause pause,
        IReadOnlyDictionary<string, DateTime> lastStartByProject, DateTime now, int free)
    {
        var waiting = items.Where(i => i.MayStart && !pause.Blocks(i)).ToList();
        var order = AskedFirst(waiting).ToList();
        var queues = waiting.Except(order)
            .GroupBy(i => i.Project, StringComparer.Ordinal)
            .Select(g => new LinkedList<BacklogItem>(WithinProject(g))).ToList();
        var last = new Dictionary<string, DateTime>(lastStartByProject, StringComparer.Ordinal);
        foreach (var (asked, n) in order.Select((i, n) => (i, n + 1))) last[asked.Project] = now.AddTicks(n);
        while (queues.Count > 0)
        {
            var heads = queues.Select(q => order.Count < free ? q.FirstOrDefault(i => IsEligible(i, pause, now)) : q.First!.Value)
                .OfType<BacklogItem>().ToList();
            if (heads.Count == 0) { free = 0; continue; }
            var next = FirstHead(heads, last);
            order.Add(next);
            last[next.Project] = now.AddTicks(order.Count);
            var queue = queues.First(q => q.First!.Value.Project == next.Project);
            queue.Remove(next);
            if (queue.Count == 0) queues.Remove(queue);
        }
        return order;
    }

    /// <summary>An item in its new place, and the items whose ranks had to be spread to make room for it.</summary>
    internal sealed record Moved(BacklogItem Item, IReadOnlyList<BacklogItem> Respaced);

    /// <summary>
    /// Where a move puts an item: just above <paramref name="beforeId"/>, taking its priority; at the top or bottom of
    /// <paramref name="priority"/> (its own when null); or at <paramref name="rank"/>, a place an earlier move told
    /// (<see cref="PutBack"/>). Null when there is no such item in its project.
    /// </summary>
    public static Moved? Move(IReadOnlyList<BacklogItem> items, BacklogItem item, string? beforeId, string? position, string? priority, double? rank = null)
    {
        if (rank is { } told) return new Moved(item with { Rank = told, Priority = priority ?? item.Priority }, []);
        var others = items.Where(i => i.Id != item.Id).ToList();
        if (beforeId is null)
        {
            var end = position == "top" ? RankAtTop(others, item.Project) : RankAtEnd(others, item.Project);
            return new Moved(item with { Rank = end, Priority = priority ?? item.Priority }, []);
        }
        if (beforeId == item.Id) return new Moved(item, []);
        var target = others.FirstOrDefault(i => i.Id == beforeId && i.Project == item.Project);
        if (target is null) return null;
        IReadOnlyList<BacklogItem> respaced = [];
        if (RankBefore(others, target, item.Id) is not { } between)
        {
            respaced = Respace(others.Where(i => i.Project == target.Project && i.Priority == target.Priority));
            target = respaced.First(i => i.Id == beforeId);
            between = RankBefore(respaced, target, item.Id)!.Value;
        }
        return new Moved(item with { Rank = between, Priority = target.Priority }, respaced);
    }

    /// <summary>
    /// The place that puts an item back after <paramref name="moved"/>: the priority and rank it had, so nothing that happens
    /// to its neighbours meanwhile changes what an undo means. When the move spread the ranks of its own band, the rank
    /// between the same two neighbours there. A spread by a LATER move changes the ranks this one names; the service then
    /// refuses the undo (<see cref="BacklogService.Outcome.Changed"/>), since the item is no longer where this move put it.
    /// </summary>
    public static (string Priority, double Rank) PutBack(IEnumerable<BacklogItem> items, BacklogItem item, Moved moved)
    {
        if (moved.Respaced.Count == 0 || moved.Respaced[0].Priority != item.Priority) return (item.Priority, item.Rank);
        var after = WithinProject(items.Where(i => i.Project == item.Project && i.Priority == item.Priority))
            .SkipWhile(i => i.Id != item.Id).Skip(1).FirstOrDefault();
        return (item.Priority, after is null
            ? moved.Respaced.Max(i => i.Rank) + RankStep
            : RankBefore(moved.Respaced, moved.Respaced.First(i => i.Id == after.Id), item.Id)!.Value);
    }

    /// <summary>
    /// The queued items' places as a short text, equal while no item was added, started, removed or moved: a caller that
    /// previewed a move names the one it saw.
    /// </summary>
    public static string Token(IEnumerable<BacklogItem> items)
    {
        var places = string.Join('\n', items.Where(i => i.IsWaiting).OrderBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => string.Create(CultureInfo.InvariantCulture, $"{i.Id} {i.Priority} {i.Rank:R}")));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(places)))[..16];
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
