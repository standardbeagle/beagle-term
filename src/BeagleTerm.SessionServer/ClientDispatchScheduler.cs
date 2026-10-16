using System.Collections.Concurrent;
using BeagleTerm.Terminal;
using G = BeagleTerm.Capabilities.GitCapabilityMethods;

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
    public async Task<bool> RunAsync(string? orderingKey, Func<Task> work, CancellationToken ct,
        Func<ValueTask>? cleanup = null, int retainedChars = 0, Func<Task>? onBusy = null,
        bool bypassExecutionSlot = false)
    {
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
                            await _capacity.Slots.WaitAsync(deadline.Token).ConfigureAwait(false);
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
                if (held >= 2) _capacity.Slots.Release();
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

        _inFlight.TryAdd(task, 0);
        _ = task.ContinueWith(t =>
        {
            _inFlight.TryRemove(t, out _);
            if (orderingKey is null) return;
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
        MaxRetainedChars = maxRetainedChars;
    }

    public SemaphoreSlim Slots { get; }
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

/// <summary>
/// Decides which requests must stay in order relative to each other.
///
/// <para>
/// The key is the STREAM a request acts on, not its method: two <c>process.input</c> frames for
/// the same PTY must not reorder, while the same two for different PTYs have no relationship at
/// all. A request that names no stream — <c>health</c>, a file read — is unordered and runs immediately, which is what keeps a new tab from
/// queueing behind someone else's agent.
/// </para>
/// </summary>
internal static class DispatchOrdering
{
    /// <summary>
    /// Ordering key for a request, or null when it may run concurrently with everything.
    ///
    /// <para>
    /// Null is reserved for families that own no session state at all. Anything that can reach a
    /// session — and therefore a PowerShell runspace, an agent conversation, or a PTY's byte
    /// stream — is always keyed, whether or not the request named its session.
    /// </para>
    /// </summary>
    /// <param name="authenticated">
    /// Pre-auth requests all share one key. Authentication is a state change every later request
    /// reads, so letting it race them would let a method be rejected by an auth check that was
    /// about to pass.
    /// </param>
    /// <param name="indexKeyOfManager">
    /// Maps a live session manager id to the reattach key it was published under, or null
    /// (<see cref="SessionManagerRegistry.IndexKeyOf"/>). A manager's requests chain on that key,
    /// so they are ordered with the <c>sm.connect</c> / <c>sm.stop</c> that name the key rather
    /// than the id.
    /// </param>
    public static string? KeyFor(JsonRpcRequest request, bool authenticated,
        Func<string, string?>? indexKeyOfManager = null)
    {
        if (!authenticated) return "auth";

        var method = request.Method;

        // Agent conversations: one chain per session, so a turn stuck on a rate-limited or
        // unresponsive agent holds up only that conversation.
        if (method.StartsWith("acp.", StringComparison.Ordinal)
            || method.StartsWith("ai.", StringComparison.Ordinal)
            || method.StartsWith("copilot.", StringComparison.Ordinal))
        {
            return Scoped(method, request.GetStringParam("sessionId"));
        }

        // A spawn names no process — it creates one — so it used to fall to "process:<default>",
        // and the GUI bridge is ONE client for every desktop: a spawn parked behind another
        // manager's slow work (a provider that takes seconds to start a child, a process gate held
        // by a 10s StopAsync) stalled every new tile in every desktop. Spawns into one manager
        // stay ordered against each other and against that manager's process list; spawns into
        // different managers no longer wait on each other.
        if (method is "process.spawn" or "process.list")
            return "process-sm:" + (request.GetStringParam("sessionManagerId") ?? "<default>");

        // A one-shot command (`process.run`) owns no stream and no session state: it runs a child to
        // completion and returns its output. Unordered, like the other stateless reads below,
        // rather than queued on the default chain behind a spawn for up to its 30s run timeout.
        if (method == "process.run")
            return null;

        // PTY / pipe byte streams and their geometry: input order IS the user's typing.
        if (method.StartsWith("process.", StringComparison.Ordinal))
            return Scoped(method, request.GetStringParam("processId"));

        if (method.StartsWith("session.", StringComparison.Ordinal))
            return Scoped(method, request.GetStringParam("sessionId"));

        if (method == "sm.stop"
            && request.GetStringParam("processId") is { Length: > 0 } processId)
            return "process:" + processId;

        // sm.connect and a key-addressed sm.stop act on a REATTACH KEY, which is also what every
        // request for the manager published under it resolves to (ManagerChain): connect, stop,
        // disconnect, exec and the rest for one desktop are one chain. Keyed on the client's
        // default chain instead, a stop could overtake a connect still queued for its key — found
        // nothing, deleted the key's transcript, answered found:false — and the connect then
        // built a runspace for a desktop whose layout was gone; and every desktop's cold connect
        // (the GUI bridge is ONE client) waited for every other desktop's.
        if (method == "sm.connect")
            return KeyChain(SessionManagerRegistry.IndexKeyFor(
                request.GetStringParam("sessionKey"), request.GetStringParam("connectionUri")));

        if (method == "sm.stop"
            && request.GetStringParam("sessionKey") is { Length: > 0 } sessionKey)
            return KeyChain(SessionManagerRegistry.IndexKeyFor(sessionKey, null));

        // A session manager's runspace: two execs submitted in order must run in that order, and
        // nothing may touch one runspace concurrently. ps.* and sm.* drive the same runspace and
        // the same command queue, so they are ONE chain per manager, not one per method family.
        // An absent id here is the client's default session — still a stream, so still ordered.
        // A new tab's sm.connect is kept clear of a stuck agent not by being unordered, but by
        // being a different family from acp.*/copilot.*/ai.*, which is what the original hang was
        // about.
        if (method.StartsWith("sm.", StringComparison.Ordinal)
            || method.StartsWith("ps.", StringComparison.Ordinal))
        {
            return ManagerChain(
                request.GetStringParam("sessionId") ?? request.GetStringParam("sessionManagerId"),
                indexKeyOfManager);
        }

        // A database connection is a stream too. DbRpcHandler keeps one SqliteConnection per
        // connectionId and SqliteConnection is not thread-safe: two queries racing on it
        // corrupt each other's state, and one query's timeout `sqlite3_interrupt`s whichever
        // statement the OTHER is running. db.connect names no connection yet, so it and any
        // request that omits the id share the client's default chain (see Scoped) rather than
        // running unordered.
        //
        // The cost of that choice, stated so it is not rediscovered: EVERY db.* request without
        // a connectionId — db.connect included — serialises on the one default key, so a slow
        // query on an unnamed connection delays a new db.connect from the same client until it
        // finishes. Safe (nothing races a SqliteConnection), and bounded by the query timeout.
        // A client that wants connects to overtake queries names its connections.
        //
        // db.connect is ALWAYS the default chain, whatever it carries: it opens a connection,
        // it does not use one, so a connectionId on it is noise — and honouring that noise gave
        // each such connect its own chain, running N connects in parallel against the
        // per-client cap. (DbRpcHandler reserves the cap slot atomically as well, so the cap
        // holds either way; this keeps connects ordered, as documented above.)
        if (method == BeagleTerm.Capabilities.DbCapabilityMethods.Connect)
            return Scoped(method, null);
        if (method.StartsWith("db.", StringComparison.Ordinal))
            return Scoped(method, request.GetStringParam("connectionId"));

        // watch/unwatch mutate the handler's per-client watch table: a fast expand/collapse
        // sends watch then unwatch, and unwatch running FIRST leaks the watcher until the
        // client disconnects — eating the 64-per-client cap until live updates stop. One chain
        // per (session, path) keeps the pair ordered.
        if (method is "filetree.watch" or "filetree.unwatch")
            return "filetree-watch:" + (request.GetStringParam("sessionId") ?? "")
                + ":" + (request.GetStringParam("path") ?? "");

        // net.watch/net.unwatch mutate the handler's one-poller-per-client table: a watch then an
        // immediate unwatch must apply in that order, or the poller the unwatch missed lives until
        // the client disconnects. One chain (the scheduler is already per client). net.listeners is
        // a stateless snapshot and stays unordered.
        if (method is "net.watch" or "net.unwatch")
            return "net-watch";

        // Mutating git operations serialize per worktree: stage-then-commit issued together must
        // not race (index.lock, or the commit landing before the stage it should include). Reads
        // stay unordered — they own no state.
        if (method.StartsWith("git.", StringComparison.Ordinal) && MutatingGit(method))
            return "git:" + (request.GetStringParam("cwd") ?? "<default>");

        // A write is a mutation of one file, so two of them to one path must land in the order they
        // were sent: unordered, a quick save-then-save (an editor's autosave beside an explicit
        // save) could run the older content last, and the file kept the edit the user had already
        // superseded. Keyed by the RESOLVED path, exactly as file.write resolves it, so `a.txt`
        // relative to /home/u and `/home/u/a.txt` are one chain; writes to different files stay
        // concurrent.
        if (method == "file.write")
            return "file:" + FileWriteKey(request.GetStringParam("path"), request.GetStringParam("cwd"));

        // file.* reads, filetree.* (reads), git.* reads, net.*, capabilities.*, health: independent
        // reads and one-shot actions. They own no stream, so ordering them buys nothing and
        // costs latency.
        return null;
    }

    private static string FileWriteKey(string? path, string? cwd)
    {
        if (string.IsNullOrEmpty(path)) return "<none>";
        string resolved;
        // A path the handler will refuse (traversal, an escape) still gets a deterministic key:
        // its own text. It is refused either way; it only has to stay ordered with its twins.
        try { resolved = FileRpcHandler.ResolveRemotePath(path, cwd); }
        catch (Exception) { resolved = path; }
        // One file, one chain, on a case-insensitive filesystem too.
        return OperatingSystem.IsWindows() ? resolved.ToUpperInvariant() : resolved;
    }

    private static bool MutatingGit(string method) => method is
        G.Stage or G.Unstage or G.StageHunk or G.Commit
        or G.StashPush or G.StashPop or G.StashDrop or G.StashApply
        or G.TagCreate or G.TagDelete
        or G.BisectStart or G.BisectGood or G.BisectBad or G.BisectSkip or G.BisectReset
        or G.Push or G.Pull or G.Fetch
        or G.Merge or G.MergeAbort or G.MergeContinue
        or G.Rebase or G.RebaseContinue or G.RebaseAbort or G.RebaseSkip or G.RebaseEditTodo
        or G.CherryPick or G.CherryPickAbort or G.CherryPickContinue
        or G.ResolveFile or G.CheckoutConflict;

    /// <summary>
    /// Interactive byte-stream traffic: keystrokes and resizes for a PTY or pipe. These are
    /// always notifications and always cheap, and losing one is user-visible corruption — a
    /// dropped keystroke, a missed resize — with no error reply to surface (a notification has
    /// no id). A client whose 32 execution slots are all held by slow requests (file.serve
    /// waiting on its byte budget, sm.stop, acp.create) still has its typing delivered: these
    /// bypass the execution-slot wait entirely, bounded as ever by the pending queues and by
    /// their own ordering chain.
    /// </summary>
    public static bool IsByteStreamInput(string method) =>
        method is "session.input" or "process.input" or "session.resize" or "process.resize";

    /// <summary>
    /// Namespaces the key by method family so the same id in two id-spaces cannot share a chain.
    ///
    /// <para>
    /// A MISSING id does not mean "no stream" — it means the client's default one. Handlers
    /// across <c>ps.*</c> and <c>sm.*</c> resolve an absent <c>sessionId</c> to
    /// <c>client.Id</c> and then touch that session's runspace, which is not reentrant. Reading
    /// the absence as "unordered" therefore let two calls onto one runspace concurrently, and
    /// PowerShell answered with the exception the client sees as
    /// <c>ps.resolveCommand failed: Internal error</c>. Inferring identity from a missing
    /// argument is the same mistake in the daemon that it was in the client.
    /// </para>
    /// </summary>
    /// <summary>The chain of a reattach key (<see cref="SessionManagerRegistry.IndexKeyFor"/>).</summary>
    private static string KeyChain(string indexKey) => "sm-key:" + indexKey;

    /// <summary>
    /// The chain of a session manager: its reattach key's when it was published under one, so a
    /// connect or stop naming the key and a request naming the id are ordered together; its own
    /// id's otherwise; the client's default session's when no id is given.
    /// </summary>
    private static string ManagerChain(string? managerId, Func<string, string?>? indexKeyOfManager)
    {
        if (string.IsNullOrEmpty(managerId)) return "sm:<default>";
        return indexKeyOfManager?.Invoke(managerId) is { Length: > 0 } indexKey
            ? KeyChain(indexKey)
            : "sm:" + managerId;
    }

    private static string Scoped(string method, string? id)
    {
        var dot = method.IndexOf('.');
        var family = dot > 0 ? method[..dot] : method;
        // The scheduler is already per-client, so one sentinel names "this client's default
        // session" without needing the client id itself.
        return family + ":" + (string.IsNullOrEmpty(id) ? "<default>" : id);
    }
}
