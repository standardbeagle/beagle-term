using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Runs one client's requests with ordering where ordering means something, and concurrency
/// everywhere else.
///
/// <para>
/// The read loop used to <c>await</c> each dispatch, so a client's requests were strictly
/// sequential. That is far stronger than anything the protocol needs, and it made every slow
/// handler a denial of service against the same connection: an <c>acp.input</c> waiting on a
/// rate-limited agent held up the <c>sm.connect</c> for a brand-new tab behind it, which the
/// user experiences as a terminal that never opens while the agent it is queued behind is
/// visibly fine. Dispatching everything concurrently instead would fix that and break something
/// worse — two <c>process.input</c> frames racing each other reorder the user's keystrokes.
/// </para>
/// <para>
/// So requests are grouped into ORDERING KEYS (see <see cref="DispatchOrdering"/>): one serial
/// chain per stream — a PTY, a session's command queue, one agent conversation — and no chain at
/// all for requests that own no stream, which run immediately. A stuck agent turn now blocks
/// exactly one conversation: its own.
/// </para>
/// <para>
/// Faults are contained per request. <see cref="DrainAsync"/> exists because the read loop no
/// longer implies quiescence: disconnect cleanup must not tear down session state while a
/// handler is still writing to it.
/// </para>
/// </summary>
internal sealed class ClientDispatchScheduler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task> _chains = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();
    private readonly Action<string> _log;

    /// <summary>Requests of ONE client that may be EXECUTING at once.</summary>
    internal const int MaxOutstanding = 32;

    /// <summary>
    /// Requests of one client admitted but not yet finished (queued on a chain, waiting for an
    /// execution slot, or running). A memory bound only — a request that is merely queued holds
    /// no execution slot, so a stuck stream cannot starve the client's other streams of slots.
    /// </summary>
    internal const int MaxPendingPerClient = 1024;

    /// <summary>
    /// Pending requests on ONE ordering key. Separate from <see cref="MaxPendingPerClient"/> so a
    /// single wedged stream (an agent turn that never returns, keystrokes piling up behind it)
    /// runs out of queue room on its own, not out of the client's whole allowance.
    /// </summary>
    internal const int MaxPendingPerKey = 256;

    /// <summary>
    /// How long an admitted request waits for an execution slot once it reaches the head of its
    /// chain. It heartbeats (<see cref="RequestProgress"/>) the whole time, so the client does not
    /// time out underneath it; past this it is answered busy rather than held indefinitely.
    /// </summary>
    internal static readonly TimeSpan DefaultSlotTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Public (allowlisted) message for a request the daemon had no room for.</summary>
    internal const string BusyMessage = "Server busy; try again";

    /// <summary><c>data.reason</c> of that answer: nothing was done. <c>bctl</c> reads it, as it does <see cref="NoPlace.Reason"/>.</summary>
    internal const string BusyReason = "server-busy";

    private readonly DispatchCapacity _capacity;
    private readonly TimeSpan _slotTimeout;
    private readonly SemaphoreSlim _slots = new(MaxOutstanding, MaxOutstanding);
    private readonly Dictionary<string, int> _pendingPerKey = new(StringComparer.Ordinal);
    private int _pending;

    /// <param name="log">Diagnostics sink.</param>
    /// <param name="capacity">
    /// The server-wide pool this client draws from. Owned by the <see cref="SessionServer"/>
    /// instance, never static: two in-process test daemons must not starve each other of slots.
    /// Null gives this scheduler a private pool.
    /// </param>
    /// <param name="slotTimeout">Override of <see cref="DefaultSlotTimeout"/> (tests).</param>
    public ClientDispatchScheduler(Action<string> log, DispatchCapacity? capacity = null,
        TimeSpan? slotTimeout = null)
    {
        _log = log;
        _capacity = capacity ?? new DispatchCapacity();
        _slotTimeout = slotTimeout ?? DefaultSlotTimeout;
    }

    /// <summary>
    /// Admits a request and queues it on its ordering key.
    ///
    /// <para>
    /// Admission never waits and never throws for lack of room. A request that cannot be admitted
    /// (its stream's queue or the client's queue is full, or the server's retained-request memory
    /// budget is spent) is answered through <paramref name="onBusy"/>, its
    /// <paramref name="cleanup"/> runs, and the method returns false. The CONNECTION is untouched:
    /// one full stream is not a reason to drop every session the client holds — that is what the
    /// old admission timeout did, by letting its cancellation unwind the read loop.
    /// </para>
    /// <para>
    /// The execution slot is taken only when the request reaches the head of its chain, so
    /// requests parked behind a stuck stream hold (bounded) memory but no slot, and the client's
    /// other streams and unordered requests keep running.
    /// </para>
    /// </summary>
    /// <returns>True when admitted (the work will run, or be answered busy, later).</returns>
    /// <param name="bypassExecutionSlot">
    /// Byte-stream input (<see cref="DispatchOrdering.IsByteStreamInput"/>) skips the execution
    /// slot wait: it can never be answered busy, because there is no reply channel for the
    /// answer and dropping it loses the user's keystrokes.
    /// </param>
    /// <param name="serverSlots">
    /// The server's slots it draws from; null: <see cref="DispatchCapacity.Slots"/>. A window has its own, so that programs
    /// cannot use up the ones its requests need.
    /// </param>
    public async Task<bool> RunAsync(string? orderingKey, Func<Task> work, CancellationToken ct,
        Func<ValueTask>? cleanup = null, int retainedChars = 0, Func<Task>? onBusy = null,
        bool bypassExecutionSlot = false, SemaphoreSlim? serverSlots = null)
    {
        serverSlots ??= _capacity.Slots;
        if (!TryAdmit(orderingKey, retainedChars, out var reason))
        {
            _log($"dispatch admission refused ({reason}) key={orderingKey ?? "<none>"}");
            try
            {
                if (onBusy is not null && !ct.IsCancellationRequested)
                    await onBusy().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"!! busy reply failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (cleanup is not null) await cleanup().ConfigureAwait(false);
            }
            return false;
        }

        Queue(orderingKey, async () =>
        {
            var held = 0; // 1 = client slot, 2 = client + server slot
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!bypassExecutionSlot)
                {
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        deadline.CancelAfter(_slotTimeout);
                        try
                        {
                            await _slots.WaitAsync(deadline.Token).ConfigureAwait(false);
                            held = 1;
                            await serverSlots.WaitAsync(deadline.Token).ConfigureAwait(false);
                            held = 2;
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            _log($"dispatch slot wait expired after {_slotTimeout.TotalSeconds:F0}s " +
                                $"key={orderingKey ?? "<none>"}; answering busy");
                            if (onBusy is not null) await onBusy().ConfigureAwait(false);
                            return;
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                await work().ConfigureAwait(false);
            }
            finally
            {
                if (held >= 2) serverSlots.Release();
                if (held >= 1) _slots.Release();
                try { if (cleanup is not null) await cleanup().ConfigureAwait(false); }
                finally { Release(orderingKey, retainedChars); }
            }
        }, ct);
        return true;
    }

    private bool TryAdmit(string? orderingKey, int retainedChars, out string reason)
    {
        lock (_gate)
        {
            if (_pending >= MaxPendingPerClient) { reason = "client queue full"; return false; }
            var perKey = 0;
            if (orderingKey is not null
                && _pendingPerKey.TryGetValue(orderingKey, out perKey)
                && perKey >= MaxPendingPerKey)
            {
                reason = "stream queue full";
                return false;
            }
            if (!_capacity.TryRetain(retainedChars)) { reason = "request memory budget spent"; return false; }

            _pending++;
            if (orderingKey is not null) _pendingPerKey[orderingKey] = perKey + 1;
            reason = "";
            return true;
        }
    }

    private void Release(string? orderingKey, int retainedChars)
    {
        _capacity.ReleaseRetained(retainedChars);
        lock (_gate)
        {
            _pending--;
            if (orderingKey is not null && _pendingPerKey.TryGetValue(orderingKey, out var n))
            {
                if (n <= 1) _pendingPerKey.Remove(orderingKey);
                else _pendingPerKey[orderingKey] = n - 1;
            }
        }
    }

    /// <summary>Admitted-but-unfinished requests of this client. Test seam.</summary>
    internal int PendingCount { get { lock (_gate) return _pending; } }

    /// <summary>
    /// Queues <paramref name="work"/> with no connection token. A null
    /// <paramref name="orderingKey"/> starts immediately; otherwise it runs after everything
    /// already queued under the same key.
    /// </summary>
    public void Run(string? orderingKey, Func<Task> work)
        => _ = RunAsync(orderingKey, work, CancellationToken.None);

    private void Queue(string? orderingKey, Func<Task> work, CancellationToken ct = default)
    {
        Task task;

        if (orderingKey is null)
        {
            task = Task.Run(() => GuardAsync(work));
        }
        else
        {
            lock (_gate)
            {
                // Chain onto the key's tail. The predecessor is already guarded, so it never
                // faults and the continuation always runs — a failed request must not strand
                // every later request on the same stream.
                var previous = _chains.TryGetValue(orderingKey, out var t) ? t : Task.CompletedTask;
                task = Task.Run(async () =>
                {
                    try { await previous.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    await GuardAsync(work).ConfigureAwait(false);
                });
                _chains[orderingKey] = task;
            }
        }

        // What is in flight is the request AND its bookkeeping: this completes after the entry is gone. Tracked by the
        // request alone, a drain found finished requests still listed and turned on them, allocating, until the
        // continuation below got a thread.
        var forgotten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlight.TryAdd(forgotten.Task, 0);
        _ = task.ContinueWith(t =>
        {
            if (orderingKey is not null)
            {
                // Drop the chain once it is idle, or a long-lived client accumulates one entry per
                // session it has ever touched.
                lock (_gate)
                {
                    if (_chains.TryGetValue(orderingKey, out var current)
                        && ReferenceEquals(current, t))
                    {
                        _chains.Remove(orderingKey);
                    }
                }
            }
            _inFlight.TryRemove(forgotten.Task, out _);
            forgotten.SetResult();
        }, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown or client teardown. The read loop unwinds on its own cancellation; there
            // is nothing here to report.
        }
        catch (Exception ex)
        {
            // DispatchAsync already answers the client for handler faults. Anything reaching
            // here escaped that, and must not become an unobserved task exception.
            _log($"!! dispatch task faulted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Waits for in-flight requests to finish, bounded by <paramref name="timeout"/>. The bound
    /// is the point: a handler wedged on an unresponsive agent must delay cleanup, not prevent
    /// it forever.
    /// </summary>
    public async Task DrainAsync(TimeSpan timeout)
    {
        if (_inFlight.IsEmpty) return;
        using var deadlineCts = new CancellationTokenSource();
        var deadline = Task.Delay(timeout, deadlineCts.Token);

        // Re-checked in a loop: a chained request can start while an earlier one is being
        // awaited, and it is in flight too.
        while (true)
        {
            var pending = _inFlight.Keys.ToArray();
            if (pending.Length == 0) break;

            var winner = await Task.WhenAny(Task.WhenAll(pending), deadline).ConfigureAwait(false);
            if (winner == deadline) break;
        }

        deadlineCts.Cancel();
        if (!_inFlight.IsEmpty)
            _log($"dispatch drain timed out with {_inFlight.Count} request(s) still running");
    }
}

/// <summary>
/// The server-wide half of dispatch capacity: execution slots shared by every client of one
/// daemon, and a budget on the request text retained by admitted-but-unfinished requests. One
/// instance per <see cref="SessionServer"/>. It used to be static, which made every in-process
/// test daemon — and every client of every daemon in the process — contend for the same slots.
/// </summary>
internal sealed class DispatchCapacity
{
    internal const int DefaultMaxExecuting = 128;
    internal const long DefaultMaxRetainedChars = 256L * 1024 * 1024;

    private long _retainedChars;

    public DispatchCapacity(int maxExecuting = DefaultMaxExecuting,
        long maxRetainedChars = DefaultMaxRetainedChars)
    {
        Slots = new SemaphoreSlim(maxExecuting, maxExecuting);
        WindowSlots = new SemaphoreSlim(maxExecuting, maxExecuting);
        WaitSlots = new SemaphoreSlim(maxExecuting, maxExecuting);
        MaxRetainedChars = maxRetainedChars;
    }

    /// <summary>For programs that ask for something and go.</summary>
    public SemaphoreSlim Slots { get; }

    /// <summary>For the user's windows, for a stop or an upgrade, and for the <c>auth</c> of whoever has just come.
    /// A program that waits keeps its slot for as long as it waits, so with one pool for all, enough of them left a
    /// window's requests without one.</summary>
    public SemaphoreSlim WindowSlots { get; }

    /// <summary>For programs that wait.</summary>
    public SemaphoreSlim WaitSlots { get; }

    public SemaphoreSlim SlotsFor(PlaceKind? kind) => kind switch
    {
        PlaceKind.Window or PlaceKind.Upkeep or PlaceKind.Arriving => WindowSlots,
        PlaceKind.Wait => WaitSlots,
        _ => Slots,
    };

    public long MaxRetainedChars { get; }
    public long RetainedChars => Interlocked.Read(ref _retainedChars);

    public bool TryRetain(int chars)
    {
        if (chars <= 0) return true;
        if (Interlocked.Add(ref _retainedChars, chars) <= MaxRetainedChars) return true;
        Interlocked.Add(ref _retainedChars, -chars);
        return false;
    }

    public void ReleaseRetained(int chars)
    {
        if (chars > 0) Interlocked.Add(ref _retainedChars, -chars);
    }
}
