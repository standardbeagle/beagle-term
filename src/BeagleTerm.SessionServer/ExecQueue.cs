namespace BeagleTerm.SessionServer;

/// <summary>
/// The command queue of ONE session manager: bounded, strictly FIFO, one command at a time.
///
/// <para>
/// <c>sm.exec</c> is answered before its pipeline finishes, so the dispatcher's admission ends long
/// before execution does. The queue behind a running command used to be a pile of
/// <c>Task.Run</c> work items parked on a semaphore: unbounded (every waiter held its command
/// string, task and cancellation source), and not FIFO, because which waiter a
/// <see cref="SemaphoreSlim"/> wakes depends on when each task happened to get scheduled. Here the
/// order is the order of <see cref="Enqueue"/> calls, which the dispatcher's per-manager ordering
/// chain makes the order the client sent them in.
/// </para>
/// <para>
/// There is no idle worker: a drain loop is started by the enqueue that finds the queue idle and
/// ends when it is empty, so an idle manager costs one small object and <see cref="TryRetire"/>
/// can drop it.
/// </para>
/// </summary>
internal sealed class ExecQueue
{
    /// <summary>Commands that may WAIT behind the running one. The running command is extra.</summary>
    public const int DefaultCapacity = 256;

    public enum EnqueueResult { Accepted, Full, Retired }

    private readonly object _lock = new();
    private readonly Queue<Func<Task>> _waiting = new();
    private readonly int _capacity;
    private bool _draining;
    private bool _retired;

    public ExecQueue(int capacity = DefaultCapacity) => _capacity = capacity;

    public int Capacity => _capacity;

    /// <summary>Commands waiting (not counting the one running).</summary>
    public int Waiting
    {
        get { lock (_lock) return _waiting.Count; }
    }

    public EnqueueResult Enqueue(Func<Task> work)
    {
        var start = false;
        lock (_lock)
        {
            if (_retired) return EnqueueResult.Retired;
            // A slot is only "waiting" while the drain loop has not yet taken it, so an idle queue
            // accepts its first item regardless of capacity.
            if (_waiting.Count >= _capacity) return EnqueueResult.Full;
            _waiting.Enqueue(work);
            if (!_draining) { _draining = true; start = true; }
        }
        if (start) _ = Task.Run(DrainAsync);
        return EnqueueResult.Accepted;
    }

    /// <summary>
    /// Marks the queue unusable if nothing is running or waiting. Returns false (and changes
    /// nothing) otherwise. A caller that then gets <see cref="EnqueueResult.Retired"/> from a stale
    /// reference must fetch a fresh queue.
    /// </summary>
    public bool TryRetire()
    {
        lock (_lock)
        {
            if (_draining || _waiting.Count > 0) return false;
            _retired = true;
            return true;
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Func<Task> next;
            lock (_lock)
            {
                if (!_waiting.TryDequeue(out next!))
                {
                    _draining = false;
                    return;
                }
            }
            try { await next(); }
            catch (Exception ex)
            {
                // Work items own their error reporting; this only keeps the loop alive.
                ServerLog.Log($"exec queue work-item faulted: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
