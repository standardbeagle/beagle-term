namespace BeagleTerm.SessionServer.Backlog;

/// <summary>Why an item is not ready to run.</summary>
internal static class NotReady
{
    public const string NoPlan = "no-plan";
    /// <summary>The user put it back; it waits until they let it go on.</summary>
    public const string Held = "held";
    /// <summary>No host was chosen for it, so nobody knows yet whose code it is planned against.</summary>
    public const string NoHost = "no-host";
    /// <summary>The user wants its plan written again; until that is done, or came to nothing, the old one does not count.</summary>
    public const string PlannedAgain = "planned-again";
    /// <summary>The plan has a question only the user can answer.</summary>
    public const string Question = "question";
    /// <summary>Main has changed in the plan's area, and an agent may look. Nothing else keeps the item from being ready.</summary>
    public const string CodeChanged = "code-changed";
    /// <summary>It needs another item's work on main first: its plan says so, or, before it has one, the overview.</summary>
    public const string WaitsFor = "waits-for";
    /// <summary>The item it needs is no longer in the backlog, so nobody can say whether its work landed; or its work was given up.</summary>
    public const string NeedsMissing = "needs-missing";
    /// <summary>Another item that is ready, at work, or not yet on main changes too many of the same files (<see cref="BacklogReadiness.MaxCommonFiles"/>), or one of the two may change any.</summary>
    public const string Overlaps = "overlaps";
    /// <summary>Another item is at work in this repository without a plan, so what it changes is not known.</summary>
    public const string UnplannedWork = "unplanned-work";
}

/// <summary>Whether an item may be ready, and if not why: the item it waits for, and the path or question it is about.</summary>
/// <param name="CommonFiles">For <see cref="NotReady.Overlaps"/>: how many files both change. Zero when the other one may change any file.</param>
internal sealed record ReadyVerdict(string? Why, string? ItemId = null, string? About = null, int CommonFiles = 0)
{
    public static readonly ReadyVerdict Ready = new((string?)null);
    public bool IsReady => Why is null;
}

/// <summary>What the rule needs of an item: its plan, and whether and where it holds files.</summary>
/// <param name="Repository">Items share files only within one repository.</param>
/// <param name="Holds">It is ready, starts, runs, or its work is not on main yet (and was not given up).</param>
/// <param name="Changed">What it really changed so far, which counts beside what its plan names.</param>
/// <param name="Landed">Its work is on main.</param>
/// <param name="ChecksSpent">No agent may look at its plan again for now, so it goes with what changed named in it.</param>
/// <param name="Held">The user put it back.</param>
/// <param name="PlanAsked">The user asked for its plan, and it is not written yet.</param>
/// <param name="GivenUp">Its work will not get to main.</param>
/// <param name="Claims">It is ready but for a look at its plan, which is due: those behind it leave its files to it.</param>
/// <param name="NoHost">It is not this host's yet (<see cref="BacklogItem.UnassignedHost"/>).</param>
/// <param name="Released">What of its plan it let go of after its start; what it really changed counts all the same.</param>
/// <param name="PutBack">It is held because the user put it back (<see cref="BacklogItem.PutBack"/>), not for a move.</param>
/// <param name="Needs">What the overview says must be on main before this one is planned (<see cref="OverviewNote"/>).</param>
internal sealed record PlannedItem(string Id, string Repository, WorkPlan? Plan, bool Holds, IReadOnlyList<string> Changed, bool Landed,
    bool ChecksSpent = false, bool Held = false, bool PlanAsked = false, bool GivenUp = false, bool Claims = false,
    IReadOnlyList<string>? Needs = null, bool NoHost = false, IReadOnlyList<string>? Released = null, bool PutBack = false);

/// <summary>
/// How often an agent looks again at one item's plan because main changed there. Each look costs AI usage, and an item in a
/// busy place would ask for one with every merge. The looks are kept on the item, not the plan, so a rewritten plan does
/// not start the count anew. A user who asks for a look gets it. No item waits for this limit: one that may not be looked at starts, and
/// its agent is told what changed (statewalk model <c>backlog-moving-main</c>).
/// </summary>
/// <param name="AtMost">Looks within <paramref name="Within"/>.</param>
/// <param name="Apart">After a look, the next waits this long, so one look covers a run of merges.</param>
internal sealed record PlanChecks(int AtMost, TimeSpan Within, TimeSpan Apart)
{
    public static readonly PlanChecks Default = new(3, TimeSpan.FromHours(24), TimeSpan.FromMinutes(30));

    /// <summary>When an agent may look again; <paramref name="now"/> or earlier means at once.</summary>
    public DateTime NextAt(IReadOnlyList<DateTime> looks, DateTime now)
    {
        var recent = looks.Where(l => l > now - Within).Order().ToList();
        if (recent.Count == 0) return now;
        var apart = recent[^1] + Apart;
        if (recent.Count < AtMost) return apart;
        var oldestLeaves = recent[^AtMost] + Within;
        return oldestLeaves > apart ? oldestLeaves : apart;
    }
}

/// <summary>A file two items both change, and what says so of this one and of the other (<see cref="ChangeSource"/>).</summary>
internal sealed record CommonFile(string Path, string By, string OtherBy);

/// <summary>What brings a file to those an item holds.</summary>
internal static class ChangeSource
{
    public const string Plan = "plan";
    /// <summary>It was seen changed, in a commit that is not on main or in its folder.</summary>
    public const string Branch = "branch";
    public const string Both = "both";
}

/// <summary>
/// The one rule for "Ready to run" (docs/design/backlog/READY.md; statewalk model <c>backlog-ready</c>): every ready item can start at
/// any time, in any order, beside every other ready or running one. Pure: the service asks it when it makes an item
/// ready, and again in the same step that starts one.
/// </summary>
internal static class BacklogReadiness
{
    /// <summary>
    /// Two items that change this many of the same files, or fewer, go side by side: each works in its own copy, so a common file costs a
    /// merge at worst, and waiting costs far more. The agent of the later one is told of them.
    /// </summary>
    internal const int MaxCommonFiles = 3;

    public static ReadyVerdict Weigh(PlannedItem item, IEnumerable<PlannedItem> items, SharedFiles shared)
    {
        if (item.Held) return new(NotReady.Held);
        if (item.NoHost) return new(NotReady.NoHost);
        if (item.Plan is not { } plan) return !item.PlanAsked && NeededFirst(item, items) is { } first ? new(NotReady.WaitsFor, first) : new(NotReady.NoPlan);
        if (plan.Questions.Count > 0) return new(NotReady.Question, About: plan.Questions[0]);
        if (item.PlanAsked) return new(NotReady.PlannedAgain);
        var others = items.Where(i => i.Id != item.Id).ToList();
        foreach (var id in plan.DependsOn)
        {
            if (others.FirstOrDefault(i => i.Id == id) is not { GivenUp: false } needed) return new(NotReady.NeedsMissing, id);
            if (!needed.Landed) return new(NotReady.WaitsFor, id);
        }
        if (FileWaits(item, others, shared).FirstOrDefault() is { } inTheWay) return inTheWay;
        // Last: a look at a plan that could not start anyway would be out of date by the time it can.
        if (!item.ChecksSpent && ChangedSince(plan, shared) is [var changed, ..]) return new(NotReady.CodeChanged, About: changed);
        return ReadyVerdict.Ready;
    }

    /// <summary>Every item whose files keep this one waiting. <see cref="Weigh"/> names the first; the task picture shows them all.</summary>
    internal static IEnumerable<ReadyVerdict> FileWaits(PlannedItem item, IEnumerable<PlannedItem> items, SharedFiles shared)
    {
        // With nothing of its own to change, nobody's files are in its way. What it changed all the same is weighed.
        if (item.Plan is not { } plan || plan.ChangesNothing && item.Changed.Count == 0) yield break;
        foreach (var other in items.Where(i => i.Id != item.Id && (i.Holds || i.Claims) && i.Repository == item.Repository))
        {
            if (other.Plan is null)
            {
                yield return new(NotReady.UnplannedWork, other.Id);
                continue;
            }
            var common = CommonFiles(item, other, shared).Count;
            if (common > 0 && MayChangeAny(other)) yield return new(NotReady.Overlaps, other.Id);
            else if (common > MaxCommonFiles || common > 0 && MayChangeAny(item)) yield return new(NotReady.Overlaps, other.Id, CommonFiles: common);
        }
    }

    /// <summary>
    /// What changed in the plan's area and still counts: <see cref="WorkPlan.ChangedSince"/> without the shared files. A file may be named as shared
    /// after the plan was marked, so whoever asks whether a plan is out of date, or names what changed, asks here.
    /// </summary>
    public static IReadOnlyList<string> ChangedSince(WorkPlan plan, SharedFiles shared) =>
        plan.ChangedSince.Count == 0 ? plan.ChangedSince : [.. shared.Without(plan.ChangedSince)];

    /// <summary>
    /// The item whose work this one is planned after. The overview only read what the items ask for, so its word keeps nobody waiting for one
    /// that is gone, given up or held back, nor for one that waits for this item itself.
    /// </summary>
    private static string? NeededFirst(PlannedItem item, IEnumerable<PlannedItem> items)
    {
        if (item.Needs is not { Count: > 0 }) return null;
        return NeededBeforePlan(item, items.ToDictionary(i => i.Id, StringComparer.Ordinal)).FirstOrDefault();
    }

    /// <summary>All of them (<see cref="NeededFirst"/>).</summary>
    internal static IEnumerable<string> NeededBeforePlan(PlannedItem item, IReadOnlyDictionary<string, PlannedItem> byId)
    {
        return (item.Needs ?? []).Where(id => byId.GetValueOrDefault(id) is { Landed: false, GivenUp: false, Held: false } && !WaitsForThis(id));

        bool WaitsForThis(string from)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var open = new Stack<string>([from]);
            while (open.TryPop(out var next))
            {
                if (next == item.Id) return true;
                if (!seen.Add(next) || byId.GetValueOrDefault(next) is not { Landed: false } i) continue;
                foreach (var d in i.Plan?.DependsOn ?? i.Needs ?? []) open.Push(d);
            }
            return false;
        }
    }

    /// <summary>
    /// The put-back items that an item waits behind, the nearest first: those it needs on main itself, and those that what it needs waits for in
    /// turn. Each may never come, and then this one does not either.
    /// </summary>
    public static List<string> PutBackBefore(PlannedItem item, IReadOnlyDictionary<string, PlannedItem> byId)
    {
        var putBack = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
        var open = new Queue<PlannedItem>([item]);
        while (open.TryDequeue(out var next))
            foreach (var id in next.Plan?.DependsOn ?? (next.PlanAsked ? [] : NeededBeforePlan(next, byId)))
            {
                // One that is ready or at work waits for nothing any more.
                if (!seen.Add(id) || byId.GetValueOrDefault(id) is not { Landed: false, GivenUp: false, Holds: false } needed) continue;
                if (needed.PutBack) putBack.Add(id);
                open.Enqueue(needed);
            }
        return putBack;
    }

    /// <summary>
    /// The files both change, but for the shared ones and those that one of them released and has not changed. What one of them only relies on is not among them: when that changes on main, the
    /// plan is marked (<see cref="Against"/>).
    /// </summary>
    public static IReadOnlyList<string> CommonFiles(PlannedItem a, PlannedItem b, SharedFiles shared)
    {
        string[] Changes(PlannedItem i) => [.. shared.Without([.. i.Plan?.Touches ?? [], .. i.Changed])];
        // A file released in a folder that the plan names frees that file, not the folder: so each common path is asked about, not each of the plan.
        bool Holds(PlannedItem i, string path) => i.Released is null or { Count: 0 } || PlanHolds(i, path) || shared.Without(i.Changed).Any(c => WorkArea.Meets(c, path));
        return WorkArea.Common(Changes(a), Changes(b), p => Holds(a, p) && Holds(b, p));
    }

    private static bool PlanHolds(PlannedItem item, string path) => item.Plan?.Touches.Any(t => WorkArea.Meets(t, path)) == true && !IsReleased(item, path);

    private static bool IsReleased(PlannedItem item, string path) => item.Released?.Any(r => WorkArea.Covers(r, path)) == true;

    /// <summary>The same with what brings each, in the order of their paths.</summary>
    public static IReadOnlyList<CommonFile> CommonFilesBy(PlannedItem a, PlannedItem b, SharedFiles shared)
    {
        static string By(PlannedItem i, string path) => (PlanHolds(i, path), i.Changed.Any(c => WorkArea.Meets(c, path))) switch
        {
            (true, true) => ChangeSource.Both,
            (true, false) => ChangeSource.Plan,
            _ => ChangeSource.Branch,
        };
        return [.. CommonFiles(a, b, shared).Order(StringComparer.Ordinal).Select(p => new CommonFile(p, By(a, p), By(b, p)))];
    }

    /// <summary>Its plan names the whole repository, or git could not say what it changed: nothing that changes a file there goes beside it.</summary>
    private static bool MayChangeAny(PlannedItem item) => item.Plan?.Touches.Contains("") == true && !IsReleased(item, "") || item.Changed.Contains("");

    /// <summary>
    /// The plan against a newer main: <paramref name="changed"/> are the paths that differ between the commit it was
    /// checked against and <paramref name="head"/>. None of them in its area: it holds for the new commit too. Otherwise
    /// it keeps the commit it was checked against, and says what changed, until somebody has looked or it starts so. A shared file
    /// (<see cref="SharedFiles"/>) never makes a plan wrong.
    /// </summary>
    public static WorkPlan Against(WorkPlan plan, string head, IEnumerable<string> changed, SharedFiles shared, DateTime now)
    {
        if (head == plan.CheckedCommit) return plan;
        string[] area = [.. plan.Touches, .. plan.ReliesOn];
        var hits = shared.Without(changed).Where(c => area.Any(a => WorkArea.Meets(a, c))).ToList();
        var before = ChangedSince(plan, shared);
        return hits.Count > 0 ? plan with { ChangedSince = [.. before.Union(hits)] }
            : before.Count > 0 ? plan
            : plan with { ChangedSince = [], CheckedCommit = head, CheckedAt = now };
    }
}
