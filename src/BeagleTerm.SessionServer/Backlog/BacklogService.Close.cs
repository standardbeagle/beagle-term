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
    /// How long after its agent finished an item that worked in the project's own folder stays open for what was committed there and nobody saw it
    /// on: the user works in that folder too. Afterwards it is a branch like any other, which <see cref="BranchLedger"/> goes on listing.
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
            if (!await RemindUntoldAsync(id, pid, ct).ConfigureAwait(false)) _workLooks.Remove(id);
            Move(id, pid, BacklogCloseEvent.Works);
            return;
        }
        KeepLastMessage(id, pid, first.Facts.Said);
        var owesWord = OwesWord(first.Item);
        // A window on it, or a conversation nobody knows, is no reason not to ask its agent how it ended.
        if (first.Keeps is { } known && !(owesWord && known.By is BacklogKeepsOpen.Window or BacklogKeepsOpen.Conversation))
        {
            _workLooks.Remove(id);
            Move(id, pid, BacklogCloseEvent.Looked, known);
            return;
        }
        // What git said a moment ago stands: an answer against closing is not asked for again at every tick, nor any while its agent owes a word.
        var isKnown = _workLooks.TryGetValue(id, out var last) && IsWithin(last.At, CloseLookEvery);
        if (isKnown && !owesWord && (last.Keeps is not null || BacklogClosingWord.IsStepLeft(first.Item))) return;
        // A reminder is not sent on what git said before.
        if (!isKnown || !owesWord || BacklogClosingWord.IsShownByWork(first.Item, nothingLeft: last.Keeps is null) || MayRemind(first.Item, pid)) _workLooks[id] = last = (Now, await WorkKeepsAsync(first.Item, ct).ConfigureAwait(false));
        var keeps = first.Keeps ?? last.Keeps;
        if (owesWord && !BacklogClosingWord.IsShownByWork(first.Item, nothingLeft: last.Keeps is null))
        {
            // What becomes of an open pull request will say how it ended.
            if (last.Keeps is not { By: BacklogKeepsOpen.Request }) await RemindAsync(id, pid, ct).ConfigureAwait(false);
            keeps ??= new(BacklogKeepsOpen.Word, BacklogClosingWord.MissingText(first.Item));
        }
        // Also when nobody reminds its agent any more.
        else if (BacklogClosingWord.IsStepLeft(first.Item)) keeps ??= new(BacklogKeepsOpen.Word, BacklogClosingWord.MissingText(first.Item));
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

    /// <summary>Commits of its own were seen: once they are on main, they say how it ended.</summary>
    private void KeepWorked(string id) => Touch(id, i => i.Worked ? i : i with { Worked = true });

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
        var baseBranch = BaseBranchOf(item);
        var main = baseBranch ?? "main";
        // Compared with main as it is there now: what was merged a minute ago is on it.
        if (Main is null) return Untold("main can't be read");
        var now = await Main.ReadAsync(folder, null, ct, baseBranch).ConfigureAwait(false);
        if (now.Error is { } stale) return Untold(stale);
        // For the ledger no work can be missing from a main that is not there; here nobody can say that it is on it.
        if (now.Branch is null) return Untold("its repository has no main branch");
        // Only what it made itself: a branch whose owner can't be told is listed with the project's (BranchLedger), and holds no session.
        var made = new HashSet<string>(StringComparer.Ordinal);
        // It may have made a branch in its folder that nobody has seen it on.
        if (await BranchReader.StandsOnAsync(folder, ct).ConfigureAwait(false) is not { } stands) return Untold("git can't tell what its folder stands on");
        var isNew = SlotOf(item) is { } rest && IsWithin(rest.Since, GuessHolds);
        // And others, committed on and left again within one turn.
        var began = BeganAt(item);
        // In the project's own folder the user works too: what nobody saw the agent on there may be theirs, and counts only for a time. For one that
        // had a worktree, and has it no more, that folder says nothing.
        if (item.Worktree is { } own ? Directory.Exists(own.Path) : isNew)
        {
            made.Add(stands);
            var behind = await ledger.LeftBehindAsync(folder, began, ct, baseBranch).ConfigureAwait(false);
            if (behind.Problem is { } silent) return Untold(silent);
            if (!behind.Any && isNew) return Untold("git keeps no record of what was committed in its folder");
            if (behind.Loose is not null) KeepWorked(item.Id);
            if (behind.Loose is { } loose) return new(BacklogKeepsOpen.Work, $"commit {loose} is on no branch, and not on {main}");
            made.UnionWith(behind.Names);
        }
        var isOwn = Owns(item, made);
        var (left, problem) = await ledger.LeftAsync(item.Project, folder, isOwn, ct).ConfigureAwait(false);
        if (problem is not null) return Untold(problem);
        if (left.Any(b => b.Commits > 0)) KeepWorked(item.Id);
        var (open, unheard) = await ledger.OpenRequestAsync(item.Project, isOwn, ct).ConfigureAwait(false);
        if (open is not null)
            return new(BacklogKeepsOpen.Request, $"pull request #{open.Number} is {(open.Draft ? "a draft" : "open")}");
        if (left is [var work, ..]) return new(BacklogKeepsOpen.Work, $"{Left(work)} on {work.Name}, and not on {work.TargetName}");
        if (unheard) return Untold("GitHub did not say which pull requests are open");
        if (!item.SettlesBranches) return null;
        // One look serves every item of a project in one pass.
        var all = ledger.Last(item.Project) is { } last && last.At >= _closePass && last.Branches.All(b => b.Facts.FilesAt is null || b.Facts.FilesAt >= _closePass) ? last : await ledger.LookAsync(item.Project, ct).ConfigureAwait(false);
        if (all.Problem is { } unread) return Untold(unread);
        return all.NotOnMain.FirstOrDefault(b => IsToSettle(item, b)) is not { } its ? null
            : its.Request is { State: "open" } request ? new(BacklogKeepsOpen.Request, $"pull request #{request.Number} is {(request.Draft ? "a draft" : "open")}")
            : its.Standing == BranchStanding.Untold ? Untold($"git can't read {its.Facts.Name}")
            : new(BacklogKeepsOpen.Work, $"{Left(its.Facts)} on {its.Facts.Name}, and not on {its.Facts.TargetName}");

        static BacklogKept Untold(string why) => new(BacklogKeepsOpen.Untold, "whether its work is on main can't be told: " + why);
    }

    /// <summary>When its agent first started, as git and its files tell it: in whole seconds.</summary>
    private static DateTime BeganAt(BacklogItem item) =>
        item.StartedAt is { } at ? new DateTime(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc) : DateTime.UnixEpoch;

    /// <summary>Whether a branch is one that this settler of old branches still has to bring to its end.</summary>
    private static bool IsToSettle(BacklogItem item, BranchWork branch) =>
        branch.Standing == BranchStanding.Leftover || item.ToSettle is { } names && (names.Contains(branch.Facts.Name) || names.Contains(BranchLedger.NameThere(branch.Facts)));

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
        var updated = Touch(id, i => i.State != BacklogStates.Running || (closing = i.Close is { Step: BacklogCloseStep.Closing }) ? i : i with { StayOpen = stay == TimeSpan.Zero ? null : new(Now + stay, Now, i.StayOpen is { UntilTyped: true }) },
            put: next => saved = _store.Commit(put: [next]));
        if (!saved) return Outcome.NotSaved;
        if (updated is null) return Outcome.NotFound;
        if (closing || updated.State != BacklogStates.Running) return Outcome.NotQueued;
        Nudge();
        return Outcome.Done;
    }

    /// <summary>Whether a client may offer <see cref="ReopenAsync"/>.</summary>
    internal static bool CanReopen(BacklogItem item) => item.State == BacklogStates.Finished && BacklogAgents.ResumeArgv(item) is not null;

    /// <summary>
    /// A finished item goes on in the conversation it had, in the folder it had, which is made again when it was removed. It is the user's to
    /// go on with: it waits for no room and no pause, and stays open until they have typed something. <c>Refused</c> says why, in the user's words.
    /// </summary>
    /// <param name="byUser">Asked in a window. Nobody else passes the pause or the limit.</param>
    public async Task<(Outcome Outcome, BacklogItem? Item, string? Why)> ReopenAsync(string id, CancellationToken ct, bool byUser = true)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, FreezeToken);
            await _tick.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Refuse("The session server is being replaced. Try again in a moment"); }
        BacklogItem? changed = null;
        try
        {
            if (IsFrozen || _unread) return Refuse(_displaced ? AnotherServesText : "The session server is being replaced. Try again in a moment");
            if (_store.Get(id) is not { } ended) return (Outcome.NotFound, null, null);
            if (Start is not { } start || !HasSession()) return Refuse("There is no session on this host to open its terminal in");
            if (ServerEnds()) return Refuse("The session server is stopping");
            if (ended.State != BacklogStates.Finished) return Refuse(ended.IsActive ? "Its session is open already" : "It has no ended session to go on with");
            if (!CanReopen(ended)) return Refuse("Its conversation is not known, or its agent can't go on with one. Try again starts it anew");
            lock (_gate)
            {
                if (_store.Get(id) is null) return (Outcome.NotFound, null, null);
                var items = _store.List();
                if (ended.SettlesBranches && SettlerOfAll(items, ended.Project) is not null) return Refuse("Another agent settles this project's old branches by now");
                if (!byUser && HeldNow.Blocks(ended.Project)) return Refuse("The backlog is paused, and only the user may reopen an item then, in the window");
                if (!byUser && NoPlaceFor(ended.Agent!, SlotsHeld(items), SlotsHeld(items), items) is { } full) return Refuse(full);
                if (!byUser && _cpuRoom.For(ended) is { } cpu) return Refuse(cpu);
                _reopening = id;
            }
            // Nobody cleans up in there meanwhile.
            lock (_cleanups)
                if (!_cleaning.Add(id)) return Refuse("Its worktree is just being cleaned up. Try again in a moment");
            try
            {
                var (outcome, item, why) = await ReopenAsync(ended, start).ConfigureAwait(false);
                changed = _store.Get(id);
                return (outcome, item, why);
            }
            finally
            {
                lock (_cleanups) _cleaning.Remove(id);
            }
        }
        finally
        {
            bool began;
            lock (_gate) (began, _startUnderWay, _startedProcess, _reopening) = (_startUnderWay, false, null, null);
            _tick.Release();
            if (changed is not null)
            {
                Changed?.Invoke(changed);
                if (!changed.IsActive) CleanUpWorktree(changed); // made for nothing
            }
            if (began) ApplyExits();
            Nudge();
        }

        static (Outcome, BacklogItem?, string?) Refuse(string why) => (Outcome.Refused, null, why);
    }

    /// <summary>
    /// The user sent the proof of an item back: its agent is told what should be otherwise, in the terminal it has or in its conversation opened
    /// again. Null: it has it. Else why not, in the user's words.
    /// </summary>
    internal async Task<string?> TellSentBackAsync(Proof.ProofRecord proof, CancellationToken ct)
    {
        if (_store.Get(proof.ItemId) is not { } item) return "The task is not in the backlog any more, so its agent can't be told. Add a new task for what is left";
        if (!item.IsActive)
        {
            var (outcome, _, why) = await ReopenAsync(item.Id, ct).ConfigureAwait(false);
            if (outcome != Outcome.Done) return why ?? "Its conversation could not be opened again";
        }
        return _store.Get(item.Id)?.ProcessId is { } pid && TellAgent is { } tell && await tell(pid, SentBackText(item, proof.Comment), ct).ConfigureAwait(false) ? null : "Its agent could not be told";
    }

    /// <summary>A terminal's own way to be told something that must reach it, also one that was opened a moment ago or is at work.</summary>
    public Func<string, string, CancellationToken, Task<bool>>? TellAgent { get; set; }

    /// <summary>One typed line (<see cref="MessageRpcHandler.MaxTypedChars"/>), whatever the user wrote: what to do stands first.</summary>
    internal static string SentBackText(BacklogItem item, string? comment) =>
        $"The user looked at the proof of “{item.Title}” ({item.Id}) and sent it back. Do what they ask, hand the changed proof in again "
        + $"(`bctl proof add {item.Id} KIND FILE --shows \"…\"`), and then say how it ended: {HandInWays(item.Id)}\n\nThey said: {comment}";

    /// <summary>Not to be cancelled: half a start would leave an agent that nobody knows. Within <see cref="_tick"/>.</summary>
    private async Task<(Outcome Outcome, BacklogItem? Item, string? Why)> ReopenAsync(BacklogItem ended, Func<BacklogItem, string, string, CancellationToken, Task<BacklogStartResult>> start)
    {
        var folder = ended.Worktree?.Path ?? ended.RanIn;
        if (folder is null) return (Outcome.Refused, null, "The folder it worked in is not known");
        if (Taken(folder, ended.Id)) return (Outcome.Refused, null, "Another agent works in its folder now");
        if (!Directory.Exists(folder))
        {
            if (ended.Worktree is not { } removed || Worktrees is not { } worktrees) return (Outcome.Refused, null, "The folder it worked in is gone");
            // As main is there now, where it can be asked; else as it was last seen.
            if (Main is { } main && Directory.Exists(removed.Checkout)
                && await main.ReadAsync(removed.Checkout, null, CancellationToken.None, removed.BaseBranch).ConfigureAwait(false) is { NoBranch: true, Error: { } missing })
                return (Outcome.Refused, null, "Its worktree could not be made again: " + missing);
            try
            {
                await worktrees.RemakeAsync(removed, ended.Id, CancellationToken.None, planned => Commit(i => i with { Worktree = planned, WorktreeState = "active" }) is not null).ConfigureAwait(false);
            }
            catch (BacklogWorktreeNotRecordedException) { return (Outcome.NotSaved, null, null); }
            catch (Exception ex)
            {
                ServerLog.Log($"backlog: {ended.Id}'s worktree could not be made again ({ex.GetType().Name}: {ex.Message})");
                return (Outcome.Refused, null, "Its worktree could not be made again" + (ex is BacklogRemakeRefusedException refused ? ": " + refused.Said : ""));
            }
        }
        // On record before it is so, with the id it will have, as any start is.
        BacklogItem? opening;
        lock (_gate)
        {
            opening = Commit(i => i with
            {
                State = BacklogStates.Running, Reopened = true, ReopenedAt = Now, Begin = null, ProcessId = SessionManagerInstance.NewProcessId(), DaemonInstanceId = InstanceId, Owner = _owner,
                RanIn = ended.RanIn ?? folder, WorktreeState = i.Worktree is null ? i.WorktreeState : "active",
                EndedAt = null, ExitCode = null, Reason = null, Close = null, Landing = null, LandingSaid = null, WentOnAfterWord = false, Silence = null, RefusedStep = null, Unsolved = false, ReleasedFiles = null,
                StayOpen = new(Now + BacklogStayOpen.Most, Now, UntilTyped: true),
            });
            if (opening is not null) (_startUnderWay, _startedProcess) = (true, opening.ProcessId);
        }
        if (opening is null) return (Outcome.NotSaved, null, null);
        BacklogStartResult result;
        try { result = await start(opening, BacklogNames.TerminalName(opening), opening.RanIn!, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: reopening {ended.Id} failed ({ex.GetType().Name}: {ex.Message})");
            result = BacklogStartResult.Failed("start-failed: its terminal could not be opened");
        }
        var pid = result.ProcessId ?? (IsLive(opening.ProcessId!) || HasEnded(opening.ProcessId!) ? opening.ProcessId : null);
        if (pid is null)
        {
            var left = _store.Get(ended.Id) ?? opening;
            // As it was. An agent that may be at work all the same keeps its folder, and nobody starts a second one by themselves.
            _store.Put(result.MayBeRunning
                ? left with { State = BacklogStates.Failed, Reason = result.Reason, EndedAt = Now, StayOpen = null, MayBeRunning = true, WorktreeState = left.Worktree is null ? left.WorktreeState : "kept: its agent may still be at work" }
                : left with
                {
                    State = ended.State, Reopened = ended.Reopened, ProcessId = ended.ProcessId, DaemonInstanceId = ended.DaemonInstanceId, Owner = ended.Owner, RanIn = ended.RanIn,
                    EndedAt = ended.EndedAt, ExitCode = ended.ExitCode, Reason = ended.Reason, Close = ended.Close, Landing = ended.Landing, LandingSaid = ended.LandingSaid, WentOnAfterWord = ended.WentOnAfterWord, Silence = ended.Silence, RefusedStep = ended.RefusedStep,
                    Unsolved = ended.Unsolved, StayOpen = ended.StayOpen, ReleasedFiles = ended.ReleasedFiles,
                });
            var said = result.Reason ?? "its terminal could not be opened";
            return (Outcome.Refused, null, "It could not be reopened: " + (said.Split(": ", 2) is [_, var words] ? words : said));
        }
        var running = Touch(ended.Id, i => i.ProcessId == pid ? i : i with { ProcessId = pid });
        lock (_gate)
        {
            _startedProcess = pid;
            _asked[ended.Id] = (TimeSpan.Zero, null);
        }
        ServerLog.Log($"backlog: reopened {ended.Id} in {opening.RanIn} as {pid}");
        return (Outcome.Done, running ?? opening, null);

        // Null: not saved, and nothing was changed.
        BacklogItem? Commit(Func<BacklogItem, BacklogItem> change)
        {
            lock (_gate)
            {
                if (_store.Get(ended.Id) is not { State: BacklogStates.Finished } now) return null;
                var next = change(now);
                return _store.Commit(put: [next]) ? next : null;
            }
        }
    }

    /// <summary>When the slots were last read: what was asked for after it belongs to the turn that is under way. Under <c>_gate</c>.</summary>
    private DateTime _slotsReadAt;

    /// <summary>The id of the item that is being reopened: nobody takes it out or starts it anew meanwhile. Under <c>_gate</c>.</summary>
    private string? _reopening;

    /// <summary>
    /// The item without its word to stay open, when its agent has begun another turn since that was given; after a reopen, one the user began.
    /// Under <c>_gate</c>.
    /// </summary>
    private BacklogItem? WithoutOldStay(BacklogItem? item, BacklogSlot? was, BacklogSlot? now, BacklogAgentFacts? facts) =>
        item is not { StayOpen: { } stay } ? null
        : (stay.UntilTyped ? facts?.UserPromptAt >= stay.At : was is { MidTurn: false } && (now is null || now.Since > was.Since) && stay.At <= _slotsReadAt)
            ? item with { StayOpen = null } : null;

    /// <summary>
    /// An agent that was reopened and has had no turn since has no account of one, and nothing left of the one before: it is at rest, as it was
    /// when its session ended.
    /// </summary>
    private static BacklogAgentFacts? SinceReopened(BacklogItem item, BacklogAgentFacts? facts) =>
        item is { Reopened: true, StayOpen.UntilTyped: true } && facts is { Activity: "ready", OwnWord: true, TurnEnded: false }
            ? facts with { TurnEnded = true, WakeUps = 0, Asked = false } : facts;
}
