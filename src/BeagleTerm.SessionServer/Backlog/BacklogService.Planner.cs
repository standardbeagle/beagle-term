namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Has plans written, one at a time (docs/design/backlog/READY.md). Nothing here makes an item ready: a plan goes the way of
/// every other one (<see cref="SetPlan"/>), and is refused when the item was planned, started or removed meanwhile.
/// </summary>
internal sealed partial class BacklogService
{
    public IPlanWriter? PlanWriter { get; set; }

    /// <summary>Where the planner reads: a copy of its own, so that nobody's unfinished work is taken for the code.</summary>
    public IBacklogWorktrees? PlanFolders { get; init; }
    public PlannerSettings Planner { get; set; } = new();

    /// <summary>Whether the AI account the planner uses would run out before it refills.</summary>
    public Func<bool> PlannerAccountShort { get; set; } = () => false;

    private readonly SemaphoreSlim _planner = new(1, 1);
    private volatile string? _planning;
    private BacklogWorktree? _planCopy;

    /// <summary>The item whose plan is being written now.</summary>
    public string? PlanningId => _planning;

    /// <summary>"Plan now": this item's plan is written next.</summary>
    public Outcome AskForPlan(string id)
    {
        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } item) return Outcome.NotFound;
            if (item.State != BacklogStates.Entered) return Outcome.NotQueued;
            updated = item with { PlanAskedAt = item.PlanAskedAt ?? Now };
            if (!_store.Commit(put: [updated])) return Outcome.NotSaved;
        }
        Changed?.Invoke(updated);
        LookSoon();
        return Outcome.Done;
    }

    private ITimer? _lookTimer;
    private readonly CancellationTokenSource _closing = new();

    /// <summary>
    /// Looks at the repositories, then has plans written as long as one is due, on the thread pool. A hand-over to another daemon ends it:
    /// that one begins the plan again, and removes the copy it was written in.
    /// </summary>
    private void LookSoon()
    {
        if (Volatile.Read(ref _disposed) != 0 || !NudgeOnChange || !PlansFirst) return;
        _ = Task.Run(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, FreezeToken);
            try
            {
                await WatchAsync(cts.Token).ConfigureAwait(false);
                while (await PlanNextAsync(cts.Token).ConfigureAwait(false)) { }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { ServerLog.Log($"backlog: looking at the plans failed ({ex.GetType().Name}: {ex.Message})"); }
        });
    }

    /// <summary>Has the next plan written, when one is due. False: none was, or one is being written already.</summary>
    public async Task<bool> PlanNextAsync(CancellationToken ct)
    {
        if (!PlansFirst || PlanWriter is not { } writer || IsFrozen || _store.SaveError is not null || !await _planner.WaitAsync(0, ct).ConfigureAwait(false)) return false;
        try
        {
            await RemovePlanFoldersAsync(ct).ConfigureAwait(false);
            BacklogItem item;
            lock (_gate)
            {
                var items = _store.List();
                var facts = items.Select(AsPlanned).ToList();
                if (PlanTurn.Next(items, i => i.State == BacklogStates.Entered ? Weigh(i, facts) : null, _store.Pause, Planner, PlanChecks, PlannerAccountShort(), Now) is not { } next) return false;
                // Counted before it begins: a daemon that dies over it every time must not begin it for ever.
                item = next with { PlanLooks = [.. (next.PlanLooks ?? []).Where(t => Now - t < TimeSpan.FromDays(1)), Now], PlanAskedAt = null };
                if (!_store.Commit(put: [item])) return false;
            }
            _planning = item.Id;
            Changed?.Invoke(item);
            string? problem;
            try { problem = await WritePlanAsync(writer, item, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ServerLog.Log($"backlog: planning {item.Id} failed ({ex.GetType().Name}: {ex.Message})");
                problem = "The plan could not be written";
            }
            finally { _planning = null; }
            await RemovePlanFoldersAsync(CancellationToken.None).ConfigureAwait(false);
            // Also when nothing else changed: it is no longer being planned.
            if (Touch(item.Id, i => i.PlanProblem == problem ? i : i with { PlanProblem = problem }) is { } after && after.PlanProblem == item.PlanProblem) Changed?.Invoke(after);
            return true;
        }
        finally { _planner.Release(); }
    }

    /// <summary>Null when the plan was stored, or was not needed any more.</summary>
    private async Task<string?> WritePlanAsync(IPlanWriter writer, BacklogItem item, CancellationToken ct)
    {
        if (MainFor(item, item.Plan?.CheckedCommit ?? BacklogMain.NoGit, ct) is not { } reading) return "The project's code can't be read";
        var main = await reading.ConfigureAwait(false);
        if (main.Head is not { } head) return main.Error ?? "The project's main branch can't be read";
        if (FolderOf(item) is not { } folder) return "The project's folder isn't known on this host";
        if (head != BacklogMain.NoGit)
        {
            bool Record(BacklogWorktree planned)
            {
                lock (_gate)
                {
                    if (_store.Get(item.Id) is not { } i || !_store.Commit(put: [i with { PlanWorktree = planned }])) return false;
                    _planCopy = planned;
                    return true;
                }
            }
            if (PlanFolders is not { } folders || await folders.CreateAsync(folder, item.Id, ct, Record, head).ConfigureAwait(false) is not { } copy)
                return "A copy of the project to plan in could not be made";
            folder = copy.Path;
        }
        // Nothing is added by hand: what the code it changed looked like is in the folder.
        var beside = _store.List().Where(i => i.Id != item.Id && (i.IsWaiting || i.HoldsFiles) && RepositoryOf(i) == RepositoryOf(item)).ToList();
        var asked = item.Plan is { } old && main.Changed.Count > 0 ? item with { Plan = old with { ChangedSince = main.Changed } } : item;
        var (plan, problem) = await writer.WriteAsync(new PlanRequest(asked, beside, SharedIn(RepositoryOf(item))), folder, head, ct).ConfigureAwait(false);
        if (plan is null) return problem ?? "The plan could not be written";
        var (outcome, _, wrong) = SetPlan(item.Id, plan with { CheckedCommit = head }, item.Plan?.Revision ?? 0);
        return outcome switch
        {
            Outcome.Refused => "The planning agent's plan can't be used: " + wrong,
            Outcome.NotSaved => NotSavedText,
            _ => null,
        };
    }

    /// <summary>Copies plans were written in, also those a daemon left behind that was killed.</summary>
    private async Task RemovePlanFoldersAsync(CancellationToken ct)
    {
        if (PlanFolders is not { } folders) return;
        // Its item was removed while it was planned: nothing else knows this copy.
        if (_planCopy is { } copy && _store.List().All(i => i.PlanWorktree != copy)) await folders.CleanupAsync(copy, ct).ConfigureAwait(false);
        _planCopy = null;
        foreach (var item in _store.List().Where(i => i.PlanWorktree is not null))
        {
            string state;
            try { state = await folders.CleanupAsync(item.PlanWorktree!, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { state = $"kept: cleanup failed ({ex.GetType().Name})"; }
            // Kept: something wrote there, and it is said once and not looked at again.
            if (state != "removed") ServerLog.Log($"backlog: the copy {item.PlanWorktree!.Path} a plan was written in: {state}");
            Touch(item.Id, i => i.PlanWorktree == item.PlanWorktree ? i with { PlanWorktree = null } : i);
        }
    }
}
