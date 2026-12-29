using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// The session of a finished item closes itself once nothing needs it (docs/design/backlog/DESIGN.md §5.4; statewalk models
/// <c>backlog-close</c>, <c>backlog-close-race</c>). Whether its agent is finished is the slot's to say (<see cref="BacklogSlot"/>), what is
/// cheap to know <see cref="BacklogCloseRule"/>'s, and what its work is the <see cref="BranchLedger"/>'s. The step moves in
/// <see cref="BacklogClose.Next"/> alone.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>How often git and GitHub are asked about the work of one finished item.</summary>
    internal static readonly TimeSpan CloseLookEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after its agent finished an item stays open for work that is only thought to be its own. Afterwards it is a branch like any
    /// other, which <see cref="BranchLedger"/> goes on listing.
    /// </summary>
    internal static readonly TimeSpan GuessHolds = TimeSpan.FromHours(1);

    /// <summary>What a terminal shows of itself that could keep it open; null: it is gone, or can't be read. Unset: nothing closes itself.</summary>
    public Func<string, BacklogTerminalFacts?>? CloseFactsOf { get; set; }

    /// <summary>Ends a terminal, if it is still as its mark says; false: somebody has turned to it, and it goes on.</summary>
    public Func<string, string, Task<bool>>? CloseTerminal { get; set; }

    private readonly SemaphoreSlim _closes = new(1, 1);
    /// <summary>When the look at all of them began. Only under <see cref="_closes"/>.</summary>
    private DateTime _closePass;
    /// <summary>When git was last asked about a finished item, and what it said. Only under <see cref="_closes"/>.</summary>
    private readonly Dictionary<string, (DateTime At, BacklogKept? Keeps)> _workLooks = new(StringComparer.Ordinal);

    /// <summary>Closes what may close, on the thread pool: git takes its time, and no tick waits for it. A hand-over waits for it.</summary>
    private void CloseFinishedSoon()
    {
        if (CloseFactsOf is null || Volatile.Read(ref _disposed) != 0 || !NudgeOnChange || _closes.CurrentCount == 0) return;
        lock (_cleanups)
        {
            if (IsFrozen) return;
            _cleanups.RemoveAll(t => t.IsCompleted);
            _cleanups.Add(Task.Run(async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, FreezeToken);
                try { await CloseFinishedAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
                catch (Exception ex) { ServerLog.Log($"backlog: closing finished sessions failed ({ex.GetType().Name}: {ex.Message})"); }
            }));
        }
    }

    /// <summary>One look at every running item: each says what keeps it open, or closes. Asked for during one, it does nothing.</summary>
    public async Task CloseFinishedAsync(CancellationToken ct)
    {
        if (Branches is null || CloseFactsOf is null || CloseTerminal is null || IsFrozen || !await _closes.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            _closePass = Now;
            var running = _store.List().Where(i => i.State == BacklogStates.Running && i.ProcessId is not null).ToList();
            foreach (var gone in _workLooks.Keys.Except(running.Select(i => i.Id), StringComparer.Ordinal).ToList()) _workLooks.Remove(gone);
            foreach (var item in running)
            {
                ct.ThrowIfCancellationRequested();
                try { await LookToCloseAsync(item.Id, item.ProcessId!, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    ServerLog.Log($"backlog: whether {item.Id}'s session can close was not told ({ex.GetType().Name}: {ex.Message})");
                }
            }
        }
        finally { _closes.Release(); }
    }

    private async Task LookToCloseAsync(string id, string pid, CancellationToken ct)
    {
        if (Cheap(id, pid) is not { } first)
        {
            _workLooks.Remove(id);
            Move(id, pid, BacklogCloseEvent.Works);
            return;
        }
        KeepLastMessage(id, pid, first.Facts.Said);
        if (first.Keeps is { } known)
        {
            _workLooks.Remove(id);
            Move(id, pid, BacklogCloseEvent.Looked, known);
            return;
        }
        // What git said a moment ago stands: an answer against closing is not asked for again at every tick.
        if (_workLooks.TryGetValue(id, out var last) && last.Keeps is not null && IsWithin(last.At, CloseLookEvery)) return;
        var keeps = await WorkKeepsAsync(first.Item, ct).ConfigureAwait(false);
        _workLooks[id] = (Now, keeps);
        if (keeps is not null)
        {
            Move(id, pid, BacklogCloseEvent.Looked, keeps);
            return;
        }
        // Git took its time: everything else is read once more, and the terminal must be as it was before git was asked.
        RefreshSlots();
        if (Cheap(id, pid) is not { } again)
        {
            Move(id, pid, BacklogCloseEvent.Works);
            return;
        }
        if (again.Keeps is null && again.Facts.Mark != first.Facts.Mark) return; // the next look begins anew
        if (again.Keeps is not null)
        {
            Move(id, pid, BacklogCloseEvent.Looked, again.Keeps);
            return;
        }
        ct.ThrowIfCancellationRequested();
        // On disk first: an end that nobody of this daemon saw would count as work that was cut off, and be done again.
        if (Move(id, pid, BacklogCloseEvent.Looked) is not { Close.Step: BacklogCloseStep.Closing }) return;
        ServerLog.Log($"backlog: {id}'s work is finished and nothing is open; its session closes");
        if (!await CloseTerminal!(pid, again.Facts.Mark).ConfigureAwait(false))
            Move(id, pid, BacklogCloseEvent.Looked, new(BacklogKeepsOpen.Typing, "somebody has just turned to its terminal"));
    }

    /// <summary>The item with what is known without git; null: its agent is not finished, or its terminal can't be read.</summary>
    private (BacklogItem Item, BacklogTerminalFacts Facts, BacklogKept? Keeps)? Cheap(string id, string pid)
    {
        if (_store.Get(id) is not { State: BacklogStates.Running } item || item.ProcessId != pid || SlotOf(item) is not { Finished: true }) return null;
        if (CloseFactsOf!(pid) is not { } facts) return null;
        return (item, facts, BacklogCloseRule.Decide(item, facts, Now, UntilText));
    }

    private string UntilText(DateTime until) => Formats().Clock(new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)), _time.GetUtcNow());

    /// <summary>
    /// Moves the item's close on, on disk. Null: it is not in that terminal any more, or could not be saved. A terminal that is gone leaves the step
    /// as it is: its end is told once its last output is read, and without <see cref="BacklogCloseStep.Closing"/> that end would count as a cut.
    /// </summary>
    private BacklogItem? Move(string id, string pid, BacklogCloseEvent what, BacklogKept? keeps = null)
    {
        if (CloseFactsOf!(pid) is null) return null;
        var saved = true;
        var moved = Touch(id, i =>
        {
            if (i.State != BacklogStates.Running || i.ProcessId != pid) return i;
            // Said since the look: it counts, up to the moment the item is marked.
            var next = BacklogClose.Next(i.Close, what, Now, what == BacklogCloseEvent.Looked ? keeps ?? BacklogCloseRule.Said(i, Now, UntilText) : keeps);
            return next == i.Close ? i : i with { Close = next };
        }, put: next => saved = _store.Commit(put: [next]));
        return saved && moved is { State: BacklogStates.Running } && moved.ProcessId == pid ? moved : null;
    }

    /// <summary>On the item once its agent is finished, so that it can be read when the terminal is gone.</summary>
    private void KeepLastMessage(string id, string pid, string? said)
    {
        if (said is not null) Touch(id, i => i.ProcessId != pid || i.LastMessage == said ? i : i with { LastMessage = said });
    }

    /// <summary>What git and GitHub say of the item's work that keeps its session open; what they can't tell does too.</summary>
    private async Task<BacklogKept?> WorkKeepsAsync(BacklogItem item, CancellationToken ct)
    {
        var ledger = Branches!;
        string?[] places = [item.RanIn, item.Worktree?.Checkout, item.Checkout, ProjectRoot(item.Project)];
        var there = places.OfType<string>().Where(Directory.Exists).ToList();
        if (there.Count == 0) return Untold("its folder is gone");
        if (there.Select(f => RepoIdentityResolver.Locate(f)?.Root).FirstOrDefault(r => r is not null) is not { } folder)
            // A folder without git has no main its work could be missing from. One that had a worktree is not such a folder.
            return item.Worktree is null ? null : Untold("its repository is gone");
        // Compared with main as it is there now: what was merged a minute ago is on it.
        if (Main is null) return Untold("main can't be read");
        if ((await Main.ReadAsync(folder, null, ct).ConfigureAwait(false)).Error is { } stale) return Untold(stale);
        // For the ledger no work can be missing from a main that is not there; here nobody can say that it is on it.
        if ((await RepositoryGit.MainOfAsync(folder, ct).ConfigureAwait(false)).Reference is null or "HEAD") return Untold("its repository has no main branch");
        var names = OwnBranches(item);
        // It may have made a branch in its folder that nobody has seen it on.
        if (await BranchReader.StandsOnAsync(folder, ct).ConfigureAwait(false) is not { } stands) return Untold("git can't tell what its folder stands on");
        var isNew = SlotOf(item) is { } rest && IsWithin(rest.Since, GuessHolds);
        // And others, committed on and left again within one turn. Git counts in whole seconds.
        var began = item.StartedAt is { } at ? new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc) : DateTime.UnixEpoch;
        // In the project's own folder the user works too: what nobody saw the agent on there may be theirs, and counts only for a time.
        if (item.Worktree is not null || isNew)
        {
            names.Add(stands);
            var behind = await ledger.LeftBehindAsync(folder, began, ct).ConfigureAwait(false);
            if (behind.Problem is { } silent) return Untold(silent);
            if (!behind.Any && isNew) return Untold("git keeps no record of what was committed in its folder");
            if (behind.Loose is { } loose) return new(BacklogKeepsOpen.Work, $"commit {loose} is on no branch, and not on main");
            names.UnionWith(behind.Names);
        }
        var (left, problem) = await ledger.LeftAsync(folder, names, ct).ConfigureAwait(false);
        if (problem is not null) return Untold(problem);
        var (open, unheard) = await ledger.OpenRequestAsync(item.Project, names, ct).ConfigureAwait(false);
        if (open is not null)
            return new(BacklogKeepsOpen.Request, $"pull request #{open.Number} is {(open.Draft ? "a draft" : "open")}");
        if (left is [var work, ..]) return new(BacklogKeepsOpen.Work, $"{Left(work)} on {work.Name}, and not on main");
        if (unheard) return Untold("GitHub did not say which pull requests are open");
        if (!item.SettlesBranches && !isNew) return null;
        // One look serves every item of a project in one pass.
        var all = ledger.Last(item.Project) is { } last && last.At >= _closePass ? last : await ledger.LookAsync(item.Project, ct).ConfigureAwait(false);
        if (all.Problem is { } unread) return Untold(unread);
        // What was committed in the project's own folder is the user's.
        IReadOnlySet<string> theirs = new HashSet<string>();
        if (isNew && ProjectRoot(item.Project) is { } root && root != folder && Directory.Exists(root)) theirs = (await ledger.LeftBehindAsync(root, began, ct).ConfigureAwait(false)).Names;
        return all.NotOnMain.FirstOrDefault(b => item.SettlesBranches && IsToSettle(item, b) || isNew && !theirs.Contains(b.Facts.Name) && MayBeIts(item, b, began)) is not { } its ? null
            : its.Request is { State: "open" } request ? new(BacklogKeepsOpen.Request, $"pull request #{request.Number} is {(request.Draft ? "a draft" : "open")}")
            : its.Standing == BranchStanding.Untold ? Untold($"git can't read {its.Facts.Name}")
            : new(BacklogKeepsOpen.Work, $"{Left(its.Facts)} on {its.Facts.Name}, and not on main");

        static BacklogKept Untold(string why) => new(BacklogKeepsOpen.Untold, "whether its work is on main can't be told: " + why);
    }

    /// <summary>Whether a branch is one that this settler of old branches still has to bring to its end.</summary>
    private static bool IsToSettle(BacklogItem item, BranchWork branch) =>
        branch.Standing == BranchStanding.Leftover || item.ToSettle is { } names && (names.Contains(branch.Facts.Name) || names.Contains(BranchLedger.NameThere(branch.Facts)));

    /// <summary>
    /// Whether an item's agent may have left this work in a worktree it made elsewhere, there still or not: git does not say who made one. It is from after the
    /// agent began, and nobody else is known to be or to have been there. A guess, so it holds only for a time (<see cref="GuessHolds"/>).
    /// </summary>
    private bool MayBeIts(BacklogItem item, BranchWork branch, DateTime began)
    {
        // The project's own folder has a directory there: what is in it is the user's.
        var link = branch.Facts.Worktree is { } tree ? Path.Combine(tree, ".git") : null;
        if (branch.InUse || link is not null && !File.Exists(link)) return false;
        // Git writes that file when it makes the worktree. Files that git could not read, or that keep an old time, have no other.
        if (branch.Facts.ChangedAt < began && (link is null || File.GetLastWriteTimeUtc(link) < began)) return false;
        if (branch.Seen is { } seen && seen.ProcessId != item.ProcessId && seen.At >= began) return false;
        return !_store.List().Any(i => i.Id != item.Id && i.Project == item.Project && (i.IsActive || i.EndedAt >= began) && OwnBranches(i).Contains(branch.Facts.Name));
    }

    /// <summary>
    /// Keeps an item's terminal open until <paramref name="stay"/> has passed, or its agent goes on; zero takes that back. The agent itself
    /// says so within its turn, and then it holds for the rest that follows.
    /// </summary>
    public Outcome StayOpen(string id, TimeSpan stay)
    {
        if (stay < TimeSpan.Zero || stay > BacklogStayOpen.Most) return Outcome.Refused;
        var saved = true;
        // One that is being closed can't be kept any more, and nobody is told that it can.
        var closing = false;
        var updated = Touch(id, i => i.State != BacklogStates.Running || (closing = i.Close is { Step: BacklogCloseStep.Closing }) ? i : i with { StayOpen = stay == TimeSpan.Zero ? null : new(Now + stay, Now) },
            put: next => saved = _store.Commit(put: [next]));
        if (!saved) return Outcome.NotSaved;
        if (updated is null) return Outcome.NotFound;
        if (closing || updated.State != BacklogStates.Running) return Outcome.NotQueued;
        Nudge();
        return Outcome.Done;
    }

    /// <summary>When the slots were last read: what was asked for after it belongs to the turn that is under way. Under <c>_gate</c>.</summary>
    private DateTime _slotsReadAt;

    /// <summary>The item without its word to stay open, when its agent has begun another turn since that was given. Under <c>_gate</c>.</summary>
    private BacklogItem? WithoutOldStay(BacklogItem? item, BacklogSlot? was, BacklogSlot? now) =>
        item is { StayOpen: { } stay } && was is { MidTurn: false } && (now is null || now.Since > was.Since) && stay.At <= _slotsReadAt
            ? item with { StayOpen = null } : null;
}
