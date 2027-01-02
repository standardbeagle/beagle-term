using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>Where a task stands, in the words every picture and list of tasks uses.</summary>
internal static class TaskStates
{
    /// <summary>Not started, and something keeps it from starting: another task, its plan, a host.</summary>
    public const string Waits = "waits";
    /// <summary>Nothing but a free place keeps it from starting.</summary>
    public const string Ready = "ready";
    public const string Running = "running";
    /// <summary>Only the user can take it further: a question, a failed start, an end nobody explained.</summary>
    public const string NeedsYou = "needs-you";
    /// <summary>Its agent is done, and its work is not on main yet.</summary>
    public const string Landing = "landing";
    public const string Finished = "finished";

    /// <param name="planAsks">Its plan has an open question for the user.</param>
    /// <param name="agentAsks">Its agent waits for the user.</param>
    /// <param name="agentRests">Its agent is done with its turn and has nothing left to run.</param>
    /// <param name="onMain">Its work is on main, and not only its files given up (<see cref="BacklogService.WorkIsOnMain"/>).</param>
    public static string Of(BacklogItem i, bool planAsks, bool agentAsks, bool agentRests, bool onMain) => i switch
    {
        { State: BacklogStates.Failed } or { IsUnclosed: true } => NeedsYou,
        { State: BacklogStates.Entered } => planAsks ? NeedsYou : Waits,
        { IsWaiting: true } => i.UnassignedHost ? Waits : Ready,
        // Before its work: what reached main does not answer the question its agent still asks.
        { State: BacklogStates.Running } when agentAsks || i.NotBegun is not null => NeedsYou,
        { Landing: BacklogLanding.GivenUp } => Finished,
        _ when onMain => Finished,
        { State: BacklogStates.Finished } => i.Landing == BacklogLanding.Waiting ? Landing : Finished,
        _ => agentRests ? Landing : Running,
    };
}

/// <summary>What kind of work a task is: as its tracker's tags say, else as its title begins.</summary>
internal static partial class TaskKinds
{
    public const string Fix = "fix", Feature = "feature", Refactoring = "refactoring", Docs = "docs", Test = "test", Other = "other";

    public static string Of(BacklogItem i) => i.SourceSaid?.Kind ?? Named(Prefix().Match(i.Title).Groups[1].Value) ?? Other;

    /// <summary>The first tag that names a kind, bare or as <c>type:fix</c>; null: none does.</summary>
    public static string? Told(IReadOnlyList<string>? tags) => tags?.Select(t => Named(t[(t.IndexOf(':') + 1)..])).FirstOrDefault(k => k is not null);

    private static string? Named(string word) => word.ToLowerInvariant() switch
    {
        "fix" or "bug" or "bugfix" or "hotfix" => Fix,
        "feat" or "feature" => Feature,
        "refactor" or "refactoring" => Refactoring,
        "doc" or "docs" or "documentation" => Docs,
        "test" or "tests" => Test,
        _ => null,
    };

    /// <summary><c>fix: …</c>, <c>feat(scope)!: …</c>, <c>Refactoring: …</c>, and a title that begins with "Fix" alone.</summary>
    [GeneratedRegex(@"\A\s*(?:([A-Za-z]+)(?:\([^)]{0,80}\))?!?:|(?i:(?<1>fix|refactor)\b))", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Prefix();
}

/// <summary>One task stands behind another.</summary>
/// <param name="From">The one that is waited for.</param>
/// <param name="To">The one that waits.</param>
/// <param name="OnFiles">It waits because both change the same files. Otherwise it needs the other's result.</param>
/// <param name="Open">It still waits for that. A result that is there stays in the picture, as the reason for the order.</param>
/// <param name="Files">How many files both change; zero where the other may change any.</param>
internal sealed record TaskWait(string From, string To, bool OnFiles, bool Open, int Files = 0);

/// <summary>The tasks that wait, one for the other, behind the one that holds up the most.</summary>
/// <param name="Holds">How many wait for its first one, at any distance.</param>
/// <param name="Ids">The longest line from there, in the order they can start.</param>
internal sealed record TaskChain(int Holds, IReadOnlyList<string> Ids);

/// <summary>How the work differs from its plan, by files. A count beside each list, for that is cut.</summary>
internal sealed record PlanDifference(IReadOnlyList<string> Unplanned, int UnplannedTotal, IReadOnlyList<string> Untouched, int UntouchedTotal)
{
    internal const int Most = 20;

    /// <summary>Null: there was no plan, or nobody knows what the work changed.</summary>
    public static PlanDifference? Of(BacklogItem i, SharedFiles shared)
    {
        if (i.Plan is not { } plan || i.ChangedPaths is not { Count: > 0 } changed || changed.Contains("")) return null;
        var unplanned = shared.Without(changed).Where(c => !plan.Touches.Any(t => WorkArea.Covers(t, c))).ToList();
        var untouched = plan.Touches.Where(t => !changed.Any(c => WorkArea.Meets(t, c))).ToList();
        return new([.. unplanned.Take(Most)], unplanned.Count, [.. untouched.Take(Most)], untouched.Count);
    }
}

/// <summary>
/// What waits for what among the tasks of a backlog (docs/features/project-view.md). The rule that keeps an item from starting
/// (<see cref="BacklogReadiness"/>) also says what is drawn here, so the picture can't show another reason than the one that counts. Pure.
/// </summary>
internal static class BacklogTaskGraph
{
    /// <summary>Everything that <paramref name="item"/> stands behind.</summary>
    /// <param name="waits">It has not started. One that has waits for nothing any more.</param>
    public static IEnumerable<TaskWait> WaitsOf(PlannedItem item, bool waits, IReadOnlyDictionary<string, PlannedItem> all, SharedFiles shared)
    {
        // The overview's word counts only until someone asks for the plan, as in the rule.
        var needs = item.Plan is { } plan ? plan.DependsOn : item.PlanAsked || !waits ? [] : BacklogReadiness.NeededBeforePlan(item, all);
        foreach (var id in needs.Distinct(StringComparer.Ordinal))
            if (id != item.Id && all.TryGetValue(id, out var needed)) yield return new(id, item.Id, OnFiles: false, Open: waits && !needed.Landed);
        if (!waits) yield break;
        foreach (var w in BacklogReadiness.FileWaits(item, all.Values, shared))
            yield return new(w.ItemId!, item.Id, OnFiles: true, Open: true, w.CommonFiles);
    }

    /// <summary>
    /// Without the same-file waits that change nothing: of two tasks where the later one waits for the earlier one anyway, through the results it needs.
    /// </summary>
    public static IReadOnlyList<TaskWait> WithoutImplied(IReadOnlyList<TaskWait> waits)
    {
        var behind = Behind(waits.Where(w => w is { Open: true, OnFiles: false }));
        return [.. waits.Where(w => !w.OnFiles || !Reach(w.From, behind).Contains(w.To))];
    }

    /// <summary>How many wait for each task, at any distance. Those nobody waits for are not in it.</summary>
    public static IReadOnlyDictionary<string, int> Holds(IReadOnlyList<TaskWait> waits)
    {
        var behind = Behind(waits.Where(w => w.Open));
        return behind.Keys.ToDictionary(id => id, id => Reach(id, behind).Count, StringComparer.Ordinal);
    }

    /// <summary>The chain behind the task that holds up the most and waits for none itself; null where no task holds up more than one.</summary>
    /// <param name="ids">The tasks it is asked for, such as those of one project, in the order that decides between equals.</param>
    public static TaskChain? LongestChain(IReadOnlyList<string> ids, IReadOnlyList<TaskWait> waits)
    {
        var among = ids.ToHashSet(StringComparer.Ordinal);
        var open = waits.Where(w => w.Open && among.Contains(w.From) && among.Contains(w.To)).ToList();
        var behind = Behind(open);
        var waiting = open.Select(w => w.To).ToHashSet(StringComparer.Ordinal);
        var first = ids.Where(id => !waiting.Contains(id) && behind.ContainsKey(id)).Select(id => (Id: id, Holds: Reach(id, behind).Count))
            .OrderByDescending(x => x.Holds).FirstOrDefault();
        return first.Holds > 1 ? new(first.Holds, LineFrom(first.Id, behind)) : null;
    }

    private static Dictionary<string, List<string>> Behind(IEnumerable<TaskWait> waits) =>
        waits.GroupBy(w => w.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(w => w.To).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

    private static HashSet<string> Reach(string from, Dictionary<string, List<string>> behind)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>(behind.GetValueOrDefault(from) ?? []);
        while (open.TryPop(out var id))
            if (id != from && seen.Add(id)) foreach (var next in behind.GetValueOrDefault(id) ?? []) open.Push(next);
        return seen;
    }

    private static List<string> LineFrom(string first, Dictionary<string, List<string>> behind)
    {
        // Two plans can name each other: what is being looked at already ends the line there.
        var longest = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> From(string id)
        {
            if (longest.TryGetValue(id, out var known)) return known;
            longest[id] = [];
            return longest[id] = [id, .. (behind.GetValueOrDefault(id) ?? []).Select(From).MaxBy(l => l.Count) ?? []];
        }
        return From(first);
    }
}

internal sealed partial class BacklogService
{
    /// <summary>What each of <paramref name="items"/> stands behind, by the rule that starts them. Where items start without a plan, none waits for another.</summary>
    internal IReadOnlyList<TaskWait> TaskWaits(IReadOnlyList<BacklogItem> items, ReadySight sight)
    {
        var facts = sight.Facts.ToDictionary(f => f.Id, StringComparer.Ordinal);
        return BacklogTaskGraph.WithoutImplied([.. items.Where(i => !i.IsBranchSettler)
            .SelectMany(i => BacklogTaskGraph.WaitsOf(facts[i.Id], PlansFirst && i.IsWaiting, facts, SharedIn(RepositoryOf(i))))]);
    }
}
