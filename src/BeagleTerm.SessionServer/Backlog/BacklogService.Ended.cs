namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// What follows when an item's terminal ends: its exit, its lease, the clean-up of its worktree, and when it is forgotten. Closing a
/// finished item's session is <see cref="BacklogClose"/>'s.
/// </summary>
internal sealed partial class BacklogService
{
    // ---- the terminal's end ---------------------------------------------------------------------------------

    /// <summary>A terminal of this daemon exited: its item, if it has one, is finished.</summary>
    public void OnExited(string processId, int? exitCode) => OnExited(processId, exitCode, Now);

    private const int MaxExits = 1000;

    /// <summary>
    /// Ends that no item could be given yet: this daemon has the terminals but not the queue (<see cref="Hold"/>), or the start
    /// is not through. Oldest first, under <c>_gate</c>; without them finished work would count as interrupted.
    /// </summary>
    private readonly List<(string ProcessId, int? ExitCode, DateTime At)> _exits = [];
    /// <summary>What this daemon knows of the queue is old (<see cref="Hold"/>): an end is not matched against it. Under <c>_gate</c>.</summary>
    private bool _queueIsOld;
    /// <summary>
    /// From the record of a start until everybody was told of it, with the terminal it opened: an end meanwhile waits, so that
    /// nobody hears of it before the start, and a start's end is not lost. Of others it is told at once. Under <c>_gate</c>.
    /// </summary>
    private bool _startUnderWay;
    private string? _startedProcess;

    private bool HasEnded(string processId)
    {
        lock (_gate) return _exits.Any(e => e.ProcessId == processId);
    }

    private void ApplyExits(bool queueIsRead = false)
    {
        (string ProcessId, int? ExitCode, DateTime At)[] exits;
        lock (_gate)
        {
            if (queueIsRead)
            {
                _queueIsOld = false;
                SaveRestsMeanwhile();
            }
            exits = [.. _exits];
            _exits.Clear();
        }
        foreach (var e in exits)
        {
            try { OnExited(e.ProcessId, e.ExitCode, e.At, again: true); }
            catch (Exception ex) { ServerLog.Log($"backlog: telling that {e.ProcessId} ended failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void OnExited(string processId, int? exitCode, DateTime at, bool again = false)
    {
        BacklogItem? done = null;
        // A thread's. Not when told again: its chat may have started again meanwhile, under the same id.
        if (!again) Free(processId);
        lock (_gate)
        {
            var item = _store.List().FirstOrDefault(i => i.ProcessId == processId && i.State == BacklogStates.Running);
            if (!again && (_queueIsOld || _startUnderWay && (item is null || processId == _startedProcess)))
            {
                if (_exits.Count >= MaxExits)
                {
                    ServerLog.Log($"backlog: over {MaxExits} terminals ended before the queue could be read; how {_exits[0].ProcessId} ended is forgotten");
                    _exits.RemoveAt(0);
                }
                _exits.Add((processId, exitCode, at));
                return;
            }
            if (item is not null)
            {
                item = AtEnd(item);
                done = item with { State = BacklogStates.Finished, EndedAt = at, ExitCode = exitCode, Landing = LandingAtEnd(item), Close = BacklogClose.Next(item.Close, BacklogCloseEvent.Ended, at) };
                // How the program took being ended says nothing of the work.
                if (done.Close is not null) done = done with { ExitCode = null };
                done = BacklogClosingWord.AtEnd(item, done, AskedAtEnd(item), at);
                _store.Put(done);
                // An agent that failed or was closed from outside measures nothing about how long the work takes.
                // One whose session was closed was measured when it finished.
                if (done.Succeeded && done.Close is null) AgentFinished(item, at);
            }
        }
        if (done is null) return;
        Changed?.Invoke(done);
        CleanUpWorktree(done);
        EndLeaseUnlessUnclosed(done, done.Close is not null ? "its session was closed" : exitCode is { } c ? $"the agent exited with {c}" : "the agent's terminal ended");
        TrimEnded();
        Nudge();
        FollowSoon();
    }

    /// <summary>
    /// An item whose worktree could not be made and is not needed: off its record once nothing of it is left, else among the kept.
    /// </summary>
    private async Task<BacklogItem> WithoutWorktreeAsync(BacklogItem item, IBacklogWorktrees worktrees)
    {
        if ((_store.Get(item.Id) ?? item).Worktree is not { } planned) return item;
        string state;
        try { state = await worktrees.CleanupAsync(planned, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
        lock (_gate)
        {
            var current = _store.Get(item.Id) ?? item;
            current = current with
            {
                Worktree = null, WorktreeState = null,
                KeptWorktrees = state == "removed" ? current.KeptWorktrees : [.. current.KeptWorktrees ?? [], new BacklogKeptWorktree(planned, state)],
            };
            _store.Put(current);
            return current;
        }
    }

    /// <summary>How often git gave no answer about an ended item's worktree, in this daemon's life, and when last. Under <see cref="_cleanups"/>.</summary>
    private readonly Dictionary<string, (int Times, DateTime At)> _unreadCleanups = new(StringComparer.Ordinal);
    private const int MaxUnreadCleanups = 5;

    /// <summary>One nobody has looked at yet, or that stays for a reason that passes (<see cref="GitBacklogWorktrees.IsKeptForNow"/>): that one is asked again.</summary>
    private bool IsToBeCleanedUp(BacklogItem item)
    {
        if (!GitBacklogWorktrees.IsKeptForNow(item.WorktreeState)) return item.WorktreeState == "active";
        // What needs it may run for days; a git that gives no answer is given up on.
        var most = item.WorktreeState == GitBacklogWorktrees.BranchUnread ? MaxUnreadCleanups : int.MaxValue;
        // Each time a minute later than the last: a git that is busy now is still busy at the next tick.
        lock (_cleanups) return !_unreadCleanups.TryGetValue(item.Id, out var last) || last.Times < most && !IsWithin(last.At, TimeSpan.FromMinutes(last.Times));
    }

    /// <summary>
    /// An item's worktree after the item ended, off the caller's thread: removed when nothing in it would be lost, kept
    /// (and the item says why) when it holds work that is not on main.
    /// </summary>
    private void CleanUpWorktree(BacklogItem item)
    {
        if (item.Worktree is not { } wt || !IsToBeCleanedUp(item) || Worktrees is not { } worktrees) return;
        lock (_cleanups)
        {
            if (IsFrozen) return; // whoever serves next cleans up what is left (ResumeAfterHandover)
            // Not by what the caller knew: it may be done, or the item at work again, in another worktree.
            if (_store.Get(item.Id) is { } known && (known.IsActive || !IsToBeCleanedUp(known) || known.Worktree?.Path != wt.Path)) return;
            if (!_cleaning.Add(item.Id)) return; // under way
            var task = Task.Run(async () =>
            {
                string state;
                // What it changed is only to be seen while its folder is there.
                await LookAtWorkAsync(item.Id, null, CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // What was merged into a branch that is gone from the remote is nowhere else for sure.
                    var gone = wt.BaseBranch is { } its && Main is { } main && Directory.Exists(wt.Path) && (await main.ReadAsync(wt.Path, null, CancellationToken.None, its).ConfigureAwait(false)).NoBranch;
                    state = !await NoteOwnBranchesAsync(_store.Get(item.Id) ?? item, CancellationToken.None).ConfigureAwait(false) ? GitBacklogWorktrees.BranchUnread
                        : gone ? $"kept: the repository has no branch {wt.BaseBranch}"
                        : BaseBranchesIn(item.Project).All.Contains(wt.Branch) ? $"kept: other work starts from {wt.Branch}" : await worktrees.CleanupAsync(wt, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
                ServerLog.Log($"backlog: {item.Id}'s worktree {wt.Path}: {state}");
                BacklogItem? updated = null;
                lock (_gate)
                {
                    if (_store.Get(item.Id) is { } current && current.Worktree?.Path == wt.Path)
                    {
                        updated = current with { WorktreeState = state };
                        _store.Put(updated);
                    }
                }
                lock (_cleanups)
                {
                    _cleaning.Remove(item.Id);
                    if (GitBacklogWorktrees.IsKeptForNow(state)) _unreadCleanups[item.Id] = (_unreadCleanups.GetValueOrDefault(item.Id).Times + 1, Now);
                    else _unreadCleanups.Remove(item.Id);
                }
                if (updated is not null) Changed?.Invoke(updated);
                Nudge(); // it may be queued again and next
            });
            _cleanups.RemoveAll(t => t.IsCompleted);
            _cleanups.Add(task);
        }
    }

    /// <summary>Hands an ended item's lease to its source: completed on success, released otherwise.</summary>
    private void EndLease(BacklogItem item, bool succeeded, string why)
    {
        if (item.Lease is not { IsHeld: true }) return;
        try { LeaseEnded?.Invoke(item, succeeded, why); }
        catch (Exception ex) { ServerLog.Log($"backlog: ending {item.Id}'s lease failed ({ex.GetType().Name})"); }
    }

    /// <summary>Nothing runs under its lease and its source has not been told yet: kept until it has, or its tracker would show it as under way for good.</summary>
    private static bool OwesItsSource(BacklogItem item) => item.Lease is { IsHeld: true };

    /// <summary>
    /// Whether an ended item may be forgotten without naming it. One whose agent may be at work may not: it is all that says
    /// its folder is taken. Nor one whose work is not on main, or that ended without closing: it is all that says so.
    /// </summary>
    private bool CanBeForgotten(BacklogItem item) => item.Id != _reopening && !item.HoldsFiles && !item.IsUnclosed && !OwesItsSource(item);

    /// <summary>
    /// The sources to save with the removal of <paramref name="leaving"/>. An import whose task is not closed over there is ready
    /// again as soon as its lease is given back, and the next pull would start a second agent on it. One that was completed is
    /// closed there: ready once more, somebody opened it again, and that is new work. One that is closed there without this
    /// host having been told so (its lease was lost first, or the answer is still under way) stays out as well.
    /// </summary>
    private IReadOnlyList<BacklogSourceConfig>? DismissedBy(IEnumerable<BacklogItem> leaving)
    {
        var unfinished = leaving.Where(i => i.SourceId is not null
            && i is not { Succeeded: true, Lease.State: BacklogLease.Completed }).ToList();
        return unfinished.Count > 0 ? Dismissed?.Invoke(unfinished) : null;
    }

    private void TrimEnded()
    {
        List<string> drop;
        List<BacklogItem> freed;
        lock (_gate)
        {
            var ended = _store.List().Where(i => i.State is BacklogStates.Finished or BacklogStates.Failed)
                .OrderByDescending(i => i.EndedAt ?? i.CreatedAt).ToList();
            var leaving = ended.Skip(MaxEnded).Where(i => CanBeForgotten(i) && !StillSettles(i)).ToList();
            // They stay until the file takes writes again: gone here alone, they would be imported anew.
            if (leaving.Count == 0 || _store.SaveError is not null) return;
            drop = leaving.Select(i => i.Id).ToList();
            freed = NoLongerWaitingFor(leaving);
            if (!_store.Commit(put: freed, remove: drop, sources: DismissedBy(leaving))) return;
        }
        foreach (var i in freed) Changed?.Invoke(i);
        foreach (var id in drop)
        {
            ServerLog.Log($"backlog: ended item {id} dropped, over the {MaxEnded} kept");
            Gone(id, hadAgent: true);
        }
    }
}
