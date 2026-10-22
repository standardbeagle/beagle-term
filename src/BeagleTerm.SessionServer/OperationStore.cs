using System.Collections.Concurrent;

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
/// In memory, bounded, and reaped on the exited-process TTL. It does not survive a daemon restart:
/// a restart ends the process too, and "this operation was lost" is an honest answer a client can
/// act on, where a record that claimed an outcome the daemon never saw would not be.
/// </para>
/// </summary>
internal sealed class OperationStore
{
    /// <summary>States an operation moves through. Only <see cref="Running"/> is non-terminal.</summary>
    internal static class States
    {
        public const string Running = "running";
        public const string Exited = "exited";
        public const string Cancelled = "cancelled";
    }

    /// <summary>The most characters of end-of-output kept per operation.</summary>
    internal const int MaxTailChars = 8 * 1024;

    /// <summary>The most lines of end-of-output kept per operation.</summary>
    internal const int MaxTailLines = 60;

    /// <summary>Hard cap on records, so a spawn loop cannot grow the daemon without bound.</summary>
    internal const int MaxRecords = 2000;

    internal sealed class Operation
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string ResourceId { get; init; }
        public required string SessionManagerId { get; init; }
        public string? Command { get; init; }
        public DateTime StartedAt { get; init; } = DateTime.UtcNow;

        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool CancelRequested;

        public string State { get; internal set; } = States.Running;
        public int? ExitCode { get; internal set; }
        public DateTime? FinishedAt { get; internal set; }
        public string? Tail { get; internal set; }

        public bool IsDone => State != States.Running;
    }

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
    public Operation Begin(string kind, string resourceId, string sessionManagerId, string? command)
    {
        var id = IdForProcess(resourceId);
        lock (_gate)
        {
            if (_operations.TryGetValue(id, out var existing)) return existing;

            // A flood of short-lived processes must not become a leak. Drop the oldest FINISHED
            // records first; a running operation is never evicted, so a wait on it stays valid.
            if (_operations.Count >= MaxRecords) EvictOldestFinished();

            var op = new Operation
            {
                Id = id,
                Kind = kind,
                ResourceId = resourceId,
                SessionManagerId = sessionManagerId,
                Command = command,
                StartedAt = _time.GetUtcNow().UtcDateTime,
            };
            _operations[id] = op;
            return op;
        }
    }

    /// <summary>Records that the operation ended. A second call for the same id changes nothing.</summary>
    public void Complete(string resourceId, int exitCode, string? tail)
    {
        if (!_operations.TryGetValue(IdForProcess(resourceId), out var op)) return;

        lock (_gate)
        {
            if (op.IsDone) return;
            op.ExitCode = exitCode;
            op.Tail = tail;
            op.FinishedAt = _time.GetUtcNow().UtcDateTime;
            op.State = op.CancelRequested ? States.Cancelled : States.Exited;
        }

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
            if (!op.IsDone) op.CancelRequested = true;
        }
    }

    public Operation? Get(string operationId) =>
        _operations.TryGetValue(operationId, out var op) ? op : null;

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

    private void EvictOldestFinished()
    {
        var victim = _operations.Values
            .Where(o => o.IsDone)
            .OrderBy(o => o.FinishedAt)
            .FirstOrDefault();
        if (victim is not null) _operations.TryRemove(victim.Id, out _);
    }
}
