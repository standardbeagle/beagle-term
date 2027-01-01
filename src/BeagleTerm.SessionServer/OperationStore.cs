using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Jobs;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// A durable-enough record of one started operation, so a client that was not attached when it
/// finished (a CLI, a second GUI, the same GUI after a reload) can still learn how it ended.
///
/// <para>
/// Exit used to be a push notification addressed to the process's owner and nothing else: an exit
/// while nobody held the process reached nobody, and a second client had no way to ask. This is the
/// pull side — ask by id, or wait by id — and it is deliberately separate from ownership, which is
/// about who may type into a shell, not who may learn that it ended.
/// </para>
/// <para>
/// In memory, bounded, and reaped on the exited-process TTL. It does not survive a daemon restart, which ends the process
/// too. What the daemon that went recorded of an operation it cut off (<see cref="Shutdown.ShutdownLedger"/>) is said by
/// the next one: run again under the old id when its starter asked for that, otherwise <see cref="States.CutOff"/>, which is
/// also said of a job that a crashed daemon had on record (<see cref="Jobs.JobKeeper"/>). Of anything else nothing was recorded
/// and the id is not found: a record that claimed an outcome no daemon saw would be a lie.
/// </para>
/// </summary>
internal sealed class OperationStore
{
    /// <summary>States an operation moves through. Only <see cref="Running"/> and <see cref="Pending"/> are non-terminal.</summary>
    internal static class States
    {
        public const string Running = "running";
        /// <summary>
        /// The session server before this one stopped while it ran, and what becomes of it is not settled yet: it is about to be
        /// started again, or it may still run in a terminal that has not answered. A wait on it goes on with the run that follows.
        /// </summary>
        public const string Pending = "pending";
        public const string Exited = "exited";
        public const string Cancelled = "cancelled";
        /// <summary>
        /// Evicted while still running, to keep the store within <see cref="MaxRecords"/>. The
        /// process may still be alive; what is gone is this record of it, so nobody will learn how
        /// it ends. Terminal, so a waiter or subscriber is told that instead of hanging on it.
        /// </summary>
        public const string Lost = "lost";
        /// <summary>
        /// The session server before this one stopped while it ran, and it was not run again: nothing runs a second time
        /// unless its starter asked for it (<see cref="Shutdown.ComesBack"/>). No result of the program and no fault: who
        /// waits for it decides whether to start it again (<see cref="Cut"/>).
        /// </summary>
        public const string CutOff = "cut-off";
    }

    /// <summary>
    /// The outcome (<see cref="RunOutcome"/>) of an operation in <paramref name="state"/>: null while it runs; a cancel
    /// is its owner's; a record evicted while the process may still run is not known, nor is how one a stopped server cut
    /// off would have ended; otherwise how it ended decides (<see cref="JobEnd"/>).
    /// </summary>
    internal static RunOutcome? OutcomeOf(string state, int? exitCode, string? command, bool neverRan = false,
        bool stopped = false, string? unknownExit = null, Cut? cut = null, bool lostWithHost = false, bool underTman = false) => state switch
    {
        States.Running or States.Pending => null,
        States.Cancelled => new JobEnd(command) { Cancelled = true }.Outcome,
        States.Lost => new JobEnd(command) { Unseen = "record-evicted" }.Outcome,
        States.CutOff => new JobEnd(command)
        {
            Unseen = cut is { MayStillRun: true } ? "cut-off-restart-unsure" : "cut-off-not-run-again",
        }.Outcome,
        _ => new JobEnd(command) { ExitCode = exitCode, NeverRan = neverRan, Stopped = stopped, UnknownExit = unknownExit, LostWithHost = lostWithHost, UnderTman = underTman }.Outcome,
    };

    /// <summary>The most characters of end-of-output kept per operation.</summary>
    internal const int MaxTailChars = 8 * 1024;

    /// <summary>The most lines of end-of-output kept per operation.</summary>
    internal const int MaxTailLines = 60;

    /// <summary>Hard cap on records, so a spawn loop cannot grow the daemon without bound.</summary>
    internal const int MaxRecords = 2000;

    /// <summary>How an operation was cut off (<see cref="States.CutOff"/>): what the server did, why it was not run again, when, and what to do now.</summary>
    internal sealed record Cut(string Action, string Why, DateTimeOffset At, string Note)
    {
        /// <summary>It was given up because nobody could tell, not because it is known to have ended.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool MayStillRun => Why is Shutdown.OperationRelaunch.StartUnsure or Shutdown.OperationRelaunch.NotReached;
    }

    internal sealed class Operation
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string ResourceId { get; init; }
        public required string SessionManagerId { get; init; }
        public string? Command { get; init; }
        public DateTime StartedAt { get; init; } = DateTime.UtcNow;
        /// <summary>The directory it was started in, when known: the project a summary files it under.</summary>
        public string? Cwd { get; init; }
        /// <summary>
        /// Started as an operation (<c>bctl op start</c>, <c>run_command</c>: <c>launch: "operation"</c>), not as an
        /// ordinary terminal. Every spawn is recorded here; only these are what a project summary counts as operations.
        /// </summary>
        public bool Launched { get; init; }

        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool CancelRequested;

        public string State { get; internal set; } = States.Running;
        public int? ExitCode { get; internal set; }
        public DateTime? FinishedAt { get; internal set; }
        public string? Tail { get; internal set; }
        /// <summary>The parent (<c>%3</c>, else its process id) this process was ended with (<c>endWithParent</c>); null otherwise.</summary>
        public string? EndedWithParent { get; internal set; }

        public bool IsDone => State is not (States.Running or States.Pending);

        /// <summary>What a <see cref="States.Pending"/> one waits for, in words.</summary>
        public string? PendingNote { get; internal set; }
        /// <summary>The run that took this one's place while it was <see cref="States.Pending"/>: a wait goes on with that one.</summary>
        internal Operation? Next { get; set; }
        /// <summary>The ids of the runs before this one: who subscribed under one of them hears of this one.</summary>
        internal IReadOnlyList<string> PriorIds { get; set; } = [];

        /// <summary>Its program never started (<see cref="ProgramNeverRan"/>): the exit code is not a program's.</summary>
        public bool NeverRan { get; internal set; }

        /// <summary>The session server ended it, though not through a cancel (its terminal was closed, or its parent left).</summary>
        public bool Stopped { get; internal set; }

        /// <summary>It went with the PTY host that held it.</summary>
        public bool LostWithHost { get; internal set; }

        /// <summary>The session server started it under tman (<see cref="JobEnd.UnderTman"/>).</summary>
        public bool UnderTman { get; internal set; }

        /// <summary>Why it has no <see cref="ExitCode"/> although it is done (<see cref="ManagedProcess.UnknownExitCause"/>); null otherwise.</summary>
        public string? UnknownExit { get; internal set; }

        /// <summary>
        /// How it ended, in the shared vocabulary (<see cref="RunOutcome"/>), or null while it runs. A program that ran and
        /// exited non-zero delivered its result (failing tests are a finding, not a failed operation); a cancel is its
        /// owner's; a record evicted while the process may still run is not known.
        /// </summary>
        public RunOutcome? Outcome => OutcomeOf(State, ExitCode, Command, NeverRan, Stopped, UnknownExit, Cut, LostWithHost, UnderTman);

        /// <summary>Set for <see cref="States.CutOff"/> only.</summary>
        public Cut? Cut { get; internal set; }
        internal string? ReportTo { get; set; }

        /// <summary>Which run this is: 1, or one more than the run a server replace cut off (<see cref="Shutdown.OperationRelaunch"/>).</summary>
        public int Attempt { get; internal set; } = 1;
        /// <summary>The first run's operation id, when this run restarted one a replace cut off.</summary>
        public string? RestartedFrom { get; internal set; }
    }

    // Old operation id (a run a replace cut off) -> the run that replaced it. Bounded with the records.
    private readonly ConcurrentDictionary<string, string> _redirects = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, Operation> _operations = new();
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;

    /// <summary>
    /// Called once per operation, when it first becomes done. Set by whoever pushes the news to
    /// clients; the store itself knows nothing of connections. A plain callback rather than an event:
    /// there is exactly one listener and it lives as long as the store.
    /// </summary>
    public Action<Operation>? Finished { get; set; }

    public OperationStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Operation id for a process: stable, derivable from the process id, never reused.</summary>
    public static string IdForProcess(string processId) => "op-" + processId;

    /// <summary>Starts recording an operation. Returns the existing one if the id is already known.</summary>
    public Operation Begin(string kind, string resourceId, string sessionManagerId, string? command, string? cwd = null,
        bool launched = false)
    {
        var id = IdForProcess(resourceId);
        Operation op;
        Operation? lost = null;
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var existing) && existing.State == States.Running) return existing;

            // A flood of short-lived processes must not become a leak. Drop the oldest FINISHED
            // records first; a running one only when nothing else is left (see EvictOldestFinished).
            if (_operations.Count >= MaxRecords) lost = EvictOldestFinished();

            op = new Operation
            {
                Id = id,
                Kind = kind,
                ResourceId = resourceId,
                SessionManagerId = sessionManagerId,
                Command = command,
                StartedAt = _time.GetUtcNow().UtcDateTime,
                Cwd = cwd,
                Launched = launched,
            };
            _operations[id] = op;
            if (existing is { State: States.Pending }) Replace(existing, op); // it ran all along
        }

        if (lost is not null) Settle(lost);
        return op;
    }

    /// <summary>Records that the operation ended. A second call for the same id changes nothing.</summary>
    public void Complete(string resourceId, int? exitCode, string? tail, string? endedWithParent = null, bool neverRan = false,
        bool stopped = false, string? unknownExit = null, bool lostWithHost = false, bool underTman = false)
    {
        if (!_operations.TryGetValue(IdForProcess(resourceId), out var op)) return;

        lock (_gate)
        {
            if (op.IsDone) return;
            op.ExitCode = exitCode;
            op.Tail = tail;
            op.EndedWithParent = endedWithParent;
            op.NeverRan = neverRan;
            op.Stopped = stopped;
            op.UnknownExit = unknownExit;
            op.LostWithHost = lostWithHost;
            op.UnderTman = underTman;
            op.FinishedAt = _time.GetUtcNow().UtcDateTime;
            op.State = op.CancelRequested ? States.Cancelled : States.Exited;
        }

        Settle(op);
    }

    /// <summary>
    /// Records that the server before this one cut the operation off and it was not run again (<see cref="States.CutOff"/>).
    /// <paramref name="quietly"/>: an earlier server has announced it already. Nothing changes when the id is known, unless it is
    /// <see cref="States.Pending"/>, which this settles.
    /// </summary>
    /// <param name="reportTo">The process its end is reported to, by its id on the server that went.</param>
    public void CutOff(string resourceId, string? command, string? cwd, Cut cut, bool quietly = false, string? reportTo = null)
    {
        var id = IdForProcess(resourceId);
        Operation op;
        Operation? lost = null;
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var had))
            {
                if (had.State != States.Pending) return;
                op = had;
            }
            else
            {
                if (_redirects.ContainsKey(id)) return; // as in Await
                if (_operations.Count >= MaxRecords) lost = EvictOldestFinished();
                op = OfServerBefore(id, resourceId, command, cwd, cut.At);
            }
            op.Cut = cut;
            op.ReportTo = reportTo;
            op.FinishedAt = _time.GetUtcNow().UtcDateTime;
            op.State = States.CutOff;
            _operations[id] = op;
        }
        if (lost is not null) Settle(lost);
        if (quietly) op.Done.TrySetResult();
        else Settle(op);
    }

    private static Operation OfServerBefore(string id, string resourceId, string? command, string? cwd, DateTimeOffset at) => new()
    {
        Id = id, Kind = "process", ResourceId = resourceId, SessionManagerId = "", Command = command, Cwd = cwd,
        Launched = true, StartedAt = at.UtcDateTime,
    };

    /// <summary>
    /// An operation of the server before this one that is not settled (<see cref="States.Pending"/>), so a client that asks for it
    /// meanwhile waits for what becomes of it instead of being told that it does not exist. Nothing changes when the id is known.
    /// </summary>
    public void Await(string resourceId, string? command, string? cwd, DateTimeOffset at, string note)
    {
        var id = IdForProcess(resourceId);
        Operation? lost = null;
        lock (_gate)
        {
            // A run that took its place answers for it: whoever asks here read the records before that one started.
            if (_operations.ContainsKey(id) || _redirects.ContainsKey(id)) return;
            if (_operations.Count >= MaxRecords) lost = EvictOldestFinished();
            var op = OfServerBefore(id, resourceId, command, cwd, at);
            op.State = States.Pending;
            op.PendingNote = note;
            _operations[id] = op;
        }
        if (lost is not null) Settle(lost);
    }

    /// <summary>Under <see cref="_gate"/>: <paramref name="next"/> is what the pending one became. Its waits go on there; nobody is told that it ended.</summary>
    private static void Replace(Operation pending, Operation next)
    {
        pending.Next = next;
        pending.Done.TrySetResult();
    }

    /// <summary>Releases waiters and tells subscribers. Outside the gate: the callback writes to clients.</summary>
    private void Settle(Operation op)
    {
        op.Done.TrySetResult();
        try { Finished?.Invoke(op); }
        catch (Exception ex) { ServerLog.Log($"operation finished callback failed: {ex.GetType().Name}"); }
    }

    /// <summary>Marks that a cancel was asked for, so the eventual exit is reported as a cancel.</summary>
    public void RequestCancel(string operationId)
    {
        if (!_operations.TryGetValue(operationId, out var op)) return;
        lock (_gate)
        {
            if (op.State == States.Running) op.CancelRequested = true;
        }
    }

    /// <summary>
    /// The operation, or — for the id of a run a server replace cut off — the run that replaced it, so a caller holding
    /// the old id (a waiter, a script) gets the new run's answer instead of "not found".
    /// </summary>
    public Operation? Get(string operationId)
    {
        if (_operations.TryGetValue(operationId, out var op)) return op;
        return _redirects.TryGetValue(operationId, out var to) && _operations.TryGetValue(to, out var next) ? next : null;
    }

    /// <summary>The run that replaced <paramref name="operationId"/>, when one did (the id it was asked by is not its own).</summary>
    public bool IsRedirected(string operationId) => !_operations.ContainsKey(operationId) && _redirects.ContainsKey(operationId);

    /// <summary>
    /// A re-run after a replace (<see cref="Shutdown.OperationRelaunch"/>): <paramref name="newOperationId"/> is run
    /// <paramref name="attempt"/> of what <paramref name="priorOperationIds"/> (oldest first) were, and each of those ids
    /// now answers with it. Bounded: at most <see cref="MaxRecords"/> redirects, oldest arbitrary ones out.
    /// </summary>
    public void Redirect(IReadOnlyList<string> priorOperationIds, string newOperationId, int attempt)
    {
        if (priorOperationIds.Count == 0 || !_operations.TryGetValue(newOperationId, out var op)) return;
        lock (_gate)
        {
            op.Attempt = attempt;
            op.RestartedFrom = priorOperationIds[0];
            op.PriorIds = [.. priorOperationIds];
            foreach (var old in priorOperationIds)
            {
                if (old == newOperationId) continue;
                if (_redirects.Count >= MaxRecords && !_redirects.ContainsKey(old))
                    foreach (var k in _redirects.Keys.Take(_redirects.Count - MaxRecords + 1)) _redirects.TryRemove(k, out _);
                _redirects[old] = newOperationId;
                // It was said to be cut off, and somebody has started it again since.
                // Or it was awaited, and this is what it became.
                if (_operations.TryGetValue(old, out var was) && was.State is States.CutOff or States.Pending && _operations.TryRemove(old, out _)
                    && was.State == States.Pending) Replace(was, op);
            }
        }
    }

    /// <summary>Snapshot, newest first. <paramref name="runningOnly"/> narrows it to live operations.</summary>
    public IReadOnlyList<Operation> List(bool runningOnly = false) =>
        _operations.Values
            .Where(o => !runningOnly || !o.IsDone)
            .OrderByDescending(o => o.StartedAt)
            .ToList();

    /// <summary>
    /// Completes when the operation is done or the timeout passes, whichever is first. Never throws
    /// for a timeout — the caller reads <see cref="Operation.IsDone"/>. Holds no lock while waiting.
    /// </summary>
    public async Task<bool> WaitAsync(Operation op, TimeSpan timeout, CancellationToken ct)
    {
        if (op.IsDone) return true;
        try
        {
            await op.Done.Task.WaitAsync(timeout, _time, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return op.IsDone;
        }
    }

    /// <summary>As <see cref="WaitAsync"/>, going on with what a <see cref="States.Pending"/> one became. Returns the one it ended on, done or not.</summary>
    public async Task<Operation> WaitForEndAsync(Operation op, TimeSpan timeout, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var left = timeout - _time.GetElapsedTime(started);
            await WaitAsync(op, left > TimeSpan.Zero ? left : TimeSpan.Zero, ct).ConfigureAwait(false);
            if (op.Next is not { } next) return op;
            op = next;
        }
    }

    /// <summary>The ids of the processes whose operations are not settled (<see cref="States.Pending"/>).</summary>
    public IReadOnlyList<string> AwaitedProcesses() =>
        _operations.Values.Where(o => o.State == States.Pending).Select(o => o.ResourceId).ToList();

    /// <summary>Drops finished records older than <paramref name="cutoff"/>. Returns how many.</summary>
    public int Reap(DateTime cutoff)
    {
        var reaped = 0;
        lock (_gate)
        {
            foreach (var (id, op) in _operations)
            {
                if (op.IsDone && op.FinishedAt is { } at && at < cutoff && _operations.TryRemove(id, out _))
                    reaped++;
            }
        }
        return reaped;
    }

    /// <summary>Records held, finished or not (health).</summary>
    public int Count => _operations.Count;

    /// <summary>Records still running (health). A number that only climbs is an exit nobody reported.</summary>
    public int RunningCount
    {
        get
        {
            var running = 0;
            foreach (var op in _operations.Values) if (!op.IsDone) running++;
            return running;
        }
    }

    /// <summary>
    /// Makes room for one record. Under <see cref="_gate"/>. Returns a RUNNING record it evicted,
    /// already marked <see cref="States.Lost"/>, for the caller to settle once the gate is released.
    /// </summary>
    private Operation? EvictOldestFinished()
    {
        var victim = _operations.Values.Where(o => o.IsDone).MinBy(o => o.FinishedAt);
        if (victim is not null)
        {
            _operations.TryRemove(victim.Id, out _);
            return null;
        }

        // Every record is running. "A running operation is never evicted" made MaxRecords a soft
        // cap: records stuck at Running (an exit that was never reported) are never reaped either,
        // so the store grew past it for the daemon's lifetime. The cap is the hard promise; the
        // oldest running record goes. It is settled as Lost, never dropped silently: a waiter used
        // to sit out its full timeout (up to an hour) and a subscriber was never told at all.
        var oldest = _operations.Values.MinBy(o => o.StartedAt);
        if (oldest is null || !_operations.TryRemove(oldest.Id, out _)) return null;
        ServerLog.Log($"operation store full ({MaxRecords} running): evicted {oldest.Id}, started {oldest.StartedAt:O}");
        oldest.State = States.Lost;
        oldest.FinishedAt = _time.GetUtcNow().UtcDateTime;
        return oldest;
    }
}
