using System.Runtime.CompilerServices;
using System.Text;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities.AccountOutlook;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>A plan's question, and what the user answered. Told to whoever plans the item again, and to its agent.</summary>
/// <param name="ToPlan">The <see cref="WorkPlan.Revision"/> of the plan that asked.</param>
internal sealed record PlanReply(string Question, string Answer, int? ToPlan = null);

/// <summary>
/// Has plans written (docs/design/backlog/READY.md). Nothing here makes an item ready: a plan goes the way of
/// every other one (<see cref="SetPlan"/>), and is refused when the item was planned, started or removed meanwhile.
/// </summary>
internal sealed partial class BacklogService
{
    internal const int MaxPlanners = 3, MaxAnswers = 20, MaxAnswerText = 4000;

    public IPlanWriter? PlanWriter { get; set; }

    /// <summary>Writes them while the account of <see cref="PlanWriter"/> is short and its own is not.</summary>
    public IPlanWriter? SparePlanWriter { get; set; }

    /// <summary>The same question as <see cref="AskAccountShort"/>, for the spare one's account.</summary>
    public Func<CancellationToken, Task<AccountShortage?>>? AskSpareShort { get; set; }

    private volatile bool _spareWrites;

    /// <summary>Where the planner reads: a copy of its own, so that nobody's unfinished work is taken for the code.</summary>
    public IBacklogWorktrees? PlanFolders { get; init; }

    /// <summary>What <c>~</c> means in a task that names a file.</summary>
    public string Home { get; init; } = FileRpcHandler.HomeDirectory;

    /// <summary>Asks whether the AI accounts the planner may use would all run out before one refills; the answer null is no. Null: nothing here can tell, and planning goes on.</summary>
    public Func<CancellationToken, Task<AccountShortage?>>? AskAccountShort { get; set; }

    private volatile bool _accountShort;

    /// <summary>What it said last, asked before a plan nobody waits for. With a spare planner: neither has enough.</summary>
    public bool AccountShort => _accountShort;

    private async Task LookAtAccountAsync(CancellationToken ct)
    {
        // Every look may ask the providers; what the user asked for is planned whatever they say. With two planners they say by which.
        var hasSpare = SparePlanWriter is not null;
        if (AskAccountShort is not { } ask || !PlanSettings.OnItsOwn && !hasSpare) return;
        // A ready one whose plan is out of date may be so only because the account was short.
        var toPlan = _store.List().Where(i => i.State == BacklogStates.Entered || i.State == BacklogStates.Ready && ChangedSince(i).Count > 0).ToList();
        if (toPlan.Count == 0 || !hasSpare && toPlan.Exists(i => i.IsPlanDue)) return;
        AccountShortage? shortage;
        bool now, spare = false;
        try
        {
            shortage = await ask(ct).ConfigureAwait(false);
            now = shortage is not null;
            if (now && hasSpare) (now, spare) = AskSpareShort is { } askSpare && await askSpare(ct).ConfigureAwait(false) is not null ? (true, false) : (false, true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServerLog.Log($"backlog: what the AI account has left could not be asked ({ex.GetType().Name})");
            return;
        }
        if (spare != _spareWrites) ServerLog.Log($"backlog: plans are written by {(spare ? $"the spare planner, as {string.Join(", ", shortage!.Names)} would run out before a refill" : "the usual planner again")}");
        _spareWrites = spare;
        if (now == _accountShort) return;
        _accountShort = now;
        StateChanged?.Invoke();
        // Whether anybody will look at a plan again has changed.
        Settle();
    }

    /// <summary>The items whose plans are being written now. Under the lock.</summary>
    private readonly HashSet<string> _planning = new(StringComparer.Ordinal);

    /// <summary>The repositories an agent looks over now. Under the lock.</summary>
    private readonly HashSet<string> _lookedOver = new(StringComparer.Ordinal);

    /// <summary>When an item whose planning did not get as far as the planner may be tried again. Under the lock.</summary>
    private readonly Dictionary<string, DateTime> _planAgain = new(StringComparer.Ordinal);

    public bool IsPlanning(string id) { lock (_gate) return _planning.Contains(id); }

    /// <summary>"Plan now", and "Plan again" for a ready item: its plan is written next, whatever limits there are.</summary>
    /// <param name="byUser">Asked in a window. Nobody else takes away a question the user has not answered, or lets go on what they held back.</param>
    public (Outcome Outcome, BacklogItem? Item) AskForPlan(string id, bool byUser = true)
    {
        // Before it is looked at, which asking does at once.
        if (byUser && _store.Get(id) is { } asked) FetchAnew(asked);
        return Ask(id, item => item, item =>
            item.UnassignedHost ? Outcome.NoHost : byUser ? null : item.Plan is { Questions.Count: > 0 } ? Outcome.AsksUser : item.HeldByUser ? Outcome.UsersHold : null);
    }

    /// <summary>
    /// The user was to be told how its planning ended, and it has: a plan was written and weighed, or none could be. Not of one that is
    /// being moved: the host it goes to tells them.
    /// </summary>
    internal bool OwesPlanNotice(BacklogItem i) => i is { NotifyOnPlan: true, PlanAskedAt: null, Move: null } && (i.Plan is not null || i.PlanProblem is not null) && !IsPlanning(i.Id)
        // About to be made ready: the notice would say otherwise.
        && NotReadyBecause(i) is not { IsReady: true };

    /// <summary>The notice is kept with the posts.</summary>
    internal void PlanNoticeGiven(string id) => Touch(id, i => i.NotifyOnPlan ? i with { NotifyOnPlan = false } : i);

    /// <summary>The user answers a plan's question: the item is planned again with it, at once.</summary>
    public (Outcome Outcome, BacklogItem? Item) AnswerPlan(string id, int revision, IReadOnlyList<PlanReply> answers) => Ask(id, item =>
        item.PlanRevision != revision ? null : item with
        {
            // A plan being written without the answer is not taken any more.
            PlanRevision = item.PlanRevision + 1,
            PlanProblem = null,
            PlanAnswers = [.. (item.PlanAnswers ?? []).Where(a => answers.All(n => n.Question != a.Question))
                .Concat(answers.Select(a => a with { ToPlan = item.Plan?.Revision })).TakeLast(MaxAnswers)],
        });

    /// <summary>What the user answered went to this host's planner, which has not failed at it: no agent writes over that.</summary>
    internal bool WritesNextPlan(BacklogItem i) => PlanWriter is not null && (i.PlanAskedAt is not null || i.PlanProblem is null);

    private (Outcome, BacklogItem?) Ask(string id, Func<BacklogItem, BacklogItem?> change, Func<BacklogItem, Outcome?>? refuse = null)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return (Outcome.NotFound, null);
            if (item.State is not (BacklogStates.Entered or BacklogStates.Ready)) return (Outcome.NotQueued, item);
            if (refuse?.Invoke(item) is { } why) return (why, item);
            if (change(item) is not { } changed) return (Outcome.Changed, item);
            // Whoever wants it planned wants it done.
            updated = changed with { State = BacklogStates.Entered, PlanAskedAt = item.PlanAskedAt ?? Now, StartAskedAt = null, HeldAt = null, HeldByUser = false, Move = null };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null);
        }
        Changed?.Invoke(updated);
        // Its files are free meanwhile.
        Settle();
        LookSoon();
        return (Outcome.Done, _store.Get(id) ?? updated);
    }

    public PlanSettings PlanSettings => _store.Plans;

    /// <summary>Changes what is given; null keeps it. An empty list of shared files leaves the usual ones, an empty base branch the repository's default.</summary>
    public Outcome SetPlanSettings(bool? onItsOwn, string? repository = null, IReadOnlyList<SharedPath>? shared = null, string? baseBranch = null)
    {
        lock (_gate)
        {
            var now = _store.Plans;
            if (onItsOwn is { } on) now = now with { OnItsOwn = on };
            if (repository is not null && shared is not null)
            {
                var all = new Dictionary<string, IReadOnlyList<SharedPath>>(now.Shared, StringComparer.Ordinal);
                if (shared.Count == 0) all.Remove(repository); else all[repository] = shared;
                now = now with { Shared = all };
            }
            if (repository is not null && baseBranch is not null) now = now.WithBranch(repository, baseBranch);
            if (!_store.Commit(plans: now)) return Outcome.NotSaved;
        }
        StateChanged?.Invoke();
        Settle();
        LookSoon();
        // What is merged into that branch is no leftover from now on.
        if (baseBranch is not null) FollowSoon();
        return Outcome.Done;
    }

    /// <summary>Where the work of an item with a base branch begins and ends; its agent would go by the repository's default.</summary>
    /// <param name="baseBranch">As it was when the item was taken: the project can say another since.</param>
    private static string BaseBranchNote(BacklogItem item, string? baseBranch) => baseBranch is not { } branch ? ""
        : item.Settles is { } one ? $"\n\nThe work on {one.Branch} ends on the branch {branch}, not on the repository's default branch: open its pull request into {branch}, or merge it there. Where this text says main, that is {branch}."
        : item.IsBranchSettler ? $"\n\nWork of this project ends on the branch {branch}, not on the repository's default branch. Where this text says main, that is {branch}."
        : $"\n\nThis work starts from the branch {branch} and ends on it, not on the repository's default branch: open its pull request into {branch}, or merge it there. Where this text says main, that is {branch}.";

    /// <summary>For one that settles all old branches: those that end elsewhere than the rest.</summary>
    private string OtherBasesNote(BacklogItem item)
    {
        if (!item.SettlesBranches || Branches?.Last(item.Project) is not { } seen) return "";
        var other = seen.Leftovers.Select(b => (b.Facts.Name, Base: b.Facts.Target ?? OwnersBase(item.Project, BranchLedger.NameThere(b.Facts)))).Where(b => b.Base is not null && b.Base != (BaseBranchOf(item) ?? ""))
            .Select(b => $"{b.Name} into {(b.Base is "" ? "the repository's default branch" : b.Base)}").Take(20).ToList();
        return other.Count == 0 ? "" : $"\n\nNot all of them end on the same branch. Merge {string.Join(", ", other)}.";
    }

    /// <summary>What an agent is told beside its task: what was planned, what the user answered, and how to merge what everybody changes.</summary>
    private string PlanNote(BacklogItem item)
    {
        if (item.Plan is not { } plan) return "";
        var changed = ChangedSince(item);
        var sb = new StringBuilder("\n\nThis folder is at commit ").Append(plan.CheckedCommit)
            .Append(changed.Count > 0 ? "; this work was planned against an earlier one. The plan: " : ", which this work was planned against. The plan: ").Append(plan.Summary);
        if (plan.TestedBy is { Length: > 0 } tested) sb.Append("\nTested by: ").Append(tested);
        if (plan.RefactorFirst is { Serves.Count: > 0 } first)
        {
            sb.Append("\nFirst refactor, as a pull request of its own that is on main before the rest: ").Append(first.What)
                .Append("\nIt changes no behaviour, and the existing tests stay as they are and pass. Take the smallest change of concepts that does it.");
            var others = first.Serves.Where(id => id != item.Id).Select(id => _store.Get(id)?.Title).OfType<string>().ToList();
            if (others.Count > 0) sb.Append(" It also serves: ").AppendJoin("; ", others).Append('.');
        }
        foreach (var a in item.PlanAnswers ?? []) sb.Append("\nThe user was asked: ").Append(a.Question).Append("\nand answered: ").Append(a.Answer);
        if (plan.CheckedCommit == BacklogMain.NoGit) return sb.ToString();
        if (plan.ChangesNothing)
            return sb.Append("\n\nOther agents change this repository at the same time, and any of its files. This work changes nothing in it: leave its files as they are. If one has to change after all, make that a task of its own.").ToString();
        var beside = ChangedBeside(item);
        sb.Append("\n\nOther agents change this repository at the same time").Append(beside.Count == 0 ? ", in other files" : "").Append(". The plan expects changes in: ").AppendJoin(", ", plan.Touches.Take(50));
        if (plan.Touches.Count > 50) sb.Append(" and ").Append(plan.Touches.Count - 50).Append(" more");
        sb.Append(". Stay within that where you can.");
        if (changed.Count > 0)
        {
            sb.Append("\nMain changed after the plan was written, where it works, and nobody has compared the two. This folder has those changes. Before you edit, read them and correct the plan where it no longer fits. Changed: ")
                .AppendJoin(", ", changed.Take(50).Select(p => p.Length > 0 ? p : "any file (git could not say which)"));
            if (changed.Count > 50) sb.Append(" and ").Append(changed.Count - 50).Append(" more");
            sb.Append('.');
        }
        if (beside.Count > 0)
        {
            sb.Append("\nWork that is not on main yet changes some of the same files:");
            foreach (var (other, files) in beside) sb.Append("\n- “").Append(other.Title).Append("” (").Append(other.Id).Append("): ").AppendJoin(", ", files);
            sb.Append("\nIn these files commit small, merge main often, keep both sides' changes, and run the file's tests after a merge.");
        }
        sb.Append("\nFiles that nearly every change touches, and how to merge them:");
        foreach (var by in SharedIn(RepositoryOf(item)).All.GroupBy(f => f.Merge)) sb.Append("\n- ").AppendJoin(", ", by.Select(f => f.Path)).Append(": ").Append(by.Key);
        return sb.ToString();
    }

    /// <summary>The work that has begun, is not on main yet and changes some of the item's files, and which. One that is only ready is told of this item when it starts.</summary>
    private List<(BacklogItem Item, IReadOnlyList<string> Files)> ChangedBeside(BacklogItem item)
    {
        var (own, shared) = (AsPlanned(item), SharedIn(RepositoryOf(item)));
        return [.. _store.List().Where(i => i.Id != item.Id && i.State != BacklogStates.Ready).Select(i => (Item: i, Planned: AsPlanned(i)))
            .Where(o => o.Planned.Holds && o.Planned.Repository == own.Repository)
            .Select(o => (o.Item, BacklogReadiness.CommonFiles(own, o.Planned, shared))).Where(o => o.Item2.Count > 0)];
    }

    private ITimer? _lookTimer;
    private readonly CancellationTokenSource _closing = new();

    /// <summary>
    /// Looks at the repositories, and has plans written as long as one is due, on the thread pool. A hand-over to another daemon ends it:
    /// that one begins the plan again, and removes the copy it was written in.
    /// </summary>
    /// <param name="why">Who asks, for the log.</param>
    private void LookSoon([CallerMemberName] string why = "") => InBackground("looking at the plans", async ct =>
    {
        await RemovePlanFoldersAsync(ct).ConfigureAwait(false);
        await Task.WhenAll([WatchSoonAsync(why, ct), .. Enumerable.Range(0, MaxPlanners).Select(_ => PlanAllAsync(ct))]).ConfigureAwait(false);
    });

    /// <summary>Reads what these items changed now, whatever was read before: something was said of them. What else follows comes with the next look.</summary>
    private void LookAtOnce(IReadOnlyList<string> ids, [CallerMemberName] string why = "")
    {
        InBackground("looking at what an item changed", async ct =>
        {
            foreach (var id in ids) await LookAtWorkAsync(id, null, ct).ConfigureAwait(false);
        });
        LookSoon(why);
    }

    private void InBackground(string what, Func<CancellationToken, Task> work)
    {
        if (Volatile.Read(ref _disposed) != 0 || !NudgeOnChange || !PlansFirst || _displaced) return;
        _ = Task.Run(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, FreezeToken);
            try { await work(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { ServerLog.Log($"backlog: {what} failed ({ex.GetType().Name}: {ex.Message})"); }
        });
    }

    /// <summary>A look asked for sooner than this after another is made when the time is over, once for all who ask until then.</summary>
    internal static readonly TimeSpan LooksApart = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _watchTurn = new(1, 1);
    /// <summary>Who asked for the look that has not begun yet; empty: there is none.</summary>
    private readonly List<string> _watchAskedBy = [];
    private long? _watchedAt;

    /// <summary>
    /// The look everybody shares who only follows the work. Asked for during one, another comes after it, since the one under way may have passed
    /// what changed; however many ask, it is one.
    /// </summary>
    internal async Task WatchSoonAsync(string why, CancellationToken ct)
    {
        lock (_watchAskedBy)
        {
            var waits = _watchAskedBy.Count > 0;
            if (!_watchAskedBy.Contains(why)) _watchAskedBy.Add(why);
            if (waits) return;
        }
        var (inTurn, begun) = (false, false);
        try
        {
            await _watchTurn.WaitAsync(ct).ConfigureAwait(false);
            inTurn = true;
            if (_watchedAt is { } last && LooksApart - _time.GetElapsedTime(last) is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            var asked = TakeAskers();
            begun = true;
            await WatchAsync(ct, WorkLookEvery, asked).ConfigureAwait(false);
        }
        finally
        {
            if (!begun) TakeAskers();
            if (inTurn)
            {
                if (begun) _watchedAt = _time.GetTimestamp();
                _watchTurn.Release();
            }
        }

        string TakeAskers()
        {
            lock (_watchAskedBy)
            {
                var all = string.Join(", ", _watchAskedBy);
                _watchAskedBy.Clear();
                return all;
            }
        }
    }

    private async Task PlanAllAsync(CancellationToken ct)
    {
        await Task.Yield();
        while (await PlanNextAsync(ct).ConfigureAwait(false)) { }
    }

    /// <summary>
    /// Room for planning that nobody waits for: the machine is not full. A second plan at the same time only where its
    /// capacity is measured and free, so that what runs is not slowed by a guess.
    /// </summary>
    private bool RoomToPlan(BacklogItem item)
    {
        if (NoRoom is not null) return false;
        var room = RoomFor(item).State;
        return _planning.Count == 0 ? room != BacklogRoom.Full : room == BacklogRoom.Free;
    }

    /// <summary>Has the next plan written, when one is due. False: none was, or as many as may be are being written.</summary>
    public async Task<bool> PlanNextAsync(CancellationToken ct)
    {
        if (!PlansFirst || PlanWriter is not { } usual || IsFrozen || ServerEnds() || _store.SaveError is not null) return false;
        await LookAtAccountAsync(ct).ConfigureAwait(false);
        var writer = _spareWrites && SparePlanWriter is { } spare ? spare : usual;
        BacklogItem item;
        bool lookFirst;
        lock (_gate)
        {
            if (_planning.Count >= MaxPlanners) return false;
            var items = _store.List();
            var facts = Facts(items);
            bool IsBeingPlanned(BacklogItem i) => _planning.Contains(i.Id);
            bool MayPlan(BacklogItem i) => (!_planAgain.TryGetValue(i.Id, out var at) || at <= Now) && !(_lookedOver.Contains(RepositoryOf(i)) && WantsOverview(i, items));
            var room = items.FirstOrDefault(i => i.State == BacklogStates.Entered && !IsBeingPlanned(i) && (i.IsPlanDue || MayPlan(i))) is { } some && RoomToPlan(some);
            if (PlanTurn.Next(items, i => Weigh(i, facts), i => ChangedSince(i).Count > 0, _store.Pause, PlanSettings, PlanChecks, _accountShort, room, MaxRunning - SlotsHeld(items),
                    IsBeingPlanned, MayPlan, Now, IsPutBackNews) is not { } next) return false;
            lookFirst = WantsOverview(next, items);
            // Counted before it begins: a daemon that dies over it every time must not begin it for ever.
            item = next with { PlanLooks = [.. (next.PlanLooks ?? []).Where(t => Now - t < TimeSpan.FromDays(1)), Now] };
            if (!_store.Commit(put: [item])) return false;
            if (lookFirst) _lookedOver.Add(RepositoryOf(item));
            _planning.Add(item.Id);
            _planAgain.Remove(item.Id);
        }
        Changed?.Invoke(item);
        if (lookFirst)
        {
            await LookOverAsync(writer, item, ct).ConfigureAwait(false);
            return await PlanNextAsync(ct).ConfigureAwait(false);
        }
        PlanUse? use = null;
        string? problem = null;
        var (ended, begun) = (false, false);
        List<PutBack> told = [];
        try
        {
            (problem, use) = await WritePlanAsync(writer, item, b => begun = b, t => told = t, ct).ConfigureAwait(false);
            // The spare one can't work here (too old, a folder it can't be held to). Whoever asked for the plan gets it from the usual
            // one, short or not, as without a spare.
            if (!begun && writer != usual && item.PlanAskedAt is not null)
                (problem, use) = await WritePlanAsync(usual, item, b => begun = b, t => told = t, ct).ConfigureAwait(false);
            ended = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: planning {item.Id} failed ({ex.GetType().Name}: {ex.Message})");
            problem = "The plan could not be written";
            ended = true;
        }
        finally
        {
            BacklogItem? after = null;
            // In one step: seen as neither planned nor being planned, it would be planned twice.
            lock (_gate)
            {
                _planning.Remove(item.Id);
                if (_store.Get(item.Id) is { } i)
                {
                    // Only a try the planner was asked in counts, and one it was let finish.
                    if (!begun || !ended) i = i with { PlanLooks = [.. (i.PlanLooks ?? []).Where(t => t != item.PlanLooks![^1])] };
                    if (!begun && ended) PlanLater(i.Id);
                    // It was told and gave no plan: the old one stands.
                    if (begun && ended && problem is not null) i = i with { PutBackTold = told };
                    // Cancelled (a hand-over, the end of the daemon): what the user asked for stays asked for.
                    if (ended)
                        i = i with
                        {
                            PlanProblem = problem, PlanUse = use is null ? i.PlanUse : i.PlanUse + use,
                            // An answer given while it was written asks for another.
                            PlanAskedAt = i.PlanRevision == item.PlanRevision ? null : i.PlanAskedAt,
                        };
                    _store.Put(after = i);
                }
            }
            if (after is not null) Changed?.Invoke(after);
        }
        Settle();
        return true;
    }

    /// <summary>Planning did not get as far as the planner. Under the lock.</summary>
    private void PlanLater(string id)
    {
        foreach (var gone in _planAgain.Keys.Where(k => _store.Get(k) is null).ToList()) _planAgain.Remove(gone);
        _planAgain[id] = Now + PlanRetry;
    }

    /// <summary>The items an agent looks over together, and is told of when it plans one of them.</summary>
    private List<BacklogItem> InRepositoryOf(BacklogItem item, IReadOnlyList<BacklogItem> items) =>
        [.. items.Where(i => i.Id != item.Id && !i.UnassignedHost && (i.IsWaiting || i.HoldsFiles) && RepositoryOf(i) == RepositoryOf(item))];

    /// <summary>
    /// Nobody has yet said what it needs first, and there are others it might need. Asked when its turn to be planned comes, so items that come
    /// meanwhile are looked over with it. What the user waits for goes without.
    /// </summary>
    private bool WantsOverview(BacklogItem item, IReadOnlyList<BacklogItem> items) =>
        item is { Plan: null, Overview: null, PlanAskedAt: null } && item.Priority != BacklogPriority.Urgent && InRepositoryOf(item, items).Count > 0;

    /// <summary>
    /// Has an agent look over the repository's items before this one is planned. What it says is kept per item, unless the task was changed
    /// meanwhile. When it gives no answer, this item is planned as if there were no overview; the others are looked over when their turn comes.
    /// </summary>
    private async Task LookOverAsync(IPlanWriter writer, BacklogItem item, CancellationToken ct)
    {
        IReadOnlyList<BacklogItem> asked = [item];
        OverviewAnswer? answer = null;
        string? problem = null;
        var ended = false;
        try
        {
            problem = await InCopyAsync(item, async (folder, _, _) =>
            {
                var others = InRepositoryOf(item, _store.List());
                var unplanned = BacklogOrder.WithinProject(others.Where(i => i is { State: BacklogStates.Entered, Plan: null, Overview: null })).Take(BacklogOverview.MaxItems - 1).ToList();
                asked = [item, .. unplanned];
                answer = new OverviewAnswer(null); // asked, and no answer yet
                answer = await writer.LookOverAsync(new OverviewRequest(asked, [.. others.Except(unplanned).Take(BacklogOverview.MaxItems)]), folder, ct).ConfigureAwait(false);
                return answer.Problem;
            }, ct).ConfigureAwait(false);
            ended = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: the overview for {item.Id} failed ({ex.GetType().Name}: {ex.Message})");
            (problem, ended) = ("The plan could not be written", true);
        }
        finally
        {
            var changed = new List<BacklogItem>();
            lock (_gate)
            {
                _planning.Remove(item.Id);
                _lookedOver.Remove(RepositoryOf(item));
                var begun = answer is { Begun: true };
                if (ended && !begun) PlanLater(item.Id);
                // Counted only against a daemon that dies over it: a look that is over is no try at a plan.
                if (_store.Get(item.Id) is { } own) _store.Put(own with { PlanLooks = [.. (own.PlanLooks ?? []).Where(t => t != item.PlanLooks![^1])] });
                if (ended)
                    foreach (var read in asked)
                    {
                        if (_store.Get(read.Id) is not { } i) continue;
                        var now = i;
                        if (begun && i.PlanRevision == read.PlanRevision && (answer!.Notes?.GetValueOrDefault(i.Id) ?? (i.Id == item.Id ? OverviewNote.Nothing : null)) is { } note)
                            now = now with { Overview = note };
                        if (i.Id == item.Id) now = now with { PlanUse = answer?.Use is { } use ? now.PlanUse + use : now.PlanUse, PlanProblem = begun ? null : problem };
                        if (now == i) continue;
                        _store.Put(now);
                        changed.Add(now);
                    }
            }
            foreach (var i in changed) Changed?.Invoke(i);
        }
        if (problem is not null) ServerLog.Log($"backlog: no overview for {item.Id} ({problem})");
        Settle();
    }

    /// <summary><c>Problem</c> is null when the plan was stored, or was not needed any more.</summary>
    private async Task<(string? Problem, PlanUse? Use)> WritePlanAsync(IPlanWriter writer, BacklogItem item, Action<bool> begins, Action<List<PutBack>> tells, CancellationToken ct)
    {
        // Before a copy is made and the planner asked: without what the task says to read first, a plan would be a guess.
        var named = PlanNamedFiles.Read(item.Prompt, Home, FolderOf(item), item.Files);
        if (named.MissingFirst.Count > 0) return (PlanNamedFiles.Problem(named.MissingFirst), null);
        PlanPictures? copied;
        try { copied = await PlanPictures.CopyAsync(named.Pictures, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ("The attached pictures can't be read on this host", null); }
        using var pictures = copied;
        PlanUse? used = null;
        var said = await InCopyAsync(item, async (folder, main, baseBranch) =>
        {
            var shared = SharedIn(RepositoryOf(item));
            var asked = item.Plan is { } old ? item with { Plan = old with { ChangedSince = [.. shared.Without(old.ChangedSince.Union(main.Changed))] } } : item;
            var items = _store.List();
            var beside = InRepositoryOf(item, items);
            // One of another repository too, when it was put back: the planner is to know that it may not come.
            beside.AddRange(items.Where(i => i.PutBack is not null && item.Plan?.DependsOn.Contains(i.Id) == true && beside.All(b => b.Id != i.Id)));
            List<PutBack> told = [.. beside.Select(b => b.PutBack).OfType<PutBack>()];
            tells(told);
            begins(true);
            var (plan, problem, use, begun) = await writer.WriteAsync(new PlanRequest(asked, beside, shared, named, pictures), folder, main.Head!, ct).ConfigureAwait(false);
            begins(begun);
            used = use;
            if (plan is null) return problem ?? "The plan could not be written";
            var (outcome, _, wrong) = SetPlan(item.Id, plan with { CheckedCommit = main.Head!, BaseBranch = baseBranch }, item.PlanRevision, told);
            return outcome switch
            {
                Outcome.Refused => "The planning agent's plan can't be used: " + wrong,
                Outcome.NotSaved => NotSavedText,
                _ => null,
            };
        }, ct).ConfigureAwait(false);
        return (said, used);
    }

    /// <summary>
    /// Has <paramref name="read"/> work in a copy of main that is there for <paramref name="item"/> as long as it takes. What went wrong, in the
    /// user's words, and which code was looked at; null: nothing.
    /// </summary>
    /// <param name="read">Given the copy, main, and the base branch that was read: the project's may be changed meanwhile.</param>
    private async Task<string?> InCopyAsync(BacklogItem item, Func<string, MainNow, string?, Task<string?>> read, CancellationToken ct)
    {
        var baseBranch = BaseBranchOf(item);
        if (MainFor(item, item.Plan?.CheckedCommit ?? BacklogMain.NoGit, baseBranch, ct) is not { } reading) return "The project's code can't be read";
        var main = await reading.ConfigureAwait(false);
        if (main.Head is not { } head) return main.Error ?? "The project's main branch can't be read";
        if (FolderOf(item) is not { } folder) return "The project's folder isn't known on this host";
        BacklogWorktree? copy = null;
        string? LookedAt(string? problem) => problem is null || main.Branch is not { } branch ? problem : $"{problem.TrimEnd('.')}. Looked at the branch {branch}, commit {head[..8]}";
        try
        {
            if (head != BacklogMain.NoGit)
            {
                bool Record(BacklogWorktree made)
                {
                    var planned = made with { BaseBranch = baseBranch };
                    lock (_gate)
                    {
                        if (_store.Get(item.Id) is not { } i || !_store.Commit(put: [i with { PlanWorktree = planned }])) return false;
                        copy = planned;
                        return true;
                    }
                }
                if (PlanFolders is not { } folders || await folders.CreateAsync(folder, item.Id, ct, Record, head).ConfigureAwait(false) is not { } made)
                    return LookedAt("A copy of the project to plan in could not be made");
                folder = made.Path;
            }
            return LookedAt(await read(folder, main, baseBranch).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServerLog.Log($"backlog: planning {item.Id} failed ({ex.GetType().Name})");
            return LookedAt("The plan could not be written");
        }
        finally
        {
            // After a hand-over it is the other daemon's to remove; the item names it.
            if (copy is not null && !IsFrozen) await RemovePlanFolderAsync(item.Id, copy, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Copies a daemon left behind that was killed while a plan was written.</summary>
    private async Task RemovePlanFoldersAsync(CancellationToken ct)
    {
        foreach (var item in _store.List().Where(i => i.PlanWorktree is not null && !IsPlanning(i.Id)))
            await RemovePlanFolderAsync(item.Id, item.PlanWorktree!, ct).ConfigureAwait(false);
    }

    private async Task RemovePlanFolderAsync(string id, BacklogWorktree copy, CancellationToken ct)
    {
        if (PlanFolders is not { } folders) return;
        string state;
        try { state = await folders.CleanupAsync(copy, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
        if (GitBacklogWorktrees.IsKeptForNow(state)) return; // with the next plan, or the next start of the server
        // Kept: something wrote there. It is said once and not looked at again.
        if (state != "removed") ServerLog.Log($"backlog: the copy {copy.Path} a plan was written in: {state}");
        Touch(id, i => i.PlanWorktree == copy ? i with { PlanWorktree = null } : i);
    }
}
