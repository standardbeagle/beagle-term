using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;
using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// No work is left on an unmerged branch (docs/design/backlog/DESIGN.md §11; statewalk model <c>branch-lifecycle</c>). The branches are the
/// <see cref="BranchLedger"/>'s to know; here is what the backlog does about them: it asks the agent that still has its terminal, else
/// queues an item that settles the branch, and starts nothing else in the project while work is left behind. One item may settle all of them.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>How often the branches of the projects are looked at.</summary>
    internal static readonly TimeSpan BranchesEvery = TimeSpan.FromMinutes(5);

    public BranchLedger? Branches { get; init; }

    /// <summary>The projects whose branches are followed: those of this host that the backlog or the user keeps.</summary>
    public Func<IReadOnlyList<(string Key, string Name)>> FollowedProjects { get; init; } = () => [];

    /// <summary>Asks the agent in a terminal to go on, as a message; false: it could not be told.</summary>
    public Func<string, string, CancellationToken, Task<bool>>? AskAgent { get; set; }

    /// <summary>After every look at a project (its name): the owner of the notice says what is new, once.</summary>
    public Action<ProjectBranches, string>? BranchesSeen { get; set; }

    /// <summary>Which projects were looked at before: what an old project had left over by then gets one item for all of it. Null: nobody keeps that.</summary>
    public BranchesTold? Told { get; init; }

    /// <summary>Projects where only what settles a leftover starts, and until their first look those that were not looked at yet.</summary>
    private volatile IReadOnlySet<string> _heldByBranches = new HashSet<string>(StringComparer.Ordinal);
    private readonly SemaphoreSlim _follows = new(1, 1);
    /// <summary>1 while a look waits for the one under way.</summary>
    private int _followWaits;
    private ITimer? _followTimer;

    /// <summary>What keeps items from starting: the user's pause, and the projects with work left behind.</summary>
    private BacklogPause HeldNow => _store.Pause with { Leftovers = _heldByBranches };

    /// <summary>Which branches hold a project's new work up, by name, for every client alike.</summary>
    private string LeftoversText(string project) => Branches?.Last(project) is { } seen
        ? !seen.Leftovers.Any() ? "Whether work was left on the project's branches can't be told: " + seen.Problem : $"Work that is {BranchFacts.Lacking(seen.Leftovers.Select(b => b.Facts))} is left on {Named([.. seen.Leftovers.Select(b => b.Facts.Name)])}. Merge or drop it first"
        : "The project's branches are being read";

    internal static string Named(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "a branch",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };

    private void StartFollowing()
    {
        if (Branches is null || _followTimer is not null) return;
        // Nothing starts in a project on the word of a daemon that has not looked at it.
        _heldByBranches = FollowedProjects().Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        _followTimer = _time.CreateTimer(CallbackGuard.ForTimer("backlog branches", m => ServerLog.Log(m), FollowSoon, _time), null, TimeSpan.FromSeconds(2), BranchesEvery);
    }

    /// <summary>
    /// A project's first item waits until its branches have been looked at: called under the lock the item is added in, so that no tick
    /// comes between. True: the caller has them looked at now (<see cref="FollowSoon"/>).
    /// </summary>
    private bool HoldUntilSeen(string project)
    {
        if (Branches is null || Branches.Last(project) is not null || !NudgeOnChange) return false;
        _heldByBranches = _heldByBranches.Append(project).ToHashSet(StringComparer.Ordinal);
        return true;
    }

    /// <summary>Looks at the branches on the thread pool. A hand-over to another daemon ends it, and waits for what is being removed.</summary>
    private void FollowSoon()
    {
        if (Branches is null || Volatile.Read(ref _disposed) != 0 || !NudgeOnChange) return;
        lock (_cleanups)
        {
            if (IsFrozen || _displaced) return;
            _cleanups.RemoveAll(t => t.IsCompleted);
            _cleanups.Add(Task.Run(async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, FreezeToken);
                try { await FollowBranchesAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception ex) { ServerLog.Log($"backlog: looking at the branches failed ({ex.GetType().Name}: {ex.Message})"); }
            }));
        }
    }

    /// <summary>
    /// One look at the branches of every followed project, and what follows from it. Asked for during one, another comes after it, since the
    /// one under way may have passed what changed; however many ask, it is one.
    /// </summary>
    public async Task FollowBranchesAsync(CancellationToken ct)
    {
        if (Branches is not { } ledger || Interlocked.Exchange(ref _followWaits, 1) == 1) return;
        try { await _follows.WaitAsync(ct).ConfigureAwait(false); }
        finally { Volatile.Write(ref _followWaits, 0); }
        try
        {
            // Read before the projects: one that is added meanwhile is held, and not taken for one that is gone.
            var held = _heldByBranches;
            var projects = FollowedProjects();
            var known = projects.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in held.Where(p => !known.Contains(p)).ToList()) Hold(gone, false);
            ledger.Merged.BeginRun();
            foreach (var (key, name) in projects)
            {
                try { await FollowAsync(ledger, key, name, asked: false, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    ServerLog.Log($"backlog: the branches of {name} could not be looked at ({ex.GetType().Name}: {ex.Message})");
                    // Not known to have work left is no reason to stand still.
                    if (ledger.Last(key) is null) Hold(key, false);
                }
            }
            ledger.Drops.Sweep();
        }
        finally { _follows.Release(); }
    }

    /// <summary>One project's branches, now: also after somebody merged or dropped one. Null: this server hands over, and does nothing about them.</summary>
    public async Task<ProjectBranches?> FollowBranchesAsync(string project, string name, CancellationToken ct)
    {
        if (Branches is not { } ledger) return null;
        Task<ProjectBranches> look;
        lock (_cleanups)
        {
            // While another daemon takes over, that one acts on what it finds; this one only looks.
            if (IsFrozen || _displaced) return null;
            _cleanups.RemoveAll(t => t.IsCompleted);
            // A freeze waits for it, and ends it.
            _cleanups.Add(look = Task.Run(async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, FreezeToken);
                await _follows.WaitAsync(cts.Token).ConfigureAwait(false);
                try { return await FollowAsync(ledger, project, name, asked: true, cts.Token).ConfigureAwait(false); }
                finally { _follows.Release(); }
            }, CancellationToken.None));
        }
        try { return await look.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <param name="asked">Somebody looks at the list: every worktree is read as it is now.</param>
    private async Task<ProjectBranches> FollowAsync(BranchLedger ledger, string project, string name, bool asked, CancellationToken ct)
    {
        var first = ledger.Last(project) is null;
        // No item is over, and no leftover settled, on the word of files that were read before.
        var open = _store.List().Where(i => i.Project == project && (i.Settles is not null || i is { State: BacklogStates.Finished, Plan: null, Landing: null or BacklogLanding.Waiting }))
            .Select(i => Owns(i)).ToList();
        bool Decides(BranchFacts f) => f.Commits == 0 && open.Any(own => IsOneOf(own, f));
        var now = await ledger.LookAsync(project, ct, asked, Decides).ConfigureAwait(false);
        foreach (var item in _store.List().Where(i => i.Project == project)) await NoteOwnBranchesAsync(item, ct).ConfigureAwait(false);
        var claim = ClaimsOn(project);
        if (ledger.HasToTidy(now, claim) && await ledger.TidyAsync(project, claim, ct).ConfigureAwait(false) > 0)
            now = await ledger.LookAsync(project, ct, now: false, Decides).ConfigureAwait(false);

        var given = ledger.Drops.List().Where(d => d.Project == project).Select(d => d.Branch).ToHashSet(StringComparer.Ordinal);
        foreach (var item in _store.List().Where(i => i.Project == project))
        {
            Record(item, now, given);
            // Started before the branches were first read.
            if (item is { SettlesBranches: true, State: BacklogStates.Running, ToSettle: null } && !now.Unread)
                Touch(item.Id, i => i is { State: BacklogStates.Running, ToSettle: null } ? i with { ToSettle = WithLeftovers(null, now) } : i);
            await AskToLandAsync(item, now, ct).ConfigureAwait(false);
        }
        ForgetSettled(project, now, given);
        SettleAtFirstLook(project, name, now);
        if (SettlerOfAll(_store.List(), project) is null)
            foreach (var b in now.Leftovers.Where(b => IsOurs(b.Facts.Name)).ToList()) SettleBranch(project, name, b, byUser: false);
        // What can't be read now is not settled by that: what held the project before goes on holding it.
        Hold(project, now.Leftovers.Any() || (now.Unread && !first && _heldByBranches.Contains(project)));
        Count(FollowedProjects());
        TellFetchTroubles();
        if (!now.Unread || now.Leftovers.Any()) BranchesSeen?.Invoke(now, name);
        return now;
    }

    /// <summary>
    /// What was left over before this server ever looked at a project gets one item for all of it, whoever made the branches: the project would
    /// stand still until somebody noticed, or get an agent for each. Once; a restart is no first look, and removing the item is an answer.
    /// </summary>
    private void SettleAtFirstLook(string project, string name, ProjectBranches now)
    {
        if (Told is not { } told || told.WasLookedAt(project)) return;
        // It got another key while its branches were read: the look under that one says.
        if (FollowedProjects().All(p => p.Key != project)) return;
        if (now.Leftovers.Any() ? SettleBranches(project, name).Outcome != Outcome.NotSaved : now.Problem is null) told.LookedAt(project);
    }

    /// <summary>An item that waits to settle a branch goes with it: somebody merged or dropped that first, and no agent is sent for nothing.</summary>
    private void ForgetSettled(string project, ProjectBranches now, IReadOnlySet<string> given)
    {
        var left = now.NotOnMain.Select(b => b.Facts.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var item in _store.List().Where(i => i.Project == project && i.IsWaiting && !HasAnswers(i) && i.Settles is { } s && !left.Contains(s.Branch)))
        {
            // What could not be read is not settled for that; a drop is known either way.
            if (now.Problem is not null && !given.Contains(item.Settles!.Branch)) continue;
            if (Remove(item.Id) == Outcome.Done) ServerLog.Log($"backlog: {item.Id} is not needed any more: {item.Settles!.Branch} is merged or dropped");
        }
        if (now.Problem is null && !now.Leftovers.Any() && SettlerOfAll(_store.List(), project) is { IsWaiting: true } all && !HasAnswers(all) && Remove(all.Id) == Outcome.Done)
            ServerLog.Log($"backlog: {all.Id} is not needed any more: nothing is left over in {all.ProjectName}");
    }

    /// <summary>How many branches of each followed project have work that is not on main, and how many of those are left over; as last looked at.</summary>
    public IReadOnlyList<(string Project, string Name, int NotOnMain, int Leftovers)> BranchCounts { get; private set; } = [];

    /// <summary>Tells the clients when the counts are others than before.</summary>
    private void Count(IReadOnlyList<(string Key, string Name)> projects)
    {
        List<(string, string, int, int)> now = [.. from p in projects
            let seen = Branches?.Last(p.Key)
            where seen is not null && seen.NotOnMain.Any()
            select (p.Key, p.Name, seen.NotOnMain.Count(), seen.Leftovers.Count())];
        if (now.SequenceEqual(BranchCounts)) return;
        BranchCounts = now;
        StateChanged?.Invoke();
    }

    private void Hold(string project, bool held)
    {
        lock (_gate)
        {
            if (_heldByBranches.Contains(project) == held) return;
            var next = _heldByBranches.ToHashSet(StringComparer.Ordinal);
            if (held) next.Add(project); else next.Remove(project);
            _heldByBranches = next;
        }
        StateChanged?.Invoke();
        Nudge();
    }

    /// <summary>When the last item that worked on a branch ended; null: none is known. One that came to settle it is none of them.</summary>
    public DateTime? LastWorkOn(string branch) =>
        _store.List().Where(i => !i.IsBranchSettler && i.Worktree?.Branch == branch).Max(i => i.EndedAt);

    /// <summary>Whether this terminal was started to settle branches.</summary>
    public bool IsSettler(string processId) => _store.List().Any(i => i.IsBranchSettler && i.ProcessId == processId);

    /// <summary>A branch the backlog or a chat's thread made for itself.</summary>
    internal static bool IsOurs(string branch) => branch.StartsWith("bl/", StringComparison.Ordinal) || GitBacklogWorktrees.IsThreadBranch(branch);

    /// <summary>The ended items whose folder was asked for the branches made in it, and when each ended.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _askedWhatItMade = new(StringComparer.Ordinal);

    /// <summary>
    /// Puts down that the branches an ended item's agent made in its folder are the item's, and end when they are merged: on the item, and on
    /// record (<see cref="LifetimeStore"/>). Git's own record of that folder has them, and it goes with the folder, so this comes before any
    /// clean-up of it. One the agent only worked on is not among them. Asked once for each end. False: git or the disk gave no answer.
    /// </summary>
    private async Task<bool> NoteOwnBranchesAsync(BacklogItem item, CancellationToken ct)
    {
        if (Branches is null || item is not { IsBranchSettler: false, State: BacklogStates.Finished or BacklogStates.Failed, StartedAt: { } started, EndedAt: { } ended, Worktree: { Path: var folder } tree }
            || _askedWhatItMade.TryGetValue(item.Id, out var asked) && asked == ended || RepositoryGit.PlaceOf(folder) is null) return true;
        if (await BranchReader.MadeInAsync(folder, item.ReopenedAt is { } again && again > started ? again : started, ended, tree.BaseBranch, b => BacklogBranchName.IsFor(b, item.Id) || b == tree.Branch, ct).ConfigureAwait(false) is not { } names
            || await RepositoryGit.CommonAsync(folder, ct).ConfigureAwait(false) is not { } repository) return false;
        var made = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names.Where(n => MayBeOwn(item, n)))
        {
            var (tip, told) = await RepositoryGit.CommitAsync(folder, "refs/heads/" + name, ct).ConfigureAwait(false);
            if (!told) return false;
            if (tip is null) continue;
            made[name] = tip;
            try
            {
                if (Branches.Lifetimes?.Store is not { } records) continue;
                var (branch, known) = (Thing.Branch(repository, name), records.Get(Thing.Branch(repository, name)));
                // That of an earlier branch of this name says nothing of this one.
                if (known is null || known.End.Kind != EndKind.Outlives && await BranchLedger.BeginningAsync(folder, name, ct).ConfigureAwait(false) is { } began && BranchLedger.IsAnother(began.At, known.Made))
                    records.Write(branch, LifetimeOwner.Item(item.Id), LifetimeEnd.Merged);
            }
            catch (IOException) { return false; }
        }
        _askedWhatItMade[item.Id] = ended;
        if (made.Count > 0)
            Touch(item.Id, i => i.EndedAt == ended ? i with { BranchTips = new Dictionary<string, string>(made.Concat(i.BranchTips ?? new Dictionary<string, string>()).DistinctBy(t => t.Key), StringComparer.Ordinal) } : i);
        return true;
    }

    /// <summary>
    /// What the backlog says of a merged branch. An item that is not over keeps all of its branches: its agent may have done nothing yet, which
    /// is not the same as merged, and one that was reopened goes on with them. Those named for an item, and those put down for it, go once it is
    /// over. That its agent was seen on one does not make it the item's, and neither does a name like an item's that no item here has.
    /// </summary>
    private Func<BranchFacts, string?, BranchClaim?> ClaimsOn(string project)
    {
        var items = _store.List().Where(i => i.Project == project).ToList();
        // One that settles branches has none of its own but that named for it: what it came for goes as soon as it is merged, if its agent is not in the folder.
        var owners = items.Select(i => (Item: i, Owns: i.IsBranchSettler ? b => BacklogBranchName.IsFor(b, i.Id) : Owns(i), IsNamed: IsNamedFor(i))).ToList();
        return (facts, putDownFor) =>
        {
            if (items.FirstOrDefault(i => i.IsActive && (i.Worktree?.Branch == facts.Name || BacklogBranchName.IsFor(facts.Name, i.Id))) is { } atIt) return Open(atIt);
            var its = owners.Where(o => IsOneOf(o.Owns, facts)).Select(o => o.Item).ToList();
            // As it is now: it may have been added since.
            if (putDownFor is not null && its.All(i => i.Id != putDownFor) && _store.Get(putDownFor) is { } put) its.Add(put);
            if (its.FirstOrDefault(i => i.State is not (BacklogStates.Finished or BacklogStates.Failed)) is { } open) return Open(open);
            if (its.Count == 0) return null;
            return (owners.Any(o => IsOneOf(o.IsNamed, facts)) ? BranchClaim.Ended : new(MergedVerdict.Unproven, "an agent worked on it, and nothing says that it made it")) with
            {
                Hold = () => Hold(its), Folders = [.. its.SelectMany(i => (i.KeptWorktrees ?? []).Select(k => k.Worktree.Path).Append(i.Worktree?.Path)).OfType<string>()],
            };
        };
        IDisposable? Hold(IReadOnlyList<BacklogItem> its)
        {
            lock (_cleanups)
            {
                // As they are now: reading the repository took a while. Whoever reopens one is refused until this is done.
                if (its.Any(i => _cleaning.Contains(i.Id) || _store.Get(i.Id) is { State: not (BacklogStates.Finished or BacklogStates.Failed) })) return null;
                foreach (var item in its) _cleaning.Add(item.Id);
            }
            return new Releaser(() => { lock (_cleanups) foreach (var item in its) _cleaning.Remove(item.Id); });
        }
        static BranchClaim Open(BacklogItem item) => new(MergedVerdict.Stays, $"its item {item.Id} is not over");
    }

    /// <summary>BeagleTerm gave it to the item, or it has the item's name.</summary>
    private static Func<string, bool> IsNamedFor(BacklogItem item) => branch => BacklogBranchName.IsFor(branch, item.Id)
        || !item.IsBranchSettler && (item.Worktree?.Branch == branch || item.KeptWorktrees?.Any(k => k.Worktree.Branch == branch) == true);

    private sealed class Releaser(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>Whether it is one of these branches, or what only the remote's copy of one holds.</summary>
    private static bool IsOneOf(Func<string, bool> isOwn, BranchFacts facts) => isOwn(facts.Name) || isOwn(BranchLedger.NameThere(facts));

    private static IReadOnlyList<string> WithLeftovers(IReadOnlyList<string>? names, ProjectBranches now) =>
        [.. (names ?? []).Union(now.Leftovers.Select(b => b.Facts.Name), StringComparer.Ordinal)];

    /// <summary>
    /// The one rule for which branches are an item's own: those BeagleTerm gave it, those its agents worked on (its earlier starts too), and those
    /// named for it, wherever they were made. One named for another item is that one's, whoever had a look at it; one that is none of these has
    /// no known owner, and is nobody's here.
    /// </summary>
    /// <param name="made">What git says was committed in its own folder, when somebody asked.</param>
    private Func<string, bool> Owns(BacklogItem item, IEnumerable<string>? made = null)
    {
        var given = (item.KeptWorktrees ?? []).Select(k => k.Worktree.Branch).Append(item.Worktree?.Branch).Append(item.Settles?.Branch).OfType<string>();
        var own = SeenOn(item).Concat(made ?? []).Where(b => MayBeOwn(item, b)).Concat(given).ToHashSet(StringComparer.Ordinal);
        return branch => own.Contains(branch) || BacklogBranchName.IsFor(branch, item.Id);
    }

    /// <summary>Not when it is named for another item, unless this one was sent, or asked, to settle that very branch.</summary>
    private static bool MayBeOwn(BacklogItem item, string branch) => !BacklogBranchName.IsForAnother(branch, item.Id)
        || item.Settles?.Branch == branch || item.ToSettle?.Contains(branch) == true
        || item.AskedToSettle?.Any(a => a.StartsWith(branch + " ", StringComparison.Ordinal)) == true;

    /// <summary>
    /// What became of an ended item's work, on the item: a plan has it watched already (<see cref="WatchAsync"/>), one without a plan learns it
    /// here. And its worktree is gone once somebody has removed it.
    /// </summary>
    private void Record(BacklogItem item, ProjectBranches now, IReadOnlySet<string> given)
    {
        if (item.IsActive || item.Worktree is not { } worktree) return;
        var own = Owns(item);
        var left = now.NotOnMain.Any(b => IsOneOf(own, b.Facts));
        var committed = now.NotOnMain.Any(b => b.Facts.Commits > 0 && IsOneOf(own, b.Facts));
        var there = Directory.Exists(worktree.Path);
        var gaveUp = given.Any(own);
        var after = Touch(item.Id, i =>
        {
            if (i.IsActive || i.Worktree != worktree) return i;
            if (i.WorktreeState is not (null or "removed" or "active") && !there) i = i with { WorktreeState = "removed" };
            if (i is not { State: BacklogStates.Finished, Plan: null }) return i;
            return i.Landing switch
            {
                null when left => i with { Landing = BacklogLanding.Waiting, Worked = i.Worked || committed },
                // What could not be read is not on main for that.
                BacklogLanding.Waiting when !left && now.Problem is null =>
                    BacklogClosingWord.AfterLanding(i with { Landing = gaveUp ? BacklogLanding.GivenUp : BacklogLanding.Landed }),
                _ => i,
            };
        });
        if (item.IsUnclosed && after is { IsUnclosed: false }) EndLeaseUnlessUnclosed(after, "all its work is on main");
    }

    /// <summary>An item that settled a branch, or tried to: it stays while the branch does, or the next look would send another agent.</summary>
    private bool StillSettles(BacklogItem item) =>
        item.Settles is { } s && Branches?.Last(item.Project) is { } seen && (seen.Problem is not null || seen.NotOnMain.Any(b => b.Facts.Name == s.Branch));

    /// <summary>What an item's own branches hold that is not on main, in words; null: nothing, so the item may be forgotten.</summary>
    public async Task<string?> WorkLeftAsync(BacklogItem item, CancellationToken ct) =>
        (await WorkLeftAsync([item], ct).ConfigureAwait(false)).GetValueOrDefault(item.Id);

    /// <summary>The same for several, by id; each repository is read once.</summary>
    public async Task<IReadOnlyDictionary<string, string>> WorkLeftAsync(IEnumerable<BacklogItem> items, CancellationToken ct)
    {
        var left = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Branches is not { } ledger) return left;
        // One that settles a branch has no worktree of its own; it is what says that an agent was sent for that commit already.
        foreach (var group in items.Select(i => (Item: i, Checkout: (i.Worktree ?? i.KeptWorktrees?.FirstOrDefault()?.Worktree)?.Checkout ?? (i.Settles is null ? null : ProjectRoot(i.Project))))
                     .Where(i => i.Checkout is not null).GroupBy(i => (Checkout: i.Checkout!, i.Item.Project), i => i.Item))
        {
            var branches = group.ToDictionary(i => i.Id, i => Owns(i), StringComparer.Ordinal);
            var (found, problem) = await ledger.LeftAsync(group.Key.Project, group.Key.Checkout, b => branches.Values.Any(own => own(b)), ct).ConfigureAwait(false);
            foreach (var (id, own) in branches)
                if (problem is not null) left[id] = $"Whether its work is on {BaseBranchOf(group.First(i => i.Id == id)) ?? "main"} can't be told: {problem}";
                else if (found.FirstOrDefault(f => IsOneOf(own, f)) is { } f) left[id] = LeftText(f);
        }
        return left;
    }

    /// <summary>Why what names a branch may not go yet, and the two ways on.</summary>
    internal static string LeftText(BranchFacts f) => $"{Left(f)} on {f.Name}, and not on {f.TargetName}. Merge it, or drop it with a reason: bctl branches drop {f.Name}";

    /// <summary>
    /// The agent rests with its terminal open and its work is not on main: it is asked to bring it there, once for each commit it got to. Not
    /// while it waits for the user or for something it started. One that settles all of a project's branches is asked in the same way to go on
    /// with those left over: once for all there are, and again when there is another, or one got to another commit.
    /// </summary>
    private async Task AskToLandAsync(BacklogItem item, ProjectBranches now, CancellationToken ct)
    {
        if (item is not { State: BacklogStates.Running, ProcessId: { } pid } || AskAgent is not { } ask || SlotOf(item) is not { Finished: true }) return;
        if (item.SettlesBranches)
        {
            await AskToSettleAsync(item, pid, now, ask, ct).ConfigureAwait(false);
            return;
        }
        var own = Owns(item);
        var work = now.NotOnMain.FirstOrDefault(b => IsOneOf(own, b.Facts) && b.Request is not { State: "open" });
        if (work is null || item.AskedToLand == work.Facts.Tip) return;
        // On record first: asked twice is worse than, after a crash, once by the next look at the branch.
        if (Touch(item.Id, i => i.State == BacklogStates.Running && i.ProcessId == pid ? i with { AskedToLand = work.Facts.Tip } : i)?.AskedToLand != work.Facts.Tip) return;
        if (!await ask(pid, $"Your task is not finished: {Left(work.Facts)} on {work.Facts.Name}, and not on {work.Facts.TargetName}. Commit what belongs to the task, push it, "
            + (work.Facts.Target is { } into ? $"open the pull request into {into} if there is none and " : "open the pull request if there is none and ") + "follow it until it is merged. If the work is not wanted after all, drop it on record: "
            + $"bctl branches drop {work.Facts.Name} --reason \"why\".", ct).ConfigureAwait(false))
            ServerLog.Log($"backlog: the agent of {item.Id} could not be asked to bring its work to {work.Facts.TargetName}");
    }

    /// <summary>What it left on its own branches counts with those left over: that keeps the project from new work just the same.</summary>
    private async Task AskToSettleAsync(BacklogItem item, string pid, ProjectBranches now, Func<string, string, CancellationToken, Task<bool>> ask, CancellationToken ct)
    {
        var own = Owns(item);
        var left = now.NotOnMain.Where(b => b.Standing == BranchStanding.Leftover || IsOneOf(own, b.Facts) && b.Request is not { State: "open" }).Select(b => b.Facts).ToList();
        var asked = item.AskedToSettle ?? [];
        if (left.All(f => asked.Contains(At(f)))) return;
        // Those that are gone need no more record. On record first, as with one branch.
        List<string> told = [.. asked.Where(a => now.NotOnMain.Any(b => At(b.Facts) == a)).Union(left.Select(At))];
        if (Touch(item.Id, i => i.State == BacklogStates.Running && i.ProcessId == pid ? i with { AskedToSettle = told } : i)?.AskedToSettle?.SequenceEqual(told) != true) return;
        if (!await ask(pid, $"Your task is not finished: work is {BranchFacts.Lacking(left)} on {Named([.. left.Select(f => f.Name)])}. Merge each{Into(left)}, or drop it on record: "
            + "bctl branches drop <branch> --reason \"why\". If only the user can decide, ask them.", ct).ConfigureAwait(false))
            ServerLog.Log($"backlog: the agent of {item.Id} could not be asked to go on with the old branches");

        static string At(BranchFacts f) => f.Name + " " + f.Tip;
        static string Into(List<BranchFacts> left) => left.All(f => f.Target is null) ? "" : $" ({string.Join(", ", left.Take(20).Select(f => $"{f.Name} into {f.TargetName}"))})";
    }

    internal static string Left(BranchFacts f)
    {
        List<string> parts = [];
        if (f.Commits is > 0 and var c) parts.Add($"{c} commit{(c == 1 ? "" : "s")}");
        if (f.Uncommitted is > 0 and var u) parts.Add($"{u} file{(u == 1 ? "" : "s")} nobody committed");
        return (parts.Count == 0 ? "work" : string.Join(" and ", parts)) + (f.Commits + f.Uncommitted == 1 ? " is" : " are");
    }

    /// <summary>
    /// Queues the item that brings a branch to its end, at the front of its project's queue. One for each commit the branch is at: when that one
    /// ended and the branch is still there, the user is told, and no agent is sent after it again and again. Asked by the user, it is queued anew.
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item) SettleBranch(string project, string name, BranchWork work, bool byUser)
    {
        BacklogItem item;
        lock (_gate)
        {
            var items = _store.List();
            // By its commit too: the look may have begun before the project got another key.
            var same = items.Where(i => i.Settles?.Branch == work.Facts.Name && (i.Project == project || i.Settles.Tip == work.Facts.Tip)).ToList();
            if (same.FirstOrDefault(i => i.IsWaiting || i.IsActive) is { } under) return (Outcome.Duplicate, under);
            if (!byUser && same.Any(i => i.Settles!.Tip == work.Facts.Tip)) return (Outcome.Duplicate, null);
            item = new BacklogItem
            {
                Id = NewId(), Project = project, ProjectName = name, Agent = BacklogAgents.Claude, CreatedAt = Now,
                Title = BacklogNames.TitleFrom("Bring " + work.Facts.Name + " to an end"), Prompt = SettlePrompt(work),
                Cwd = work.Facts.Worktree is { } tree && Directory.Exists(tree) ? tree : null,
                Priority = BacklogPriority.Urgent, Rank = BacklogOrder.RankAtTop(items, project),
                State = PlansFirst ? BacklogStates.Ready : BacklogStates.Queued,
                Source = new BacklogSource("branch", work.Facts.Name, null), Settles = new(work.Facts.Name, work.Facts.Tip),
                BaseBranch = work.Facts.Target ?? OwnersBase(project, BranchLedger.NameThere(work.Facts)) ?? PlanSettings.BranchOf(project),
            };
            if (!_store.Commit(put: [item])) return (Outcome.NotSaved, null);
        }
        ServerLog.Log($"backlog: {item.Id} settles {work.Facts.Name}, whose work is not on {work.Facts.TargetName}");
        Changed?.Invoke(item);
        Nudge();
        return (Outcome.Done, item);
    }

    /// <summary>The item that settles all of a project's old branches, while it waits or its agent is there.</summary>
    private static BacklogItem? SettlerOfAll(IReadOnlyList<BacklogItem> items, string project) =>
        items.FirstOrDefault(i => i.SettlesBranches && i.Project == project && (i.IsWaiting || i.IsActive));

    /// <summary>
    /// What goes when a project's items move to another key, where each may have such an item: one that waits, for the other, and the items for
    /// one branch. Two agents that are at work already go on.
    /// </summary>
    private static List<string> DoubledByMove(IReadOnlyList<BacklogItem> moving, IReadOnlyList<BacklogItem> there, string project)
    {
        List<string> gone = [];
        if (SettlerOfAll(moving, project) is { } one && SettlerOfAll(there, project) is { } other)
        {
            if (one.IsWaiting && !HasAnswers(one)) gone.Add(one.Id);
            else if (other.IsWaiting && !HasAnswers(other)) gone.Add(other.Id);
        }
        List<BacklogItem> all = [.. moving, .. there];
        if (SettlerOfAll(all, project) is not null) gone.AddRange(CoveredBySettlerOfAll(all, project));
        return gone;
    }

    /// <summary>
    /// The waiting items for one branch each that such an item makes needless: they would send a second agent to the same branches. Not one the
    /// user wants started now, or holds back, or answered.
    /// </summary>
    private static List<string> CoveredBySettlerOfAll(IReadOnlyList<BacklogItem> items, string project) =>
        [.. items.Where(i => i is { Settles: not null, IsWaiting: true, StartAskedAt: null, HeldAt: null } && !HasAnswers(i) && i.Project == project).Select(i => i.Id)];

    /// <summary>
    /// Queues the one item that settles everything left over in a project. <c>Duplicate</c>: there is one, and it is the answer.
    /// </summary>
    public (Outcome Outcome, BacklogItem? Item) SettleBranches(string project, string name) =>
        Add(new AddRequest(project, name, BacklogAgents.Claude, SettleAllPrompt, SettleAllTitle, null, BacklogPriority.Urgent, null, null,
            new BacklogSource("branches", null, null), SettlesBranches: true));

    internal const string SettleAllTitle = "Settle the old branches";

    /// <summary>The task of such an item where nobody wrote another one.</summary>
    internal const string SettleAllPrompt = """
        Settle the old branches of this project. Work that is not on main was left on them, and no new work starts in the project until each is merged or dropped.

        bctl branches lists them. Yours are those that are "left over"; leave alone any that somebody works on. You are in a new folder of your own. A branch that has a worktree is checked out there: work on it in that folder.

        Begin with an overview: which belong together, which main has already by another way, which are worth finishing. Then bring each one to its end:
        1. Merge it, if the work is wanted: finish it, commit what belongs to it, bring it up to date with main, run the checks the project asks for, push, and follow its pull request until it is on main.
        2. Drop it, if main has the same or it is of no use any more: bctl branches drop <branch> --reason "why". That keeps a copy of the commits for 90 days. Do not delete a branch by hand.

        Read what a branch holds before you drop it. Queue no other agent for them. If only the user can decide about some, settle the others first and then ask about those together.

        You are done when bctl branches shows nothing left over.
        """;

    private static string SettlePrompt(BranchWork work)
    {
        var f = work.Facts;
        var where = f.Worktree is { } tree && Directory.Exists(tree) ? "You are in its worktree." : $"It has no worktree now. You are in a new folder of your own: switch it to the branch with git switch {f.Name}.";
        var request = work.Request switch
        {
            { State: "open", Number: var n } => $"Its pull request #{n} is open and nobody has touched it for a while: find out what keeps it from being merged.",
            _ when !work.RequestTold => "Whether it has a pull request could not be told: look first.",
            _ => "It has no open pull request. If the project works with them, open one; look for a closed one first, and why it was closed.",
        };
        return $"""
            Bring the branch {f.Name} to its end. {Left(f)} on it, and not on {f.TargetName}, and nobody works on it any more.

            {where} {request}

            Read what was done and what it was for. Then do one of two things:
            1. Merge it: commit what belongs to it, bring it up to date with {f.TargetName}, run the checks the project asks for, push, and follow the pull request until it is on {f.TargetName}.
            2. Drop it, if {f.TargetName} has the same by another way or it is of no use any more: bctl branches drop {f.Name} --reason "why". That keeps a copy of the commits for 90 days. Do not delete the branch by hand.

            Work that is worth something but not finished is finished, not dropped. If only the user can decide, ask them.
            """;
    }
}
