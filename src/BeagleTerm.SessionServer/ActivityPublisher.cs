using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Tells a process's owner when its activity (see <see cref="ActivityClassifier"/>) changes, as a
/// <c>process.activity</c> notification — the push half of what <c>process.list</c> reports on pull.
///
/// <para>
/// The classifier is clock-dependent (a prompt only counts after the output has been quiet), so
/// nothing happens at the moment the state changes; a poll is the honest mechanism. It is bounded
/// by the classifier's own cache: a pane whose output has not changed since the last tick costs a
/// timestamp comparison, not a screen read, and nothing is sent unless the verdict moved. The
/// first verdict of a process is reported only if it is not <c>unknown</c>, so a plain shell
/// produces no traffic at all.
/// </para>
///
/// <para>
/// The one change that cannot wait for the poll is a prompt being answered: the answer's output
/// reaches the page at once, and a lit "needs input" that outlives it by up to a second is long
/// enough for the GUI to relight a desktop the user just left — a flash, a chime and a taskbar
/// flash for a question already answered. So a process that was last classified as waiting on the
/// user <see cref="Nudge"/>s the publisher on its next output, and a tick runs within
/// <see cref="NudgeDelay"/> instead of at the next second.
/// </para>
/// </summary>
internal sealed class ActivityPublisher : IDisposable
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    /// <summary>How soon after a nudge the early tick runs: long enough to take a burst as one tick.</summary>
    internal static readonly TimeSpan NudgeDelay = TimeSpan.FromMilliseconds(30);
    /// <summary>
    /// The closest an early tick may follow the previous one. A prompt that repaints in place (a
    /// spinner beside a question) re-arms its nudge on every tick that still finds it waiting; this
    /// bounds that to a few ticks a second rather than one per frame.
    /// </summary>
    internal static readonly TimeSpan MinNudgeSpacing = TimeSpan.FromMilliseconds(100);

    private readonly ProcessRpcHandler _processes;
    private readonly TimeSpan _interval;
    private int _nudgePending;
    private long _lastPollStartedMs = long.MinValue / 2;
    // processId -> the state last sent and to whom (or last seen, for a first-time unknown). Per owner:
    // a GUI that reconnects is a new owner and has heard nothing, so it is told the current state
    // again — a prompt that went unanswered while the GUI was closed must still be there on reopen.
    private static readonly ManagedProcess.Surface EmptySurface = new(null, null, null);
    private readonly Dictionary<string, (string State, string? Owner, ManagedProcess.Surface Surface, ActivityClassifier.BackgroundWork? Background, TurnOutcome? Outcome)> _sent = new();

    /// <summary>
    /// A turn shorter than this is not news. The classifier reports working on ANY output, including the echo of
    /// the user's own typing; a few seconds of that ending is not "it finished".
    /// </summary>
    internal static readonly TimeSpan MinTurn = TimeSpan.FromSeconds(5);

    /// <summary>
    /// An agent's turn that ended and has not been read: the Inbox's "To review" row. Kept here, not in the page,
    /// because the page is the part that goes away — a window closed, reloaded or replaced by an update came back
    /// to an empty Inbox while the agents it was waiting on had finished. A reconnecting owner hears it with the
    /// rest of the replayed activity; it goes when the user reads it (<see cref="Settle"/>), or when the process
    /// starts another turn, asks a question, or is gone.
    /// </summary>
    internal sealed record TurnOutcome(DateTime At, string? Said);

    private sealed class Turn
    {
        public DateTime? WorkingSince;
        public TurnOutcome? Outcome;
    }

    /// <summary>The daemon's event bus, once wired; null emits nothing.</summary>
    internal Events.EventBus? Bus { get; set; }

    // processId -> (state, outcome) last EMITTED as an event. Independent of owners: an event is about the
    // process, and is raised once per change whether or not any window is attached.
    private readonly Dictionary<string, (string State, TurnOutcome? Outcome)> _emitted = new();

    private readonly object _turnsLock = new();
    private readonly Dictionary<string, Turn> _turns = new();
    private Timer? _timer;
    private int _polling;

    /// <param name="pollInterval">Test seam: the regular tick (default <see cref="PollInterval"/>).</param>
    public ActivityPublisher(ProcessRpcHandler processes, TimeSpan? pollInterval = null)
    {
        _processes = processes;
        _interval = pollInterval ?? PollInterval;
        processes.ActivityNudge = Nudge;
        processes.SettleOutcome = Settle;
    }

    /// <summary>The user read this process's ended turn. False when it had none to settle.</summary>
    internal bool Settle(string processId)
    {
        lock (_turnsLock)
        {
            if (!_turns.TryGetValue(processId, out var turn) || turn.Outcome is null) return false;
            turn.Outcome = null;
        }
        Nudge();
        return true;
    }

    /// <summary>Follows one verdict through the turn it belongs to; the process's unread outcome after it.</summary>
    internal TurnOutcome? TrackTurn(string processId, ActivityClassifier.Verdict verdict, DateTime now)
    {
        lock (_turnsLock)
        {
            if (!_turns.TryGetValue(processId, out var turn)) _turns[processId] = turn = new Turn();
            switch (verdict.State)
            {
                case ActivityClassifier.Working:
                    // A new turn supersedes the outcome of the last one.
                    turn.Outcome = null;
                    turn.WorkingSince ??= now;
                    break;
                case ActivityClassifier.NeedsInput:
                    // So does a question it is blocked on: that is the row now, and it is not "finished".
                    turn.Outcome = null;
                    turn.WorkingSince = null;
                    break;
                case ActivityClassifier.Idle:
                    if (turn.WorkingSince is { } began && now - began >= MinTurn)
                    {
                        var said = verdict.Evidence?.Trim();
                        turn.Outcome = new TurnOutcome(now, string.IsNullOrEmpty(said) ? null : said);
                    }
                    turn.WorkingSince = null;
                    break;
            }
            return turn.Outcome;
        }
    }

    public void Start() => _timer ??= new Timer(_ => Poll(DateTime.UtcNow), null, _interval, _interval);

    /// <summary>
    /// Asks for a tick soon (see the class remarks). Called from a process's read loop, so it costs a
    /// flag exchange: a nudge already pending absorbs the rest of the burst, and rescheduling only
    /// once is also what keeps a stream of output from pushing the tick out forever.
    /// </summary>
    internal void Nudge()
    {
        if (Interlocked.Exchange(ref _nudgePending, 1) == 1) return;
        var sinceLast = Environment.TickCount64 - Volatile.Read(ref _lastPollStartedMs);
        var dueMs = Math.Max(NudgeDelay.TotalMilliseconds, MinNudgeSpacing.TotalMilliseconds - sinceLast);
        Reschedule(TimeSpan.FromMilliseconds(dueMs));
    }

    private void Reschedule(TimeSpan due)
    {
        try { _timer?.Change(due, _interval); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>One tick. Public to tests so they control the clock instead of waiting on a timer.</summary>
    internal void Poll(DateTime now)
    {
        // A slow tick must not stack a second one on top of it. A nudged tick that lands on a running
        // one may come after the output it was for, so it is tried again rather than dropped.
        if (Interlocked.Exchange(ref _polling, 1) == 1)
        {
            if (Volatile.Read(ref _nudgePending) == 1) Reschedule(NudgeDelay);
            return;
        }
        Volatile.Write(ref _nudgePending, 0);
        Volatile.Write(ref _lastPollStartedMs, Environment.TickCount64);
        try
        {
            var seen = new HashSet<string>();
            foreach (var process in _processes.LiveProcesses())
            {
                var id = process.Model.Id;
                seen.Add(id);
                // A stop that no key started (SIGTSTP from `kill`, a program suspending itself) is found
                // here; a change publishes from RefreshSuspended, an unchanged one re-checks the owner.
                if (process.UnderJobParent && !process.RefreshSuspended()) _processes.PublishSuspension(process);
                _processes.TryGetOwnerClient(id, out var owner);
                var ownerId = owner?.Id;

                // A notification is news once: taken (and so forgotten) even when nobody is attached,
                // because replaying a stale "build finished" to a GUI that reconnects an hour later is noise.
                // Before the verdict: a process that exited since the listing has no verdict, and
                // skipping it here dropped the notification it raised on its way out.
                var notes = ProcessRpcHandler.DeliverNotifications(process, owner);
                if (Bus is { } bus)
                    foreach (var (title, body) in notes)
                        bus.Emit(Events.EventTypes.ProcessNotify, _processes.EventSubjectOf(process),
                            new { title = Events.EventTypes.Bound(title, 256), body = Events.EventTypes.Bound(body) });

                if (process.CurrentActivity(now) is not { } verdict) continue;

                var surface = process.CurrentSurface();
                var outcome = TrackTurn(id, verdict, now);
                EmitChanges(process, verdict, outcome);
                var had = _sent.TryGetValue(id, out var previous);
                if (had ? previous.State == verdict.State && previous.Owner == ownerId && previous.Surface == surface
                          && previous.Background == verdict.Background && previous.Outcome == outcome
                        : verdict.State == ActivityClassifier.Unknown && surface == EmptySurface) continue;
                _sent[id] = (verdict.State, ownerId, surface, verdict.Background, outcome);
                if (owner is null) continue;
                var notification = JsonRpcProtocol.SerializeNotification("process.activity", new
                {
                    processId = id,
                    sessionManagerId = process.Model.SessionManagerId,
                    state = verdict.State,
                    evidence = verdict.Evidence,
                    lastOutputAt = process.LastOutputAt,
                    status = surface.Status,
                    progress = surface.Progress,
                    progressState = surface.ProgressState,
                    title = surface.Title,
                    // OSC 1337 SetUserVar, kept by the daemon (UserVarMap): display-only text.
                    userVars = surface.UserVars,
                    background = BackgroundPayload(verdict.Background),
                    outcome = outcome is null ? null : new
                    {
                        at = new DateTimeOffset(DateTime.SpecifyKind(outcome.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                        said = outcome.Said,
                    },
                });
                _ = owner.WriteLineAsync(notification, CancellationToken.None);
            }

            // A process that is gone must not keep an entry for the daemon's lifetime.
            foreach (var id in _sent.Keys.Where(k => !seen.Contains(k)).ToList()) _sent.Remove(id);
            foreach (var id in _emitted.Keys.Where(k => !seen.Contains(k)).ToList()) _emitted.Remove(id);
            lock (_turnsLock)
            {
                foreach (var id in _turns.Keys.Where(k => !seen.Contains(k)).ToList()) _turns.Remove(id);
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Activity poll failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }
    }

    /// <summary>
    /// <c>process.state</c> on every change of verdict, and <c>process.turnEnded</c> when a turn's outcome
    /// appears. A process's first verdict is news only if it is not <c>unknown</c>, as for the push: a plain
    /// shell raises nothing.
    /// </summary>
    private void EmitChanges(ManagedProcess process, ActivityClassifier.Verdict verdict, TurnOutcome? outcome)
    {
        if (Bus is not { } bus) return;
        var id = process.Model.Id;
        var had = _emitted.TryGetValue(id, out var last);
        if (!had && verdict.State == ActivityClassifier.Unknown && outcome is null) return;
        _emitted[id] = (verdict.State, outcome);
        if (!had || last.State != verdict.State)
            bus.Emit(Events.EventTypes.ProcessState, _processes.EventSubjectOf(process), new
            {
                from = had ? last.State : null,
                to = verdict.State,
                evidence = Events.EventTypes.Bound(verdict.Evidence),
            });
        if (outcome is not null && (!had || last.Outcome != outcome))
            bus.Emit(Events.EventTypes.ProcessTurnEnded, _processes.EventSubjectOf(process),
                new { said = Events.EventTypes.Bound(outcome.Said) });
    }

    /// <summary>What the agent still has running behind its turn, on the wire; null when nothing.</summary>
    internal static object? BackgroundPayload(ActivityClassifier.BackgroundWork? work) =>
        work is { Any: true } w
            ? new
            {
                agents = w.Agents, shells = w.Shells, monitors = w.Monitors,
                subagents = w.Subagents.Select(a => new { kind = a.Kind, doing = a.Doing, waitingOn = a.WaitingOn }).ToArray(),
            }
            : null;

    public void Dispose() { _timer?.Dispose(); _timer = null; }
}
