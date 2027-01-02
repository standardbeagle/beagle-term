using System.Diagnostics;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.ProgramQuestion;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Main as it is now, against a plan: its newest commit, and the paths that changed since <c>since</c>. <paramref name="Error"/>
/// says why it could not be read.
/// </summary>
internal sealed record MainNow(string? Head, IReadOnlyList<string> Changed, string? Error = null)
{
    /// <summary>The branch that was read; null: it has no name, or nobody said.</summary>
    public string? Branch { get; init; }

    /// <summary>The base branch asked for is not there (any more), which git and its remote both said. Not so where nobody could tell.</summary>
    public bool NoBranch { get; init; }
}

/// <summary>
/// Entered and Ready to run (docs/design/backlog/READY.md; statewalk model <c>backlog-ready</c>). An item is made ready only here
/// (<see cref="Settle"/>), under the lock and against every other item, and started only when the same rule still holds in
/// the step that takes it (<see cref="StillReady"/>). Every one of an item's facts that can change the answer comes in
/// through this file.
/// </summary>
internal sealed partial class BacklogService
{
    internal const int MaxPlanPaths = 500, MaxPlanItems = 50, MaxPlanText = 16_000, MaxPlanPathText = 64_000;
    /// <summary>How long an item whose repository cannot be read waits before main is asked for again.</summary>
    internal static readonly TimeSpan MainRetry = TimeSpan.FromMinutes(1);
    /// <summary>The same for planning that did not get as far as the planner: the code could not be read or copied.</summary>
    internal static readonly TimeSpan PlanRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MainTimeout = TimeSpan.FromSeconds(30);

    public bool PlansFirst { get; private set; }

    /// <summary>Reads main for an item, and what changed there since a commit. Tests put their own here.</summary>
    public Func<BacklogItem, string, CancellationToken, Task<MainNow>>? ReadMain { get; set; }

    private Task<MainNow>? MainFor(BacklogItem item, string since, string? baseBranch, CancellationToken ct) =>
        ReadMain is { } read ? read(item, since, ct)
        : Main is not { } main ? null
        : FolderOf(item) is { } folder ? main.ReadAsync(folder, since, ct, baseBranch)
        : Task.FromResult(new MainNow(null, [], "The project's folder isn't known on this host"));

    /// <summary>Which repository an item changes. Two folders of one repository must give the same text.</summary>
    public Func<BacklogItem, string> RepositoryOf { get; set; } = i => i.Project;

    /// <summary>
    /// The branch an item's work starts from and ends on: its own, else its project's; once it has begun, what its worktree was made from, whatever
    /// the project says since. Null: the repository's default. Wherever main is named of an item, this branch takes its place.
    /// </summary>
    public string? BaseBranchOf(BacklogItem item)
    {
        var named = item.IsWaiting || item is { State: BacklogStates.Starting, Worktree: null } ? item.BaseBranch ?? PlanSettings.BranchOf(RepositoryOf(item))
            // Without a worktree it began in the project's checkout, on the default, or in the folder of a branch it settles.
            : item.Worktree is { } made ? made.BaseBranch : item.BaseBranch;
        return named is "" ? null : named;
    }

    /// <summary>The branches other than the default that work of a project ends on, as long as the project or one of its items says so.</summary>
    public BaseBranches BaseBranchesIn(string project)
    {
        var items = _store.List().Where(i => i.Project == project).ToList();
        string[] all = [.. items.SelectMany(i => (i.KeptWorktrees ?? []).Select(k => k.Worktree.BaseBranch).Append(i.Worktree?.BaseBranch).Append(i.BaseBranch).Append(BaseBranchOf(i)))
            .Append(PlanSettings.BranchOf(project)).OfType<string>().Where(b => b.Length > 0).Distinct(StringComparer.Ordinal)];
        return all.Length == 0 ? BaseBranches.None : new(all, branch => OwnerOf(branch, items, all) is { } owner ? BaseOf(owner, branch) is { } its ? [its] : [] : null);
    }

    /// <summary>
    /// Whose work a branch is: the item it was made for or is named for, else the one whose agent was seen on it. Null: nobody knows, and so for a
    /// base branch, where many agents come by.
    /// </summary>
    private BacklogItem? OwnerOf(string branch, IReadOnlyList<BacklogItem> items, IReadOnlyCollection<string> bases)
    {
        var workers = items.Where(i => !i.IsBranchSettler).ToList();
        return workers.FirstOrDefault(i => BacklogBranchName.IsFor(branch, i.Id) || i.Worktree?.Branch == branch || i.KeptWorktrees?.Any(k => k.Worktree.Branch == branch) == true)
            ?? (bases.Contains(branch) ? null : workers.FirstOrDefault(i => Owns(i)(branch)));
    }

    /// <summary>What a branch of an item ends on: one of an earlier start on what that start was made from.</summary>
    private string? BaseOf(BacklogItem owner, string branch) =>
        // In line again it keeps the last one until its next start.
        owner.Worktree is { } last && last.Branch == branch ? last.BaseBranch
        : owner.KeptWorktrees?.FirstOrDefault(k => k.Worktree.Branch == branch) is { } kept ? kept.Worktree.BaseBranch : BaseBranchOf(owner);

    /// <summary>The base branch of the item whose work a branch is, empty for the default; null: nobody knows whose it is.</summary>
    private string? OwnersBase(string project, string branch) =>
        _store.List().Where(i => i.Project == project).ToList() is var items && OwnerOf(branch, items, []) is { } owner ? BaseOf(owner, branch) ?? "" : null;

    /// <summary>What changed for a plan: all of it, when the plan is for another branch than the item's work starts from now.</summary>
    private IReadOnlyList<string> ChangedFor(BacklogItem item, WorkPlan plan, IReadOnlyList<string> changed) =>
        plan.BaseBranch == BaseBranchOf(item) ? changed : BacklogMain.Everything;

    /// <summary>The files a repository's changes share (<see cref="SharedFiles"/>).</summary>
    public SharedFiles SharedIn(string repository) => SharedFiles.For(_store.Plans.Shared.GetValueOrDefault(repository) ?? []);

    /// <summary>The files an item has in common with another one, and what says so of each: for whoever asks why it waits.</summary>
    public IReadOnlyList<CommonFile> CommonFiles(BacklogItem item, string otherId) =>
        _store.Get(otherId) is { } other ? BacklogReadiness.CommonFilesBy(AsPlanned(item), AsPlanned(other), SharedIn(RepositoryOf(item))) : [];

    /// <summary>What changed since the item's plan was checked, for everyone who asks (<see cref="BacklogReadiness.ChangedSince"/>); empty without a plan.</summary>
    public IReadOnlyList<string> ChangedSince(BacklogItem item) =>
        item.Plan is { ChangedSince.Count: > 0 } plan ? BacklogReadiness.ChangedSince(plan, SharedIn(RepositoryOf(item))) : [];

    /// <summary>The documents main's history says should be shared in a project; null when it can't be read here.</summary>
    public async Task<IReadOnlyList<SharedFileProposal>?> ProposeSharedAsync(string project, CancellationToken ct) =>
        Main is { } main && CheckoutOf(ProjectRoot(project), _store.List()) is { } folder
        && await main.RecentCommitsAsync(folder, SharedFileProposals.Within, ct, PlanSettings.BranchOf(project)).ConfigureAwait(false) is { } commits
            ? SharedFileProposals.From(commits, SharedIn(project)) : null;

    public PlanChecks PlanChecks { get; set; } = PlanChecks.Default;

    private string NewState => PlansFirst ? BacklogStates.Entered : BacklogStates.Queued;
    /// <summary>
    /// Where an item goes whose start came to nothing. It held its files all along, so it is ready as before, unless its task turned out
    /// to be another one, which has no plan.
    /// </summary>
    private string BackInLine(BacklogItem item) => !PlansFirst ? BacklogStates.Queued
        : item.Plan is null && !item.IsBranchSettler ? BacklogStates.Entered : BacklogStates.Ready;

    /// <summary>
    /// Items an older build had in line: each needs a plan first, and none is dropped or started. And back, without plans, but
    /// for those held back: one may be on its way to another host.
    /// </summary>
    private IEnumerable<BacklogItem> ToWeigh(IEnumerable<BacklogItem> items) => PlansFirst
        ? items.Where(i => i.State == BacklogStates.Queued).Select(i => i with { State = BacklogStates.Entered })
        : items.Where(i => i.State is BacklogStates.Entered or BacklogStates.Ready && i.HeldAt is null).Select(i => i with { State = BacklogStates.Queued });

    private string? LandingAtEnd(BacklogItem item) => PlansFirst ? BacklogClosingWord.LandingAtEnd(item, looked: Main is not null) : item.Landing;

    private PlannedItem AsPlanned(BacklogItem i) => new(i.Id, RepositoryOf(i), i.Plan, i.HoldsFiles && !i.IsBranchSettler, i.ChangedPaths ?? [],
        WorkIsOnMain(i), MayNotLook(i), i.HeldAt is not null,
        // Without anybody to write it, the plan it has is the one that counts.
        i.PlanAskedAt is not null && PlanWriter is not null, i.Landing == BacklogLanding.GivenUp,
        // Not one that is over without work that could still land, such as one whose start failed, though its agent may be running.
        Needs: i.Overview?.Needs.Where(n => _store.Get(n) is { } needed && (needed.IsWaiting || needed.HoldsFiles && !needed.MayBeRunning)).ToList(),
        NoHost: i.UnassignedHost, Released: i.ReleasedFiles?.Select(r => r.Path).ToList(), PutBack: i.PutBack is not null);

    /// <summary>
    /// No agent looks at its plan again for now: by the limit, because the last try did not reach one, or because planning is off or the AI account
    /// short. Not while one is looking: that answer is waited for.
    /// </summary>
    private bool MayNotLook(BacklogItem i)
    {
        lock (_gate)
            return !_planning.Contains(i.Id) && (PlanWriter is not null && (!PlanSettings.OnItsOwn || _accountShort) || PlanChecks.NextAt(i.PlanLooks ?? [], Now) > Now || _planAgain.TryGetValue(i.Id, out var at) && at > Now);
    }

    /// <summary>Every item as the rule sees it, and who among them claims files for the look it waits for (<see cref="Claims"/>).</summary>
    private IReadOnlyCollection<PlannedItem> Facts(IReadOnlyList<BacklogItem> items)
    {
        var facts = items.ToDictionary(i => i.Id, AsPlanned, StringComparer.Ordinal);
        foreach (var i in BacklogOrder.WithinProject(items.Where(i => i.State == BacklogStates.Entered && ChangedSince(i).Count > 0)))
            if (Claims(i, facts.Values)) facts[i.Id] = facts[i.Id] with { Claims = true };
        return facts.Values;
    }

    /// <summary>
    /// Its plan is about to be looked at, and nothing else keeps it from being ready: an item behind it that changes many of them does not go first. It would
    /// change them once more, and so on for ever. Where nobody is going to look, the item keeps nobody waiting. A look the user asked for counts too.
    /// </summary>
    private bool Claims(BacklogItem item, IEnumerable<PlannedItem> all) =>
        ChangedSince(item).Count > 0 && PlanWriter is not null
        && (IsPlanning(item.Id) || item.PlanAskedAt is not null || !_store.Pause.Blocks(item.Project) && !MayNotLook(item))
        && Weigh(item, AsPlanned(item) with { PlanAsked = false, ChecksSpent = false }, all).Why == NotReady.CodeChanged;

    private ReadyVerdict Weigh(BacklogItem item, IEnumerable<PlannedItem> all) => Weigh(item, AsPlanned(item), all);

    /// <summary>One that settles branches waits for nobody: what it changes is what they hold already.</summary>
    private ReadyVerdict Weigh(BacklogItem item, PlannedItem seen, IEnumerable<PlannedItem> all) =>
        item is { IsBranchSettler: true, HeldAt: null } ? ReadyVerdict.Ready : BacklogReadiness.Weigh(seen, all, SharedIn(RepositoryOf(item)));

    /// <summary>Why an entered item is not ready, for every client alike; null for an item that is not Entered.</summary>
    public ReadyVerdict? NotReadyBecause(BacklogItem item, IReadOnlyList<BacklogItem>? all = null) =>
        item.State != BacklogStates.Entered ? null : Weigh(item, Facts(all ?? _store.List()));

    /// <summary>The whole backlog as the rule sees it at one moment: many items are weighed by one look, not by one each.</summary>
    internal sealed record ReadySight(IReadOnlyCollection<PlannedItem> Facts, IReadOnlyDictionary<string, PutBackWait> PutBack)
    {
        public PutBackWait PutBackOf(string id) => PutBack.GetValueOrDefault(id, NoPutBack);
    }

    internal ReadySight LookAt(IReadOnlyList<BacklogItem> items) => new(Facts(items), PutBackWaits());

    internal ReadyVerdict? NotReadyBecause(BacklogItem item, ReadySight sight) => item.State != BacklogStates.Entered ? null : Weigh(item, sight.Facts);

    /// <summary>
    /// Whether its plan's questions wait for the user (<see cref="BacklogPlanQuestions"/> puts them to them). Not of an item that is held back, nor of one that
    /// is planned again: that plan may ask something else, or nothing. Where nobody is left to do that, the questions stand. What was answered is never asked again.
    /// </summary>
    public bool AsksUser(BacklogItem i) => PlansFirst
        && i is { State: BacklogStates.Entered, HeldAt: null, UnassignedHost: false, Plan.Questions.Count: > 0, PlanAnswered: false } && (i.PlanAskedAt is null || PlanWriter is null);

    /// <summary>
    /// Brings every item's status in line with the rule: a ready one that no longer fits is Entered again, and entered ones
    /// become ready in the order they would start, each against those made ready before it. One that is ready keeps its
    /// place over one that would like to be, except over an urgent one.
    /// </summary>
    internal void Settle()
    {
        if (_displaced) return;
        List<BacklogItem> changed;
        lock (_gate)
        {
            // In line although plans are wanted, or the other way round: the setting was changed.
            var weighed = ToWeigh(_store.List()).ToArray();
            if (weighed.Length > 0) _store.Put(weighed);
            changed = PlansFirst ? [.. weighed, .. SettleLocked()] : [.. weighed];
            changed.AddRange(WaitsOtherwise().Where(i => changed.All(c => c.Id != i.Id)));
        }
        foreach (var i in changed) Changed?.Invoke(i);
        if (changed.Any(i => i.State == BacklogStates.Ready)) Nudge();
    }

    /// <summary>
    /// Its plan depends on an item the user put back, and no planner was told of that time yet: as that one may never come, the plan is to be written
    /// again. Once for each time, so a plan that keeps the dependency stands.
    /// </summary>
    internal bool IsPutBackNews(BacklogItem i) =>
        i is { State: BacklogStates.Entered, Plan.DependsOn.Count: > 0 } && PutBackAmong(i.Plan.DependsOn).Exists(p => i.PutBackTold?.Contains(p) != true);

    private List<PutBack> PutBackAmong(IEnumerable<string> ids) =>
        [.. ids.Select(_store.Get).Where(i => i is not null && !WorkIsOnMain(i) && i.Landing != BacklogLanding.GivenUp).Select(i => i!.PutBack).OfType<PutBack>()];

    /// <summary>How an item stands to those the user put back: the ones it waits behind, the nearest first, and how many wait behind it when it is one.</summary>
    internal sealed record PutBackWait(List<string> Before, int Behind);

    private static readonly PutBackWait NoPutBack = new([], 0);

    public PutBackWait PutBackWaitOf(BacklogItem item) => PutBackWaits().GetValueOrDefault(item.Id, NoPutBack);

    /// <summary>Those of every item that has any.</summary>
    private Dictionary<string, PutBackWait> PutBackWaits()
    {
        var waits = new Dictionary<string, PutBackWait>(StringComparer.Ordinal);
        var items = _store.List();
        if (!PlansFirst || items.All(i => i.PutBack is null)) return waits;
        // One that began once, and is over, waits for nothing its plan names.
        var facts = items.ToDictionary(i => i.Id, i => i.IsWaiting ? AsPlanned(i) : AsPlanned(i) with { Plan = null, Needs = null }, StringComparer.Ordinal);
        foreach (var i in items.Where(i => i.State == BacklogStates.Entered))
        {
            if (BacklogReadiness.PutBackBefore(facts[i.Id], facts) is not { Count: > 0 } before) continue;
            waits[i.Id] = waits.GetValueOrDefault(i.Id, NoPutBack) with { Before = before };
            foreach (var id in before) waits[id] = waits.GetValueOrDefault(id, NoPutBack) is var w ? w with { Behind = w.Behind + 1 } : w;
        }
        return waits;
    }

    /// <summary>What the clients were last told of each. Under the lock.</summary>
    private Dictionary<string, string> _putBackSaid = new(StringComparer.Ordinal);

    /// <summary>The items that stand otherwise to the put-back ones than the clients were told, though nothing of their own changed. Under the lock.</summary>
    private List<BacklogItem> WaitsOtherwise()
    {
        var now = PutBackWaits().ToDictionary(w => w.Key, w => $"{string.Join(' ', w.Value.Before)}/{w.Value.Behind}/{(w.Value.Before.Count > 0 ? _store.Get(w.Value.Before[0])?.Title : null)}", StringComparer.Ordinal);
        var ids = now.Keys.Union(_putBackSaid.Keys, StringComparer.Ordinal).Where(id => now.GetValueOrDefault(id) != _putBackSaid.GetValueOrDefault(id)).ToList();
        _putBackSaid = now;
        return [.. ids.Select(_store.Get).OfType<BacklogItem>()];
    }

    private List<BacklogItem> SettleLocked()
    {
        var changed = new List<BacklogItem>();
        var now = _store.List().ToDictionary(i => i.Id, StringComparer.Ordinal);
        var facts = now.Values.ToDictionary(i => i.Id, AsPlanned, StringComparer.Ordinal);

        // The one that starts last gives way: the others stay as they were seen.
        foreach (var i in BacklogOrder.WithinProject(now.Values.Where(i => i.State == BacklogStates.Ready)).Reverse().ToList())
        {
            if (Weigh(i, facts.Values).IsReady) continue;
            var back = i with { State = BacklogStates.Entered, StartAskedAt = null };
            // True whether or not it can be saved: it must not start.
            _store.Put(back);
            facts[i.Id] = AsPlanned(now[i.Id] = back);
            changed.Add(back);
        }
        foreach (var i in BacklogOrder.WithinProject(now.Values.Where(i => i.State == BacklogStates.Entered)).ToList())
        {
            if (GivingWayTo(i, facts, now) is not { } others)
            {
                if (Claims(i, facts.Values)) facts[i.Id] = facts[i.Id] with { Claims = true };
                continue;
            }
            BacklogItem[] both = [i with { State = BacklogStates.Ready, Reason = null }, .. others];
            if (!_store.Commit(put: both)) break;
            foreach (var one in both) facts[one.Id] = AsPlanned(now[one.Id] = one);
            changed.AddRange(both);
        }
        return changed;
    }

    /// <summary>
    /// The ready items that must be Entered again for this one to be ready: none for one that fits as it is, and null when it can't be
    /// ready. Only an urgent item gets this, only from items that are not urgent and that nobody asked to start, and never from work that has begun.
    /// </summary>
    private List<BacklogItem>? GivingWayTo(BacklogItem item, IReadOnlyDictionary<string, PlannedItem> facts, IReadOnlyDictionary<string, BacklogItem> now)
    {
        var trial = new Dictionary<string, PlannedItem>(facts, StringComparer.Ordinal);
        var giving = new List<BacklogItem>();
        while (true)
        {
            var verdict = Weigh(item, trial.Values);
            if (verdict.IsReady) return giving;
            if (item.Priority != BacklogPriority.Urgent || verdict.Why != NotReady.Overlaps || !now.TryGetValue(verdict.ItemId!, out var other)
                || !other.GivesWay) return null;
            var back = other with { State = BacklogStates.Entered };
            giving.Add(back);
            trial[other.Id] = AsPlanned(back);
        }
    }

    internal const string NoHostText = "Waits for a host: a connected one that has the project and a free place takes it";

    /// <summary>One held back by a move that was cut short may be on two hosts, and only the user can say which of them goes on.</summary>
    internal static string HeldText(BacklogItem i) =>
        i.Move is not null ? "It is being moved to another host. If that was cut short, it may be listed there too: let only one go on, then remove the other"
        : i.Arrival is { } came && came.At == i.HeldAt ? "It came from another host, and waits until you let it go on. If it is still listed there too, let only one go on, then remove the other"
        : "You put it back; it waits until you let it go on";

    // ---- the start ------------------------------------------------------------------------------------------------

    /// <summary>What main was when a start looked: for which item, at which revision of its plan, and whether that fits.</summary>
    private sealed record MainLook(string Item, int Revision, string? Commit, string? BaseBranch, bool Fits);

    /// <summary>The item main is to be read for before it can start. Only the tick uses it, one at a time.</summary>
    private BacklogItem? _toLookAt;

    /// <summary>
    /// Reads main for an item that could start now. What it finds is written to the item, so one that no longer fits is
    /// Entered when this returns, and one whose repository cannot be read waits and says so.
    /// </summary>
    private async Task<MainLook> LookAtMainAsync(BacklogItem next, CancellationToken ct)
    {
        if (next.Plan is not { } plan)
        {
            Settle();
            return new MainLook(next.Id, 0, null, null, false);
        }
        var main = new MainNow(plan.CheckedCommit, []);
        var baseBranch = BaseBranchOf(next);
        if (ReadMain is not null || Main is not null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, FreezeToken);
            cts.CancelAfter(MainTimeout);
            try { main = await MainFor(next, plan.CheckedCommit, baseBranch, cts.Token)!.ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                ServerLog.Log($"backlog: reading main for {next.Id} failed ({ex.GetType().Name}: {ex.Message})");
                main = new MainNow(null, []);
            }
        }
        var fits = false;
        string? commit = null;
        Touch(next.Id, i =>
        {
            // Another plan came while main was read, or main moved once more: that is looked at next.
            if (i.State != BacklogStates.Ready || i.Plan is not { } now || now.Revision != plan.Revision || now.CheckedCommit != plan.CheckedCommit
                || now.ChangedSince.Count != plan.ChangedSince.Count || BaseBranchOf(i) != baseBranch) return i;
            if (main.Head is not { } head) return i with { NotBefore = Now + MainRetry, Reason = main.Error ?? "The project's main branch can't be read" };
            var shared = SharedIn(RepositoryOf(i));
            var compared = BacklogReadiness.Against(now, head, ChangedFor(i, now, main.Changed), shared, Now);
            var fresh = BacklogReadiness.ChangedSince(compared, shared).Count == 0;
            // It goes all the same when nobody may look: on main as it is now, with what changed named to its agent.
            if (!fresh && MayNotLook(i) && compared.CheckedCommit != head) compared = compared with { CheckedCommit = head, CheckedAt = Now, BaseBranch = baseBranch };
            (fits, commit) = (fresh || MayNotLook(i), compared.CheckedCommit);
            return ReferenceEquals(compared, now) ? i : i with { Plan = compared };
        });
        Settle();
        return new MainLook(next.Id, plan.Revision, commit, baseBranch, fits);
    }

    /// <summary>
    /// Asked under the lock, in the step that takes the item: it is the one main was read for, with the plan that was
    /// compared, and the rule still holds beside everything else.
    /// </summary>
    private bool StillReady(BacklogItem item, MainLook? look, IReadOnlyList<BacklogItem> items) =>
        item.State == BacklogStates.Ready && item.Plan is { } plan && look is { Fits: true } && look.Item == item.Id
        && look.Revision == plan.Revision && look.Commit == plan.CheckedCommit && look.BaseBranch == BaseBranchOf(item) && Weigh(item, items.Select(AsPlanned)).IsReady;

    /// <summary>
    /// "Start now": a ready item goes first. It still waits for the machine to have room and for a pause to end. <paramref name="revision"/> is
    /// the plan the user saw: one written since is not started unseen.
    /// </summary>
    /// <param name="byUser">Asked in a window: it starts also when as many agents run as may (<see cref="BacklogItem.MayPassLimit"/>).</param>
    public (Outcome Outcome, BacklogItem? Item) StartNext(string id, int revision, bool byUser = false)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null);
            if (item.State == BacklogStates.Entered) return (Outcome.NotReady, item);
            if (item.State != BacklogStates.Ready) return (Outcome.NotQueued, item);
            if (item.PlanRevision != revision) return (Outcome.Changed, item);
            updated = item with { StartAskedAt = item.StartAskedAt ?? Now, StartAskedByUser = byUser || item.MayPassLimit, NotBefore = null };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
        }
        Changed?.Invoke(updated);
        if (byUser) FetchAnew(updated);
        Nudge();
        return (Outcome.Done, updated);
    }

    /// <summary>"Back to entered", and with <paramref name="held"/> false "Let it go on". One that has begun is not stopped by it.</summary>
    /// <param name="byUser">Asked in a window. What the user held back, nobody else lets go on.</param>
    public (Outcome Outcome, BacklogItem? Item) SetHeld(string id, bool held, bool byUser = true)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null);
            if (!item.IsWaiting) return (Outcome.NotQueued, item);
            if (!held && item.HeldByUser && !byUser) return (Outcome.UsersHold, item);
            if (item.Move is null && held == (item.HeldAt is not null) && (!held || !byUser || item.HeldByUser)) return (Outcome.Done, item);
            updated = held ? item with { State = BacklogStates.Entered, HeldAt = item.HeldAt ?? Now, HeldByUser = byUser || (item.Move?.HeldByUser ?? item.HeldByUser), StartAskedAt = null, Move = null }
                : item with { HeldAt = null, HeldByUser = false, Move = null, State = PlansFirst ? item.State : NewState };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
        }
        Changed?.Invoke(updated);
        Settle();
        LookSoon();
        return (Outcome.Done, _store.Get(id) ?? updated);
    }

    /// <summary>
    /// Holds it back for the move <paramref name="by"/>. Another move of the same item is over with that, also one that was cut
    /// short: how the item was held before the first of them is kept, so the last one can put it back. <c>Linked</c>: it can't go alone.
    /// <c>Moving</c>: it has only just come here, and until that is over no other move could take it out.
    /// </summary>
    /// <param name="ifUnassigned"><c>Changed</c> unless it still waits for a host that nobody chose: a move nobody asked for ends none that somebody did.</param>
    /// <param name="bringsFiles">The mover takes attached files along. A window from before there were any does not, and the item would lose them.</param>
    /// <param name="bringsBranch">The same of the item's base branch.</param>
    public (Outcome Outcome, BacklogItem? Item) HoldForMove(string id, string by, bool ifUnassigned = false, bool bringsFiles = false, bool bringsBranch = false) => ChangeWaiting(id, item => item with
    {
        State = BacklogStates.Entered, HeldAt = item.HeldAt ?? Now, HeldByUser = true, StartAskedAt = null,
        Move = item.Move is { } before ? before with { By = by, Edited = false, At = Now }
            : new BacklogMove(by, item.HeldAt, item.HeldByUser, item.StartAskedAt, item.PlanRevision, At: Now),
    }, item => ifUnassigned && item is not { UnassignedHost: true, HeldAt: null, Move: null } ? Outcome.Changed
        : !bringsFiles && item.Files is { Count: > 0 } ? Outcome.HasFiles
        : !bringsBranch && BaseBranchOf(item) is not null ? Outcome.HasBranch : WhyNotMove(item));

    /// <summary>Why the item can't go to another host now; null when it can. Asked before its files are copied there, and again as it is held back.</summary>
    internal Outcome? WhyNotMove(string id)
    {
        lock (_gate) return _store.Get(id) is { } item ? WhyNotMove(item) : Outcome.NotFound;
    }

    private Outcome? WhyNotMove(BacklogItem item) =>
        !item.IsWaiting ? Outcome.NotQueued
        : item.Arrival is { } came && IsWithin(came.At, BacklogArrival.Stays) ? Outcome.Moving
        // A move takes the task and its plan along, not what the user answered to its earlier agents.
        : HasAnswers(item) ? Outcome.HasAnswers : IsLinked(item) ? Outcome.Linked : null;

    /// <summary>
    /// It waits for another item here, or one here waits for it. Another host knows neither: the one would start too early, the other never.
    /// </summary>
    private bool IsLinked(BacklogItem item) =>
        item.Plan?.DependsOn.Any(d => _store.Get(d) is { } other && other.Landing != BacklogLanding.Landed) == true
        || _store.List().Any(i => i.IsWaiting && i.Id != item.Id && i.Plan?.DependsOn.Contains(item.Id) == true);

    /// <summary>A clock set back since counts as over: nothing may be kept from the user for longer than the time itself.</summary>
    private bool IsWithin(DateTime since, TimeSpan time) => Now - since is var past && past >= TimeSpan.Zero && past < time;

    /// <summary>The move came to nothing: the item is as it was before. <c>NotMoving</c>: it is not this move's any more.</summary>
    public (Outcome Outcome, BacklogItem? Item) EndMove(string id, string by) => ChangeWaiting(id, item => item.Move is { } m && m.By == by
        ? item with { HeldAt = m.HeldAt, HeldByUser = m.HeldByUser, Move = null, State = PlansFirst ? item.State : NewState,
            // "Start now" was for the plan the user saw then.
            StartAskedAt = m.PlanRevision == item.PlanRevision ? m.StartAskedAt : null }
        : null);

    /// <summary>
    /// This host takes an item that no host was chosen for. Not while a move of it to another host is under way or was cut short: that host may
    /// have it already, and may have started it.
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item) TakeHere(string id)
    {
        BacklogItem updated;
        bool unseen;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null);
            if (!item.UnassignedHost) return (Outcome.Done, item);
            if (!item.IsWaiting) return (Outcome.NotQueued, item);
            if (item.Move is not null) return (Outcome.Moving, item);
            updated = item with { UnassignedHost = false, State = item.HeldAt is null ? NewState : item.State };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
            unseen = HoldUntilSeen(item.Project);
        }
        Changed?.Invoke(updated);
        if (unseen) FollowSoon();
        Settle();
        Nudge();
        LookSoon();
        return (Outcome.Done, _store.Get(id) ?? updated);
    }

    /// <summary>The items no host was chosen for, in the order they are given to one. Not those held back, by the user or for a move that is under way or was cut short.</summary>
    public IReadOnlyList<BacklogItem> WithoutHost() =>
        [.. BacklogOrder.WithinProject(_store.List().Where(i => i is { UnassignedHost: true, IsWaiting: true, HeldAt: null }))];

    /// <summary>
    /// How many of this host's own items are due before one that came now: those that may start, and those an agent is about to plan. One that
    /// waits for the user or for another item's work takes no place soon.
    /// </summary>
    public int DueCount
    {
        get
        {
            var items = _store.List();
            var (pause, now) = (HeldNow, Now);
            var plansItself = PlanWriter is not null && PlanSettings.OnItsOwn && !AccountShort;
            return items.Count(i => BacklogOrder.IsEligible(i, pause, now) || i is { State: BacklogStates.Entered, UnassignedHost: false, HeldAt: null } && !pause.Blocks(i)
                && (plansItself || i.PlanAskedAt is not null) && NotReadyBecause(i, items)?.Why is NotReady.NoPlan or NotReady.CodeChanged or NotReady.PlannedAgain);
        }
    }

    private (Outcome, BacklogItem?) ChangeWaiting(string id, Func<BacklogItem, BacklogItem?> change, Func<BacklogItem, Outcome?>? refuse = null)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null);
            if (!item.IsWaiting) return (Outcome.NotQueued, item);
            if (refuse?.Invoke(item) is { } why) return (why, item);
            if (change(item) is not { } changed) return (Outcome.NotMoving, item);
            updated = changed;
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
        }
        Changed?.Invoke(updated);
        Settle();
        LookSoon();
        return (Outcome.Done, _store.Get(id) ?? updated);
    }

    // ---- facts that change the answer -----------------------------------------------------------------------------

    /// <summary>
    /// Stores a plan for an entered or ready item; the rule then decides. <paramref name="revision"/> is the plan it replaces (0: none):
    /// another one written meanwhile is not lost under it. <c>Problem</c> says what is wrong with a plan that is refused.
    /// </summary>
    /// <param name="told">The put-back items its writer was told of; null: those there are now.</param>
    public (Outcome Outcome, BacklogItem? Item, string? Problem) SetPlan(string id, WorkPlan plan, int revision, IReadOnlyList<PutBack>? told = null)
    {
        var (clean, problem) = Checked(plan);
        if (clean is null) return (Outcome.Refused, null, problem);
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null, null);
            if (!item.IsWaiting) return (Outcome.NotQueued, item, null);
            if (item.UnassignedHost) return (Outcome.NoHost, item, null);
            if (item.PlanRevision != revision) return (Outcome.Changed, item, "another plan was written meanwhile");
            clean = clean with { DependsOn = [.. clean.DependsOn.Where(d => !_landedAndGone.Contains(d))] };
            var items = _store.List();
            if (WrongNeed(item.Id, clean, items) is { } wrong) return (Outcome.Refused, item, wrong);
            if (clean.RefactorFirst is { Serves.Count: > 0 } first)
                clean = clean with { RefactorFirst = first with { Serves = [item.Id, .. first.Serves.Where(s => s != item.Id && items.Any(i => i.Id == s)).Distinct(StringComparer.Ordinal)] } };
            updated = item with { Plan = clean with { Revision = revision + 1 }, PlanRevision = revision + 1, PlanProblem = null, PlanAskedAt = null, StartAskedAt = null,
                PutBackTold = [.. PutBackAmong(clean.DependsOn).Where(p => told?.Contains(p) != false)] };
            // Whatever the last plan allowed, this one is weighed first.
            if (updated.State == BacklogStates.Ready) updated = updated with { State = BacklogStates.Entered };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null, null);
        }
        Changed?.Invoke(updated);
        Settle();
        return (Outcome.Done, _store.Get(id) ?? updated, null);
    }

    /// <summary>What is wrong with the items a plan waits for: such a one would wait for ever, and say something else.</summary>
    private static string? WrongNeed(string id, WorkPlan plan, IReadOnlyList<BacklogItem> items)
    {
        var byId = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        if (plan.DependsOn.Any(d => !byId.ContainsKey(d))) return "it waits for an item that is not in the backlog";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>(plan.DependsOn);
        while (open.TryPop(out var next))
        {
            if (next == id) return "it waits for itself, or for an item that waits for it";
            if (!seen.Add(next) || !byId.TryGetValue(next, out var item) || item.Landing == BacklogLanding.Landed) continue;
            foreach (var d in item.Plan?.DependsOn ?? []) open.Push(d);
        }
        return null;
    }

    /// <summary>Landed items no longer listed: a plan being written meanwhile may still name one. Under the lock.</summary>
    private readonly HashSet<string> _landedAndGone = new(StringComparer.Ordinal);

    /// <summary>The items whose plans waited for one of <paramref name="leaving"/> whose work is on main: once it is no longer listed, nobody could tell.</summary>
    private List<BacklogItem> NoLongerWaitingFor(IEnumerable<BacklogItem> leaving)
    {
        var landed = leaving.Where(i => i.Landing == BacklogLanding.Landed).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        if (_landedAndGone.Count + landed.Count > MaxEnded) _landedAndGone.Clear();
        _landedAndGone.UnionWith(landed);
        return landed.Count == 0 ? [] : [.. _store.List().Where(i => i.Plan is { } p && p.DependsOn.Any(landed.Contains))
            .Select(i => i with { Plan = i.Plan! with { DependsOn = [.. i.Plan.DependsOn.Where(d => !landed.Contains(d))] } })];
    }

    /// <summary>A commit's full hash, or what the files of a folder without git had in them.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\A(files:)?[0-9a-f]{40,64}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CommitName();

    /// <summary>The plan with its paths as they are compared, or what is wrong with it. Too much is refused, never cut off.</summary>
    private static (WorkPlan? Plan, string? Problem) Checked(WorkPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Summary)) return (null, "the plan says nothing; put what changes in summary");
        // It becomes an argument of git.
        if (!CommitName().IsMatch(plan.CheckedCommit ?? "")) return (null, "the plan names no commit it was checked against; give the full id of the one you read (git rev-parse HEAD) as commit");
        if (plan.ChangesNothing && plan.Touches.Count > 0) return (null, "the plan says it changes nothing in the repository, and names files it changes; leave one of the two out");
        if (plan.Touches.Count == 0 && !plan.ChangesNothing) return (null, "the plan names no file it changes; name them in touches, or say \"changesNothing\": true when the work changes nothing in the repository");
        if (plan.Touches.Count + plan.ReliesOn.Count > MaxPlanPaths) return (null, $"the plan names more than {MaxPlanPaths} paths; name folders");
        if (Math.Max(plan.DependsOn.Count, plan.RefactorFirst?.Serves.Count ?? 0) > MaxPlanItems) return (null, $"the plan names more than {MaxPlanItems} items; name only those it needs first");
        plan = plan with { Questions = [.. plan.Questions.Distinct(StringComparer.Ordinal)], Choices = plan.Choices is { } all ? [.. all.DistinctBy(c => c.Question, StringComparer.Ordinal)] : null };
        // With more, it could never be answered in full.
        if (plan.Questions.Count > MaxAnswers) return (null, $"the plan asks more than {MaxAnswers} questions; put some together");
        if (plan.Questions.Any(q => q.Length > MaxAnswerText)) return (null, $"a question of the plan is longer than {MaxAnswerText} characters");
        if (plan.Questions.Any(q => q.Contains('\0'))) return (null, "a question of the plan holds a character that is no text");
        if (plan.Choices?.Select(Wrong).FirstOrDefault(w => w is not null) is { } wrong) return (null, wrong);
        if (plan.Size is not null && !WorkPlan.Sizes.Contains(plan.Size)) return (null, "the plan's size is none of " + string.Join(", ", WorkPlan.Sizes));
        if (plan.IsMajor && string.IsNullOrWhiteSpace(plan.RefactorFirst?.What)) return (null, "a plan of size l or xl says which refactoring comes first, or why none is worth it");
        if (string.IsNullOrWhiteSpace(plan.RefactorFirst?.What)) plan = plan with { RefactorFirst = null };
        if (plan.Summary.Length + (plan.TestedBy?.Length ?? 0) + (plan.RefactorFirst?.What.Length ?? 0) + plan.Questions.Sum(q => q.Length)
            + (plan.Choices?.Sum(c => (c.Why?.Length ?? 0) + c.Options.Sum(o => o.Label.Length + (o.Detail?.Length ?? 0))) ?? 0) > MaxPlanText) return (null, $"the plan is longer than {MaxPlanText} characters");
        if (plan.Touches.Concat(plan.ReliesOn).Concat(plan.DependsOn).Sum(p => (long)p.Length) > MaxPlanPathText) return (null, $"the plan's paths are longer than {MaxPlanPathText} characters; name folders");
        foreach (var p in plan.Touches.Concat(plan.ReliesOn))
            if (WorkArea.Normalize(p) is null) return (null, $"not a path in the repository: {(p.Length > 200 ? p[..200] : p)}");
        static IReadOnlyList<string> Clean(IReadOnlyList<string> paths) => [.. paths.Select(p => WorkArea.Normalize(p)!).Distinct(StringComparer.OrdinalIgnoreCase)];
        // Nothing another item changes there makes it wrong: its agent reads what is there when it starts.
        if (plan.ChangesNothing) return (plan with { ReliesOn = [], ChangedSince = [] }, null);
        // Without git nothing tells one agent's changes from another's.
        if (plan.CheckedCommit == BacklogMain.NoGit) return (plan with { Touches = BacklogMain.Everything, ReliesOn = [], ChangedSince = [] }, null);
        return (plan with { Touches = Clean(plan.Touches), ReliesOn = Clean(plan.ReliesOn), ChangedSince = [] }, null);
    }

    /// <summary>What is wrong with what a plan gives beside a question; its round shows it as any other's (<see cref="QuestionRound"/>).</summary>
    private static string? Wrong(PlanChoices asked)
    {
        static bool Fits(string? text, int most) => text is null || text.Length <= most && !text.Contains('\0');
        if (asked.Options.Count > QuestionRound.MaxOptions) return $"a question of the plan has more than {QuestionRound.MaxOptions} options";
        if (asked.Options.Any(o => o.Label.Length == 0 || o.Label.Any(char.IsControl) || !Fits(o.Label, QuestionRound.MaxLabelChars))) return $"an option of a question is a label of 1 to {QuestionRound.MaxLabelChars} characters in one line; put the rest in its detail";
        if (asked.Options.DistinctBy(o => o.Label, StringComparer.Ordinal).Count() != asked.Options.Count) return "a question of the plan has the same option twice";
        if (!asked.Options.All(o => Fits(o.Detail, QuestionRound.MaxDetailChars)) || !Fits(asked.Why, QuestionRound.MaxDetailChars)) return $"an option's detail and a question's why are at most {QuestionRound.MaxDetailChars} characters";
        return asked.Recommended is { } label && asked.Options.All(o => o.Label != label) ? "a question of the plan recommends what is none of its options; give the label as it is there" : null;
    }

    /// <summary>Main moved in a repository: every plan there is compared with it, and those it reaches are Entered again.</summary>
    /// <param name="changedSince">What changed between a commit and <paramref name="head"/>; null when that cannot be told.</param>
    /// <param name="baseBranch">The branch <paramref name="head"/> is of, where it is not the default: only items that start from it are compared.</param>
    public void MainMoved(string repository, string head, Func<string, IReadOnlyList<string>?> changedSince, string? baseBranch = null)
    {
        foreach (var item in _store.List().Where(i => i.IsWaiting && i.Plan is not null && RepositoryOf(i) == repository && BaseBranchOf(i) == baseBranch))
        {
            var since = item.Plan!.CheckedCommit;
            if (since == head || changedSince(since) is not { } changed) continue;
            // One that starts meanwhile works on the commit it was taken with.
            Touch(item.Id, i => i.IsWaiting && i.Plan is { } plan && plan.CheckedCommit == since
                ? i with { Plan = BacklogReadiness.Against(plan, head, ChangedFor(i, plan, changed), SharedIn(repository), Now) } : i);
        }
        Settle();
    }

    /// <summary>
    /// The user says that an item's work is on main, or was given up: its files are free. Also while its terminal is open, unless
    /// its agent is at work; and then until that goes on. That agent itself may say so within its turn, when nobody else will later: it is
    /// kept, and carried out once the turn is over (<see cref="CarryOutWord"/>). That it was given up may be said by anyone and at any time, and
    /// is kept in the same way; its task is then not done either (<see cref="BacklogItem.Unsolved"/>).
    /// </summary>
    /// <param name="by">The terminal that proved to be the caller.</param>
    public Outcome SetLanding(string id, string landing, string? by = null)
    {
        // A word is of the turn it was said in: what a prompt before it took back is gone by then.
        ReadSlots();
        var saved = true;
        // It had ended without closing, and its tracker was told nothing until now.
        var (owed, kept) = (false, false);
        var updated = Touch(id, i =>
            {
                var said = BacklogClosingWord.Say(i, landing, MaySettle(i), kept = IsKept(i, landing, by), MaySayUnsolved(i));
                owed = i.IsUnclosed && !said.IsUnclosed;
                return said;
            },
            // Somebody asks for it: nobody is told that a word counts which the daemon that ends the item never sees.
            put: next => saved = _store.Commit(put: [next]));
        if (!saved) return Outcome.NotSaved;
        if (updated is null) return Outcome.NotFound;
        if (owed) EndLeaseUnlessUnclosed(updated, "its agent or the user said that it is solved");
        Settle();
        // At once, so that what it does from now on is told from what it had done.
        if (updated.LandingSaid is not null) LookAtOnce([id]);
        return BacklogClosingWord.Counts(updated, landing, kept) ? Outcome.Done : Outcome.NotQueued;
    }

    /// <summary>Without plans nobody follows what a word makes of its files: that of its own agent counts for its task alone.</summary>
    private bool IsKept(BacklogItem i, string landing, string? by) =>
        (PlansFirst || landing == BacklogLanding.Landed) && !_displaced && BacklogClosingWord.MayBeKept(i, landing, byItsAgent: by is not null && i.ProcessId == by);

    // ---- main and the agents' work, looked at while something depends on it ------------------------------------------

    /// <summary>The repositories; null: nothing is looked at (tests, and a backlog that starts work without plans).</summary>
    public BacklogMain? Main { get; init; }

    /// <summary>
    /// The branches of its project an item's agent was seen on. An agent may work on one it made itself, in a folder of its
    /// own; the copy it was given then shows nothing.
    /// </summary>
    public Func<BacklogItem, IReadOnlyList<string>> BranchesOf { get; init; } = _ => [];

    /// <summary>The terminals of this host: their id, the folder each is in, and when it last did something. Asked once for each look.</summary>
    public Func<IReadOnlyList<(string ProcessId, string Folder, DateTime At)>> Terminals { get; init; } = () => [];

    private int _watching;

    /// <summary>
    /// How often at most the folder of an agent at work is read for what it changed. The timer looks once in <see cref="BacklogMain.FetchEvery"/>;
    /// whatever else asks for a look (an item is added, planned, moved) says nothing of what that agent did.
    /// </summary>
    internal static readonly TimeSpan WorkLookEvery = TimeSpan.FromSeconds(30);

    /// <summary>What was last read of each item's folder. Only within <see cref="WatchAsync"/>.</summary>
    private readonly Dictionary<string, FolderReading> _readings = new(StringComparer.Ordinal);

    /// <summary>
    /// One look at everything a status depends on: what agents changed, what of it is on main, and what else came to
    /// main. A repository is read only while one of its items has a plan and waits, works or has not landed.
    /// </summary>
    /// <param name="workEvery">A folder somebody works in is left alone when it was read less than this ago, and one that rests as long as nothing
    /// says that it changed (<see cref="FolderReading.Next"/>). Zero: every folder is read now.</param>
    /// <param name="why">Who asked, for the log.</param>
    public async Task WatchAsync(CancellationToken ct, TimeSpan workEvery = default, string why = "")
    {
        if (!PlansFirst || Main is not { } main || IsFrozen || Interlocked.Exchange(ref _watching, 1) == 1) return;
        try
        {
            var concerned = _store.List().Where(i => i.Plan is not null && (i.IsWaiting || i.IsActive || i.HoldsFiles)).ToList();
            foreach (var gone in _readings.Keys.Except(concerned.Select(i => i.Id), StringComparer.Ordinal).ToList()) _readings.Remove(gone);
            var (git, began) = (RepositoryGit.Count(), Stopwatch.GetTimestamp());
            var (read, rested, compared, left) = (0, 0, 0, 0);
            var refs = new GitRefs();
            var terminals = workEvery > TimeSpan.Zero ? Terminals() : [];
            var untold = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in concerned.Where(i => i.IsActive || i.Landing == BacklogLanding.Waiting || IsLeftOnRecord(i)))
            {
                var at = Now;
                var (reading, files) = await ReadingAsync(item, refs, terminals, workEvery, ct).ConfigureAwait(false);
                _readings[item.Id] = reading;
                // Before the folder is read: what moves from here on is another state of them.
                var said = reading.Phase is FolderPhase.Stale or FolderPhase.Read ? await RefsOfAsync(item, refs, ct).ConfigureAwait(false) : null;
                if (workEvery == TimeSpan.Zero || reading.IsDue(at, workEvery))
                {
                    read++;
                    if (reading.Phase == FolderPhase.Stale) rested++;
                    if (IsTold(item, await LookAtWorkAsync(item.Id, refs, ct).ConfigureAwait(false))) _readings[item.Id] = reading.Taken(at, said, item.Worktree is { } wt ? main.Files.Newest(wt.Path) : null);
                    else _readings[item.Id] = reading with { UntoldAt = at };
                }
                else if (reading.Phase == FolderPhase.Read && (said is null || said != reading.Refs || files is not null && !ReferenceEquals(files, reading.Files)))
                {
                    compared++;
                    if (IsTold(item, await LookAtWorkAsync(item.Id, refs, ct, files).ConfigureAwait(false))) _readings[item.Id] = reading with { Refs = said, Files = files, OpenElsewhere = false };
                }
                else
                {
                    left++;
                    if (reading.Phase == FolderPhase.Stale) untold.Add(item.Id);
                }
            }
            foreach (var repository in concerned.GroupBy(i => (Name: RepositoryOf(i), BaseBranch: BaseBranchOf(i))))
            {
                if (repository.Select(FolderOf).FirstOrDefault(f => f is not null) is not { } folder) continue;
                var now = await main.ReadAsync(folder, null, ct, repository.Key.BaseBranch).ConfigureAwait(false);
                if (now.Head is not { } head || IsFrozen) continue;
                // Main may just have been fetched.
                var seen = new GitRefs();
                foreach (var item in repository.Where(i => MayHaveLanded(i) && !untold.Contains(i.Id)))
                    await LookAtLandingAsync(folder, item.Id, seen, ct).ConfigureAwait(false);
                var changed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (var since in repository.Where(i => i.IsWaiting).Select(i => i.Plan!.CheckedCommit).Distinct(StringComparer.Ordinal).Where(c => c != head))
                    changed[since] = await main.ChangedAsync(folder, since, head, ct).ConfigureAwait(false);
                if (!IsFrozen) MainMoved(repository.Key.Name, head, changed.GetValueOrDefault, repository.Key.BaseBranch);
            }
            if (git.Started > 0 || read > 0)
                ServerLog.Log($"backlog: looked at the agents' work{(why.Length > 0 ? $" (asked by {why})" : "")}: {read} folders read, {rested} of them at rest, {compared} only compared with main, {left} left alone, {git.Started} git processes, {Stopwatch.GetElapsedTime(began).TotalMilliseconds:0} ms");
        }
        finally
        {
            Volatile.Write(ref _watching, 0);
            TellFetchTroubles();
        }
    }

    /// <summary>The phase of an item's folder now, and the files of its last reading as long as that one holds.</summary>
    private async Task<(FolderReading Reading, FolderFiles? Files)> ReadingAsync(BacklogItem item, GitRefs refs, IReadOnlyList<(string ProcessId, string Folder, DateTime At)> terminals, TimeSpan every, CancellationToken ct)
    {
        var rest = RestOf(item);
        var (there, files, moved) = (false, (FolderFiles?)null, false);
        DateTime? activeAt = null;
        if (item.Worktree is { Path: var folder } && Directory.Exists(folder))
        {
            there = true;
            var stands = await BacklogMain.StandsAtAsync(folder, refs, ct).ConfigureAwait(false);
            if (stands is { } at) files = Main!.Files.Last(folder, at.Branch, at.Head);
            // Where that can't be told without git, only the time says when to read it again.
            moved = stands is not null && (files is null || _readings.GetValueOrDefault(item.Id)?.Files is { } told && (told.Branch, told.Head) != (files.Branch, files.Head));
            // Its own agent's rest says more than the output of its terminal.
            activeAt = terminals.Where(t => t.ProcessId != item.ProcessId && Projects.ProjectRegistry.Within(t.Folder, folder)).Max(t => (DateTime?)t.At);
        }
        // One that sits in a wait within its turn goes on in the same folder without a new rest being seen.
        var settled = !item.IsActive || RestsFor(rest, IdleGrace);
        var standing = new FolderStanding(item.State, item.ProcessId, item.Landing, item.LandingSaid, item.WentOnAfterWord, rest is { } r ? (r.Since, r.Kind, r.MidTurn) : null, there);
        return (FolderReading.Next(_readings.GetValueOrDefault(item.Id), new(IsAtWork(item), settled, standing, activeAt, moved), Now, every), files);
    }

    /// <summary>The phase the next look would find an item's folder in; null: it was not read yet.</summary>
    internal async Task<FolderPhase?> PhaseOfAsync(string id, CancellationToken ct) =>
        _readings.ContainsKey(id) && _store.Get(id) is { } item ? (await ReadingAsync(item, new(), Terminals(), WorkLookEvery, ct).ConfigureAwait(false)).Reading.Phase : null;

    /// <summary>What the references say of an item's work (<see cref="BacklogMain.RefsOfAsync"/>).</summary>
    private async Task<string?> RefsOfAsync(BacklogItem item, GitRefs refs, CancellationToken ct)
    {
        if (item.Worktree is not { } wt || (Directory.Exists(wt.Path) ? wt.Path : FolderOf(item)) is not { } folder) return null;
        var (owns, branches) = (Owns(item), BranchesToRead(item).ToHashSet(StringComparer.Ordinal));
        return await Main!.RefsOfAsync(folder, wt.BaseBranch, branches, b => owns(b) || branches.Contains(b), refs, ct).ConfigureAwait(false);
    }

    /// <summary>Whether a look at an item's work told all there is: with its folder gone and no commit known, that is nothing.</summary>
    private bool IsTold(BacklogItem item, WorkDone? work) => work is not null ? !work.Paths.Contains(BacklogMain.Everything[0])
        : item.Worktree is not { } wt || !Directory.Exists(wt.Path) && _store.Get(item.Id) is not { Tip: not null };

    /// <summary>The branches that could not be fetched more than once in a row, by project; as last looked at.</summary>
    public IReadOnlyList<(string Project, FetchTrouble Trouble)> FetchTroubles { get; private set; } = [];

    /// <summary>Tells the clients when other branches fail than before, or one failed again.</summary>
    private void TellFetchTroubles()
    {
        if (Main is not { } main) return;
        var items = _store.List();
        List<(string Project, FetchTrouble Trouble)> now = [.. from p in FollowedProjects().Select(p => p.Key).Union(items.Select(i => i.Project), StringComparer.Ordinal)
            let folder = CheckoutOf(ProjectRoot(p), items)
            where folder is not null
            from t in main.Fetching.TroublesIn(folder)
            select (p, t)];
        var same = now.Select(t => (t.Project, t.Trouble.Branch, t.Trouble.Failures)).SequenceEqual(FetchTroubles.Select(t => (t.Project, t.Trouble.Branch, t.Trouble.Failures)));
        if (same) return;
        FetchTroubles = now;
        StateChanged?.Invoke();
    }

    /// <summary>The user wants this item to go on: what waits after a failed fetch is tried now.</summary>
    private void FetchAnew(BacklogItem item)
    {
        if (FolderOf(item) is { } folder) Main?.Fetching.TryAnew(folder);
    }

    private string? FolderOf(BacklogItem item) => FolderOf(item, _store.List());

    /// <summary>Its agent goes on and nobody said that its work is over: what is read of it now decides nothing but which files it holds.</summary>
    private bool IsAtWork(BacklogItem item) => item is { IsActive: true, Landing: null, LandingSaid: null } && RestOf(item) is null;

    /// <summary>
    /// It waits for its start with files on record: a start that came to nothing was looked at, maybe while its folder was still being made. Nobody works
    /// on them, and they count against everyone else's until a look finds that no commit off main has them.
    /// </summary>
    private static bool IsLeftOnRecord(BacklogItem item) => item is { IsWaiting: true, ChangedPaths.Count: > 0 };

    /// <summary>
    /// Marks an item's work as landed when all of it is on main: what its record names, and nothing newer is there. That of an open
    /// agent only while it rests, and when it has something to show (<see cref="HasOwnWorkAsync"/>).
    /// </summary>
    /// <param name="seen">What this look has read of the branches. It is enough for a no, which the next look may take back; what lands is read anew.</param>
    private async Task LookAtLandingAsync(string folder, string id, GitRefs seen, CancellationToken ct)
    {
        if (Main is not { } main || _store.Get(id) is not { Tip: { } tip } item || !MayHaveLanded(item)) return;
        var rest = RestOf(item);
        if (item.IsActive && !RestsLongEnough(rest) || !await MayBeOnMainAsync(folder, item, tip, seen, ct).ConfigureAwait(false)) return;
        var baseBranch = BaseBranchOf(item);
        // Its branches go on being changed (a review) after its own folder is gone. Kept before anything else is asked: once
        // merged and removed, only the last commit seen on one says what must be on main.
        var tips = (item.BranchTips ?? new Dictionary<string, string>()).Where(t => MayBeOwn(item, t.Key)).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
        var paths = new SortedSet<string>(item.ChangedPaths ?? [], StringComparer.Ordinal);
        var (moved, unknown) = (false, false);
        // Read for this item alone: what it decides frees files.
        var refs = new GitRefs();
        foreach (var branch in BranchesToRead(item))
        {
            if (await main.BranchAsync(folder, branch, ct, baseBranch, refs).ConfigureAwait(false) is not { } work) continue;
            if (work.Tip is not { } live) { unknown = true; continue; }
            if (tips.GetValueOrDefault(branch) == live) continue;
            tips[branch] = live;
            paths.UnionWith(work.Paths);
            moved = true;
        }
        if (moved)
        {
            if (IsFrozen) return;
            var kept = Touch(id, i => i.Landing == item.Landing && i.State == item.State && i.Tip == tip && ReferenceEquals(i.BranchTips, item.BranchTips)
                ? i with { BranchTips = tips, ChangedPaths = [.. paths] } : i);
            if (kept is null || !ReferenceEquals(kept.BranchTips, tips)) return;
            item = kept;
            Settle();
        }
        if (unknown || !await main.HasLandedAsync(folder, tip, ct, baseBranch, b => b == item.Worktree?.Branch || tips.GetValueOrDefault(b) == tip, refs, filesOnly: true).ConfigureAwait(false)) return;
        foreach (var (branch, last) in tips)
            if (!await main.HasLandedAsync(folder, last, ct, baseBranch, b => b == branch, refs, filesOnly: true).ConfigureAwait(false)) return;
        var worked = item.Worked;
        if (item.IsActive)
        {
            worked = await HasOwnWorkAsync(folder, item, [tip, .. tips.Values], ct).ConfigureAwait(false);
            if (!worked && rest is { Kind: BacklogSlotKind.Unsure, Free: false }) return;
        }
        // Git reads whole folders for these, so they come last.
        if (await HasOpenWorkAsync(item, ct).ConfigureAwait(false))
        {
            // The last reading did not know of it: the next look reads the folder, and the item holds what is there.
            _readings.Remove(id);
            return;
        }
        if (item.IsActive && await HasOpenFilesElsewhereAsync(item, ct).ConfigureAwait(false))
        {
            if (_readings.GetValueOrDefault(id) is { } last) _readings[id] = last with { OpenElsewhere = true };
            return;
        }
        if (item.IsActive) ReadSlots();
        if (IsFrozen) return;
        // Its agent, or somebody after it, may have gone on while this was read.
        var after = Touch(id, i => i.Landing == item.Landing && i.State == item.State && i.Tip == tip && ReferenceEquals(i.BranchTips, item.BranchTips)
            && (!i.IsActive || KnownSlot(i) is { } now && now.Since == rest!.Since && RestsLongEnough(now)) ? BacklogClosingWord.AfterLanding(i with { Landing = BacklogLanding.Landed, Worked = i.Worked || worked }) : i);
        if (item.IsUnclosed && after is { IsUnclosed: false }) EndLeaseUnlessUnclosed(after, "all its work is on main");
        if (after is { IsFreed: true }) ServerLog.Log($"backlog: all of {id}'s work is on main and its agent rests; its files are free until it goes on");
        Settle();
    }

    /// <summary>Whether it is worth reading anew for an item: a branch of its moved, its last commit is on main, and no file is known to be open in its folders.</summary>
    private async Task<bool> MayBeOnMainAsync(string folder, BacklogItem item, string tip, GitRefs seen, CancellationToken ct)
    {
        foreach (var branch in BranchesToRead(item))
            if (await Main!.BranchAsync(folder, branch, ct, BaseBranchOf(item), seen).ConfigureAwait(false) is { } work && (work.Tip is null || work.Tip != item.BranchTips?.GetValueOrDefault(branch))) return true;
        if (item.Worktree is { Path: var own } && _readings.GetValueOrDefault(item.Id) is { Phase: FolderPhase.Read } reading
            && (reading.OpenElsewhere || await BacklogMain.StandsAtAsync(own, seen, ct).ConfigureAwait(false) is { } at && Main!.Files.Last(own, at.Branch, at.Head) is { Open: not { Count: 0 } })) return false;
        return await Main!.HasLandedAsync(folder, tip, ct, BaseBranchOf(item), b => b == item.Worktree?.Branch || item.BranchTips?.GetValueOrDefault(b) == tip, seen, filesOnly: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Those that its agents were seen on and that can be its own. One that is only named for it (<see cref="Owns"/>) keeps its session open, and
    /// is not among them: nothing was recorded of it.
    /// </summary>
    private IEnumerable<string> BranchesToRead(BacklogItem item) => SeenOn(item).Where(b => MayBeOwn(item, b));

    private IEnumerable<string> SeenOn(BacklogItem item) => BranchesOf(item).Union(item.BranchTips?.Keys ?? [], StringComparer.Ordinal);

    /// <summary>Uncommitted files in the folder it left behind, and commits newer than those looked at, are on nobody's main.</summary>
    private async Task<bool> HasOpenWorkAsync(BacklogItem item, CancellationToken ct) =>
        item.Worktree is { } wt && Directory.Exists(wt.Path) && (await Main!.WorkAsync(wt.Path, ct, wt.BaseBranch).ConfigureAwait(false) is not { Uncommitted: false } now || now.Tip != item.Tip);

    /// <summary>The same in a folder its agent made itself: those known from the last look, and their files as they are now.</summary>
    private async Task<bool> HasOpenFilesElsewhereAsync(BacklogItem item, CancellationToken ct)
    {
        if (Branches?.Last(item.Project) is not { } seen) return false;
        var own = Owns(item);
        foreach (var folder in seen.Branches.Where(b => own(b.Facts.Name)).Select(b => b.Facts.Worktree).OfType<string>().Where(f => f != item.Worktree?.Path))
            if (Directory.Exists(folder) && await Main!.Files.ReadAsync(folder, ct).ConfigureAwait(false) is not { Count: 0 }) return true;
        return false;
    }

    /// <summary>
    /// What an item changed that is not on main, each time anew: from the worktree it was given, or the last commit seen there once that is gone, and from the
    /// branches its agent was seen on. Never throws: what cannot be read stays as it was known.
    /// </summary>
    /// <returns>What was read; null: it could not be told.</returns>
    /// <param name="shared">What this look has read of the branches; it counts only for an agent at work whose commit is the one known. Null: nothing yet.</param>
    /// <param name="files">The files of its folder as they were read before. They say what it holds, and never that it is over, nor that a word stands. Null: they are read now.</param>
    private async Task<WorkDone?> LookAtWorkAsync(string id, GitRefs? shared, CancellationToken ct, FolderFiles? files = null)
    {
        if (!PlansFirst || Main is not { } main || _store.Get(id) is not { Plan: not null, Worktree: { } wt } before) return null;
        var folder = wt.Path;
        if (!Directory.Exists(folder))
        {
            // Its terminal has ended and its folder is gone: nothing there can be newer than what was said of it.
            if (!before.IsActive)
            {
                // A plan's word says nothing of a branch its agent made itself, which outlives the folder: git is asked about that one.
                var ownBranch = BranchesToRead(before).Any();
                Touch(id, i => i is { IsActive: false, Landing: BacklogLanding.Waiting } && (ownBranch ? i.LandingSaid : BacklogClosingWord.On(i)) is { } word && i.Worktree?.Path == wt.Path ? i with { Landing = word } : i);
                Settle();
            }
            if (_store.Get(id) is not { Tip: not null } still || !(still.HoldsFiles || still.IsActive || IsLeftOnRecord(still)) || FolderOf(still) is not { } checkout) return null;
            (before, folder) = (still, checkout);
        }
        // Its turn was over before the folder is read: what is found there is all that turn did.
        var rested = RestOf(before) is { } rest && RestsFor(rest, IdleGrace) ? rest : null;
        WorkDone? work;
        Dictionary<string, string>? tips = null;
        // Its folder may stand on any branch of its own, and what was merged of one is finished wherever it is seen.
        var owns = new Lazy<Func<string, bool>>(() => Owns(before));
        try
        {
            var refs = shared is not null && IsAtWork(before) ? shared : new();
            work = await ReadAsync().ConfigureAwait(false);
            // It may have taken over a main that is newer than the one read before, whose commits would then count as its own.
            if (work is not null && work.Tip != before.Tip && refs == shared)
            {
                refs = new();
                work = await ReadAsync().ConfigureAwait(false);
            }
            if (work is not null && _store.Get(id) is { } item)
                foreach (var branch in BranchesToRead(item))
                {
                    var other = await main.BranchAsync(folder, branch, ct, wt.BaseBranch, refs).ConfigureAwait(false);
                    if (other is null && item.BranchTips?.GetValueOrDefault(branch) is { } last)
                    {
                        // The branch is gone, not the work.
                        other = await LastAsync(last, b => b == branch).ConfigureAwait(false);
                    }
                    if (other is null) continue;
                    if (other.Tip is not { } tip) return null;
                    (tips ??= new(StringComparer.Ordinal))[branch] = tip;
                    if (tip == work.Tip) continue;
                    work = work with { OffMain = work.OffMain || other.OffMain, Paths = [.. work.Paths.Concat(other.Paths).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] };
                }

            Task<WorkDone?> ReadAsync() => folder == wt.Path ? main.WorkAsync(folder, ct, wt.BaseBranch, refs, b => owns.Value(b), files) : LastAsync(before.Tip!, b => owns.Value(b));

            // When git has thrown the commit away too, what it changed is still on record.
            async Task<WorkDone?> LastAsync(string last, Func<string, bool> of) => await main.ChangedByAsync(folder, last, ct, wt.BaseBranch, refs, of).ConfigureAwait(false) is var known
                && ReferenceEquals(known.Paths, BacklogMain.Everything) ? known with { Paths = before.ChangedPaths ?? [] } : known;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServerLog.Log($"backlog: what {id} changed could not be read ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
        if (IsFrozen) return null;
        if (work is null) return null;
        // An old reading may add to what the item holds. That something is free again is for a new one to say: the file may have been changed since.
        if (files is not null && (before.ChangedPaths ?? []).Except(work.Paths, StringComparer.Ordinal).Any()) return await LookAtWorkAsync(id, shared, ct).ConfigureAwait(false);
        bool SameTips(IReadOnlyDictionary<string, string>? was) =>
            (was?.Count ?? 0) == (tips?.Count ?? 0) && (tips ?? []).All(t => was!.GetValueOrDefault(t.Key) == t.Value);
        Touch(id, i =>
        {
            if (i.Worktree?.Path != wt.Path || !(i.HoldsFiles || i.IsActive || IsLeftOnRecord(i))) return i;
            // A word given meanwhile is measured from a new reading.
            if (files is not null && (i.Tip != before.Tip || i.Landing != before.Landing || i.LandingSaid != before.LandingSaid)) return i;
            var same = i.Tip == work.Tip && SameTips(i.BranchTips);
            // Git did not say which files: no sign that a freed agent did anything.
            var unread = work.Paths.Contains(BacklogMain.Everything[0]);
            if (i.IsFreed && unread && (same || i.Tip is null)) return i;
            var more = !same || unread || work.Paths.Except(i.ChangedPaths ?? []).Any();
            // Its terminal has ended since the user spoke. Their word stands if nothing was done after it, which only a look begun after the end
            // can tell. Files not committed may be newer than their word.
            if (i is { IsActive: false, Landing: BacklogLanding.Waiting, LandingSaid: { } said })
            {
                if (before.IsActive || unread || files is not null) return i;
                i = i.Tip is not null && !more && !work.Uncommitted ? i with { Landing = said } : i with { LandingSaid = null };
            }
            if (i is { State: BacklogStates.Running, Landing: null, WentOnAfterWord: true, Tip: not null })
            {
                if (more) i = BacklogClosingWord.TakeBack(i);
                else if (rested is not null && files is null && KnownSlot(i)?.Since == rested.Since) i = BacklogClosingWord.Resume(i);
            }
            // Somebody changed something after its files were freed. Without a tip nobody has looked since the user freed them.
            if (i.IsFreed && i.Tip is not null && (more || work.Uncommitted && i.LandingSaid is null)) i = BacklogClosingWord.TakeBack(i);
            var worked = i.Worked || work.OffMain;
            if (!same || worked != i.Worked || !work.Paths.SequenceEqual(i.ChangedPaths ?? []))
                i = i with { Tip = work.Tip, ChangedPaths = work.Paths, BranchTips = tips, Worked = worked };
            // Over, and it changed nothing, as its plan said: there is nothing to wait for on main.
            return !before.IsActive && files is null && !work.Uncommitted && i is { IsActive: false, Landing: BacklogLanding.Waiting, LandingSaid: null, ChangesNoFile: true, Worked: false }
                ? i with { Landing = BacklogLanding.Landed } : i;
        });
        Settle();
        return work;
    }

    /// <summary>Records something that is so already, whether or not it can be saved now. The item as it is after it; null when it is gone.</summary>
    /// <param name="put">Records it; false: it was not, and nobody is told of it. Null: <see cref="BacklogStore.Put"/>.</param>
    private BacklogItem? Touch(string id, Func<BacklogItem, BacklogItem> change, Func<BacklogItem, bool>? put = null)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return null;
            updated = change(item);
            if (ReferenceEquals(updated, item)) return item;
            if (put is null) _store.Put(updated);
            else if (!put(updated)) return item;
        }
        Changed?.Invoke(updated);
        return updated;
    }
}
