using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the process is doing: the screen read for a prompt, what the agent and its hooks report, the questions the daemon holds
/// open, and the one verdict made of them (<see cref="CurrentActivity(DateTime)"/>).
/// </summary>
internal sealed partial class ManagedProcess
{
    // The expensive half of activity classification (reading the screen, matching rules) cached
    // against the output that produced it, so a poll of many panes only re-reads one whose output
    // changed since the last poll. The clock-dependent half is cheap and runs every time.
    private readonly object _activityLock = new();
    private long _activityForTicks = -1;
    /// <summary>Reads a screen (<see cref="ActivityClassifier.MatchPrompt"/>). Test seam.</summary>
    internal Func<string?, string?, string?, ActivityClassifier.Verdict> MatchPrompt { get; set; } = ActivityClassifier.MatchPrompt;
    private ActivityClassifier.Verdict _activityMatch = ActivityClassifier.Verdict.UnknownVerdict;
    private string? _activityForProgram;
    // The last verdict the screen classifier gave (never a reported one): a prompt that is still on
    // screen holds through its own repaints instead of flickering to working and back.
    private ActivityClassifier.Verdict? _lastClassified;
    // 1 while the last verdict handed out was needs-input: the next output may be the answer, and the
    // read loop nudges the publisher (once — it is cleared by the nudge and re-armed only by a verdict
    // that still says needs-input), so the light goes out with the answer instead of up to a poll later.
    private int _awaitingAnswer;

    /// <summary>
    /// Asks the activity publisher for an early tick (<see cref="ActivityPublisher.Nudge"/>). Set when
    /// the process is indexed; invoked from the read loop on the first output after a needs-input verdict.
    /// </summary>
    internal Action? ActivityNudge { get; set; }

    /// <summary>
    /// The user typed into this terminal: a key that types or edits (<see cref="UserDraft.UserInputSeq"/>
    /// moved), never a terminal's reply to a query, a mouse report or a focus event. Set when the process is
    /// indexed; what <see cref="InboxFollow.Acted"/> hears. Invoked on the input path, so it must be cheap.
    /// </summary>
    internal Action<ManagedProcess>? UserTyped { get; set; }

    /// <summary>Test seam: whether the next output will nudge.</summary>
    internal bool AwaitingAnswerForTest => Volatile.Read(ref _awaitingAnswer) == 1;

    /// <summary>A reader's verdict: recorded, and handed out with the record's mark. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict HandedLocked(ActivityClassifier.Verdict verdict, out ActivityChanges changes, bool stated = false)
    {
        Volatile.Write(ref _awaitingAnswer, verdict.State == ActivityClassifier.NeedsInput ? 1 : 0);
        RecordLocked(verdict.State, stated);
        changes = _activityChanges;
        return verdict;
    }

    /// <summary>
    /// How often the state in force has changed: <c>All</c>, and of those the ones recorded as something was said
    /// (<see cref="CountStatementLocked"/>), <c>Stated</c>. The rest a reading found, and may be as old as the last one.
    /// </summary>
    internal readonly record struct ActivityChanges(long All, long Stated);

    /// <summary>The count as it is, for a wait that begins now. Reads no screen; a feed's end nobody has looked at since is recorded first,
    /// so that it is not taken for a change after this.</summary>
    internal ActivityChanges ActivityChangesNow()
    {
        lock (_activityLock)
        {
            if (Feed is { IsEnded: true }) FeedOverLocked(out _);
            return _activityChanges;
        }
    }

    // The state in force, and the signal a writer waiting for this terminal to be ready parks on
    // (TerminalInputWriter's "when ready" mode). Every verdict passes HandedLocked, and the activity tick asks
    // for one each second, so a change of state wakes the waiter within a tick without it reading the
    // screen itself; a statement of the program's (CountStatementLocked) and the exit wake it at once.
    // The count goes up with every change of it, in the same critical section: a wait that compares two counts knows
    // that the state changed between them, also when it is the same state again (ActivityWait).
    private string? _handedState;
    private ActivityChanges _activityChanges;

    /// <summary>The one place the state in force changes. Under <c>_activityLock</c>.</summary>
    private void RecordLocked(string state, bool stated = false)
    {
        var had = _handedState;
        if (had == state) return;
        lock (_answeredBy)
        {
            if (state == ActivityClassifier.NeedsInput) AnotherQuestionLocked();
            Volatile.Write(ref _handedState, state);
        }
        // What a daemon before this one handed over is of the state it handed over, which is recorded here first.
        if (had is not null) (_lastAsk, _reportAsked) = (null, false);
        _activityChanges = new(_activityChanges.All + 1, _activityChanges.Stated + (stated ? 1 : 0));
        SignalActivityChange();
    }

    /// <summary>
    /// The program, its agent's hook or a wait on the user has just said something: the state that follows is recorded in
    /// the critical section the statement was made in. Left to the next reader, a turn that began and ended between two
    /// reads never happened, and a wait for "idle again" (<see cref="ActivityWait"/>) ran to its time limit.
    ///
    /// <para>
    /// The screen cannot be read here (lock order: see <see cref="CurrentActivity(DateTime, out ActivityChanges)"/>). Where it
    /// decides, its last reading stands in if nothing was printed since; otherwise the next reader records the state.
    /// Nothing but the record changes: what a reading settles is settled by a reading.
    /// </para>
    /// </summary>
    /// <param name="questionOver">A question the daemon held open has just ended. That state is over whatever the unread screen shows:
    /// it is unknown until the next reading, so that another question before it is a change.</param>
    /// <param name="asks">The program has just stated another question than the one it stated last. It changes no state where that one
    /// was still in force, and a key that waited for it is not for this one all the same (<see cref="TypingPlace"/>).</param>
    private void CountStatementLocked(DateTime utcNow, bool questionOver = false, bool asks = false)
    {
        var before = _asks;
        RecordStatementLocked(utcNow, questionOver);
        if (asks && _asks == before && _handedState == ActivityClassifier.NeedsInput) AnotherPlaceLocked();
        CardOverLocked(utcNow, before);
    }

    /// <summary>Another question, though the state is needs-input as it was: no change of it tells the window. Under <c>_activityLock</c>.</summary>
    private void AnotherPlaceLocked()
    {
        lock (_answeredBy) AnotherQuestionLocked();
        _typedEcho?.PlaceMayHaveMoved();
    }

    // Whether a card's question was open when the state was last recorded. The wait on it may have run out since, and nobody said so.
    private bool _cardAsked;

    /// <summary>Whether a card's open question has the terminal asking, whatever its program does. Under <c>_activityLock</c>.</summary>
    private bool CardAsksLocked(DateTime utcNow) => _cardAsked || UserWaitLocked(utcNow).Open;

    /// <summary>
    /// After the state was recorded: the card's question is over and the terminal still asks, so a dialog came up beside it. What
    /// was meant for the card's place is not for that one. One the program stated is another place already. Under <c>_activityLock</c>.
    /// </summary>
    /// <param name="before">The questions counted before the state was recorded.</param>
    private void CardOverLocked(DateTime utcNow, long before)
    {
        var open = UserWaitLocked(utcNow).Open;
        var over = _cardAsked && !open;
        _cardAsked = open;
        if (over && _asks == before && _handedState == ActivityClassifier.NeedsInput && !HasStatedAskLocked()) AnotherPlaceLocked();
    }

    /// <summary>Whether the program, or its agent's hook, has stated the question in force: it said nothing else since, and no key has answered it. Under <c>_activityLock</c>.</summary>
    private bool HasStatedAskLocked() =>
        (_lastAsk is not null && _lifecycle is { State: ActivityClassifier.NeedsInput } said && AnswersReadLocked <= said.AnswerMark)
        || SpokenLocked(_pump.LastOutputAt, settle: false).Verdict?.State == ActivityClassifier.NeedsInput;

    /// <summary>Under <c>_activityLock</c> and <c>_answeredBy</c>.</summary>
    private void AnotherQuestionLocked()
    {
        _asks++;
        _answered = 0;
        _answeredBy.Clear();
    }

    private void RecordStatementLocked(DateTime utcNow, bool questionOver)
    {
        if (Model.State == ProcessModelState.Exited || Feed is { IsEnded: true }) return;
        if (UserWaitLocked(utcNow).Open)
        {
            RecordLocked(ActivityClassifier.NeedsInput, stated: true);
            return;
        }
        var last = _pump.LastOutputAt;
        var (verdict, lifecycle, _) = SpokenLocked(last, settle: false);
        if (verdict is null)
        {
            var sinceOutput = last is null ? (TimeSpan?)null : utcNow - last.Value;
            // Nothing is unread where there is no screen, or nothing on it yet.
            var read = !_pump.HasScreen || last is null || _activityForTicks == last.Value.Ticks;
            // A question was on the screen when it was last read and no key has answered it: only the screen can say
            // whether it still is, whatever a hook (of another tool call, say) reports. Not once another state has been in
            // force since: that question is history.
            if (!read && _handedState == ActivityClassifier.NeedsInput && _activityMatch is { State: ActivityClassifier.NeedsInput, Generic: false } && AnswersReadLocked == _activityMatchAnswers) return;
            verdict = read && _pump.HasScreen
                ? ActivityClassifier.Decide(_activityMatch, sinceOutput, _lastClassified) : ActivityClassifier.Verdict.UnknownVerdict;
            if (lifecycle is not null) verdict = LifecycleVerdictLocked(lifecycle, verdict, sinceOutput, utcNow).Verdict;
            // An agent that did not say what it left running may show it in its footer, and that would be "working" still.
            if (!read && (verdict.State == ActivityClassifier.Unknown || (verdict.State == ActivityClassifier.Idle && !_hasReportedBackground)))
            {
                if (!questionOver) return;
                verdict = ActivityClassifier.Verdict.UnknownVerdict;
            }
        }
        RecordLocked(HeldForBackgroundLocked(verdict, utcNow).State, stated: true);
    }

    private TaskCompletionSource _activityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes at this process's next change of activity state (or report, or exit).</summary>
    internal Task NextActivityChange() => Volatile.Read(ref _activityChanged).Task;

    private void SignalActivityChange()
    {
        Interlocked.Exchange(ref _activityChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
        if (WatchSignal is { } signal)
        {
            try { signal(); }
            catch (Exception ex) { ServerLog.Log($"Process {Model.Id} watch signal failed: {ex.GetType().Name}"); }
        }
    }

    /// <summary>The activity state in force (needs-input, working, idle, unknown), or null before the first verdict or statement.</summary>
    internal string? HandedState => Volatile.Read(ref _handedState);

    /// <summary>
    /// Told that this terminal's screen or activity state may have changed: its <see cref="ScreenWatchHub"/>
    /// sets a flag and arms a timer. Must only signal — it runs on the read loop under the output lock, and
    /// on whatever thread handed out a verdict. Null while nobody watches.
    /// </summary>
    internal Action? WatchSignal
    {
        get => _watchSignal;
        set
        {
            _watchSignal = value;
            _pump.ScreenChanged = value;
        }
    }

    private volatile Action? _watchSignal;

    /// <summary>The screen as a watcher sees it, with the revision it reflects; null for a pipe.</summary>
    internal (WatchFrame Frame, long Revision)? WatchFrame(bool styles) => _pump.TryWatchFrame(styles);

    /// <summary>
    /// The text in this agent's input box — the rows between the last two horizontal rules, prompt glyph
    /// removed (<see cref="ActivityClassifier.InputBoxText"/>) — or null when it is not a recognised agent or
    /// no box is on screen. What "did the Enter submit it" is judged by.
    /// </summary>
    internal string? InputBoxText()
    {
        if (!_pump.HasScreen || DetectedAgent is null) return null;
        var (tail, _) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        return ActivityClassifier.InputBoxText(tail);
    }

    /// <summary>
    /// What stands where this agent's input box would be, so that a line typed now would answer or choose something: a question
    /// or dialog, in its own words where the screen has them, or "" when there is only no box to see. Null: nothing does, or this is no
    /// agent. An agent that always draws its box (<see cref="AgentCatalog.Agent.DrawsInputBox"/>) is judged by the box alone, which
    /// outranks any report: with it on the screen, the keys go there.
    /// </summary>
    internal string? InTheWayOfALine(ActivityClassifier.Verdict verdict)
    {
        if (!_pump.HasScreen || DetectedAgent is not { } agent) return null;
        if (AgentCatalog.Find(agent) is not { DrawsInputBox: true })
            return verdict is { State: ActivityClassifier.NeedsInput, Generic: false } ? verdict.Evidence ?? "" : null;
        var (tail, _) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
        if (ActivityClassifier.ShowsInputBox(tail)) return null;
        // The screen's own words first: the agent's say no more than "dialog open".
        if (ActivityClassifier.MatchPrompt(agent, tail) is { State: ActivityClassifier.NeedsInput, Evidence: { Length: > 0 } asked }) return asked;
        return verdict.State == ActivityClassifier.NeedsInput ? verdict.Evidence ?? "" : "";
    }

    /// <summary>
    /// Whether the cursor's row is asking for a secret (<see cref="ActivityClassifier.IsSecretPrompt"/>): a sudo,
    /// ssh or gpg password, a PIN, a one-time code. False for a pipe and on the alternate screen.
    /// </summary>
    internal bool ShowsSecretPrompt()
    {
        if (!_pump.HasScreen) return false;
        var (_, cursorLine) = _pump.TryScreenTailAndCursor(1, 400);
        return ActivityClassifier.IsSecretPrompt(cursorLine);
    }

    /// <summary>What the kernel says about this terminal's shell: this host's, unless a test gives another.</summary>
    internal Func<int, ShellTty?> ShellTtyReader { get; set; } = ShellPromptProbe.Read;

    /// <summary><see cref="UserDraft.LineSeq"/> at the shell's last prompt mark (<c>OSC 133;A</c>), or -1: a key that can answer ends it.</summary>
    private long _promptMark = -1;

    /// <summary>Whether the shell itself is at its prompt now (<see cref="ShellPromptProbe"/>).</summary>
    internal ShellPromptState ShellPrompt()
    {
        if (!_pump.HasScreen || !IsRunning) return ShellPromptState.Busy;
        // Output that is here and not drawn may be a question, and the screen still shows a prompt. So the screen counts only
        // if it showed everything before it was read, and nothing came while it was.
        var hosted = _connection as PtyHost.HostPtyConnection;
        var drawn = hosted?.DrawnUpTo;
        if (hosted is not null && drawn is null) return ShellPromptState.Busy;
        var tty = ShellTtyReader(ProgramPid ?? 0);
        var (line, textAfter) = _pump.TryInputLine();
        if (hosted is not null && hosted.DrawnUpTo != drawn) return ShellPromptState.Busy;
        return ShellPromptProbe.Judge(Model.Command, line, tty, marked: Volatile.Read(ref _promptMark) == Draft.LineSeq, textAfter);
    }

    /// <summary>The agent's command line this restarted shell has not been given yet, while it is held.</summary>
    internal HeldShellResume? HeldResume { get; set; }

    /// <summary>Read loop: output arrived; if it may be an answer, ask for a tick now.</summary>
    private void NudgeIfAwaitingAnswer()
    {
        if (Volatile.Read(ref _awaitingAnswer) == 0 || Interlocked.Exchange(ref _awaitingAnswer, 0) == 0) return;
        try { ActivityNudge?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} activity nudge failed: {ex.GetType().Name}"); }
    }

    // The agent running under this pane's shell, found by walking its process tree. Re-checked every
    // AgentLookupInterval, because a snapshot of the process table is the one costly step and a user
    // starts or quits an agent a few times an hour.
    private static readonly TimeSpan AgentLookupInterval = TimeSpan.FromSeconds(2);
    /// <summary>
    /// The same lookup for a pane that has printed nothing since the last one: an agent starting or quitting draws
    /// (its screen, or the shell's prompt), so a silent pane runs what it ran. Every idle pane used to snapshot the
    /// process table every 2 s for as long as it was open.
    /// </summary>
    private static readonly TimeSpan SilentAgentLookupInterval = TimeSpan.FromSeconds(60);
    private string? _foundAgent;
    private DateTime _agentLookedUpAt = DateTime.MinValue;
    private DateTime? _agentLookupOutputAt;
    private bool _agentTableRead;

    /// <summary>Test hook: how the process table is read.</summary>
    internal Func<IReadOnlyList<AgentProcessDetector.ProcInfo>> ProcessTable { get; set; } = AgentProcessDetector.SharedSnapshot;

    /// <summary>
    /// The clock a program-status record is stamped with as its report arrives (the age bound,
    /// <see cref="ProgramStatusSet.ExpireStaleWorking"/>, is measured from it). Test hook: a test host on a fake clock
    /// sets it, and reads activity at that clock's time.
    /// </summary>
    internal TimeProvider StatusClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// For a test whose <see cref="StatusClock"/> stands still: the same clock for the program's output. Whether it printed after
    /// a report compares the two (<see cref="PrintedPastLocked"/>), and on a slow machine the real clock runs ahead.
    /// </summary>
    internal TimeProvider OutputClock { init => _pump.OutputClock = value; }

    /// <summary>
    /// The agent CLI this pane runs, by the same rule the classifier uses (<see cref="EffectiveProgram"/>):
    /// its spawn command when that is an agent, else the agent last found under its shell; null for
    /// anything else. Published with the activity (<c>process.activity {agent}</c>) so a window can say
    /// WHICH agent a card is without keeping a list of agents of its own. Read after
    /// <see cref="CurrentActivity"/>, which is what refreshes the lookup.
    /// </summary>
    internal string? DetectedAgent
    {
        get
        {
            if (SpawnedAgent is { } spawned) return spawned;
            lock (_activityLock) return _foundAgent;
        }
    }

    /// <summary>The agents whose shims this terminal was started with (<see cref="AgentPluginEnvironment.ShimmedIn"/>). Not known after a live upgrade.</summary>
    internal IReadOnlyList<string> AgentShims { private get; init; } = [];

    /// <summary>Its agent runs without BeagleTerm's tools although the terminal offers them: its shell found the real program before the shim.</summary>
    internal bool AgentWentPastShim { get { lock (_activityLock) return _foundAgentWentPast; } }
    private bool _foundAgentWentPast;

    /// <summary>The agent this terminal was started as, by a name that is only that agent's; any other start is looked up in the process table.</summary>
    private string? SpawnedAgent => AgentCatalog.Named(ActivityClassifier.ProgramName(Model.Command))?.Program;

    /// <summary>
    /// What the classifier reads this terminal as while no agent is found in it: its command, or nothing it knows when that
    /// command has an agent's name and is not shown to be the agent (<see cref="AgentCatalog.Agent.SharesName"/>).
    /// </summary>
    private string UnprovenProgram =>
        AgentCatalog.Find(ActivityClassifier.ProgramName(Model.Command)) is { SharesName: true } ? "another-program" : Model.Command;

    /// <summary>
    /// Whether <see cref="DetectedAgent"/> says something when it is null: that no agent runs here. Until the first lookup, as
    /// right after a live upgrade, it only means that nobody has looked.
    /// </summary>
    internal bool AgentLookedUp
    {
        get
        {
            if (SpawnedAgent is not null) return true;
            lock (_activityLock) return _agentTableRead;
        }
    }

    /// <summary>
    /// Whether this terminal's agent — the one nearest its shell, looked up again now rather than from the last
    /// poll — is an agent other than <paramref name="agent"/>. A hook of <paramref name="agent"/>'s then belongs to an
    /// agent that terminal's agent started (a <c>claude -p</c> an agy runs as a tool), not to the terminal
    /// (<see cref="ClaudeHookScope"/>). False when no agent is found: that is no evidence of nesting.
    /// </summary>
    internal bool RunsAnotherAgentThan(string agent, DateTime utcNow)
    {
        // A hook's report is a few a turn, not a poll: look again so an agent the user swapped in a moment ago counts.
        lock (_activityLock) _agentLookedUpAt = DateTime.MinValue;
        _ = EffectiveProgram(utcNow);
        return DetectedAgent is { } found && !string.Equals(found, agent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The program the classifier should treat this pane as: what it was spawned as when that is an agent,
    /// else an agent found under it, else the spawn command (so a plain shell stays unknown).
    /// </summary>
    /// <remarks>
    /// Called OUTSIDE <c>_activityLock</c>, and takes it only to claim and to publish: the scan is
    /// the one costly step (a full process-table snapshot), and the emulator's OSC callback takes
    /// that lock while the pump's lock is held — a scan under it stalled every PTY read.
    /// </remarks>
    private string? EffectiveProgram(DateTime utcNow)
    {
        if (SpawnedAgent is not null) return Model.Command;
        var pid = _connection.Pid;
        if (pid <= 0) return UnprovenProgram;
        var outputAt = _pump.LastOutputAt;
        lock (_activityLock)
        {
            var interval = _agentLookedUpAt != DateTime.MinValue && outputAt == _agentLookupOutputAt ? SilentAgentLookupInterval : AgentLookupInterval;
            if (utcNow - _agentLookedUpAt < interval) return _foundAgent ?? UnprovenProgram;
            _agentLookedUpAt = utcNow; // claimed: a concurrent poll uses the previous answer
            _agentLookupOutputAt = outputAt;
        }
        var table = ProcessTable();
        // A table that could not be read (AgentProcessDetector.Snapshot answers empty) is no evidence: the pane's own
        // shell would be in any real one. Keep the last answer, or every window drops the agent's name and project
        // until the next lookup and shows the bare program instead.
        var readable = table.Count > 0;
        var agentProcess = readable ? AgentProcessDetector.FindProcess(pid, table) : null;
        var found = agentProcess is null ? null : AgentProcessDetector.Match(agentProcess);
        lock (_activityLock)
        {
            if (readable)
            {
                _agentTableRead = true;
                // The agent under the shell has gone (quit, killed, swapped for another): what it said it was doing
                // went with it, as on the terminal's own exit — a shell with no shell integration shows no prompt
                // mark to drop it, and a quit claude left its working records up for days.
                var gone = false;
                if (_foundAgent is { } previous && !string.Equals(previous, found, StringComparison.OrdinalIgnoreCase))
                {
                    gone = true;
                    var dropped = _programStatus.DropTransient();
                    _promptHold.Gone();
                    _runningTaskIds = null;
                    // So does its account of the work it left running behind its turn: kept, it held the shell at
                    // "working · background" for as long as the terminal lived, with nothing left to run.
                    var heldBackground = _hasReportedBackground || _heldFor is not null;
                    _reportedBackground = null;
                    _hasReportedBackground = false;
                    _stopAccount = null;
                    _heldFor = null;
                    _agentSpoke = false;
                    // And what its hooks said was running: its tools and subagents went with it.
                    _work.Gone();
                    if (dropped || heldBackground)
                        ServerLog.Log($"activity: {Model.Id} {previous} is gone: its working/blocked/idle status records and background report dropped");
                }
                _foundAgent = found;
                _foundAgentWentPast = found is not null && AgentShims.Contains(found) && AgentPluginEnvironment.WentPastShim(found, agentProcess!.Args);
                // Another process is another run of the agent: its session is not the one before it, however that one ended.
                if (_foundAgentPid != 0 && _foundAgentPid != (agentProcess?.Pid ?? 0))
                {
                    _agentSession = null;
                    _sessionNotHanded = false;
                    _agentSpoke = false;
                    _promptHold.Gone();
                }
                _foundAgentPid = agentProcess?.Pid ?? 0;
                if (gone) CountStatementLocked(utcNow);
            }
            return _foundAgent ?? UnprovenProgram;
        }
    }

    // A program blocked on its own surface (an interview round, a plan to approve) is waiting for the
    // user, whatever its screen draws: claude's spinner runs for the whole tool call, which ended a
    // reported needs-input within a second. The daemon sees the wait itself (surface.waitEvent), so it
    // states it. The grace covers the gap between a caller's long-poll chunks; an answer ends it at once.
    internal static readonly TimeSpan UserWaitGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// One wait on the user's answer to the question <paramref name="Thread"/> names (a surface id, a notice's answer
    /// thread). The handle <see cref="BeginUserWait"/> returns and <see cref="EndUserWait"/> takes back.
    /// </summary>
    internal sealed record UserWait(string Thread, string Evidence);

    // The waits in flight, newest last. A wait leaves when its long-poll returns OR when its question is settled
    // (SettleUserWait) — whichever comes first: a long-poll can outlive the answer it waited for (a second wait
    // on the same surface, a caller that went away mid-poll), and it is no longer a question once answered.
    private readonly List<UserWait> _userWaits = [];
    // The last wait that ran out unanswered: the grace before the caller's next poll.
    private (UserWait Wait, DateTime At)? _userWaitLapsed;
    // Waits a donor daemon had open when it handed this terminal over (RestoreActivity): no long-poll of this daemon's
    // holds them, so each is held until its question is settled, its caller polls again, or HandedUserWaitHold passes.
    private readonly List<(UserWait Wait, DateTime Until)> _handedWaits = [];

    /// <summary>
    /// How long a wait handed over by a live upgrade keeps the terminal at needs-input with no caller polling here: the
    /// reconnect window of a caller that follows the daemon across a replace (bctl's 3 minutes), with room for its
    /// grace. A question still unanswered after that is asked again by the caller's next poll, as any lapsed wait is.
    /// </summary>
    internal static readonly TimeSpan HandedUserWaitHold = TimeSpan.FromMinutes(3);

    /// <summary>This process began waiting for the user's answer to the question in <paramref name="thread"/>.</summary>
    internal UserWait BeginUserWait(string thread, string evidence)
    {
        var wait = new UserWait(thread, evidence);
        lock (_activityLock)
        {
            _userWaits.Add(wait);
            // The caller's long-poll is back (on this daemon, after a live upgrade): it holds the question now.
            _handedWaits.RemoveAll(h => h.Wait.Thread == thread);
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        return wait;
    }

    /// <summary>
    /// The wait returned: with the answer (<paramref name="answered"/>), or empty to be asked again. A wait whose
    /// question was settled meanwhile is already gone, and leaves no grace behind.
    /// </summary>
    internal void EndUserWait(UserWait wait, bool answered, DateTime now)
    {
        lock (_activityLock)
        {
            var open = UserWaitLocked(now).Open;
            if (!_userWaits.Remove(wait)) return;
            if (answered) { if (_userWaitLapsed?.Wait.Thread == wait.Thread) _userWaitLapsed = null; }
            else _userWaitLapsed = (wait, now);
            CountStatementLocked(now, questionOver: open);
        }
    }

    /// <summary>
    /// The question in <paramref name="thread"/> is no longer the user's to answer — answered or submitted, pressed,
    /// dismissed, withdrawn or closed (<see cref="Posts.AnswerDelivery"/>, at the moment it records that): every wait
    /// on it stops counting now, whether or not its long-poll has returned yet. The windows and the phone hear it with the
    /// answer, not at the next tick: until then they would list the terminal as still waiting, beside the answered question.
    /// </summary>
    internal void SettleUserWait(string thread)
    {
        bool settled;
        lock (_activityLock)
        {
            var now = StatusClock.GetUtcNow().UtcDateTime;
            var open = UserWaitLocked(now).Open;
            settled = _userWaits.RemoveAll(w => w.Thread == thread) + _handedWaits.RemoveAll(h => h.Wait.Thread == thread) > 0;
            if (_userWaitLapsed?.Wait.Thread == thread) (_userWaitLapsed, settled) = (null, true);
            CountStatementLocked(now, questionOver: open);
        }
        if (settled) NudgeActivity();
    }

    /// <summary>The activity evidence of a read-only terminal whose feeder has ended.</summary>
    internal const string FeedEndedEvidence = "feed ended";

    internal const int MaxReportedEvidenceChars = 200;
    // Output within this long of a report is the program drawing the very prompt it reported.
    private static readonly TimeSpan ReportGrace = TimeSpan.FromSeconds(1);
    private (string State, string? Evidence, DateTime At)? _reported;
    // A report has asked since the state in force became needs-input; it may be settled by now (SettleReported) and the state the same.
    private bool _reportAsked;
    // The last input that answered nothing (an arrow, a focus event). What the program prints right after it is that
    // key's effect — the choice redrawn one line down — not the program moving on from what it reported.
    // Being resumed counts as one too: what follows is the program drawing itself again.
    private DateTime? _movedAt;

    // Keys that can answer a question, written while job control had the program stopped: they wait in its terminal, and
    // count once it runs again (ReleaseUnreadLocked). ReadThrough is Draft.AnswerSeq before the first of them; At is when
    // the last one was written, null while none has turned out to be such a key.
    private (long ReadThrough, DateTime? At)? _unreadAnswers;

    /// <summary>How many keys that can answer a question the program has been able to read. Under _activityLock.</summary>
    private long AnswersReadLocked => _unreadAnswers?.ReadThrough ?? Draft.AnswerSeq;

    /// <summary><see cref="AnswersReadLocked"/> for who tells one ask from the next (<see cref="WaitAttention"/>).</summary>
    internal long AnswersRead { get { lock (_activityLock) return AnswersReadLocked; } }

    /// <summary>Whether output at <paramref name="output"/> says the program went on after what it stated at <paramref name="said"/>. Under _activityLock.</summary>
    private bool PrintedPastLocked(DateTime said, DateTime output) =>
        output > said + ReportGrace && !IsSuspended && !(_movedAt is { } moved && moved > said && output <= moved + ReportGrace);

    /// <summary>
    /// An explicit statement from the program (via its hook) of what it is doing. Wins over the
    /// screen classifier until someone presses a key that can answer it (<see cref="UserDraft.AnswerSeq"/>), or it
    /// prints something after the report that is not the redraw of an arrow key, or of being resumed.
    /// </summary>
    internal void ReportActivity(string state, string? evidence, DateTime now)
    {
        lock (_activityLock)
        {
            // The first one may only say what the screen has shown already; the same words with nothing printed since are the same question.
            var asks = state == ActivityClassifier.NeedsInput && (_reported is { State: ActivityClassifier.NeedsInput } had
                ? had.Evidence != evidence || _pump.LastOutputAt > had.At : _reportAsked || CardAsksLocked(now));
            _reported = (state, evidence, now);
            AgentSpokeLocked();
            CountStatementLocked(now, asks: asks);
            _reportAsked |= state == ActivityClassifier.NeedsInput && _handedState == state;
        }
        SignalActivityChange();
    }

    // What the agent needs the user to type at its prompt. Under _activityLock.
    private readonly PromptHold _promptHold = new();

    /// <summary>What the agent said it needs the user to do at its prompt, and has not got yet; null: nothing.</summary>
    internal PromptHold.Need? NeedsAtPrompt { get { lock (_activityLock) return _promptHold.Now; } }

    /// <summary><see cref="PromptHold.UserPromptAt"/>.</summary>
    internal DateTime? UserPromptAt { get { lock (_activityLock) return _promptHold.UserPromptAt; } }

    // Under _activityLock.
    private DateTime? _stepRefusedAt;

    /// <summary>When Claude's own permission check last refused a step of the terminal's agent, not of a subagent; null: not that this daemon has heard.</summary>
    internal DateTime? StepRefusedAt { get { lock (_activityLock) return _stepRefusedAt; } }

    /// <summary>The terminal's own agent said, beside <see cref="ReportActivity"/>, what it is doing; not one of its hooks.</summary>
    internal void ReportOwnWord(string state, string? evidence, DateTime now)
    {
        if (state != ActivityClassifier.NeedsInput) return;
        lock (_activityLock) _promptHold.Said(evidence, now);
    }

    /// <summary>Whether keys go into a dialog the agent shows within its turn, and so are no prompt. Under <c>_activityLock</c>.</summary>
    private bool InDialogLocked(bool asked) => asked && (_stopAccount ?? AgyAccountLocked()) is null;

    // The agent's lifecycle, as its own hooks report it (AgentLifecycle): held until the next report, never
    // expired by output or input. Null until the agent reports one; then it is the authority on this terminal.
    private LifecycleReport? _lifecycle;

    // The hook's report that stated the question in force, not a repeat of it. It outlives a "working" that changes no state (the
    // screen shows a dialog, or was not read since: Claude reports one between any two of its permission questions), and ends
    // with the state: what a hook asked before that says nothing about the question that is in force now.
    private LifecycleReport? _lastAsk;

    /// <summary>
    /// Whether a hook that asks states another question than the one in force. With none stated by a hook yet, the screen may have
    /// shown its dialog before the hook arrived; but where a card's open question is what the terminal waits for, this one is the
    /// program's own. Under <c>_activityLock</c>.
    /// </summary>
    private bool AsksAnotherLocked(string source, string? evidence, DateTime now) =>
        _lastAsk is { } had ? !RepeatsLocked(had, source, evidence) : CardAsksLocked(now);

    /// <summary>After a hook's report was counted: remembers the one that stated the question in force. Under <c>_activityLock</c>.</summary>
    private void RememberAskLocked(bool another)
    {
        if (_lifecycle is { State: ActivityClassifier.NeedsInput } && _handedState == ActivityClassifier.NeedsInput && (another || _lastAsk is null))
            _lastAsk = _lifecycle;
    }

    /// <summary>
    /// The agent's lifecycle hook says where its turn is (<c>hook:Stop</c> → idle, <c>hook:UserPromptSubmit</c> →
    /// working, <c>hook:SessionStart</c> → idle …). Holds until the next report (<see cref="AgentLifecycle"/>).
    /// </summary>
    /// <param name="fired">When the hook fired (its own clock), or null when the sender does not say. A report that fired
    /// before the one in force — or before the agent's session ended — is older news and is ignored: each hook is its own
    /// process on its own connection and process.reportActivity is unordered, so a PostToolUse whose bctl was slow
    /// to dial landed after the Stop it preceded and held the terminal "working" until the next turn's Stop.</param>
    /// <param name="wakeUps">With a Stop: how many wake-ups the agent scheduled for itself; null when it did not say.</param>
    /// <param name="asked">With a Stop: whether its closing message ends on a question to the user; null when it did not say.</param>
    internal void ReportLifecycle(string state, string source, string? evidence, DateTime now, DateTime? fired = null,
        int? wakeUps = null, bool? asked = null, string? said = null)
    {
        lock (_activityLock)
        {
            var asks = state == ActivityClassifier.NeedsInput && AsksAnotherLocked(source, evidence, now);
            if (ReportLifecycleLocked(state, source, evidence, now, fired, wakeUps, asked, said))
            {
                CountStatementLocked(now, asks: asks);
                RememberAskLocked(asks);
            }
        }
        SignalActivityChange();
    }

    /// <summary>
    /// Whether a hook that asks speaks of the question in force, <paramref name="had"/>: Claude's reminder of the dialog it showed a
    /// moment ago, or the same words with nothing printed since. Not once a key has answered it. Under <c>_activityLock</c>.
    /// </summary>
    private bool RepeatsLocked(LifecycleReport had, string source, string? evidence)
    {
        if (had.AnswerMark != Draft.AnswerSeq) return false;
        var sameWords = had.Source == source && had.Evidence == evidence;
        return source == NotificationHookSource ? had.Source != source || sameWords : sameWords && !(_pump.LastOutputAt > had.At);
    }

    /// <summary>
    /// A hook that says both where the turn is and what still runs behind it (a Stop with its <c>background_tasks</c>): one
    /// report, applied whole or not at all. Taken as two, a Stop landing late lost its lifecycle half to the ordering rule
    /// while its background half stood, and a reader between the two saw "finished" before "a job still runs".
    /// </summary>
    internal void ReportTurnEnd(string state, string source, string? evidence, DateTime now, DateTime? fired,
        IReadOnlyList<ActivityClassifier.ReportedTask> tasks, string? agent, int? wakeUps, bool? asked, string? said = null)
    {
        var closed = false;
        lock (_activityLock)
            if (ReportLifecycleLocked(state, source, evidence, now, fired, wakeUps, asked, said))
            {
                // A newer list landed first: it stands, and this account spoke for another one.
                if (fired < _backgroundFired) _stopAccount = null;
                else
                {
                    var work = ActivityClassifier.FromReportedTasks(tasks);
                    closed = ApplyBackgroundLocked(work, tasks, agent, fired);
                    // Only here: a list alone, or a subagent's, is not the agent's account of its turn.
                    if (fired is { } at && source == StopHookSource && ActivityClassifier.RunningSubagents(tasks, work) is { } running)
                        _work.SubagentsAccounted(running, at);
                }
                if (fired <= _subagentSawWorkAt) _stopAccount = null; // the same moment: in doubt, there is work
                CountStatementLocked(now);
            }
        if (closed) NudgeActivity();
        SignalActivityChange();
    }

    // When the agent's session ended (its SessionEnd hook), by the hook's clock: nothing it fired before then lands.
    private DateTime? _sessionEndedAt;
    // When the newest report fired that says where the turn is: every one but the idle reminder, which only repeats that
    // the turn is over. What fired before it is of an earlier turn, or an earlier moment of this one.
    private DateTime? _turnFloor;
    private int _staleReportsLogged;

    /// <summary>
    /// Whether a report that fired at <paramref name="fired"/> is older news than what is in force. The idle reminder fires a
    /// minute after the Stop whose rest it repeats, and carries no account: a Stop that lands after it still counts, or an
    /// agent with a job behind its turn read as merely idle. Under <c>_activityLock</c>.
    /// </summary>
    private bool IsStaleLocked(DateTime? fired, bool stop)
    {
        if (fired is not { } f) return false;
        if (f < _sessionEndedAt || f < _turnFloor) return true;
        return _lifecycle?.Fired is { } inForce && f < inForce && !(stop && IsIdleReminder(_lifecycle));
    }

    private static bool IsIdleReminder(LifecycleReport report) =>
        report is { State: ActivityClassifier.Idle, Source: NotificationHookSource };

    /// <summary>False when the report is older news and nothing of it was applied.</summary>
    private bool ReportLifecycleLocked(string state, string source, string? evidence, DateTime now, DateTime? fired = null,
        int? wakeUps = null, bool? asked = null, string? said = null)
    {
        var had = _lifecycle;
        var stop = state == ActivityClassifier.Idle && source == StopHookSource;
        if (IsStaleLocked(fired, stop))
        {
            if (_staleReportsLogged++ < 16)
                ServerLog.Log($"activity: {Model.Id} ignored {state} ({source}): it fired before the report in force ({had?.Source ?? "session end"})");
            return false;
        }
        // A Stop landing after the idle reminder is the same rest, which began no later than the reminder. It is ordered by
        // its own time from here on: were it the Stop of the turn before, the hooks of the turn between the two still land.
        _lifecycle = had is not null && fired is { } f && f < had.Fired
            ? had with { Source = source, Evidence = evidence, Fired = f }
            : new LifecycleReport(state, source, evidence, now, InputCount, fired, Draft.AnswerSeq);
        AgentSpokeLocked();
        if (fired is { } at && (_turnFloor is not { } floor || at > floor)
            && !(state == ActivityClassifier.Idle && source == NotificationHookSource)) _turnFloor = at;
        // A Stop's account speaks for the rest it began, and only a Stop gives one: every Stop replaces it, with "did not
        // say" where it carries nothing. A new turn, a turn that was cut off (Interrupt, StopFailure) or a session started
        // anew ends it. Claude Code's idle reminder (Notification) is that same rest.
        if (stop) _stopAccount = new StopAccount(wakeUps, asked, _lifecycle.At, Said: said);
        else if (state != ActivityClassifier.Idle || source != NotificationHookSource) _stopAccount = null;
        if (had?.State != state || had.Source != source)
            ServerLog.Log($"activity: {Model.Id} reported {state} ({source})");
        return true;
    }

    // The Claude session whose hooks speak for this terminal, since when (by its hooks' clock), and the process the agent
    // was found as. Under _activityLock.
    private string? _agentSession;
    private DateTime _agentSessionSince;
    private int _foundAgentPid;
    private bool _otherSessionLogged;
    // A live upgrade handed over an agent whose session the donor did not name (an older build): until one is bound, a
    // session that starts while the agent works is one it started (_strangerSessions), not the terminal's.
    private bool _sessionNotHanded;
    private const int MaxStrangerSessions = 1024;
    private readonly List<string> _strangerSessions = [];

    /// <summary>
    /// Whether a hook of Claude session <paramref name="session"/> is the terminal's own agent speaking. The first session
    /// heard is the terminal's, until it ends, its process goes, or it rests with nothing running and another one speaks
    /// (its end was lost). While it works, or has work behind its turn, another session is one it started — a
    /// <c>claude -p</c> in a tool call inherits the terminal's identity and this plugin — and its Stop is not the
    /// terminal's: taken for it, a nested run's "nothing left to do" ended the turn of the agent that waited for it.
    /// </summary>
    /// <param name="startedBy">With a SessionStart: what started it (<c>startup</c>, <c>resume</c>, <c>clear</c>,
    /// <c>compact</c>); null when the sender does not say. Only the user's own hand at the prompt clears a session, or
    /// resumes one while no tool call runs: such a session is the terminal's though the one before it never said it ended.</param>
    internal bool SpeaksForSession(string session, string hookEvent, DateTime fired, string? startedBy = null)
    {
        lock (_activityLock)
        {
            var byTheUser = hookEvent == "SessionStart" && (startedBy == "clear" || (startedBy == "resume" && _work.ToolCount == 0));
            if (_agentSession is null && _sessionNotHanded && AgentHasWorkLocked())
            {
                var started = hookEvent == "SessionStart" && !byTheUser && startedBy != "compact";
                if (started && !_strangerSessions.Contains(session))
                {
                    // Full, the oldest goes: a tool call that starts them one after another has long ended that one.
                    if (_strangerSessions.Count >= MaxStrangerSessions) _strangerSessions.RemoveAt(0);
                    _strangerSessions.Add(session);
                }
                if (_strangerSessions.Contains(session)) return false;
            }
            if (_agentSession == session)
            {
                if (hookEvent == "SessionEnd") _agentSession = null;
                return true;
            }
            if (_agentSession is not null
                && (hookEvent == "SessionEnd" || fired < _agentSessionSince || (!byTheUser && AgentHasWorkLocked())))
            {
                if (!_otherSessionLogged)
                    ServerLog.Log($"activity: {Model.Id} ignores the hooks of a Claude session its agent started (first: {hookEvent})");
                _otherSessionLogged = true;
                return false;
            }
            // A straggler of the session that ended binds nothing; what it says is older news already.
            if (hookEvent == "SessionEnd" || fired < _sessionEndedAt) return true;
            if (_agentSession is not null) _stopAccount = null; // the account was the other session's
            _agentSession = session;
            _agentSessionSince = fired;
            _sessionNotHanded = false;
            _strangerSessions.Clear();
            return true;
        }
    }

    private bool AgentHasWorkLocked() =>
        _lifecycle is { State: not ActivityClassifier.Idle } || _work.ToolCount > 0 || _work.SubagentCount > 0
        || (_hasReportedBackground && _reportedBackground is { Any: true });

    // What the agent's hooks say is running (tools, subagents) and when one was last heard: the evidence that its
    // silence is expected (ActivityQuiet). Under _activityLock.
    private readonly AgentWork _work = new();

    // What the agent itself said that shows a turn of its, and whether it would say so at all (agy asks what this terminal
    // understands before it says anything). Under _activityLock.
    private bool _agentWorked;
    private bool _askedForStatus;

    /// <summary>
    /// Whether the agent has begun its work, by its own reports and never by its screen; null: that cannot be told now, because it
    /// thinks about its first prompt, or does not report such things.
    /// </summary>
    internal bool? HasBegun(bool agy)
    {
        lock (_activityLock)
        {
            // An account handed over by the daemon before this one is of a turn that ended.
            if (_agentWorked || (_stopAccount ?? AgyAccountLocked()) is not null) return true;
            if (agy)
            {
                var said = _programStatus.Snapshot.Where(r => AgentStatusApps.IsAgents(r.EffectiveApp)).Select(r => r.Record.State).ToList();
                return said.Any(s => s is ProgramStatusProtocol.Working or ProgramStatusProtocol.Done) ? true : _askedForStatus || said.Count > 0 ? false : null;
            }
            return _lifecycle is { State: not ActivityClassifier.Idle } ? null : false;
        }
    }

    /// <summary>Whether a hook of the agent's was heard at all.</summary>
    internal bool HasHookReport { get { lock (_activityLock) return _lifecycle is not null || _agentWorked; } }

    /// <summary>
    /// One hook of the agent's, as <c>bctl activity hook</c> relays it (<c>process.reportActivity {event}</c>): what it
    /// says starts or ends — a tool call, a subagent, the turn, the whole session. It decides no state on its own (the
    /// lifecycle report beside it does); it is what <see cref="QuietOf"/> reads.
    /// </summary>
    internal void ReportHook(AgentHook hook)
    {
        var gone = false;
        lock (_activityLock)
        {
            // The agent's own hook, or a subagent's (IsSubagentLocked): an agent_id alone does not say, since a session
            // started as `claude --agent x` carries one on every hook of its own.
            var main = !IsSubagentLocked(hook.AgentId);
            // Not UserPromptSubmit: a Claude that is not signed in sends that too, and StopFailure at once after it.
            if (hook.Event is "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "PermissionDenied" or "SubagentStart" or "PermissionRequest" or "Stop" or "Interrupt")
                _agentWorked = true;
            switch (hook.Event)
            {
                case "PreToolUse":
                    if (main) _work.ToolStarted(hook.ToolUseId, hook.ToolName, hook.At);
                    else _work.Heard(hook.At);
                    break;
                case "PostToolUse" or "PostToolUseFailure" or "PermissionDenied":
                    if (main) _work.ToolEnded(hook.ToolUseId, hook.At);
                    else _work.Heard(hook.At);
                    if (main && hook.Event == "PermissionDenied" && !(hook.At <= _stepRefusedAt)) _stepRefusedAt = hook.At;
                    break;
                case "SubagentStart":
                    _work.SubagentStarted(hook.AgentId, hook.AgentType, hook.At);
                    break;
                case "SubagentStop":
                case "StopFailure" when !main: // an API error ended it: Claude Code sends this instead
                    _work.SubagentEnded(hook.AgentId, hook.At);
                    break;
                case "Stop" or "StopFailure" or "Interrupt" or "UserPromptSubmit":
                    if (main) _work.TurnEnded(hook.At);
                    else _work.Heard(hook.At);
                    if (main && hook.Event == "UserPromptSubmit") _promptHold.Prompted(hook.At);
                    break;
                case "SessionStart":
                    if (main) { _work.Gone(); _work.Heard(hook.At); }
                    break;
                case "SessionEnd":
                    if (main) gone = true;
                    break;
                default:
                    _work.Heard(hook.At);
                    break;
            }
            if (gone)
            {
                AgentSessionEndedLocked(hook.At);
                CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
            }
        }
        SignalActivityChange();
    }

    /// <summary>
    /// Whether a hook's <c>agent_id</c> is a subagent's: one SubagentStart announced. Any other — none, or the id a
    /// <c>claude --agent</c> session puts on every hook of its own — is the terminal's agent. Before, any agent_id was
    /// taken for a subagent's, and an <c>--agent</c> session's own tool calls never said it was working.
    /// </summary>
    internal bool IsSubagent(string? agentId) { lock (_activityLock) return IsSubagentLocked(agentId); }

    private bool IsSubagentLocked(string? agentId) => agentId is not null && _work.WasAnnounced(agentId);

    /// <summary>
    /// The agent's session ended (its SessionEnd hook: it quit, or was cleared away): nothing it said is still true. Its
    /// lifecycle report, its account of background work, its transient status records and what its hooks said was
    /// running all go — as when it leaves the process tree, but at once, without waiting for the next lookup. An
    /// exited agent must leave no working record behind. Under <c>_activityLock</c>.
    /// </summary>
    private void AgentSessionEndedLocked(DateTime fired)
    {
        if (_sessionEndedAt is not { } was || fired > was) _sessionEndedAt = fired;
        _lifecycle = null;
        _reportedBackground = null;
        _hasReportedBackground = false;
        _stopAccount = null;
        _heldFor = null;
        _runningTaskIds = null;
        _programStatus.DropTransient();
        _promptHold.Gone();
        _work.Gone(fired);
        ServerLog.Log($"activity: {Model.Id} its agent's session ended: lifecycle, background report and status records dropped");
    }

    // The last CPU total of the processes under this terminal, the table it came from, and when (ActivityQuiet).
    private (long Ticks, IReadOnlyList<AgentProcessDetector.ProcInfo> Table, DateTime At)? _childCpu;

    /// <summary>How old a CPU sample may be and still be compared with: older, and the next look starts again.</summary>
    internal static readonly TimeSpan ChildCpuSampleAge = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether this working terminal has gone quiet (<see cref="ActivityQuiet"/>), given the verdict just read. The
    /// process table is read only once it has been silent for <see cref="ActivityQuiet.After"/>, and from the daemon's
    /// shared snapshot, so a busy fleet of terminals costs nothing here.
    /// </summary>
    internal ActivityQuiet.Quiet? QuietOf(ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        if (IsService) return null; // it may be silent for days
        ActivityQuiet.Facts facts;
        lock (_activityLock)
            facts = new ActivityQuiet.Facts(_pump.LastOutputAt, _work.LastHeardAt, _work.Running(), IsSuspended,
                _lifecycle is not null || _work.LastHeardAt is not null);
        if (!ActivityQuiet.Silent(verdict, facts, utcNow))
        {
            lock (_activityLock) { _childCpu = null; _childBusyAt = null; _childCompared = false; }
            return null;
        }
        return ActivityQuiet.Decide(verdict, facts, SampleChildCpu(utcNow), utcNow);
    }

    /// <summary>Whether this working terminal's activity is flowing (<see cref="ActivityFlow"/>), given the verdict just read.</summary>
    internal bool FlowingAt(ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        ActivityQuiet.Facts facts;
        lock (_activityLock)
            facts = new ActivityQuiet.Facts(_pump.LastOutputAt, _work.LastHeardAt, null, IsSuspended, false);
        return ActivityFlow.IsFlowing(verdict, facts, utcNow);
    }

    /// <summary>
    /// What the why-line reads of this terminal beyond its verdict and quiet (<see cref="ActivityWhy.Facts"/>): the
    /// newest sign of life (output, a hook of its agent's, the report behind its verdict), what its hooks say runs,
    /// and whether a process under it used CPU in the quiet rule's last sample.
    /// </summary>
    internal (DateTime? LastActivityAt, string? RunningTool, int Tools, int Subagents, bool ChildBusy, (int Done, int Total)? Steps) WhyFacts(
        ActivityClassifier.Verdict? verdict, DateTime utcNow)
    {
        lock (_activityLock)
        {
            DateTime? last = _pump.LastOutputAt;
            if (_work.LastHeardAt is { } heard && (last is null || heard > last)) last = heard;
            if (verdict?.ReportedAt is { } reported && (last is null || reported > last)) last = reported;
            var busy = _childBusyAt is { } b && utcNow - b < ChildBusyHold;
            return (last, _work.Running()?.What, _work.ToolCount, _work.SubagentCount, busy, Steps);
        }
    }

    /// <summary>
    /// The agent's task list as progress (its TodoWrite, counted by bctl): steps completed of how many; null before it
    /// reports one, or after a nonsense count. A fact, never a time guess.
    /// </summary>
    internal (int Done, int Total)? Steps => _steps is { } st ? (st.Done, st.Total) : null;
    private sealed record StepCount(int Done, int Total);
    private volatile StepCount? _steps;

    internal void ReportSteps(int done, int total)
    {
        _steps = total is > 0 and <= 500 && done >= 0 && done <= total ? new StepCount(done, total) : null;
    }

    /// <summary>The why-line the activity tick last decided for this terminal (<see cref="ActivityWhy"/>); null before.</summary>
    internal ActivityWhy.Why? LastWhy { get => Volatile.Read(ref _lastWhy); set => Volatile.Write(ref _lastWhy, value); }
    private ActivityWhy.Why? _lastWhy;

    // When a process under this terminal was last seen using CPU (ActivityQuiet): busy holds for ChildBusyHold after
    // it, so a build that pauses on the network for a second does not flip the terminal quiet and back.
    private DateTime? _childBusyAt;

    /// <summary>How long a process under the terminal counts as busy after it was last seen using CPU.</summary>
    internal static readonly TimeSpan ChildBusyHold = TimeSpan.FromSeconds(30);

    private ActivityQuiet.ChildCpu SampleChildCpu(DateTime utcNow)
    {
        var pid = _connection.Pid;
        if (pid <= 0) return ActivityQuiet.ChildCpu.Unavailable;
        var table = ProcessTable();
        if (table.Count == 0 || AgentProcessDetector.DescendantCpu(pid, table) is not { } ticks)
            return ActivityQuiet.ChildCpu.Unavailable;
        lock (_activityLock)
        {
            var previous = _childCpu;
            if (previous is not { } p || utcNow - p.At > ChildCpuSampleAge)
            {
                // A first look, or one too old to mean "since then": a baseline, and the answer waits a look.
                _childCpu = (ticks, table, utcNow);
                _childCompared = false;
            }
            else if (!ReferenceEquals(p.Table, table))
            {
                if (ticks > p.Ticks) _childBusyAt = utcNow;
                _childCpu = (ticks, table, utcNow);
                _childCompared = true;
            }
            if (_childBusyAt is { } b && utcNow - b < ChildBusyHold) return ActivityQuiet.ChildCpu.Busy;
            return _childCompared ? ActivityQuiet.ChildCpu.Idle : ActivityQuiet.ChildCpu.Pending;
        }
    }

    private bool _childCompared;

    /// <summary>How many tool calls and subagents the agent's hooks say are running (<see cref="AgentWork"/>). Test seam.</summary>
    internal (int Tools, int Subagents, DateTime? LastHeardAt) AgentWorkForTest
    {
        get { lock (_activityLock) return (_work.ToolCount, _work.SubagentCount, _work.LastHeardAt); }
    }

    /// <summary>Every write to this terminal so far, by anyone (the user's keys and every other writer's).</summary>
    private long InputCount => Draft.UserInputSeq + Draft.OtherInputSeq;

    /// <summary>The lifecycle report in force, if any. Test seam.</summary>
    internal LifecycleReport? LifecycleForTest { get { lock (_activityLock) return _lifecycle; } }

    // The state and source last logged, so a transition is logged once with what decided it.
    private string? _loggedActivity;

    /// <summary>Logs a change of this terminal's verdict with its source (hook:…, osc, report, heuristic:…, screen). Under _activityLock.</summary>
    private void LogTransitionLocked(ActivityClassifier.Verdict verdict, string source)
    {
        var key = verdict.State + "|" + source;
        if (key == _loggedActivity) return;
        var was = _loggedActivity;
        _loggedActivity = key;
        // The screen classifier's flips are not logged (they are the guess, and frequent) unless the terminal has an
        // agent that reports its lifecycle, where a screen reading that overrides the report is exactly the line to see.
        if (source == "screen" && _lifecycle is null) return;
        ServerLog.Log($"activity: {Model.Id} {(was is null ? "-" : was.Split('|')[0])} -> {verdict.State} ({source})");
    }

    // Screen reads made for the activity verdict, daemon-wide: the tick's costly step, counted for the scale test.
    private static long s_screenReads;
    internal static long ScreenReadsForTest => Interlocked.Read(ref s_screenReads);

    /// <summary>Test seam: output arrived at <paramref name="at"/> (the screen is left as it is).</summary>
    internal void NoteOutputForTest(DateTime at) => _pump.NoteOutputAtForTest(at);

    /// <summary>When this process last wrote anything, or null if never.</summary>
    internal DateTime? LastOutputAt => _pump.LastOutputAt;

    // What the agent said it has running behind its turn (its Stop / SubagentStop hook, see
    // ReportBackground), and whether its screen has shown the turn over since: a busy marker AFTER that is
    // a new turn, whose own Stop will say again, so the report is dropped then and not before — the Stop
    // hook runs while the spinner of the turn it ends is still drawn.
    private ActivityClassifier.BackgroundWork? _reportedBackground;
    private bool _hasReportedBackground;
    private bool _turnOverSinceReport;
    // When the hook of that report fired: one that fired before it is older news (the late Stop of the turn before).
    private DateTime? _backgroundFired;
    // When a subagent that stopped last saw work still running: a Stop older than that did not know of it.
    private DateTime? _subagentSawWorkAt;
    // What the Stop in force said (see StopAccount): gone with the next turn, or with the agent.
    private StopAccount? _stopAccount;
    // The last background work this process was held working for, and when: the grace after it ends.
    private ActivityClassifier.BackgroundWork? _heldFor;
    private DateTime _heldAt = DateTime.MinValue;

    /// <summary>
    /// What the agent's Stop said about the turn it ended, beside the tasks still running: how many wake-ups it scheduled
    /// for itself, whether its closing message ends on a question to the user, that message (<c>Said</c>, no token in it), and when. Null members: it did not say.
    /// Only its <c>hook:Stop</c> lifecycle report makes one (<see cref="ReportLifecycle"/>), never a background report alone;
    /// for agy, its program status does (<see cref="AgyAccountLocked"/>).
    /// </summary>
    internal sealed record StopAccount(int? WakeUps, bool? Asked, DateTime At, bool NeverSaysAsked = false, string? Said = null);

    /// <summary>The agent's Stop account in force and what its hooks say still runs (<see cref="Backlog.BacklogSlotRule"/>).</summary>
    internal (StopAccount? Stop, int Subtasks, int Subagents) RestAccount
    {
        get { lock (_activityLock) return (_stopAccount ?? AgyAccountLocked(), _work.ToolCount + _work.SubagentCount, _work.SubagentCount); }
    }

    /// <summary>Whether its hooks say that its turn is inside commands it runs in a shell, and in nothing else.</summary>
    internal bool RunsOnlyCommands
    {
        get { lock (_activityLock) return _work.RunsOnlyCommands; }
    }

    /// <summary>
    /// The account agy's own <c>done</c> gives. agy has no Stop hook here: it stays at <c>working</c> while anything it left runs
    /// or is scheduled, and says <c>idle</c>, not <c>done</c>, for a turn stopped with Esc (measured on 1.6.4). Its message is only
    /// the first line of the answer: a question there was asked, none there says nothing about the rest. It stands until agy says
    /// something else, whatever a redraw prints meanwhile. Under <c>_activityLock</c>.
    /// </summary>
    private StopAccount? AgyAccountLocked()
    {
        if (_programStatus.Count == 0) return null;
        foreach (var v in _programStatus.Snapshot)
            if (v.Record is { State: ProgramStatusProtocol.Done, Source: ProgramStatusProtocol.SourceOsc7501 } r
                && string.IsNullOrEmpty(r.Id) && v.EffectiveApp == AgentStatusApps.Agy
                // Reported to be at work since, by whatever means.
                && !(_reported is { } later && later.State != ActivityClassifier.Idle && later.At > r.UpdatedAt))
                return new StopAccount(WakeUps: 0, Asked: Posts.TextQuestion.Find(r.Msg) is null ? null : true, r.UpdatedAt, NeverSaysAsked: true);
        return null;
    }

    /// <summary>
    /// The agent's own account of the work still running behind its turn — the authoritative one, which the
    /// screen's reading of its footer only stands in for. Null work means "nothing is running"; it is still a
    /// report, and it outranks a footer that says otherwise.
    /// </summary>
    /// <param name="work">What still runs, as counted (<see cref="ActivityClassifier.FromReportedTasks"/>).</param>
    /// <param name="tasks">The tasks the report listed, with their ids: what closes the child status records the agent
    /// opened for tasks that have since ended (<see cref="ProgramStatusSet.CloseEndedTasks"/>); null when not known.</param>
    /// <param name="agent">Whose hook reported (<c>claude</c>): whose records those are (<see cref="AgentStatusApps"/>).</param>
    /// <param name="fired">When the hook fired, or null when the sender does not say. A report that fired before the one in
    /// force, or before the agent's session ended, is ignored, as a lifecycle report is (<see cref="ReportLifecycle"/>).</param>
    internal void ReportBackground(ActivityClassifier.BackgroundWork? work,
        IReadOnlyList<ActivityClassifier.ReportedTask>? tasks = null, string? agent = null, DateTime? fired = null)
    {
        var closed = false;
        lock (_activityLock)
        {
            if (fired is { } f && (f < _backgroundFired || f < _sessionEndedAt || f < _turnFloor))
            {
                ServerLog.Log($"activity: {Model.Id} ignored a background report: it fired before the one in force");
                return;
            }
            // It says what runs, not how the turn ended: the account of an earlier Stop spoke for another list.
            _stopAccount = null;
            closed = ApplyBackgroundLocked(work, tasks, agent, fired);
            CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        if (closed) NudgeActivity();
    }

    /// <summary>Puts a background report in force; true when it closed status records. Under <c>_activityLock</c>.</summary>
    private bool ApplyBackgroundLocked(ActivityClassifier.BackgroundWork? work, IReadOnlyList<ActivityClassifier.ReportedTask>? tasks,
        string? agent, DateTime? fired)
    {
        _backgroundFired = fired;
        _reportedBackground = work is { Any: true } ? work : null;
        _hasReportedBackground = true;
        _turnOverSinceReport = false;
        if (tasks is null) return false;
        AnnounceReportedSubagentsLocked(tasks);
        // A subagent the agent lists as ended has ended, though its SubagentStop never arrived.
        foreach (var t in tasks)
            if (t.Id is { Length: > 0 } && ActivityClassifier.IsSubagentTask(t.Type) && ActivityClassifier.IsEndedStatus(t.Status))
                _work.SubagentEnded(t.Id, fired ?? StatusClock.GetUtcNow().UtcDateTime);
        var states = tasks.Select(t => new ProgramStatusSet.ReportedTaskState(t.Id, !ActivityClassifier.IsEndedStatus(t.Status))).ToList();
        _runningTaskIds = states.Where(t => t.Running && t.Id is not null).Select(t => t.Id!).ToHashSet(StringComparer.Ordinal);
        if (AgentStatusApps.For(agent) is not { } apps || !_programStatus.CloseEndedTasks(states, apps)) return false;
        ServerLog.Log($"activity: {Model.Id} closed status records of background tasks that ended ({agent} hook)");
        return true;
    }

    /// <summary>
    /// A SubagentStop's <c>background_tasks</c>: what a subagent saw when it stopped. It is not the agent's account of its
    /// turn — that is the main Stop's (<see cref="ReportBackground"/>) — so it never replaces that account. A subagent's
    /// empty list used to overwrite "2 shells still running" from the Stop before it, and the terminal read as finished
    /// while its shells ran. It may only close the status records of tasks it names as ended, and stop vouching for them.
    /// Work it saw running is news to a Stop that fired before it, or in the same millisecond: that Stop's account no longer says all there is.
    /// </summary>
    internal void ReportSubagentBackground(IReadOnlyList<ActivityClassifier.ReportedTask> tasks, string? agent = null, DateTime? fired = null)
    {
        var closed = false;
        lock (_activityLock)
        {
            if (fired is { } at && !(at <= _subagentSawWorkAt) && tasks.Any(t => !ActivityClassifier.IsEndedStatus(t.Status)))
            {
                _subagentSawWorkAt = at;
                // The Stop's own time, never the lifecycle's: that is the idle reminder's once it has come.
                if (!(at < _backgroundFired)) _stopAccount = null;
            }
            AnnounceReportedSubagentsLocked(tasks);
            var ended = tasks.Where(t => t.Id is not null && ActivityClassifier.IsEndedStatus(t.Status))
                .Select(t => new ProgramStatusSet.ReportedTaskState(t.Id, false)).ToList();
            if (ended.Count == 0) return;
            _runningTaskIds?.ExceptWith(ended.Select(t => t.Id!));
            // An anonymous running task keeps CloseEndedTasks to the records named as ended: it never closes the unlisted.
            ended.Add(new ProgramStatusSet.ReportedTaskState(null, true));
            if (AgentStatusApps.For(agent) is { } apps && _programStatus.CloseEndedTasks(ended, apps))
            {
                closed = true;
                CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
                ServerLog.Log($"activity: {Model.Id} closed status records of background tasks a subagent saw end ({agent} hook)");
            }
        }
        if (closed) NudgeActivity();
    }

    /// <summary>
    /// A subagent the agent's own report lists (its <c>background_tasks</c>, running or ended) is a subagent, whether or not
    /// this daemon saw its SubagentStart: its tool calls are not the terminal's turn. The hook may predate the plugin, or
    /// the SubagentStart a previous daemon heard before a live upgrade. Under <c>_activityLock</c>.
    /// </summary>
    private void AnnounceReportedSubagentsLocked(IReadOnlyList<ActivityClassifier.ReportedTask> tasks)
    {
        foreach (var t in tasks)
            if (t.Id is { Length: > 0 } id && ActivityClassifier.IsSubagentTask(t.Type)) _work.Announce(id);
    }

    // The ids of the tasks the agent's last background report said still run: the records it opened for them are
    // vouched for, and are not aged out (ProgramStatusSet.ExpireStaleWorking).
    private HashSet<string>? _runningTaskIds;

    /// <summary>
    /// The agent's Stop report, when its turn is over and the same Stop said background work still runs; null
    /// otherwise. Under <c>_activityLock</c>.
    /// </summary>
    private LifecycleReport? TurnEndedWithBackgroundLocked() =>
        _lifecycle is { State: ActivityClassifier.Idle, Source: StopHookSource } stop
        && _hasReportedBackground && _reportedBackground is { Any: true }
            ? stop
            : null;

    /// <summary>The lifecycle source of Claude Code's Stop hook (<c>bctl activity hook stop</c>).</summary>
    internal const string StopHookSource = "hook:Stop";

    /// <summary>The lifecycle source of Claude Code's Notification hook (its reminder that it sits idle, among others).</summary>
    internal const string NotificationHookSource = "hook:Notification";

    /// <summary>Applies <see cref="ActivityClassifier.HoldForBackground"/> with this process's report and grace. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict WithBackground(ActivityClassifier.Verdict verdict, DateTime utcNow)
    {
        if (_hasReportedBackground)
        {
            if (!verdict.Busy) _turnOverSinceReport = true;
            else if (_turnOverSinceReport)
            {
                _hasReportedBackground = false;
                _reportedBackground = null;
                _stopAccount = null;
            }
        }
        var held = HeldForBackgroundLocked(verdict, utcNow);
        if (held.InBackground && held.Background is { Any: true } work)
        {
            _heldFor = work;
            _heldAt = utcNow;
        }
        else if (verdict.Busy)
        {
            // The agent woke: the grace was for exactly this, and is spent.
            _heldFor = null;
        }
        return held;
    }

    /// <summary>What <see cref="WithBackground"/> makes of a verdict, changing nothing. Under <c>_activityLock</c>.</summary>
    private ActivityClassifier.Verdict HeldForBackgroundLocked(ActivityClassifier.Verdict verdict, DateTime utcNow)
    {
        var inForce = _hasReportedBackground && !(verdict.Busy && _turnOverSinceReport);
        var reported = inForce ? _reportedBackground ?? new ActivityClassifier.BackgroundWork(0, 0, 0) : null;
        var ending = utcNow - _heldAt < ActivityClassifier.BackgroundEndGrace ? _heldFor : null;
        return ActivityClassifier.HoldForBackground(verdict, reported, ending);
    }

    /// <summary>
    /// The question the daemon itself holds open on the terminal (a surface or notice wait, still unanswered), if any. A wait
    /// whose question has been answered, withdrawn or closed is not here at all (<see cref="SettleUserWait"/>), however long
    /// its long-poll lingers. Under <c>_activityLock</c>.
    /// </summary>
    private (bool Open, string? Evidence) UserWaitLocked(DateTime utcNow)
    {
        if (_userWaits.Count > 0) return (true, _userWaits[^1].Evidence);
        // A wait the donor held open at a live upgrade counts until its question is settled, its caller's
        // long-poll comes back here, or the hold runs out — never longer than a reconnect could take.
        for (var i = _handedWaits.Count - 1; i >= 0; i--)
            if (utcNow < _handedWaits[i].Until) return (true, _handedWaits[i].Wait.Evidence);
        return _userWaitLapsed is { } lapsed && utcNow - lapsed.At < UserWaitGrace ? (true, lapsed.Wait.Evidence) : (false, null);
    }

    /// <summary>
    /// The program's own word: its program-status records (OSC 7501 and the aliases) and an RPC report, the newest statement
    /// winning — the precedence is written once, in <see cref="ProgramStatusActivity"/>. Its verdict, or null with the
    /// agent's lifecycle report when that is newer than any other statement and decides with the screen, or neither: then
    /// the screen decides alone. Under <c>_activityLock</c>.
    /// </summary>
    /// <param name="settle">Drop the statements the program has printed past, as a reading does; false: only leave them out.</param>
    private (ActivityClassifier.Verdict? Verdict, LifecycleReport? Lifecycle, string Source) SpokenLocked(DateTime? last, bool settle = true)
    {
        if (settle && last is { } l0) ExpireLegacyStateLocked(l0);
        var records = _programStatus.Snapshot;
        if (!settle && last is { } l1) records = [.. records.Where(v => !IsPrintedPastLegacyLocked(v.Record, l1))];
        var spoken = ProgramStatusActivity.Decide(records, last, ReportGrace);
        var source = "osc";
        // The agent's turn is over (its Stop hook) and it reported work still running behind it: a `working` its
        // program says over OSC 7501 after that is the background work, not a new turn — Claude Code keeps its own
        // records at working while a subagent runs. A new turn reports itself (UserPromptSubmit, PreToolUse), which
        // replaces the Stop. So the program's word is read as the turn at rest, and the hold below makes it
        // "working · background", which tells the user nothing is being done for them right now.
        // It decides as the Stop itself would (AgentLifecycle's idle), not through the screen: a draft the user has
        // typed and not sent is input, and must not read as a turn starting.
        var turnAtRest = false;
        if (spoken is { Verdict.State: ActivityClassifier.Working } busy && TurnEndedWithBackgroundLocked() is { } stop)
        {
            spoken = (new ActivityClassifier.Verdict(ActivityClassifier.Idle, stop.Evidence, Marked: true,
                Source: stop.Source, ReportedAt: stop.At), busy.At);
            turnAtRest = true;
        }
        if (_reported is { } r)
        {
            if (last is { } l && PrintedPastLocked(r.At, l)) { if (settle) _reported = null; }
            else if (spoken is null || r.At >= spoken.Value.At) { spoken = (new ActivityClassifier.Verdict(r.State, r.Evidence), r.At); source = "report"; turnAtRest = false; }
        }
        if (_lifecycle is { } lc && (spoken is null || lc.At >= spoken.Value.At)) return (null, lc, "");
        if (spoken is not { } said) return (null, null, "");
        // The program's own statement (OSC 7501 and its aliases) is stamped as such: it is the agent saying
        // where it is, not a reading of its screen, so what acts on "at its prompt" may trust it as it trusts
        // a lifecycle hook (ActivityClassifier.IsOwnWord) — agy has no prompt rules and says so this way.
        var own = source == "osc" && !turnAtRest ? said.Verdict with { Source = ActivityClassifier.OwnWordOsc, ReportedAt = said.At } : said.Verdict;
        return (own, null, turnAtRest ? StopHookSource + "+background" : source);
    }

    private (ActivityClassifier.Verdict Verdict, string Source) LifecycleVerdictLocked(LifecycleReport lifecycle,
        ActivityClassifier.Verdict screen, TimeSpan? sinceOutput, DateTime utcNow) =>
        AgentLifecycle.Decide(lifecycle, screen, sinceOutput, InputCount != lifecycle.InputMark, AnswersReadLocked > lifecycle.AnswerMark, utcNow);

    /// <summary>
    /// What this process is doing right now (see <see cref="ActivityClassifier"/>), or null once it
    /// has exited. A pipes process (a /claude chat) has no screen to read and reports unknown: its
    /// own protocol says when it wants input, and the chat surface already shows that.
    /// </summary>
    internal ActivityClassifier.Verdict? CurrentActivity(DateTime utcNow) => CurrentActivity(utcNow, out _);

    /// <param name="changes">How often the state in force has changed, this verdict's included: two readings with the same
    /// count saw the same state with no other between them (<see cref="ActivityWait"/>).</param>
    /// <inheritdoc cref="CurrentActivity(DateTime)"/>
    internal ActivityClassifier.Verdict? CurrentActivity(DateTime utcNow, out ActivityChanges changes)
    {
        // Also when its own word decides below: whether an agent runs in it decides where it is listed (StaysOn).
        if (StartedToStayOn && Model.State != ProcessModelState.Exited) EffectiveProgram(utcNow);
        long reading;
        lock (_activityLock)
        {
            changes = _activityChanges;
            if (Model.State == ProcessModelState.Exited) return null;
            // A read-only terminal whose feeder is done is over in every sense but its screen, which stays
            // for the user to read until they close it: idle, saying why.
            if (Feed is { IsEnded: true }) return FeedOverLocked(out changes);
            _handedWaits.RemoveAll(h => utcNow >= h.Until);
            if (_programStatus.ExpireStaleWorking(utcNow, ProgramStatusSet.StaleWorkingAge, _runningTaskIds))
                ServerLog.Log($"activity: {Model.Id} expired working status records older than {ProgramStatusSet.StaleWorkingAge.TotalHours:0}h");
            if (!_pump.HasScreen || IsService || SpokenLocked(_pump.LastOutputAt).Verdict is not null)
                return DecidedLocked(ActivityClassifier.Verdict.UnknownVerdict, utcNow, out changes);
            reading = ++_screenReadings;
        }

        // Lock order: the pump's lock is held while it feeds the emulator, and the emulator's OSC
        // callback (OnOsc) takes _activityLock. Reading the screen tail UNDER _activityLock here
        // takes the two in the opposite order and deadlocks the reader against the poller, so the
        // tail is read between two short critical sections, never inside one.
        var ticks = _pump.LastOutputAt?.Ticks ?? 0;
        var program = EffectiveProgram(utcNow);
        bool stale;
        long answers;
        lock (_activityLock) (stale, answers) = (ticks != _activityForTicks || program != _activityForProgram, AnswersReadLocked);

        ActivityClassifier.Verdict? computed = null;
        if (stale)
        {
            Interlocked.Increment(ref s_screenReads);
            var (tail, cursorLine) = _pump.TryScreenTailAndCursor(ActivityClassifier.ScreenLinesRead, ActivityClassifier.ScreenCharsRead);
            computed = MatchPrompt(program, tail, cursorLine);
        }

        lock (_activityLock)
        {
            var match = _activityMatch;
            // A reading that began later may have finished first: its match stands, and this older one is dropped.
            if (computed is not null && reading > _activityMatchReading)
            {
                _activityMatch = match = computed;
                _activityForTicks = ticks;
                _activityForProgram = program;
                _activityMatchReading = reading;
                _activityMatchAnswers = answers;
            }
            return DecidedLocked(match, utcNow, out changes);
        }
    }

    // Screen readings begun, and the one whose match is in force with the count of answering keys when it began.
    private long _screenReadings;
    private long _activityMatchReading;
    private long _activityMatchAnswers;
    // When the newest verdict was handed out, by its reader's clock.
    private DateTime _decidedAt = DateTime.MinValue;

    /// <summary>How far a reader's clock may be behind the newest verdict's and still be an older reading, not a clock set back.</summary>
    private static readonly TimeSpan SlowReading = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The verdict of one reading, from what has been said by NOW and the screen as <paramref name="match"/> gives it. Reading a
    /// screen takes time: decided from the statements at its start, a slow reading recorded a state that was already over, and
    /// the next one its end — a turn that never was. Under <c>_activityLock</c>.
    /// </summary>
    private ActivityClassifier.Verdict DecidedLocked(ActivityClassifier.Verdict match, DateTime utcNow, out ActivityChanges changes)
    {
        if (Feed is { IsEnded: true }) return FeedOverLocked(out changes);
        if (utcNow < _decidedAt && _decidedAt - utcNow < SlowReading) utcNow = _decidedAt;
        else _decidedAt = utcNow;
        var last = _pump.LastOutputAt;
        var (verdict, lifecycle, source) = SpokenLocked(last);
        if (verdict is null)
        {
            var sinceOutput = last is null ? (TimeSpan?)null : utcNow - last.Value;
            verdict = match;
            if (_pump.HasScreen && !IsService)
            {
                // The screen's own verdict is what holds a prompt or an idle through its repaints; the
                // background hold goes on top, so an idle footer's ticking timers do not unsettle it.
                verdict = _lastClassified = ActivityClassifier.Decide(match, sinceOutput, _lastClassified);
                source = "screen";
            }
            if (lifecycle is not null) (verdict, source) = LifecycleVerdictLocked(lifecycle, verdict, sinceOutput, utcNow);
            else if (!_pump.HasScreen) return HandedLocked(OverUserWaitLocked(verdict, utcNow), out changes);
        }
        verdict = OverUserWaitLocked(WithBackground(verdict, utcNow), utcNow);
        LogTransitionLocked(verdict, source);
        var before = _asks;
        verdict = HandedLocked(verdict, out changes);
        CardOverLocked(utcNow, before);
        return verdict;
    }

    /// <summary>The feeder said it is done: a statement, though it is recorded by whoever looks first.</summary>
    private ActivityClassifier.Verdict FeedOverLocked(out ActivityChanges changes) =>
        HandedLocked(new ActivityClassifier.Verdict(ActivityClassifier.Idle, FeedEndedEvidence), out changes, stated: true);

    /// <summary>
    /// A question the daemon itself holds open is laid over the rest of the verdict, last (<see cref="ActivityClassifier.OverUserWait"/>):
    /// needs-input, with any background work the agent has running named beside it. Under <c>_activityLock</c>.
    /// </summary>
    private ActivityClassifier.Verdict OverUserWaitLocked(ActivityClassifier.Verdict verdict, DateTime utcNow) =>
        UserWaitLocked(utcNow) is { Open: true } wait ? ActivityClassifier.OverUserWait(verdict, wait.Evidence) : verdict;
}
