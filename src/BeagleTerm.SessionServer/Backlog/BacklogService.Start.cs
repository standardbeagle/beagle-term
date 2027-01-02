using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Starting the next item: which one may go, its room, lease, folder and worktree, and what is recorded of a start that did or did
/// not happen. Whether its agent then began its work is <see cref="BacklogBegin"/>'s.
/// </summary>
internal sealed partial class BacklogService
{
    private async Task<bool> TryStartNextAsync(CancellationToken ct)
    {
        try { return await StartNextAsync(ct).ConfigureAwait(false); }
        finally
        {
            // Whatever ended meanwhile is told now, after its start: it may have been this one's own terminal.
            bool started;
            lock (_gate) (started, _startUnderWay, _startedProcess) = (_startUnderWay, false, null);
            if (started) ApplyExits();
        }
    }

    private async Task<bool> StartNextAsync(CancellationToken ct)
    {
        var start = Start;
        // As it is now, to the end of this start.
        var plansFirst = PlansFirst;
        BacklogItem next;
        BacklogItem? elsewhere = null;
        DateTime? asked;
        bool mayPassLimit;
        string? checkout, agent, baseBranch;
        var now = Now;
        MainLook? look = null;
        if (_toLookAt is { } toLookAt)
        {
            _toLookAt = null;
            look = await LookAtMainAsync(toLookAt, ct).ConfigureAwait(false);
            if (!look.Fits) return true; // it is Entered now, or waits; the next one may go
            // An agent whose files were free may have gone on while main was read.
            ReadSlots();
            now = Now;
        }
        lock (_gate)
        {
            var items = _store.List();
            var running = SlotsHeld(items);
            // A thread that waits asked before this start: the user is waiting for it.
            var taken = running + ThreadsWaiting(now);
            var noPlace = BacklogAgents.All.ToDictionary(a => a, a => NoPlaceFor(a, taken, running, items));
            // Not one whose last worktree is still being removed: the new one would go where that one is.
            HashSet<string> cleaning;
            lock (_cleanups) cleaning = [.. _cleaning];
            var rested = items.Where(i => !cleaning.Contains(i.Id)).ToList();
            var pick = PickAgent();
            // Who starts it, and why not now.
            string? AgentOf(BacklogItem i) => i.Agent ?? pick;
            (string Wait, string Text)? HeldBackBy(BacklogItem i) => AgentOf(i) is not { } its ? (BacklogWaits.NoAgent, NoAgentText)
                : (NoAccountFor(its) ?? (i.MayPassLimit ? null : noPlace.GetValueOrDefault(its))) is { } full ? (BacklogWaits.RunningCap, full) : null;
            var candidate = BacklogOrder.Next(rested.Where(i => HeldBackBy(i) is null), HeldNow, _lastStart, now);
            // At the limit it is said also when nothing waits: an item added next reads why it does.
            var heldBack = candidate is null ? BacklogOrder.Next(rested, HeldNow, _lastStart, now) : null;
            if (candidate is null && (heldBack is not null ? HeldBackBy(heldBack) : taken >= MaxRunning ? HeldBackBy(ThreadRequest) : null) is { } why)
            {
                SetBlocked(why.Wait, why.Text);
                return false;
            }
            if (candidate is null || start is null)
            {
                SetBlocked(null, null);
                return false;
            }
            if (ServerEnds())
            {
                SetBlocked(BacklogWaits.NoSession, ServerEndsText);
                return false;
            }
            // Nothing could start here now: say so without touching the item, so no source lease is taken and given
            // back on every tick while the host waits for a session.
            if (!HasSession())
            {
                SetBlocked(BacklogWaits.NoSession, NoSessionText);
                return false;
            }
            agent = AgentOf(candidate);
            var room = RoomFor(candidate);
            if (room.State == BacklogRoom.Full)
            {
                SetBlocked(BacklogWaits.Capacity, room.Text ?? "Waiting for capacity");
                return false;
            }
            // It could start. Main is read for it outside the lock, and all of this is asked again with what that said.
            if (plansFirst && !candidate.IsBranchSettler && !StillReady(candidate, look, items))
            {
                _toLookAt = candidate;
                return true;
            }
            // Where it works (DESIGN.md §5.1): its folder, else the project's checkout.
            checkout = FolderOf(candidate, items);
            baseBranch = candidate is { Settles: not null, Cwd: not null } ? null : BaseBranchOf(candidate);
            (asked, mayPassLimit) = (candidate.StartAskedAt, candidate.MayPassLimit);
            next = candidate with
            {
                State = BacklogStates.Starting, Agent = agent, AgentPicked = candidate.Agent is null, Attempts = candidate.Attempts + 1, NotBefore = null, StartAskedAt = null,
                DaemonInstanceId = InstanceId, Owner = _owner,
                Checkout = checkout, RanIn = null, Worktree = null, WorktreeState = null, MayBeRunning = false, PermissionsSkipped = null, ReleasedFiles = null,
                KeptWorktrees = candidate is { Worktree: { } left, WorktreeState: { } state } && state != "removed"
                    ? [.. candidate.KeptWorktrees ?? [], new BacklogKeptWorktree(left, state)]
                    : candidate.KeptWorktrees,
            };
            // Not begun without a record of it: the claim and the worktree that follow would be nobody's after a kill.
            if (_store.Commit(put: [next]))
            {
                _startUnderWay = true;
                SetBlocked(null, null);
            }
            // Another server has had it: the store has what the file says now.
            else if (_store.Get(candidate.Id) is { } there && !ReferenceEquals(there, candidate)) elsewhere = there;
            else
            {
                SetBlocked(BacklogWaits.NotSaved, NotSavedText);
                return false;
            }
        }
        if (elsewhere is not null)
        {
            Changed?.Invoke(elsewhere);
            return true; // the next one may go
        }
        Changed?.Invoke(next);
        TellBlocked();
        BacklogWorktree? worktree = null;

        IBacklogGrant? grant = null;
        var inLine = false;
        string? opening = null;
        BacklogStartResult result;
        try
        {
            // Nothing is booked or claimed for an item that could only wait: its source would see a lease come and go.
            if (checkout is not null && (next is { Settles: not null, Cwd: not null } || Worktrees is not null && RepoIdentityResolver.Locate(checkout) is null) && Taken(checkout, next.Id))
                throw new BacklogFolderTakenException();
            if (Capacity is { } capacity)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, FreezeToken);
                cts.CancelAfter(AcquireTimeout);
                inLine = true;
                grant = await capacity.AcquireAsync(next, cts.Token).ConfigureAwait(false);
                inLine = false;
            }
            // Room can take long, and the user may have paused meanwhile. Its source is not asked for work that is not to begin.
            if (MayNotBegin(next) is { } held) throw new BacklogHeldException(held);
            // The branch it was to be brought to is gone: it ends on the default then, or it would wait for ever and hold the project.
            if (next.IsBranchSettler && BaseBranchOf(next) is { } end && checkout is not null && Main is { } asks
                && (await asks.ReadAsync(checkout, null, ct, end).ConfigureAwait(false)).NoBranch)
            {
                lock (_gate) _store.Put(next = (_store.Get(next.Id) ?? next) with { BaseBranch = "" });
                baseBranch = null;
            }
            // A plan has the commit it was checked against. Without one the branch is read now: it may be there no more.
            string? from = plansFirst && !next.IsBranchSettler ? next.Plan?.CheckedCommit : null;
            if (baseBranch is not null && from is null && checkout is not null)
            {
                var there = Main is { } main ? await main.ReadAsync(checkout, null, ct, baseBranch).ConfigureAwait(false) : new MainNow(null, []);
                from = there.Head ?? throw new BacklogNoBaseBranchException(there.Error ?? $"The branch {baseBranch} can't be read");
            }
            // Its source's lease, taken now and never earlier, so a queued item stays free for others in its source until
            // it really starts (DESIGN.md §8). Taken elsewhere: skip it; source unreachable: it waits, uncounted.
            var claimed = Claim is { } claim ? await claim(next, ct).ConfigureAwait(false) : BacklogClaim.None;
            var needsPlan = false;
            if (claimed.Lease is { } lease)
            {
                lock (_gate)
                {
                    var leased = (_store.Get(next.Id) ?? next) with { Lease = lease };
                    next = claimed.Said is { } said ? Following(leased, said) : leased;
                    needsPlan = plansFirst && next.Prompt != leased.Prompt;
                    _store.Put(next);
                }
            }
            if (claimed.Skip is { } skip)
                result = new BacklogStartResult(null, skip, Skipped: true);
            else if (claimed.NotSaved)
                result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
            else if (claimed.Wait is { } unreachable)
                result = new BacklogStartResult(null, unreachable, RetryIn: SourceRetry);
            else if (needsPlan)
                result = BacklogStartResult.Waiting(BacklogWaits.Behind, "its task was changed, and is planned again first");
            else if (checkout is null || !Directory.Exists(checkout))
                result = BacklogStartResult.Failed("no-folder: the project has no folder on this host", final: true);
            else
            {
                // Looked at last: booking and asking the source take seconds, and an agent that came meanwhile counts.
                // An agent that is not asked for permission gets its own folder even where nobody else works. When there is none to
                // be had it may still work in the checkout, and is asked.
                // One that settles a branch works in that branch's own folder, once nobody else is there; without one, always in a new one.
                var inPlace = next is { Settles: not null, Cwd: not null };
                bool MustBeApart() => !inPlace && (plansFirst || next.IsBranchSettler || baseBranch is not null) && RepoIdentityResolver.Locate(checkout) is not null || Taken(checkout, next.Id);
                var apart = MustBeApart();
                if (inPlace && apart) throw new BacklogFolderTakenException();
                if (Worktrees is { } worktrees && !inPlace && (apart || MaySkipPermissions(next)))
                {
                    bool Record(BacklogWorktree made)
                    {
                        var planned = made with { BaseBranch = baseBranch };
                        lock (_gate)
                        {
                            var named = (_store.Get(next.Id) ?? next) with { Worktree = planned, WorktreeState = "active" };
                            if (!_store.Commit(put: [named])) return false;
                            next = named;
                            return true;
                        }
                    }
                    try { worktree = await worktrees.CreateAsync(checkout, next.Id, ct, Record, from).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not (OperationCanceledException or BacklogWorktreeNotRecordedException))
                    {
                        if (apart || MustBeApart()) throw new BacklogWorktreeException(ex.Message);
                        ServerLog.Log($"backlog: no worktree for {next.Id} ({ex.Message}); it is started in the checkout, with permission questions");
                        next = await WithoutWorktreeAsync(next, worktrees).ConfigureAwait(false);
                    }
                    // Recorded already (Record), before it was made.
                    if (worktree is null && (apart || MustBeApart())) throw new BacklogFolderTakenException();
                }
                if (SlotLostWhileStarting(next, mayPassLimit) is { } full)
                    result = BacklogStartResult.Waiting(BacklogWaits.RunningCap, full);
                else
                {
                    // On record before it is so, with the id it will have: what became of the start may not be saved, and a
                    // killed daemon would leave an item that looks as if it had never begun, beside an agent at work.
                    // Asked under the lock that takes a pause: one confirmed before this record is kept, one after it finds the
                    // agent running (tests/Statewalk/models/checked/backlog-pause.kdl). A server told to end by now starts it
                    // no more (backlog-ending.kdl); one told a moment later may still, as it may any terminal.
                    bool recorded;
                    var tells = TellsBeginning(next);
                    lock (_gate)
                    {
                        if (MayNotBegin(next) is { } heldNow) throw new BacklogHeldException(heldNow);
                        // Nor beside an agent that went on in the same files while this one got ready. Its files are free no more.
                        // Whether its plan may be looked at again is settled: it has the commit it was taken with, and is told what changed.
                        if (plansFirst && !next.IsBranchSettler && !BacklogReadiness.Weigh(AsPlanned(_store.Get(next.Id) ?? next) with { ChecksSpent = true },
                                _store.List().Select(AsPlanned), SharedIn(RepositoryOf(next))).IsReady)
                            throw new BacklogHeldException((BacklogWaits.Behind, "An agent went on in the same files"));
                        next = (_store.Get(next.Id) ?? next) with
                        {
                            ProcessId = SessionManagerInstance.NewProcessId(), DaemonInstanceId = InstanceId, StartedAt = Now, Begin = tells ? new BacklogBegin(BacklogBeginStep.Awaited, Now) : null,
                            RanIn = worktree?.Path ?? checkout,
                            ToSettle = next.SettlesBranches && Branches?.Last(next.Project) is { } old ? WithLeftovers(next.ToSettle, old) : next.ToSettle,
                            PermissionsSkipped = MaySkipPermissions(next) ? worktree is not null && CanKeepAgyRules(worktree.Path) : null,
                        };
                        recorded = _store.Commit(put: [next]);
                    }
                    if (!recorded) result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
                    else
                    {
                        opening = next.ProcessId;
                        var note = BacklogFiles.Note(next) + BaseBranchNote(next, inPlace ? BaseBranchOf(next) : baseBranch) + OtherBasesNote(next) + PlanNote(next) + AnswersNote(next) + StartNote(next);
                        var launched = string.IsNullOrEmpty(note) ? next : next with { Prompt = next.Prompt + note };
                        result = await start(launched, BacklogNames.TerminalName(next), worktree?.Path ?? checkout, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (BacklogWorktreeNotRecordedException)
        {
            result = BacklogStartResult.Waiting(BacklogWaits.NotSaved, NotSavedText);
        }
        catch (BacklogHeldException ex)
        {
            result = BacklogStartResult.Waiting(ex.Wait, ex.Message);
        }
        catch (BacklogFolderTakenException)
        {
            result = new BacklogStartResult(null, next is { Settles: not null, Cwd: not null } ? BranchFolderTakenText : FolderTakenText, RetryIn: FolderRetry);
        }
        catch (BacklogNoBaseBranchException ex)
        {
            // Nothing was tried: it waits, says why, and goes once the branch can be read.
            result = new BacklogStartResult(null, ex.Message, RetryIn: SourceRetry);
        }
        catch (BacklogWorktreeException ex)
        {
            result = BacklogStartResult.Failed($"worktree-failed: {ex.Message}");
        }
        catch (OperationCanceledException) when (inLine)
        {
            // Still in line for room when its time there was over (AcquireTimeout) or the hand-over came: it, or whoever serves next, asks
            // again. Nothing was tried, so it is no failed try, however often that happens.
            var (wait, text) = MayNotBegin(next) ?? (BacklogWaits.Capacity, "Waiting for capacity");
            result = BacklogStartResult.Waiting(wait, text);
        }
        catch (OperationCanceledException)
        {
            // Once its terminal was asked for, a cancelled start says nothing about whether the agent runs.
            result = opening is not null
                ? BacklogStartResult.Unsure("start-unsure: the start was cancelled before it was known whether the agent runs")
                : BacklogStartResult.Failed("start-cancelled: the start was cancelled before its terminal was opened");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: start of {next.Id} failed ({ex.GetType().Name}: {ex.Message})");
            result = BacklogStartResult.Failed($"start-failed: {ex.GetType().Name}");
        }

        // Neither a pause nor the server's end ends a wait for room or a worktree, and one that came to nothing under it was no
        // try of the agent. Nor is it one when the ending server refused the terminal: asked for just before it was told to end.
        if (result is { ProcessId: null, Wait: null, Final: false, Skipped: false, RetryIn: null } && (opening is null || ServerEnds())
            && MayNotBegin(next) is { } heldMeanwhile)
        {
            ServerLog.Log($"backlog: {next.Id} was held back while it got ready ({heldMeanwhile.Text}), which came to nothing ({result.Reason})");
            result = BacklogStartResult.Waiting(heldMeanwhile.Wait, heldMeanwhile.Text);
        }

        // It failed after its terminal had opened: the agent is at work, or was, and another start would be a second one.
        if (result.ProcessId is null && opening is not null && (IsLive(opening) || HasEnded(opening)))
        {
            ServerLog.Log($"backlog: {next.Id} has its terminal although its start failed ({result.Reason})");
            result = BacklogStartResult.Started(opening);
        }

        // It is all that has the user's answer: it stays, and says why it did not start.
        if (result.Skipped && _store.Get(next.Id)?.UserAnswers is { Count: > 0 })
            result = BacklogStartResult.Failed($"taken-elsewhere: {result.Reason}", final: true);

        if (result.Skipped)
        {
            // Normal contention: someone else took the work in its source. The item goes without a word to the user; the
            // log and the source's own counters (backlog source list) say so for whoever asks.
            lock (_gate)
            {
                // Not this server's to take out any more: put back, and the other one asks the source itself.
                if (_displaced) result = BacklogStartResult.Waiting(BacklogWaits.NoSession, AnotherServesText);
                else _store.Remove(next.Id);
            }
        }
        if (result.Skipped)
        {
            try { grant?.Release("backlog-start-skipped"); } catch (Exception ex) { ServerLog.Log($"backlog: releasing a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: skipped {next.Id} ({next.Source?.Kind}:{next.Source?.Ref}): {result.Reason}");
            Gone(next.Id);
            return true;
        }

        BacklogItem after;
        // It was no try when it only has to wait, so what was asked for stands, unless its task is another one now.
        if (BackInLine(_store.Get(next.Id) ?? next) == BacklogStates.Entered) asked = null;
        lock (_gate)
        {
            var begin = _store.Get(next.Id)?.Begin;
            // The item may have been changed meanwhile (reorder, priority): keep those, apply the outcome.
            var current = (_store.Get(next.Id) ?? next) with
            {
                // Still named: by it another server on the file knows that this one wrote what became of the start.
                ProcessId = null, DaemonInstanceId = InstanceId, Owner = null, StartedAt = null, RanIn = null, Begin = null,
            };
            if (result.ProcessId is { } pid)
            {
                after = current with
                {
                    State = BacklogStates.Running, ProcessId = pid, DaemonInstanceId = InstanceId, Owner = _owner,
                    StartedAt = Now, EndedAt = null, ExitCode = null, Reason = null, RanIn = worktree?.Path ?? checkout,
                    Begin = begin is null ? null : begin with { StartedAt = Now },
                    Conversation = ConversationOf(pid) ?? current.Conversation,
                };
                _startedProcess = pid;
                _lastStart[current.Project] = Now;
                _asked[after.Id] = (TimeSpan.Zero, null);
            }
            else if (result.Wait is { } wait)
            {
                after = current with { State = BackInLine(current), Attempts = Math.Max(0, current.Attempts - 1), StartAskedAt = asked };
                // A pause says so itself on every item it holds (WaitOf), and one whose files were taken says that when it is weighed
                // again: neither is what the other items wait for.
                if (!OnlyItsOwn(wait)) SetBlocked(wait, result.Reason);
            }
            else if (result.RetryIn is { } later)
            {
                after = current with
                {
                    State = BackInLine(current), Attempts = Math.Max(0, current.Attempts - 1), Reason = result.Reason, StartAskedAt = asked,
                    NotBefore = Now + later,
                };
            }
            else if (result.Final || current.Attempts >= MaxAttempts)
            {
                after = current with
                {
                    State = BacklogStates.Failed, Reason = result.Reason, EndedAt = Now, MayBeRunning = result.MayBeRunning,
                    WorktreeState = result.MayBeRunning && current.Worktree is not null ? "kept: its agent may still be at work" : current.WorktreeState,
                };
            }
            else
            {
                after = current with
                {
                    State = BackInLine(current), Reason = result.Reason,
                    NotBefore = Now + RetryBackoff * current.Attempts,
                };
            }
            if (after.IsWaiting) after = after.Unpicked();
            _store.Put(after);
        }
        if (result.ProcessId is { } bound)
        {
            try
            {
                grant?.Bind(bound);
                // Over already: nobody is told of a terminal's end twice, so what it had booked goes back here.
                if (HasEnded(bound)) grant?.Release("backlog-agent-ended");
            }
            catch (Exception ex) { ServerLog.Log($"backlog: binding a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: started {after.Id} ({after.Agent}) in {after.ProjectName} as {bound}");
        }
        else
        {
            try { grant?.Release("backlog-start-failed"); } catch (Exception ex) { ServerLog.Log($"backlog: releasing a booking failed ({ex.GetType().Name})"); }
            ServerLog.Log($"backlog: {after.Id} did not start ({result.Reason}); now {after.State}");
            // A worktree made for a start that did not happen holds nothing: cleaned up like any ended one, half made or not.
            CleanUpWorktree(after);
            // A lease taken for a start that did not happen goes back at once: the work is free for others again. Not while an
            // agent may be on that work: then it goes back when the user retries or removes the item.
            if (!after.MayBeRunning) EndLease(after, false, $"it did not start: {result.Reason}");
        }
        Changed?.Invoke(after);
        // Not listed as ready for a moment longer than it is, nor taken again by this loop.
        if (result.Wait == BacklogWaits.Behind)
        {
            Settle();
            if (after.Plan is null) LookSoon();
        }
        // A start keeps the loop going this tick, and so does an item that only waits on its source, was paused or lost its files (others
        // may go); a failure waits for the next one.
        return result.ProcessId is not null || result.RetryIn is not null || result.Wait is { } own && OnlyItsOwn(own);
    }

    /// <summary>A wait that came up while an item was starting and says nothing about the others.</summary>
    private static bool OnlyItsOwn(string wait) => wait is BacklogWaits.Paused or BacklogWaits.ProjectPaused or BacklogWaits.Leftovers or BacklogWaits.Behind;

    private BacklogRoom RoomFor(BacklogItem item)
    {
        try { return Capacity?.Check(item) ?? BacklogRoom.Unlimited; }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: capacity check failed ({ex.GetType().Name}); deciding by the running cap alone");
            return BacklogRoom.Unlimited;
        }
    }

    /// <summary>
    /// Where an item starts: the folder it names, else the project's checkout. An item is often added by an agent in its own
    /// worktree, which is removed when that agent has finished: then the project's checkout too, where there is one. Not for one
    /// that settles a branch, whose folder is the branch's own.
    /// </summary>
    private string? FolderOf(BacklogItem item, IReadOnlyCollection<BacklogItem> items)
    {
        if (item.Cwd is { } named && (item.Settles is not null || Directory.Exists(named))) return named;
        return CheckoutOf(ProjectRoot(item.Project), items) is { } checkout && (item.Cwd is null || Directory.Exists(checkout)) ? checkout : item.Cwd;
    }

    /// <summary>
    /// A project's folder may be the worktree an item was given, where the repository has no main working tree (bare): its
    /// agent still works there, or left work there. An item that names no folder is placed against the checkout behind it.
    /// </summary>
    private static string? CheckoutOf(string? root, IReadOnlyCollection<BacklogItem> items)
    {
        for (var i = 0; root is not null && i <= items.Count; i++)
        {
            var given = items.SelectMany(x => (x.KeptWorktrees ?? []).Select(k => k.Worktree).Prepend(x.Worktree))
                .FirstOrDefault(w => w is not null && SamePath(w.Path, root));
            if (given is null || !Directory.Exists(given.Checkout)) break;
            root = given.Checkout;
        }
        return root;
    }

    /// <summary>
    /// Whether somebody else works anywhere in <paramref name="checkout"/>'s working tree: another item than
    /// <paramref name="itemId"/>, or any agent, whoever started it.
    /// </summary>
    private bool Taken(string checkout, string itemId)
    {
        var tree = TreeOf(checkout);
        return _store.List().Where(i => i.Id != itemId).Select(i => i.WorksIn).OfType<string>().Concat(AgentFolders())
            .Any(folder => SamePath(TreeOf(folder), tree));
    }

    /// <summary>The working tree a folder is in, so an item naming a folder inside it counts as in it. The folder itself outside git.</summary>
    private static string TreeOf(string folder)
    {
        try
        {
            // `/repo/.` is `/repo`, and an agent may name through a link the folder a project has by where it really is.
            folder = RepoPaths.RealPath(folder);
            return RepoIdentityResolver.Locate(folder)?.Root ?? folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return folder; }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class BacklogWorktreeException(string message) : Exception(message);

    /// <summary>The branch the work is to start from can't be read. It never starts from another one instead.</summary>
    private sealed class BacklogNoBaseBranchException(string message) : Exception(message);

    /// <summary>The folder is taken and is not in git: two agents there would overwrite each other's edits.</summary>
    private sealed class BacklogFolderTakenException : Exception;

    /// <summary>
    /// The cap's text when the slot <paramref name="item"/> is starting into has gone: booking room, taking the source's lease
    /// and making a worktree take a while, and a finished agent the user prompted meanwhile holds its slot again.
    /// </summary>
    /// <param name="mayPassLimit">The user started it over the limit: who went on is still seen, as its files may be taken.</param>
    private string? SlotLostWhileStarting(BacklogItem item, bool mayPassLimit)
    {
        RefreshSlots();
        if (mayPassLimit) return null;
        lock (_gate)
        {
            var items = _store.List();
            var others = items.Count(i => i.Id != item.Id && HoldsSlot(i)) + _threads.Count;
            return NoPlaceFor(item.Agent!, others, others, items);
        }
    }
}
