using System.Text;
using BeagleTerm.Sessions;

namespace BeagleTerm.SessionServer;

/// <summary>What the program says about itself: OSC signals, status records, notifications, title, progress and badges.</summary>
internal sealed partial class ManagedProcess
{
    // ── What the program says about itself, in-band (see OscSignals) ───────────────────────

    internal const int MaxPendingNotifications = 8;
    private readonly Queue<(string Title, string Body)> _notifications = new();
    private string? _status;
    private string? _title;
    private (string State, int? Percent)? _progress;
    private readonly Osc99Assembler _osc99 = new();
    private readonly UserVarMap _userVars = new();
    private System.Collections.Immutable.ImmutableList<ProcessBadge> _badges = System.Collections.Immutable.ImmutableList<ProcessBadge>.Empty;

    /// <summary>Test seam: feeds one OSC payload as the screen would.</summary>
    internal void OnOscForTest(string payload) => OnOsc(payload);

    /// <summary>
    /// Called from the screen feed, under the output lock: parse, record, return. Notifications queue
    /// (bounded; the oldest is dropped) for the publisher to deliver once, so a program that prints a
    /// thousand of them costs a queue of eight, never a thousand toasts and never a stalled read loop.
    /// A kitty notification sent in pieces is joined first (<see cref="Osc99Assembler"/>), and user
    /// variables are kept in a bounded map (<see cref="UserVarMap"/>) that rides the activity push.
    /// </summary>
    private void OnOsc(string payload)
    {
        if (OscSignals.ParseTitle(payload) is { } title)
        {
            lock (_activityLock) _title = title.Length == 0 ? null : title;
            return;
        }
        if (OscSignals.Parse(payload) is not { } signal) return;
        var (statusChanged, asks) = (false, false);
        lock (_activityLock)
        {
            switch (signal)
            {
                case OscSignals.Notify n:
                    (statusChanged, asks) = NotifiedLocked(n);
                    break;
                case OscSignals.NotifyPart part:
                    if (_osc99.Feed(part, DateTime.UtcNow) is { } joined) (statusChanged, asks) = NotifiedLocked(joined);
                    break;
                case OscSignals.UserVar v:
                    _userVars.Apply(v);
                    break;
                case OscSignals.CwdReport cwd:
                    // Read on the next activity push (ProcessRpcHandler.CurrentCwdOf), never resolved here: this runs
                    // under the output lock, and checking the path touches the disk.
                    // A shell's own report of a new directory is a visit for the smart cd (behind this lock: queued).
                    var moved = _reportedCwd?.Path != cwd.Path;
                    if (moved && (cwd.Host is not { Length: > 0 } reportHost || ProcessCwd.IsThisHost(reportHost)))
                        SmartCd.SmartCdEngine.Current?.NoteVisit(cwd.Path);
                    _reportedCwd = cwd;
                    _reportedCwdSeq++;
                    _reportedCwdAt = DateTime.UtcNow;
                    if (moved) FolderChanged?.Invoke();
                    break;
                case OscSignals.Progress p:
                    _progress = p.State == "clear" ? null : (p.State, p.Percent);
                    statusChanged = _programStatus.ApplyAlias(ProgramStatusActivity.FromConEmuProgress(p.State, p.Percent),
                        ProgramStatusProtocol.SourceOsc94, StatusClock.GetUtcNow().UtcDateTime, carriesProgress: true);
                    break;
                case OscSignals.State s:
                    // An alias of OSC 7501 (see ProgramStatusSet): the same records, the same precedence.
                    statusChanged = _programStatus.ApplyAlias(ProgramStatusActivity.FromBeagleState(s.Value, s.Evidence),
                        ProgramStatusProtocol.SourceBeagleState, StatusClock.GetUtcNow().UtcDateTime, carriesProgress: false);
                    // BeagleState is what the documented agent hooks print (Claude's, Codex's notify, Gemini's): a
                    // lifecycle statement, held until the next one rather than until the program next prints.
                    if (AgentLifecycle.StateOf(s.Value) is { } lifecycleState)
                    {
                        asks = lifecycleState == ActivityClassifier.NeedsInput && (_lastAsk is not null || CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime));
                        ReportLifecycleLocked(lifecycleState, "hook:beagle-state", s.Evidence, DateTime.UtcNow);
                        statusChanged = true;
                    }
                    break;
                case OscSignals.Status st:
                    _status = st.Text.Length == 0 ? null : st.Text;
                    statusChanged = _programStatus.ApplyStatusAlias(st.Text, StatusClock.GetUtcNow().UtcDateTime);
                    break;
                case OscSignals.ProgramStatus { Parsed: ProgramStatusProtocol.Query }:
                    _askedForStatus = true;
                    ReplyToStatusQuery();
                    return;
                case OscSignals.ProgramStatus { Parsed: ProgramStatusProtocol.Report report }:
                    // In doubt it is another one: what was printed between the two is not known here.
                    asks = report.State == ProgramStatusProtocol.Blocked
                        && (_programStatus.Snapshot.Any(known => known.Record.State == ProgramStatusProtocol.Blocked)
                            || CardAsksLocked(StatusClock.GetUtcNow().UtcDateTime));
                    var saidAt = StatusClock.GetUtcNow().UtcDateTime;
                    // A clear leaves no record to ask.
                    var had = AppOf(_promptHold.All.Record ?? report.Id);
                    statusChanged = _programStatus.Apply(report, saidAt);
                    var app = report.State == ProgramStatusProtocol.Clear ? had : AppOf(report.Id) ?? report.App;
                    _promptHold.Reported(report, app, saidAt);
                    // A record with another app is a program's that the agent ran.
                    if (AgentStatusApps.IsWordOf(DetectedAgent, app)) AgentSpokeLocked();
                    if (report.State is ProgramStatusProtocol.Working or ProgramStatusProtocol.Done && AgentStatusApps.IsAgents(app)) _agentWorked = true;
                    // An agent without hooks says only by this that a turn began.
                    if (_lifecycle is null && report.State == ProgramStatusProtocol.Working && AgentStatusApps.IsAgents(app)) _promptHold.Prompted(saidAt);
                    break;
                case OscSignals.PromptStart:
                    statusChanged = _programStatus.DropTransient();
                    _promptHold.Gone();
                    Volatile.Write(ref _promptMark, Draft.LineSeq);
                    break;
            }
            if (statusChanged) CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime, asks: asks);
            if (signal is OscSignals.State) RememberAskLocked(asks);
        }
        // A changed record is pushed on an early tick (bounded by ActivityPublisher.MinNudgeSpacing, which is
        // also what rate-limits anything a record causes outside the terminal).
        if (statusChanged) NudgeActivity();
    }

    // The agent in this terminal has said what it is doing (OSC 7501, a hook, an RPC report), so its notifications and its
    // bell say nothing more about that. Of this run of the agent: the next one may be another agent. Under _activityLock.
    private bool _agentSpoke;
    // When anything was last written to the program. Under _activityLock.
    private DateTime? _inputAt;

    /// <summary>The agent reported its state itself, which outranks what was read from its notification or bell. Under _activityLock.</summary>
    private void AgentSpokeLocked()
    {
        _agentSpoke = true;
        _programStatus.ClearNotification();
    }

    private (bool Changed, bool Asks) NotifiedLocked(OscSignals.Notify n)
    {
        EnqueueNotificationLocked(n);
        return NeedsYouLocked(ProgramStatusProtocol.SourceNotification, n, StatusClock.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// A notification or bell of an agent that does not report its state: it needs the user (<see cref="ProgramStatusSet.ApplyNotification"/>).
    /// Any other program's is only a notification. Under _activityLock.
    /// </summary>
    private (bool Changed, bool Asks) NeedsYouLocked(string source, OscSignals.Notify said, DateTime now)
    {
        if (_agentSpoke || IsReadOnly || IsService || DetectedAgent is not { } agent) return (false, false);
        var asks = _programStatus.Snapshot.Any(known => known.Record.State == ProgramStatusProtocol.Blocked) || CardAsksLocked(now);
        return (_programStatus.ApplyNotification(source, agent, said.Title, said.Body, now), asks);
    }

    /// <summary>The program rang the bell. Right after input it is the answer to a key that does nothing there, and asks nothing.</summary>
    private void OnBell()
    {
        lock (_activityLock)
        {
            var now = StatusClock.GetUtcNow().UtcDateTime;
            if (_inputAt is { } typed && now - typed <= ReportGrace) return;
            var (changed, asks) = NeedsYouLocked(ProgramStatusProtocol.SourceBell, new OscSignals.Notify("", ""), now);
            if (!changed) return;
            CountStatementLocked(now, asks: asks);
        }
        NudgeActivity();
    }

    // ── Program status (OSC 7501, ProgramStatus.cs) ──────────────────────────────────────

    private readonly ProgramStatusSet _programStatus = new();

    /// <summary>Feature-detection replies in flight at once; a program asking faster than they drain is not answered more.</summary>
    internal const int MaxPendingStatusReplies = 4;
    private int _pendingStatusReplies;

    /// <summary>
    /// <c>OSC 7501 ; ? ST</c>: writes <see cref="ProgramStatusProtocol.QueryReply"/> to the program's input. Off the
    /// read loop (this runs under the output lock, and a program not reading its stdin must never stall it), under
    /// the input write lock so it cannot land inside a user's keystrokes, and bounded.
    /// </summary>
    private void ReplyToStatusQuery()
    {
        if (IsReadOnly || Model.State == ProcessModelState.Exited) return;
        if (Interlocked.Increment(ref _pendingStatusReplies) > MaxPendingStatusReplies)
        {
            Interlocked.Decrement(ref _pendingStatusReplies);
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                var bytes = Encoding.ASCII.GetBytes(ProgramStatusProtocol.QueryReply);
                lock (_inputWriteLock) WriteLocked(bytes, typist: null);
            }
            catch (Exception ex) { ServerLog.Log($"Process {Model.Id} program-status reply failed: {ex.GetType().Name}"); }
            finally { Interlocked.Decrement(ref _pendingStatusReplies); }
        });
    }

    /// <summary>RIS: every record goes (DECSTR and a screen switch never reach here).</summary>
    private void OnFullReset()
    {
        bool changed;
        lock (_activityLock)
        {
            changed = _programStatus.Reset();
            if (changed) CountStatementLocked(StatusClock.GetUtcNow().UtcDateTime);
        }
        if (changed) NudgeActivity();
    }

    /// <summary>A record that ends when answered also ends when the program prints after it (<see cref="ProgramStatusProtocol.EndsWhenAnswered"/>). Under _activityLock.</summary>
    private void ExpireLegacyStateLocked(DateTime lastOutputAt) =>
        _programStatus.RemoveWhere(r => IsPrintedPastLegacyLocked(r, lastOutputAt));

    private bool IsPrintedPastLegacyLocked(ProgramStatusRecord r, DateTime lastOutputAt) =>
        ProgramStatusProtocol.EndsWhenAnswered(r.Source) && PrintedPastLocked(r.UpdatedAt, lastOutputAt);

    /// <summary>The program's status records, root first, with inherited apps; empty when none.</summary>
    internal IReadOnlyList<ProgramStatusView> ProgramStatus
    {
        get { lock (_activityLock) return _programStatus.Snapshot; }
    }

    private void NudgeActivity()
    {
        try { ActivityNudge?.Invoke(); }
        catch (Exception ex) { ServerLog.Log($"Process {Model.Id} activity nudge failed: {ex.GetType().Name}"); }
    }

    private void EnqueueNotificationLocked(OscSignals.Notify n)
    {
        if (_notifications.Count >= MaxPendingNotifications) _notifications.Dequeue();
        _notifications.Enqueue((n.Title, n.Body));
    }

    /// <summary>Records a notification raised over RPC (the same queue the OSC path feeds).</summary>
    internal void Notify(string title, string body)
    {
        lock (_activityLock)
            EnqueueNotificationLocked(new OscSignals.Notify(
                OscSignals.Clean(title, OscSignals.MaxTitleChars), OscSignals.Clean(body, OscSignals.MaxTextChars)));
    }

    /// <summary>Sets the status line and progress over RPC. A null <paramref name="status"/> leaves it; empty clears.</summary>
    internal void SetSurface(string? status, string? progressState, int? percent)
    {
        lock (_activityLock)
        {
            if (status is not null) _status = status.Length == 0 ? null : OscSignals.Clean(status, OscSignals.MaxTextChars);
            if (progressState is not null)
                _progress = progressState == "clear" ? null : (progressState, percent is { } p ? Math.Clamp(p, 0, 100) : null);
        }
    }

    /// <param name="Title">
    /// The window title the program set (OSC 0/2), activity glyph removed — Claude Code titles its
    /// terminal with what the session is about. Null when it set none.
    /// </param>
    /// <param name="UserVars">
    /// The user variables the program set (OSC 1337 SetUserVar), bounded and sanitized; null when none.
    /// An immutable snapshot replaced only on change, so two surfaces of an unchanged map are equal.
    /// </param>
    /// <param name="Badges">
    /// The status badges the program set over RPC (<see cref="ProcessBadges"/>); null when none. An
    /// immutable list replaced only on change, so two surfaces of unchanged badges are equal.
    /// </param>
    /// <param name="ProgramStatus">
    /// The program's status records (OSC 7501 and its aliases, <see cref="ProgramStatusSet"/>); null when none.
    /// Immutable and replaced only on change, so two surfaces of unchanged records are equal.
    /// </param>
    /// <param name="Inferred">A model's guess from the screen (<see cref="StateSummary.ScreenStateSummarizer"/>), only while
    /// nothing the program said is newer: its own word always wins.</param>
    internal sealed record Surface(string? Status, string? ProgressState, int? Progress, string? Title = null,
        IReadOnlyDictionary<string, string>? UserVars = null, IReadOnlyList<ProcessBadge>? Badges = null,
        IReadOnlyList<ProgramStatusView>? ProgramStatus = null, StateSummary.InferredStatus? Inferred = null);

    /// <summary>The program's own status line, progress, title, user variables and badges, as last stated.</summary>
    internal Surface CurrentSurface()
    {
        lock (_activityLock)
            return new Surface(_status, _progress?.State, _progress?.Percent, _title, _userVars.Snapshot,
                _badges.IsEmpty ? null : _badges, _programStatus.Count == 0 ? null : _programStatus.Snapshot,
                CurrentInferredLocked());
    }

    // The summarizer's last guess (StateSummary), and AnswersRead before its screen was read. Kept until replaced; shown
    // only while it is the newest word.
    private (StateSummary.InferredStatus Guess, long Answers)? _inferred;

    /// <summary>
    /// When the program last said what it is doing — its newest program-status record, RPC report or lifecycle hook —
    /// or null when it never has. What the summarizer measures "missing or stale" by, and what hides a guess.
    /// </summary>
    internal DateTime? OwnWordAt
    {
        get { lock (_activityLock) return OwnWordAtLocked(); }
    }

    private DateTime? OwnWordAtLocked()
    {
        DateTime? at = null;
        static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
        foreach (var v in _programStatus.Snapshot) at = Max(at, v.Record.UpdatedAt);
        at = Max(at, _reported?.At);
        at = Max(at, _lifecycle?.At);
        return at;
    }

    /// <summary>
    /// The guess, while nothing the program said is newer than the screen it was made from. A guessed question also ends
    /// with a key that can answer it, whether that came before the model's answer or after.
    /// </summary>
    private StateSummary.InferredStatus? CurrentInferredLocked() =>
        IsService || _inferred is not var (guess, answers) || OwnWordAtLocked() is { } said && guess.At <= said
            || guess.State == StateSummary.InferredStatus.NeedsInput && AnswersReadLocked > answers ? null : guess;

    /// <summary>
    /// The program that spoke has ended and another copy of it runs in this terminal (tman starts a service again): nothing said
    /// up to then holds.
    /// </summary>
    internal void ForgetSaidUntil(DateTime until)
    {
        lock (_activityLock)
        {
            var changed = _programStatus.RemoveWhere(r => r.UpdatedAt <= until);
            if (_reported is { } said && said.At <= until) (_reported, changed) = (null, true);
            if (_lifecycle is { } report && report.At <= until) (_lifecycle, changed) = (null, true);
            if (!changed) return;
        }
        NudgeActivity();
    }

    /// <summary>Takes a guess for this terminal. False (and nothing kept) once it has exited.</summary>
    /// <param name="guess">What the model made of the screen.</param>
    /// <param name="answers"><see cref="AnswersRead"/> as it was before that screen was read.</param>
    internal bool SetInferredStatus(StateSummary.InferredStatus guess, long answers)
    {
        if (Model.State == ProcessModelState.Exited) return false;
        lock (_activityLock) _inferred = (guess, answers);
        NudgeActivity();
        return true;
    }

    /// <summary>Whether this terminal has a screen the summarizer can read (a PTY; not a pipe, not a read-only feed).</summary>
    internal bool HasScreenForSummary => _pump.HasScreen && !IsReadOnly;

    /// <summary>The visible screen's last <paramref name="lines"/> rows as text, or null; unredacted — the caller redacts.</summary>
    internal string? ScreenTextForSummary(int lines) =>
        _pump.HasScreen ? _pump.TryScreenTailAndCursor(lines, StateSummary.ScreenRedactor.MaxChars * 2).Tail : null;

    /// <summary>The same with each line whole that the terminal wrapped, so that a secret in it can be told; unredacted too.</summary>
    internal string? ScreenLinesUnwrapped(int lines) => _pump.TryScreenTail(lines, StateSummary.ScreenRedactor.MaxChars * 2, joinWrapped: true);

    /// <summary>The status badges the program set, in order; empty when none.</summary>
    internal IReadOnlyList<ProcessBadge> Badges
    {
        get { lock (_activityLock) return _badges; }
    }

    /// <summary>
    /// Applies a badge change (<see cref="ProcessBadges.Apply"/>) under the activity lock: all of it, or —
    /// when it would exceed the bound — none of it and the reason. The caller has proved the request is
    /// this process's own.
    /// </summary>
    internal string? ApplyBadges(ProcessBadges.Change change)
    {
        lock (_activityLock)
        {
            var (next, error) = ProcessBadges.Apply(_badges, change);
            if (error is null) _badges = next;
            return error;
        }
    }

    /// <summary>The badge the user may press under <paramref name="key"/>, or null.</summary>
    internal ProcessBadge? BadgeOf(string key)
    {
        lock (_activityLock) return _badges.Find(b => b.Key == key);
    }

    /// <summary>The user variables the program set; null when none. See <see cref="UserVarMap"/>.</summary>
    internal IReadOnlyDictionary<string, string>? UserVars()
    {
        lock (_activityLock) return _userVars.Snapshot;
    }

    /// <summary>How many notifications are waiting to be taken (tests).</summary>
    internal int PendingNotificationCount { get { lock (_activityLock) return _notifications.Count; } }

    /// <summary>Notifications raised since the last call, oldest first. Each is returned exactly once.</summary>
    internal IReadOnlyList<(string Title, string Body)> TakeNotifications()
    {
        lock (_activityLock)
        {
            if (_notifications.Count == 0) return [];
            var list = _notifications.ToArray();
            _notifications.Clear();
            return list;
        }
    }
}
