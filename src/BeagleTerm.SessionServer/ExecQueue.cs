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
/// Bounded twice, because a count is not a size: 256 waiting commands of a frame's worth each is
/// tens of gigabytes. Every item declares the bytes it retains (its command text), and that charge
/// is held from <see cref="Enqueue"/> until the item has FINISHED running — the dispatcher's own
/// memory allowance is released when <c>sm.exec</c> is acknowledged, which is exactly when this
/// queue starts being the only thing keeping the string alive. The charge counts against this
/// queue's budget and against a daemon-wide <see cref="ExecByteBudget"/> shared by every manager,
/// so many managers cannot each fill their own.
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

    /// <summary>
    /// Bytes one manager's commands may retain, running one included. An idle queue accepts its
    /// first command whatever its size (the frame limit already bounds a single command), so this
    /// never refuses a command that has nothing in front of it.
    /// </summary>
    public const long DefaultByteCapacity = 32L * 1024 * 1024;

    public enum EnqueueResult { Accepted, Full, Retired, TooLarge }

    private readonly object _lock = new();
    private readonly Queue<(Func<Task> Work, long Bytes, string? Tag)> _waiting = new();
    private readonly int _capacity;
    private readonly long _byteCapacity;
    private readonly ExecByteBudget _shared;
    private long _chargedBytes;
    private bool _draining;
    private bool _retired;

    public ExecQueue(int capacity = DefaultCapacity, long byteCapacity = DefaultByteCapacity,
        ExecByteBudget? sharedBudget = null)
    {
        _capacity = capacity;
        _byteCapacity = byteCapacity;
        _shared = sharedBudget ?? ExecByteBudget.Daemon;
    }

    public int Capacity => _capacity;

    public long ByteCapacity => _byteCapacity;

    /// <summary>Commands waiting (not counting the one running).</summary>
    public int Waiting
    {
        get { lock (_lock) return _waiting.Count; }
    }

    /// <summary>
    /// Nothing running and nothing waiting. Between two queued commands the queue is NOT idle even
    /// though the runspace momentarily is — the drain loop is about to start the next one — so this,
    /// not the exec gate, is what says a manager has no command work left.
    /// </summary>
    public bool IsIdle
    {
        get { lock (_lock) return !_draining && _waiting.Count == 0; }
    }

    /// <summary>Bytes charged to this queue: every waiting item plus the one running.</summary>
    public long ChargedBytes
    {
        get { lock (_lock) return _chargedBytes; }
    }

    /// <summary>The bytes a queued command retains: its text, as the UTF-16 the runtime holds.</summary>
    public static long BytesOf(string? command, string? cwd = null) =>
        ((long)(command?.Length ?? 0) + (cwd?.Length ?? 0)) * sizeof(char);

    /// <summary>
    /// The client-facing reason for a refused enqueue. A queue is retired only when its manager
    /// is stopping, so that refusal is the allowlisted stopping text — "Command queue is full"
    /// told the user to wait and retry a session that was going away.
    /// </summary>
    public static string RefusalMessage(EnqueueResult result) => result switch
    {
        EnqueueResult.TooLarge => "Command queue is full: the commands already waiting are too large",
        EnqueueResult.Retired => SessionManagerInstance.StoppingMessage,
        _ => "Command queue is full",
    };

    /// <param name="work">The item to run in its turn.</param>
    /// <param name="retainedBytes">
    /// What <paramref name="work"/> keeps alive while it waits and runs (see <see cref="BytesOf"/>).
    /// Charged until the item finishes; a refused item is charged nothing.
    /// </param>
    /// <param name="tag">Names the item for <see cref="TryRemove"/>; null if it is never removed.</param>
    public EnqueueResult Enqueue(Func<Task> work, long retainedBytes = 0, string? tag = null)
    {
        if (retainedBytes < 0) retainedBytes = 0;
        var start = false;
        lock (_lock)
        {
            if (_retired) return EnqueueResult.Retired;
            // A slot is only "waiting" while the drain loop has not yet taken it, so an idle queue
            // accepts its first item regardless of capacity.
            if (_waiting.Count >= _capacity) return EnqueueResult.Full;
            // Same rule for bytes: nothing charged means nothing in front of it, so it runs.
            var idle = _chargedBytes == 0;
            if (!idle && _chargedBytes + retainedBytes > _byteCapacity) return EnqueueResult.TooLarge;
            if (!_shared.TryCharge(retainedBytes)) return EnqueueResult.TooLarge;
            _chargedBytes += retainedBytes;
            _waiting.Enqueue((work, retainedBytes, tag));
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

    /// <summary>
    /// Takes a still-WAITING item out of the queue and releases its charge, so it neither runs nor
    /// holds a slot. False if no waiting item has that tag — it is running, finished, or the drain
    /// loop has just taken it (the caller must then let the item decline to run itself).
    ///
    /// <para>
    /// A cancelled command used to stay queued as a no-op until its turn. Behind a command that
    /// would not stop, that turn never came: it kept its slot and its bytes, so cancelling the
    /// commands piled up behind a stuck one freed nothing and the queue stayed "full".
    /// </para>
    /// </summary>
    public bool TryRemove(string tag)
    {
        long bytes = -1;
        lock (_lock)
        {
            var count = _waiting.Count;
            for (var i = 0; i < count; i++)
            {
                var item = _waiting.Dequeue();
                if (bytes < 0 && string.Equals(item.Tag, tag, StringComparison.Ordinal))
                {
                    bytes = item.Bytes;
                    continue;
                }
                _waiting.Enqueue(item); // rotate: order of the rest is preserved
            }
            if (bytes < 0) return false;
            _chargedBytes -= bytes;
        }
        _shared.Release(bytes);
        return true;
    }

    /// <summary>
    /// Retires the queue and runs every still-WAITING item now, out of turn, instead of behind the
    /// running one. For a manager whose runspace was given up because its running command would
    /// not stop (<c>SessionManagerInstance.StopAsync</c>): the drain loop is parked on that command
    /// forever, so the items behind it would otherwise never report. Each item owns its own error
    /// reporting and is expected to fail fast (the manager refuses it before touching the
    /// runspace); each is still bounded by <paramref name="perItemBound"/> so a stuck one cannot
    /// hold the caller. Returns how many items were taken.
    /// </summary>
    public async Task<int> AbandonWaitingAsync(TimeSpan perItemBound)
    {
        List<(Func<Task> Work, long Bytes, string? Tag)> items;
        lock (_lock)
        {
            _retired = true;
            items = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var item in items)
        {
            try { await item.Work().WaitAsync(perItemBound).ConfigureAwait(false); }
            catch (Exception ex)
            {
                ServerLog.Log($"exec queue: abandoned work-item faulted: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                lock (_lock) _chargedBytes -= item.Bytes;
                _shared.Release(item.Bytes);
            }
        }
        return items.Count;
    }

    private TaskCompletionSource? _idle;

    /// <summary>
    /// Completes when nothing is running and nothing is waiting (<see cref="IsIdle"/>). For a stop
    /// that has failed the waiting items and must also let the item IN FLIGHT finish reporting
    /// before its manager is disposed. The caller bounds the wait: an item that never ends (a
    /// pipeline that would not stop) never makes the queue idle.
    /// </summary>
    public Task WhenIdleAsync()
    {
        lock (_lock)
        {
            if (!_draining && _waiting.Count == 0) return Task.CompletedTask;
            return (_idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            (Func<Task> Work, long Bytes, string? Tag) next;
            TaskCompletionSource? idle = null;
            bool done;
            lock (_lock)
            {
                done = !_waiting.TryDequeue(out next);
                if (done)
                {
                    _draining = false;
                    idle = _idle;
                    _idle = null;
                }
            }
            if (done)
            {
                idle?.TrySetResult(); // outside the lock
                return;
            }
            try { await next.Work(); }
            catch (Exception ex)
            {
                // Work items own their error reporting; this only keeps the loop alive.
                ServerLog.Log($"exec queue work-item faulted: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // Released only now: the item held its command for its whole run, not just its wait.
                lock (_lock) _chargedBytes -= next.Bytes;
                _shared.Release(next.Bytes);
            }
        }
    }
}

/// <summary>
/// Bytes of command text retained across EVERY manager's <see cref="ExecQueue"/>. Per-queue budgets
/// alone multiply by the number of managers a client cares to connect.
/// </summary>
internal sealed class ExecByteBudget
{
    public const long DefaultCapacity = 256L * 1024 * 1024;

    /// <summary>The daemon's one budget.</summary>
    public static ExecByteBudget Daemon { get; } = new(DefaultCapacity);

    private readonly long _capacity;
    private long _charged;

    public ExecByteBudget(long capacity) => _capacity = capacity;

    public long Charged => Interlocked.Read(ref _charged);

    /// <summary>
    /// Charges <paramref name="bytes"/> if they fit. An empty budget takes any single charge (the
    /// frame limit already bounds one command), so the limit can never refuse a lone command.
    /// </summary>
    public bool TryCharge(long bytes)
    {
        if (bytes <= 0) return true;
        while (true)
        {
            var current = Interlocked.Read(ref _charged);
            if (current != 0 && current + bytes > _capacity) return false;
            if (Interlocked.CompareExchange(ref _charged, current + bytes, current) == current) return true;
        }
    }

    public void Release(long bytes)
    {
        if (bytes > 0) Interlocked.Add(ref _charged, -bytes);
    }
}
