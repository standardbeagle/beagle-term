using BeagleTerm.Core.Utilities;
using System.Diagnostics;

namespace BeagleTerm.Agents;

/// <summary>The outcomes a turn can end with. Strings, because they go on the wire as they are.</summary>
public static class AgentTurnOutcomes
{
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Exited = "exited";
}

/// <summary>
/// The outcome of ONE named turn. <see cref="Outcome"/> is null when the agent's ending said
/// neither success nor failure in a way the daemon recognises (a /claude result line without the
/// fields it reads).
/// </summary>
public sealed record AgentTurnLastOutcome(long Ordinal, string? Outcome, bool Uncertain);

/// <summary>
/// What the daemon knows about an agent's turns at one <see cref="StateVersion"/>. Immutable, so a
/// snapshot captured under the state lock can be handed to any thread.
/// </summary>
public sealed record AgentTurnSnapshot(
    long StateVersion,
    long TurnOrdinal,
    long CompletedOrdinal,
    bool Uncertain,
    bool ErrorReported,
    AgentTurnLastOutcome? LastOutcome)
{
    public static readonly AgentTurnSnapshot Initial = new(0, 0, 0, false, false, null);

    /// <summary>A turn is open: one was begun and has not ended.</summary>
    public bool Running => TurnOrdinal > CompletedOrdinal;

    /// <summary>
    /// The wire shape, spelled explicitly so it is the same whichever serializer carries it
    /// (the daemon's camelCasing one and the GUI's both). <c>lastOutcome</c> is absent until a
    /// turn has ended; inside it <c>outcome</c> is absent when unknown and <c>uncertain</c> only
    /// appears when true.
    /// </summary>
    public Dictionary<string, object?> ToWire()
    {
        var wire = new Dictionary<string, object?>
        {
            ["stateVersion"] = StateVersion,
            ["turnOrdinal"] = TurnOrdinal,
            ["completedOrdinal"] = CompletedOrdinal,
            ["uncertain"] = Uncertain,
            ["errorReported"] = ErrorReported,
        };
        if (LastOutcome is { } last)
        {
            var outcome = new Dictionary<string, object?> { ["ordinal"] = last.Ordinal };
            if (last.Outcome is not null) outcome["outcome"] = last.Outcome;
            if (last.Uncertain) outcome["uncertain"] = true;
            wire["lastOutcome"] = outcome;
        }
        return wire;
    }

    /// <summary>The wire shape with extra fields beside the state (an id, a kind, an output sequence).</summary>
    public Dictionary<string, object?> ToWire(params (string Name, object? Value)[] extra)
    {
        var wire = ToWire();
        foreach (var (name, value) in extra) wire[name] = value;
        return wire;
    }
}

/// <summary>
/// An <see cref="AgentTurnState"/> as a live upgrade carries it to the next daemon: the snapshot fields and the
/// /claude bookkeeping a snapshot leaves out.
/// </summary>
public sealed record AgentTurnHandover(
    long StateVersion,
    long TurnOrdinal,
    long CompletedOrdinal,
    bool Uncertain,
    bool ErrorReported,
    AgentTurnLastOutcome? LastOutcome,
    bool StartPending,
    string? EarlyResultOutcome,
    long? EarlyResultSeq,
    int QueuedStart,
    bool Latched,
    bool Exited);

/// <summary>What one queued notification announces: a turn <c>began</c>, or an <c>ended</c>-kind change.</summary>
public static class AgentTurnKinds
{
    public const string Began = "began";
    public const string Ended = "ended";
}

/// <summary>
/// One queued notification: the kind, the state it reports, and for a /claude ending the ring
/// sequence of the chunk that held the result line's newline.
/// </summary>
public sealed record AgentTurnAnnouncement(string Kind, AgentTurnSnapshot State, long? OutputSeq = null);

/// <summary>
/// The daemon's count of an agent's turns (B11): how many began, how many ended, and how the last
/// one ended. One instance per agent session or /claude process, in memory beside it.
///
/// <para>
/// <b>The lock guards fields and nothing else. No I/O happens under it, ever.</b> A change and the
/// QUEUING of the notification that reports it happen in one hold, so one agent's notifications
/// leave in <see cref="AgentTurnSnapshot.StateVersion"/> order; the notification itself is
/// delivered after the lock is released, by a single drainer (whichever thread released the lock
/// and found the queue unclaimed). A sink that writes to a socket synchronously therefore never
/// runs while this lock is held, and a reentrant producer (an idle handler that starts the next
/// turn) only queues behind the drainer that is calling it.
/// </para>
/// <para>
/// The /claude members (<see cref="PrepareTurnStart"/> and the rest) implement the table in the
/// sidebar spec §3.7, with two amendments that override it: <c>queuedStart</c> is a count, and
/// uncertainty LATCHES for the life of the instance — once a prompt has overlapped a running turn,
/// every later turn of that process incarnation is uncertain, because the stream lost count and a
/// later result can never be proven to belong to a later prompt.
/// </para>
/// </summary>
public sealed class AgentTurnState
{
    private readonly object _lock = new();
    private readonly Queue<(Action<AgentTurnAnnouncement> Sink, AgentTurnAnnouncement Announcement)> _outbox = new();
    private bool _draining;

    private long _version;
    private long _turn;
    private long _completed;
    private bool _uncertain;
    private bool _errorReported;
    private AgentTurnLastOutcome? _last;

    // /claude only. Never in a snapshot.
    private bool _startPending;
    private (string? Outcome, long OutputSeq)? _earlyResult;
    private int _queuedStart;
    private bool _latched;
    private bool _exited;

    /// <summary>Test seam: whether the CURRENT thread holds the state lock (a sink must never see true).</summary>
    public bool IsHeldByCurrentThread => Monitor.IsEntered(_lock);

    /// <summary>Test seam: the /claude count of prompts accepted behind an open turn.</summary>
    internal int QueuedStartForTest { get { lock (_lock) return _queuedStart; } }

    /// <summary>Test seam: whether a prompt overlap has latched this incarnation uncertain.</summary>
    internal bool LatchedForTest { get { lock (_lock) return _latched; } }

    public AgentTurnSnapshot Snapshot()
    {
        lock (_lock) return SnapshotLocked();
    }

    /// <summary>
    /// Begins a turn. Returns its ordinal, or null while a turn is open — which is no change, no
    /// version and no announcement, never a refusal.
    /// </summary>
    public long? Begin(bool uncertain = false, Action<AgentTurnAnnouncement>? sink = null)
    {
        long? began;
        lock (_lock)
        {
            began = BeginLocked(uncertain);
            if (began is not null) EnqueueLocked(sink, AgentTurnKinds.Began);
        }
        DrainOutsideLock();
        return began;
    }

    /// <summary>
    /// Ends the open turn. Returns its ordinal, or null when none was open (no change). The stored
    /// outcome is <c>failed</c> when a failure was reported against the turn. With
    /// <paramref name="announceUnchanged"/> the sink is told the current state even when nothing
    /// ended — an idle that ends no turn still says so, with the version it already had.
    /// </summary>
    public long? End(string? outcome, Action<AgentTurnAnnouncement>? sink = null, bool announceUnchanged = false)
    {
        long? ended;
        lock (_lock)
        {
            ended = EndLocked(outcome);
            if (ended is not null || announceUnchanged) EnqueueLocked(sink, AgentTurnKinds.Ended);
        }
        DrainOutsideLock();
        return ended;
    }

    /// <summary>
    /// Ends the open turn and, in the SAME hold, runs <paramref name="alsoUnderLock"/> — a
    /// field-only action (clearing an in-flight flag) that must be true before anyone can begin
    /// the next turn. See ACP's <c>RunTurnAsync</c>.
    /// </summary>
    public long? End(string? outcome, Action alsoUnderLock, Action<AgentTurnAnnouncement>? sink, bool announceUnchanged = false)
    {
        long? ended;
        lock (_lock)
        {
            ended = EndLocked(outcome);
            alsoUnderLock();
            if (ended is not null || announceUnchanged) EnqueueLocked(sink, AgentTurnKinds.Ended);
        }
        DrainOutsideLock();
        return ended;
    }

    /// <summary>Begins a turn if <paramref name="tryClaim"/> (field-only, under the lock) succeeds.</summary>
    public long? BeginIf(Func<bool> tryClaim, bool uncertain, Action<AgentTurnAnnouncement>? sink, out bool claimed)
    {
        long? began = null;
        lock (_lock)
        {
            claimed = tryClaim();
            if (claimed)
            {
                began = BeginLocked(uncertain);
                if (began is not null) EnqueueLocked(sink, AgentTurnKinds.Began);
            }
        }
        DrainOutsideLock();
        return began;
    }

    /// <summary>Sets <c>errorReported</c> on the open turn; nothing when none is open.</summary>
    public bool NoteFailure(Action<AgentTurnAnnouncement>? sink = null, bool announceUnchanged = false)
    {
        bool changed;
        lock (_lock)
        {
            changed = Running && !_errorReported;
            if (changed) { _errorReported = true; _version++; }
            if (changed || announceUnchanged) EnqueueLocked(sink, AgentTurnKinds.Ended);
        }
        DrainOutsideLock();
        return changed;
    }

    /// <summary>Sets <c>uncertain</c> on the open turn; nothing when none is open.</summary>
    public bool MarkUncertain(Action<AgentTurnAnnouncement>? sink = null)
    {
        bool changed;
        lock (_lock)
        {
            changed = MarkUncertainLocked();
            if (changed) EnqueueLocked(sink, AgentTurnKinds.Ended);
        }
        DrainOutsideLock();
        return changed;
    }

    /// <summary>Queues the current state, unchanged, behind everything already queued.</summary>
    public void Announce(string kind, Action<AgentTurnAnnouncement> sink)
    {
        lock (_lock) EnqueueLocked(sink, kind);
        DrainOutsideLock();
    }

    // ---- /claude: a turn start, an overlapping one, and a result (spec §3.7, IMPL-NOTES 3/4/6) ----

    /// <summary>
    /// A <c>turnStart</c> arrived. Marks the start pending and returns whether a turn is open now
    /// (<c>overlapped</c>), which the commit needs. The caller then writes OUTSIDE the lock.
    /// </summary>
    public bool PrepareTurnStart()
    {
        lock (_lock)
        {
            _startPending = true;
            _earlyResult = null;
            return Running;
        }
    }

    /// <summary>A turn is open, or a prompt is being written that will open one.</summary>
    public bool RunningOrStarting
    {
        get { lock (_lock) return Running || _startPending; }
    }

    /// <summary>The write returned: the prompt is with the agent.</summary>
    public void CommitTurnStart(bool overlapped, Action<AgentTurnAnnouncement>? sink)
    {
        lock (_lock)
        {
            var early = _earlyResult;
            _startPending = false;
            _earlyResult = null;
            if (_exited) { /* its exit ended whatever was open; a dead process begins nothing */ }
            else if (Running)
            {
                // The open turn is not this prompt's. It is with the agent; its turn begins (as
                // uncertain) when the open one ends. Nothing is announced now.
                _queuedStart++;
                _latched = true;
            }
            else
            {
                if (overlapped) _latched = true;
                if (BeginLocked(overlapped || _latched) is not null)
                {
                    EnqueueLocked(sink, AgentTurnKinds.Began);
                    if (early is { } e && EndLocked(e.Outcome) is not null)
                        EnqueueLocked(sink, AgentTurnKinds.Ended, e.OutputSeq);
                }
            }
        }
        DrainOutsideLock();
    }

    /// <summary>The write threw before any byte reached the pipe: nothing began.</summary>
    public void AbortTurnStart()
    {
        lock (_lock)
        {
            _startPending = false;
            _earlyResult = null;
        }
    }

    /// <summary>
    /// The write threw from the write or the flush: some bytes may have reached the agent. Never
    /// retried. A dead process begins nothing; otherwise the open turn becomes uncertain, or an
    /// uncertain one begins (and, with a result recorded meanwhile, ends in the same hold).
    /// </summary>
    public void TurnStartDeliveryUncertain(bool processExited, Action<AgentTurnAnnouncement>? sink)
    {
        lock (_lock)
        {
            var early = _earlyResult;
            _startPending = false;
            _earlyResult = null;
            if (processExited || _exited) { }
            else if (Running)
            {
                if (MarkUncertainLocked()) EnqueueLocked(sink, AgentTurnKinds.Ended);
            }
            else if (BeginLocked(uncertain: true) is not null)
            {
                EnqueueLocked(sink, AgentTurnKinds.Began);
                if (early is { } e && EndLocked(e.Outcome) is not null)
                    EnqueueLocked(sink, AgentTurnKinds.Ended, e.OutputSeq);
            }
        }
        DrainOutsideLock();
    }

    /// <summary>
    /// A <c>result</c> line. Ends the open turn (and begins the next uncertain one while prompts
    /// are queued behind it); with no turn open and a start in flight, it is kept as that start's
    /// early result; otherwise ignored.
    /// </summary>
    public void OnResult(string? outcome, long outputSeq, Action<AgentTurnAnnouncement>? sink)
    {
        lock (_lock)
        {
            if (_exited) { }
            else if (Running)
            {
                EndLocked(outcome);
                EnqueueLocked(sink, AgentTurnKinds.Ended, outputSeq);
                if (_queuedStart > 0)
                {
                    _queuedStart--;
                    if (BeginLocked(uncertain: true) is not null) EnqueueLocked(sink, AgentTurnKinds.Began);
                }
            }
            else if (_startPending && _earlyResult is null)
            {
                _earlyResult = (outcome, outputSeq);
            }
        }
        DrainOutsideLock();
    }

    /// <summary>The process exited: the open turn ends <c>exited</c> and the /claude fields clear.</summary>
    public void OnExited(Action<AgentTurnAnnouncement>? sink)
    {
        lock (_lock)
        {
            _exited = true;
            _startPending = false;
            _earlyResult = null;
            _queuedStart = 0;
            if (EndLocked(AgentTurnOutcomes.Exited) is not null) EnqueueLocked(sink, AgentTurnKinds.Ended);
        }
        DrainOutsideLock();
    }

    // ---- a live upgrade (docs/design/live-upgrade.md §4): the count moves with its process ----

    /// <summary>
    /// Everything this instance knows, for the next daemon to carry on from. Taken while the process's reads are
    /// frozen, so no result line can land between it and the adopter's first read. Queued announcements are not
    /// carried: they belong to the holder of the old connection, and every client re-reads the state on attach.
    /// </summary>
    public AgentTurnHandover ExportForHandover()
    {
        lock (_lock)
            return new AgentTurnHandover(_version, _turn, _completed, _uncertain, _errorReported, _last,
                _startPending, _earlyResult?.Outcome, _earlyResult?.OutputSeq, _queuedStart, _latched, _exited);
    }

    /// <summary>The adopter's half of <see cref="ExportForHandover"/>, before the first byte is read. Announces nothing.</summary>
    public void RestoreFromHandover(AgentTurnHandover state)
    {
        lock (_lock)
        {
            _version = Math.Max(0, state.StateVersion);
            _turn = Math.Max(0, state.TurnOrdinal);
            _completed = Math.Clamp(state.CompletedOrdinal, 0, _turn);
            _uncertain = state.Uncertain;
            _errorReported = state.ErrorReported;
            _last = state.LastOutcome;
            _startPending = state.StartPending;
            _earlyResult = state.EarlyResultSeq is { } seq ? (state.EarlyResultOutcome, seq) : null;
            _queuedStart = Math.Max(0, state.QueuedStart);
            _latched = state.Latched;
            _exited = state.Exited;
        }
    }

    // ---- under the lock ----

    private bool Running => _turn > _completed;

    private AgentTurnSnapshot SnapshotLocked() =>
        new(_version, _turn, _completed, _uncertain, _errorReported, _last);

    private long? BeginLocked(bool uncertain)
    {
        if (Running) return null;
        _turn++;
        _uncertain = uncertain;
        _errorReported = false;
        _version++;
        return _turn;
    }

    private long? EndLocked(string? outcome)
    {
        if (!Running) return null;
        _completed = _turn;
        _last = new AgentTurnLastOutcome(_completed, _errorReported ? AgentTurnOutcomes.Failed : outcome, _uncertain);
        _uncertain = false;
        _errorReported = false;
        _version++;
        return _completed;
    }

    private bool MarkUncertainLocked()
    {
        if (!Running || _uncertain) return false;
        _uncertain = true;
        _version++;
        return true;
    }

    private void EnqueueLocked(Action<AgentTurnAnnouncement>? sink, string kind, long? outputSeq = null)
    {
        if (sink is null) return;
        _outbox.Enqueue((sink, new AgentTurnAnnouncement(kind, SnapshotLocked(), outputSeq)));
    }

    /// <summary>
    /// Delivers queued announcements in order, outside the lock, from one thread at a time. A
    /// call made while the lock is still held (a nested hold) leaves the work to the outermost.
    /// </summary>
    private void DrainOutsideLock()
    {
        if (Monitor.IsEntered(_lock)) return;
        lock (_lock)
        {
            if (_draining || _outbox.Count == 0) return;
            _draining = true;
        }
        while (true)
        {
            (Action<AgentTurnAnnouncement> Sink, AgentTurnAnnouncement Announcement) next;
            lock (_lock)
            {
                if (!_outbox.TryDequeue(out next))
                {
                    _draining = false;
                    return;
                }
            }
            try
            {
                next.Sink(next.Announcement);
            }
            catch (Exception ex)
            {
                // A sink is a notification write; one that throws must not stop the ones queued
                // behind it, and must not leave the drainer claimed forever.
                CoreLog.Note("AgentTurnState", $"announcement sink threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
