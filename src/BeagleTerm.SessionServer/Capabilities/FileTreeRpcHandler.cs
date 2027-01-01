using System.Collections.Concurrent;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Handles the <c>filetree.*</c> capability methods: <c>filetree.list</c> (enumerate a
/// directory tree to a depth), <c>filetree.stat</c> (describe one entry), and
/// <c>filetree.watch</c> / <c>filetree.unwatch</c> (stream live filesystem changes to the
/// requesting client as <c>filetree.event</c> notifications). The filesystem is always
/// reachable locally, so the capability is always available (default probe).
///
/// Watches are per-connection state: each is keyed by (clientId, normalized path) and owns a
/// <see cref="FileSystemWatcher"/> whose Created/Changed/Deleted/Renamed subscriptions are held
/// by an <see cref="EventSubscriptionTracker"/> (never bare <c>+=</c>). Raw FS events feed a
/// per-watch debounce buffer; after a quiet window the buffered distinct events are coalesced
/// and pushed as <c>filetree.event</c> notifications. A watch is torn down on
/// <c>filetree.unwatch</c>, on client disconnect (<see cref="CleanupClient"/>, wired from
/// SessionServer's client-removal path), or on handler <see cref="Dispose"/> (server shutdown).
/// </summary>
internal sealed class FileTreeRpcHandler : CapabilityHandler, IDisposable
{
    /// <summary>
    /// Upper bound on entries returned by a single <c>filetree.list</c>. When the tree exceeds
    /// this, enumeration stops and the response is flagged <c>truncated = true</c> rather than
    /// streaming an unbounded payload across the bridge.
    /// </summary>
    internal const int MaxEntries = 5000;

    /// <summary>Quiet window (ms) a watch waits after the last raw FS event before flushing.</summary>
    internal const int DebounceMs = 150;

    /// <summary>
    /// Cap on distinct events buffered per watch before an early flush is forced. Bounds memory
    /// against a sustained event storm (e.g. a recursive copy into the watched directory).
    /// </summary>
    internal const int MaxBufferedEvents = 256;

    /// <summary>
    /// Upper bound on concurrent watches a single client may hold. Each watch consumes a
    /// <see cref="FileSystemWatcher"/> — on Linux an inotify instance, drawn from the per-user
    /// <c>fs.inotify.max_user_instances</c> pool (default 128) shared with every other consumer.
    /// A client that watches unboundedly would exhaust that pool for the whole user, not just this
    /// process, so past the cap a <c>filetree.watch</c> is rejected with a clear error.
    /// </summary>
    internal const int MaxWatchesPerClient = 64;

    /// <summary>
    /// Overall wall-clock budget for a single <c>filetree.list</c> / <c>filetree.stat</c>. Past this
    /// the client is answered with a timeout error rather than being left to hang. Bounds the
    /// client-visible latency even when the underlying syscall wedges on a hung NFS/DrvFS mount (the
    /// stuck thread cannot be aborted in managed code, but neither the client nor the dispatch loop
    /// waits on it).
    /// </summary>
    internal static readonly TimeSpan ListStatTimeout = TimeSpan.FromSeconds(30);
    internal const int MaxNativeOperations = 8;
    private readonly SemaphoreSlim _nativeSlots;
    private readonly TimeSpan _listStatTimeout;
    private readonly TimeProvider _time;

    /// <summary>How long an operation waits for a free slot before it is refused. Part of its <see cref="ListStatTimeout"/>.</summary>
    internal static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Operations that may wait for a slot at once. Each also holds one of its client's
    /// <see cref="ClientDispatchScheduler.MaxOutstanding"/> execution slots, so this many and
    /// <see cref="MaxNativeOperations"/> together stay below that.
    /// </summary>
    internal const int MaxWaitingOperations = 16;
    /// <summary>Public message for an operation that got no slot.</summary>
    internal const string BusyMessage = "The file system is busy with other requests. Try again in a moment.";
    private readonly int _maxWaiting;
    private int _waiting;
    // Slots released by the deadline while their syscall is still wedged. A dead mount never
    // answers, so without the deadline-side release eight of those held the whole pool for the
    // daemon's lifetime and every later list/stat was refused.
    private int _lostNativeSlots;
    /// <summary>
    /// Wedged syscalls whose slot may be reclaimed while they are still running. Reclaiming is
    /// what keeps a dead mount from disabling the pool, but each reclaim leaves a thread parked in
    /// the kernel and hands its slot to a new one, so unbounded it turned the "eight operations"
    /// limit into eight NEW threads every <see cref="ListStatTimeout"/> for as long as a client
    /// kept asking about that mount. Past this many, a timed-out call keeps its slot until its
    /// syscall really ends: blocked threads are capped at
    /// <see cref="MaxNativeOperations"/> + this, and a mount that dead answers <see cref="BusyMessage"/>.
    /// </summary>
    internal const int MaxAbandonedNativeOperations = 16;
    private readonly int _maxAbandoned;
    // Abandoned (slot reclaimed) and still running.
    private int _abandonedRunning;

    public override string CapabilityId => CapabilityIds.FileTree;

    // Native work outlives a timeout response, but holds only the filesystem pool's slot.
    private readonly ConcurrentDictionary<long, Task> _inFlight = new();
    private long _opSeq;

    // (clientId, sessionId, normalizedPath) -> live watch registration. One watcher per key; a
    // second watch on the same key replaces the first (idempotent re-watch). sessionId scopes the
    // watch to the requesting session so sessions sharing one connection (all local sessions do)
    // don't collide on a bare (clientId, path) key and can be routed their own events.
    private readonly ConcurrentDictionary<(string ClientId, string SessionId, string Path), WatchRegistration> _watches = new();

    private int _disposed;

    // Narrow synchronization seams for deterministic concurrency tests. Production leaves these
    // null, so the watch path pays only a null check and contains no test-specific scheduling.
    internal Action? BeforeWatchTryUpdateForTest { get; set; }
    internal Action? WatchInstalledForTest { get; set; }
    internal Action? DisposeStartedForTest { get; set; }

    /// <summary>Slots the deadline reclaimed from still-wedged syscalls. Test/diagnostic seam.</summary>
    internal int LostNativeSlots => Volatile.Read(ref _lostNativeSlots);

    /// <summary>Timed-out syscalls still parked on a thread after their slot was reclaimed.</summary>
    internal int AbandonedNativeOperations => Volatile.Read(ref _abandonedRunning);

    /// <summary>Operations waiting for a slot.</summary>
    internal int WaitingOperations => Volatile.Read(ref _waiting);

    public FileTreeRpcHandler() : this(new SemaphoreSlim(MaxNativeOperations, MaxNativeOperations), ListStatTimeout) { }

    internal FileTreeRpcHandler(SemaphoreSlim nativeSlots, TimeSpan listStatTimeout,
        int maxAbandoned = MaxAbandonedNativeOperations, int maxWaiting = MaxWaitingOperations,
        TimeProvider? time = null)
    {
        _nativeSlots = nativeSlots;
        _listStatTimeout = listStatTimeout;
        _maxAbandoned = maxAbandoned;
        _maxWaiting = maxWaiting;
        _time = time ?? TimeProvider.System;
        Register("filetree.list", RpcWork.Plumbing, HandleList);
        Register("filetree.stat", RpcWork.Plumbing, HandleStat);
        Register("filetree.watch", RpcWork.Plumbing, HandleWatch);
        Register("filetree.unwatch", RpcWork.Plumbing, HandleUnwatch);
    }

    private Task HandleList(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return Task.CompletedTask;

        var path = request.GetStringParam("path");
        if (string.IsNullOrEmpty(path))
        {
            return client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
        }

        // depth defaults to 1 (immediate children); clamp negatives up to 1.
        var depth = GetIntParam(request, "depth") ?? 1;
        if (depth < 1) depth = 1;

        // The scheduler permits unrelated requests while this offloaded syscall owns its slot.
        return OffloadAndRespond(client, request.Id, cancellationToken, ct =>
        {
            if (!Directory.Exists(path))
                throw new RpcFault(JsonRpcProtocol.InvalidParams, "Not a directory");
            return List(path, depth, ct);
        });
    }

    private Task HandleStat(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return Task.CompletedTask;

        var path = request.GetStringParam("path");
        if (string.IsNullOrEmpty(path))
        {
            return client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
        }

        return OffloadAndRespond(client, request.Id, cancellationToken, _ => Stat(path));
    }

    /// <summary>
    /// Runs a blocking filesystem <paramref name="compute"/> on a bounded dedicated thread, then writes its
    /// result (or an error) back to <paramref name="client"/>. The work
    /// is raced against <see cref="ListStatTimeout"/>: if it does not finish in time — a wedged
    /// mount — the client is answered with a timeout error and the enumeration is asked to cancel
    /// (best effort; a native syscall stuck in the kernel retains its filesystem slot until the OS
    /// frees it, but releases general dispatch capacity after the reply). A <see cref="RpcFault"/> maps
    /// to its carried JSON-RPC error code; any other exception maps to InternalError.
    /// </summary>
    internal Task OffloadAndRespond(ServerClient client, object? requestId,
        CancellationToken connectionToken, Func<CancellationToken, object> compute)
    {
        return RespondAsync();

        async Task RespondAsync()
        {
            object result;
            try
            {
                result = await RunNativeAsync(connectionToken, compute, client.ReadLoopOver).ConfigureAwait(false);
            }
            catch (RpcFault fault)
            {
                await TryWriteErrorAsync(client, requestId, fault.Code, fault.Message).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                // Client disconnected while we waited or worked — no one to answer.
                if (connectionToken.IsCancellationRequested || client.ReadLoopOver.IsCompleted) return;
                await TryWriteErrorAsync(client, requestId, JsonRpcProtocol.InternalError,
                    "Filesystem operation timed out").ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                // Opaque public message only — raw detail (paths, IO internals) stays in ServerLog.
                RpcErrorScrub.LogFault("filetree offload", ex);
                await TryWriteErrorAsync(client, requestId, JsonRpcProtocol.InternalError,
                    RpcErrorScrub.PublicInternalError).ConfigureAwait(false);
                return;
            }

            try
            {
                await client.WriteResponseAsync(requestId, result, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* connection is going away; nothing more to do */ }
        }
    }

    /// <summary>
    /// Runs native filesystem work off the dispatch path: on its own thread (a hung syscall must
    /// not starve the pool that serves control RPCs), holding one slot of the per-handler native
    /// pool, under the list/stat deadline. The deadline releases the slot when the syscall is
    /// still wedged — the slot is counted lost rather than held until the mount answers, which
    /// for a dead one is never — but only for the first <see cref="MaxAbandonedNativeOperations"/>
    /// such calls at a time; beyond that the slot stays with its thread, so the number of threads
    /// parked in the kernel has a ceiling.
    /// </summary>
    /// <param name="callerLeft">Done when the caller's connection ended. It ends the wait for a slot; an operation that
    /// has its slot runs on. <paramref name="connectionToken"/> does not say it: the daemon gives handlers its own lifetime.</param>
    internal async Task<T> RunNativeAsync<T>(CancellationToken connectionToken,
        Func<CancellationToken, T> compute, Task? callerLeft = null)
    {
        connectionToken.ThrowIfCancellationRequested();
        var began = _time.GetTimestamp();
        await TakeSlotAsync(connectionToken, callerLeft).ConfigureAwait(false);

        var slotReleased = 0;
        void ReleaseSlot()
        {
            if (Interlocked.Exchange(ref slotReleased, 1) == 0) _nativeSlots.Release();
        }

        var id = Interlocked.Increment(ref _opSeq);
        // One deadline for the wait and the work. Disposed when the work ends, so its timer does not outlive a fast one.
        var left = _listStatTimeout - _time.GetElapsedTime(began);
        var deadline = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, _time);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, deadline.Token);
        var timeout = Task.Delay(Timeout.Infinite, cts.Token);
        Task<T> work;
        try
        {
            work = Task.Factory.StartNew(() =>
            {
                try
                {
                    cts.Token.ThrowIfCancellationRequested();
                    return compute(cts.Token);
                }
                finally { ReleaseSlot(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            cts.Dispose();
            deadline.Dispose();
            ReleaseSlot();
            throw;
        }

        // 0 = undecided, 1 = work finished first (its result goes to the caller), 2 = the caller
        // gave up first (a result produced later has no owner and must be disposed here).
        var resultState = 0;
        // 0 = not abandoned, 1 = counted in _abandonedRunning, 2 = the work has ended. The two
        // sides exchange through it so the count is taken and returned exactly once whichever
        // of "deadline abandons" and "work ends" gets there first.
        var abandonState = 0;
        _inFlight[id] = work;
        _ = work.ContinueWith(t =>
        {
            if (Interlocked.Exchange(ref abandonState, 2) == 1)
                Interlocked.Decrement(ref _abandonedRunning);
            // Observe faults even when the request already returned a timeout or disconnected.
            _ = t.Exception;
            if (t.IsCompletedSuccessfully &&
                Interlocked.CompareExchange(ref resultState, 1, 0) == 2 &&
                t.Result is IDisposable orphan)
            {
                // A watcher constructed after the deadline was never registered by anyone.
                try { orphan.Dispose(); } catch { }
            }
            cts.Dispose();
            deadline.Dispose();
            _inFlight.TryRemove(id, out _);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var winner = await Task.WhenAny(work, timeout).ConfigureAwait(false);

        // If the work finished as the timeout's cancellation raced in, the work's answer stands.
        // The abandon claim is a compare-and-swap against the continuation's: exactly one side
        // owns a late result, so it is either returned or disposed, never dropped.
        if (winner != work && !work.IsCompleted &&
            Interlocked.CompareExchange(ref resultState, 2, 0) == 0)
        {
            if (connectionToken.IsCancellationRequested)
                throw new OperationCanceledException();
            // The deadline, not the client, ended this. The syscall is still wedged — reclaim
            // its slot (idempotent with the work's own release) and count it lost, unless too
            // many abandoned calls are already parked: then the slot stays held, and the work's
            // own finally returns it whenever the syscall does.
            if (Interlocked.Increment(ref _abandonedRunning) > _maxAbandoned)
            {
                Interlocked.Decrement(ref _abandonedRunning);
            }
            else if (Interlocked.CompareExchange(ref abandonState, 1, 0) != 0)
            {
                // The work ended in the meantime: nothing is parked, and its slot is already back.
                Interlocked.Decrement(ref _abandonedRunning);
            }
            else
            {
                ReleaseSlot();
                Interlocked.Increment(ref _lostNativeSlots);
            }
            throw new OperationCanceledException("Filesystem operation timed out");
        }
        return await work.ConfigureAwait(false);
    }

    /// <summary>
    /// Takes a native slot, waiting for one in a line of at most <see cref="MaxWaitingOperations"/>, first come first
    /// served, for at most <see cref="SlotWait"/>. Waits without a thread. A caller that leaves gives up its place.
    /// </summary>
    /// <exception cref="RpcFault">No slot: the line is full, or the wait is over.</exception>
    /// <exception cref="OperationCanceledException">The caller left, or the daemon is going.</exception>
    private async Task TakeSlotAsync(CancellationToken connectionToken, Task? callerLeft)
    {
        if (_nativeSlots.Wait(0)) return;
        try
        {
            if (Interlocked.Increment(ref _waiting) > _maxWaiting)
                throw new RpcFault(JsonRpcProtocol.InternalError, BusyMessage);

            using var bound = new CancellationTokenSource(SlotWait < _listStatTimeout ? SlotWait : _listStatTimeout, _time);
            using var ends = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, bound.Token);
            var slot = _nativeSlots.WaitAsync(ends.Token);
            if (callerLeft is not null && await Task.WhenAny(slot, callerLeft).ConfigureAwait(false) != slot)
                ends.Cancel();
            try { await slot.ConfigureAwait(false); }
            catch (OperationCanceledException)
                when (!connectionToken.IsCancellationRequested && callerLeft is not { IsCompleted: true })
            {
                throw new RpcFault(JsonRpcProtocol.InternalError, BusyMessage);
            }
            if (callerLeft is { IsCompleted: true })
            {
                // It left as the slot came free: the slot goes to the next in line.
                _nativeSlots.Release();
                throw new OperationCanceledException("The caller left while it waited");
            }
        }
        finally { Interlocked.Decrement(ref _waiting); }
    }

    private static async Task TryWriteErrorAsync(ServerClient client, object? requestId, int code, string message)
    {
        try { await client.WriteErrorAsync(requestId, code, message, CancellationToken.None); }
        catch { /* connection is going away */ }
    }

    /// <summary>
    /// Awaits native list/stat work, including calls whose response already timed out.
    /// Responses belong to the returned handler task, not this native-work test seam.
    /// </summary>
    internal async Task WaitForInFlightAsync()
    {
        try { await Task.WhenAll(_inFlight.Values.ToArray()).ConfigureAwait(false); }
        catch { /* Native faults are observed above and mapped by RespondAsync while connected. */ }
    }

    /// <summary>
    /// A filesystem request that failed in a way the client should see as a specific JSON-RPC error
    /// (e.g. InvalidParams for "not a directory"), carried out of the offloaded work.
    /// </summary>
    private sealed class RpcFault : Exception
    {
        public int Code { get; }
        public RpcFault(int code, string message) : base(message) => Code = code;
    }

    // --- watch / unwatch -------------------------------------------------------

    private async Task HandleWatch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        var sessionId = request.GetStringParam("sessionId") ?? "";
        var key = (client.Id, sessionId, Normalize(path));

        // Reject once the client is at its watch cap — but only for a genuinely new key. A
        // re-watch of an existing (client, session, path) replaces in place and must stay allowed.
        // This count guard is a soft bound: with dispatch no longer serialized, two concurrent
        // watches of distinct new keys on one client can both pass and overshoot the cap by a race's
        // worth. That is acceptable — the cap protects against unbounded inotify growth, not a
        // security boundary, and a one-or-two overshoot doesn't exhaust the per-user pool.
        if (!_watches.ContainsKey(key) && CountWatches(client.Id) >= MaxWatchesPerClient)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"Watch limit reached ({MaxWatchesPerClient} per client)", cancellationToken);
            return;
        }

        WatchRegistration registration;
        try
        {
            // Directory.Exists and the FileSystemWatcher constructor are blocking filesystem
            // calls: on a dead mount they would hang ON the dispatch path. They run under the
            // same native budget and deadline as list/stat.
            registration = await RunNativeAsync(cancellationToken, ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(path))
                    throw new RpcFault(JsonRpcProtocol.InvalidParams, "Not a directory");
                return new WatchRegistration(client, path, sessionId);
            }, client.ReadLoopOver).ConfigureAwait(false);
        }
        catch (RpcFault fault)
        {
            await client.WriteErrorAsync(request.Id, fault.Code, fault.Message, cancellationToken);
            return;
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested && !client.ReadLoopOver.IsCompleted)
                await TryWriteErrorAsync(client, request.Id, JsonRpcProtocol.InternalError,
                    "Filesystem operation timed out");
            return;
        }

        try
        {
            // Install with an explicit compare-and-swap loop. ConcurrentDictionary may invoke an
            // AddOrUpdate update delegate more than once, including for attempts that lose a race;
            // capturing a value in that delegate and disposing it afterward can therefore dispose a
            // registration this request never displaced. TryUpdate tells us exactly which replacement
            // won, so only that displaced registration is torn down.
            while (true)
            {
                if (!_watches.TryGetValue(key, out var existing))
                {
                    if (_watches.TryAdd(key, registration))
                        break;
                    continue;
                }

                BeforeWatchTryUpdateForTest?.Invoke();
                if (!_watches.TryUpdate(key, registration, existing))
                    continue;

                existing.Dispose();
                break;
            }

            WatchInstalledForTest?.Invoke();

            // Lost a race with Dispose() (server shutdown), or with this client's own disconnect
            // cleanup: the native half above can take up to the list/stat deadline (30s), and
            // cleanup runs after a 5s drain, so a watch installed after CleanupClient walked this
            // client's keys is seen by nobody — a live FileSystemWatcher (an inotify instance)
            // for a connection that no longer exists, until the daemon exits. Cleanup raises its
            // flag before it walks (and the install above is a full fence), so whichever runs
            // second sees the other. Undo so nothing dangles.
            var shuttingDown = Volatile.Read(ref _disposed) == 1;
            if (shuttingDown || client.DisconnectCleanupStarted)
            {
                // A later concurrent re-watch may already have replaced us. Remove only our own
                // value; removing by key here would tear down that newer registration (ABA race).
                if (((ICollection<KeyValuePair<(string ClientId, string SessionId, string Path), WatchRegistration>>)_watches)
                    .Remove(new KeyValuePair<(string ClientId, string SessionId, string Path), WatchRegistration>(key, registration)))
                    registration.Dispose();
                if (shuttingDown)
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                        "Server is shutting down", cancellationToken);
                return;
            }

            await client.WriteResponseAsync(request.Id,
                new { watching = true, path }, cancellationToken);
        }
        catch (Exception ex)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "filetree.watch", ex,
                cancellationToken);
        }
    }

    /// <summary>Test seam: total number of live watch registrations across all clients/sessions.</summary>
    internal int WatchCount => _watches.Count;

    /// <summary>Number of live watches held by a client, across all its sessions.</summary>
    private int CountWatches(string clientId)
    {
        var count = 0;
        foreach (var key in _watches.Keys)
            if (key.ClientId == clientId) count++;
        return count;
    }

    private async Task HandleUnwatch(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        var path = request.GetStringParam("path");
        if (string.IsNullOrEmpty(path))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'path' parameter", cancellationToken);
            return;
        }

        var sessionId = request.GetStringParam("sessionId") ?? "";
        var key = (client.Id, sessionId, Normalize(path));
        if (_watches.TryRemove(key, out var registration))
            registration.Dispose();

        await client.WriteResponseAsync(request.Id,
            new { watching = false, path }, cancellationToken);
    }

    /// <summary>
    /// Disposes every watch belonging to <paramref name="clientId"/>. Wired into SessionServer's
    /// client-disconnect path so a dropped connection leaves no live watcher or event handler.
    /// </summary>
    internal void CleanupClient(string clientId)
    {
        foreach (var (key, registration) in _watches)
        {
            if (key.ClientId != clientId) continue;
            if (_watches.TryRemove(key, out var removed))
                removed.Dispose();
        }
    }

    /// <summary>Server shutdown: dispose all watches across all clients.</summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        DisposeStartedForTest?.Invoke();
        foreach (var (key, registration) in _watches)
        {
            if (_watches.TryRemove(key, out var removed))
                removed.Dispose();
        }
    }

    /// <summary>
    /// Normalizes a directory path into a stable watch key: full path, trailing separators
    /// trimmed, case-folded on Windows (the filesystem is case-insensitive there) and left
    /// case-sensitive elsewhere.
    /// </summary>
    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    /// <summary>
    /// Enumerates <paramref name="root"/> to <paramref name="depth"/> levels. Each directory's
    /// children are ordered directories-first then files, alphabetical (ordinal) by name; the
    /// total is capped at <see cref="MaxEntries"/> (cap hit -> <c>truncated = true</c>).
    /// Directories whose contents can't be read (access denied, races) are skipped rather than
    /// failing the whole listing.
    /// </summary>
    internal static FileTreeListResponse List(string root, int depth, CancellationToken cancellationToken = default)
    {
        var entries = new List<FileTreeEntry>();
        var truncated = Descend(root, depth, entries, cancellationToken);
        return new FileTreeListResponse(entries, truncated);
    }

    /// <summary>
    /// Recursively appends the ordered children of <paramref name="dir"/> to
    /// <paramref name="entries"/>. Returns true if the entry cap was hit (truncation). Honors
    /// <paramref name="cancellationToken"/> inside the enumeration so an overlong or timed-out
    /// listing aborts promptly (throws <see cref="OperationCanceledException"/>) instead of running
    /// to completion.
    /// </summary>
    private static bool Descend(string dir, int remainingDepth, List<FileTreeEntry> entries,
        CancellationToken cancellationToken)
    {
        // Never collect (and stat, and sort) more than the remaining response capacity. A directory
        // with millions of entries (/nix/store, a huge node_modules, a Maildir) would otherwise
        // allocate a multi-million-element array and issue millions of stat syscalls before the
        // MaxEntries cap in the append loop ever applied — a repeatable CPU/memory spike.
        // EnumerateFileSystemEntries is lazy, so once we have enough we stop reading the rest.
        var budget = MaxEntries - entries.Count;
        if (budget <= 0) return true;

        var children = new List<FileTreeEntry>();
        bool overflow = false;
        try
        {
            foreach (var childPath in Directory.EnumerateFileSystemEntries(dir))
            {
                // Abort a huge/slow listing the moment the operation is cancelled (client gone or the
                // overall list/stat timeout elapsed) rather than statting every remaining entry.
                cancellationToken.ThrowIfCancellationRequested();

                if (children.Count >= budget)
                {
                    // The directory has more children than we can return; flag truncation without
                    // statting or sorting the tail.
                    overflow = true;
                    break;
                }
                children.Add(BuildEntry(childPath));
            }
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }

        // Order: directories first, then files, each alphabetical (ordinal).
        children.Sort(CompareEntries);

        foreach (var child in children)
        {
            if (entries.Count >= MaxEntries)
                return true;

            entries.Add(child);

            // A linked directory is listed but not descended into here: a link can point back up the
            // tree, and one level of a multi-level listing must not walk a cycle. Expanding it lists it.
            if (remainingDepth > 1 && child.Kind == "dir" && !child.Link)
            {
                if (Descend(child.Path, remainingDepth - 1, entries, cancellationToken))
                    return true;
            }
        }

        return overflow;
    }

    /// <summary>Directories before files; within a kind, ordinal-alphabetical by name.</summary>
    private static int CompareEntries(FileTreeEntry a, FileTreeEntry b)
    {
        var aDir = a.Kind == "dir";
        var bDir = b.Kind == "dir";
        if (aDir != bDir)
            return aDir ? -1 : 1;
        return string.CompareOrdinal(a.Name, b.Name);
    }

    /// <summary>
    /// Returns a <see cref="FileTreeStatResponse"/> for one path: found + populated entry when
    /// it exists, found = false + null entry when it does not (a missing path is not an error).
    /// </summary>
    internal static FileTreeStatResponse Stat(string path)
    {
        // A broken link is still an entry (shown as broken), though neither Exists may see it.
        if (!File.Exists(path) && !Directory.Exists(path) && !FollowedLink.Inspect(path).IsLink)
            return new FileTreeStatResponse(Entry: null, Found: false);

        return new FileTreeStatResponse(BuildEntry(path), Found: true);
    }

    /// <summary>
    /// Builds a <see cref="FileTreeEntry"/> for a path that is known to exist (or is a broken link).
    /// A link (symlink, or a junction on Windows) is described by its TARGET — kind, size and mtime —
    /// and flagged <c>link</c>, because the target is what the user is looking at: a folder of
    /// symlinked videos used to list every one as size 0 with the link's own mtime. A link that leads
    /// nowhere keeps kind "symlink", is flagged <c>broken</c>, and carries the link's own mtime.
    /// Size is the file length (0 for directories); mtime is ISO-8601 ("O") UTC.
    /// </summary>
    private static FileTreeEntry BuildEntry(string path)
    {
        string kind;
        long size = 0;
        FollowedLink followed;

        try
        {
            followed = FollowedLink.Inspect(path);
            if (followed.Broken)
                kind = "symlink";
            else if (followed.IsDirectory)
                kind = "dir";
            else
            {
                kind = "file";
                size = followed.Length;
            }
        }
        catch
        {
            // Entry vanished or is unreadable mid-enumeration; describe it minimally as a file.
            return new FileTreeEntry(Path.GetFileName(path), path, "file", 0, DateTime.UnixEpoch.ToString("O"));
        }

        var mtime = followed.LastWriteTimeUtc.ToString("O");
        return new FileTreeEntry(Path.GetFileName(path), path, kind, size, mtime,
            Link: followed.IsLink, Broken: followed.Broken, LinkTarget: followed.LinkTarget);
    }

    /// <summary>
    /// One live <c>filetree.watch</c>: a <see cref="FileSystemWatcher"/> over a single directory
    /// (non-recursive), the tracker that owns its four event subscriptions, the target client,
    /// and a debounce buffer. Raw FS events are coalesced <b>per path</b> (last event wins) into a
    /// buffer that flushes one <c>filetree.event</c> notification per changed entry after the
    /// debounce window quiesces (or early if the buffer cap is hit), emitted in arrival order.
    /// Disposal stops events first (EnableRaisingEvents = false), then unwinds the tracker, timer,
    /// and watcher.
    ///
    /// Coalescing per path (not per (path, changeType)) means a create+delete of the same path
    /// within one window collapses to the single final state — no "ghost" entry from a
    /// <c>deleted</c> being applied before its <c>created</c>. Flushing in arrival (sequence) order
    /// makes delivery deterministic rather than dependent on Dictionary enumeration order.
    ///
    /// Silent event loss on a faulted client heals: the GUI re-lists every watched directory on
    /// <c>session:reconcile</c> (see filetree.svelte.ts capabilities:listed handler), and an
    /// overflowed watcher pushes an explicit <c>resync</c> (see <see cref="OnError"/>). So even if a
    /// coalesced or dropped event is imperfect, the client's view reconverges on the server truth.
    /// </summary>
    private sealed class WatchRegistration : IDisposable
    {
        // Non-recursive: IncludeSubdirectories = false. Subdirectory watching multiplies events
        // (every nested write fires) and the GUI lazy-loads deeper levels via filetree.list on
        // expand, so a watch maps to exactly one visible directory level.
        private const bool IncludeSubdirectories = false;

        private readonly ServerClient _client;
        private readonly string _sessionId;
        // The directory path exactly as the client requested it (not the OS-resolved full path):
        // the client caches its view under this string, so a resync must name it identically.
        private readonly string _watchedPath;
        private readonly FileSystemWatcher _watcher;
        private readonly EventSubscriptionTracker _tracker = new();
        private readonly Timer _debounceTimer;
        private readonly object _gate = new();

        // Coalesce buffer: last event wins per full path, tagged with a monotonic sequence number so
        // the flush can emit in arrival order. Keyed by path alone (not (path, changeType)) so a
        // burst of events on one file — including a create then delete — collapses to its final
        // state, not to one notification per distinct change type.
        private readonly Dictionary<string, (FileTreeEvent Event, long Seq)> _buffer = new();
        private long _seq;
        private bool _disposed;

        public WatchRegistration(ServerClient client, string path, string sessionId)
        {
            _client = client;
            _sessionId = sessionId;
            _watchedPath = path;
            _debounceTimer = new Timer(CallbackGuard.ForTimer("file tree change flush", m => ServerLog.Log(m), Flush), null, Timeout.Infinite, Timeout.Infinite);

            _watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = IncludeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size,
            };

            // FileSystemWatcher's events are FileSystemEventHandler / RenamedEventHandler /
            // ErrorEventHandler (not EventHandler<T>), so use the back-compat 2-thunk Track overload.
            // Tracker-guarded so Dispose reverses every += — never a bare subscription (see
            // event-subscriptions rule).
            _tracker.Track(() => _watcher.Created += OnChanged, () => _watcher.Created -= OnChanged);
            _tracker.Track(() => _watcher.Changed += OnChanged, () => _watcher.Changed -= OnChanged);
            _tracker.Track(() => _watcher.Deleted += OnChanged, () => _watcher.Deleted -= OnChanged);
            _tracker.Track(() => _watcher.Renamed += OnRenamed, () => _watcher.Renamed -= OnRenamed);
            _tracker.Track(() => _watcher.Error += OnError, () => _watcher.Error -= OnError);

            _watcher.EnableRaisingEvents = true;
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            var changeType = e.ChangeType switch
            {
                WatcherChangeTypes.Created => "created",
                WatcherChangeTypes.Deleted => "deleted",
                _ => "changed",
            };
            Enqueue(new FileTreeEvent(e.FullPath, changeType, OldPath: null, SessionId: _sessionId));
        }

        private void OnRenamed(object sender, RenamedEventArgs e) =>
            Enqueue(new FileTreeEvent(e.FullPath, "renamed", e.OldFullPath, _sessionId));

        /// <summary>
        /// The watcher's internal buffer overflowed (an event storm exceeded InternalBufferSize) or
        /// the watch faulted. Any buffered events are now an incomplete picture, so we drop them and
        /// push a single <c>resync</c> naming the watched directory — the client re-lists it rather
        /// than being silently served a stale tree (fail-fast, no silent event loss).
        /// </summary>
        private void OnError(object sender, ErrorEventArgs e)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _buffer.Clear();
                _buffer[_watchedPath] =
                    (new FileTreeEvent(_watchedPath, "resync", OldPath: null, SessionId: _sessionId), ++_seq);
                _debounceTimer.Change(0, Timeout.Infinite);
            }
        }

        private void Enqueue(FileTreeEvent evt)
        {
            bool flushNow;
            lock (_gate)
            {
                if (_disposed) return;
                // Last event for a path wins; the fresh sequence number moves it to the end of the
                // arrival order so the flush emits create-before-change etc. in the order they landed.
                _buffer[evt.Path] = (evt, ++_seq);
                flushNow = _buffer.Count >= MaxBufferedEvents;
                // Reset the quiet window; fire immediately if the buffer cap is reached.
                _debounceTimer.Change(flushNow ? 0 : DebounceMs, Timeout.Infinite);
            }
        }

        private void Flush()
        {
            FileTreeEvent[] toSend;
            lock (_gate)
            {
                if (_disposed || _buffer.Count == 0) return;
                // Deterministic delivery: order by arrival sequence, not Dictionary enumeration order.
                toSend = _buffer.Values.OrderBy(b => b.Seq).Select(b => b.Event).ToArray();
                _buffer.Clear();
            }

            foreach (var evt in toSend)
            {
                var notification = JsonRpcProtocol.SerializeNotification("filetree.event", evt);
                _ = _client.WriteLineAsync(notification, CancellationToken.None);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _buffer.Clear();
            }

            // Stop new events, then unwind subscriptions, then dispose the timer and watcher.
            try { _watcher.EnableRaisingEvents = false; } catch { }
            _tracker.Dispose();
            _debounceTimer.Dispose();
            _watcher.Dispose();
        }
    }
}
