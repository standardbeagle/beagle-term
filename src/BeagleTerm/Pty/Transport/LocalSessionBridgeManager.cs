using System.Collections.Concurrent;
using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Manages the single local SessionServer bridge. Implements ISessionBridgeManager
/// so local sessions can be routed through the bridge using the same BridgeSessionContext
/// pattern as workspace and WSL sessions.
/// </summary>
public sealed partial class LocalSessionBridgeManager : ISessionBridgeManager, IDisposable
{
    /// <summary>The one connection key this manager owns: a local config's own key.</summary>
    internal const string LocalKey = TransportConfig.LocalConnectionKey;

    /// <summary>
    /// Bounded, deliberately short. The local daemon is either on this machine or it is not:
    /// there is no VPN to come back, and the reconnect-or-spawn attempt itself already covers the
    /// "it restarted" case. ~10s total (1s + 3s + 6s) beats the remote ramp's 13 minutes, which
    /// would leave every local terminal frozen with no verdict.
    /// </summary>
    private const int MaxReconnectAttempts = 3;

    private static readonly int[] DefaultBackoffMs = [1_000, 3_000, 6_000];

    /// <summary>Backoff schedule; overridden by tests so the loop does not sleep 10s.</summary>
    internal int[] BackoffMs { get; set; } = DefaultBackoffMs;

    /// <summary>
    /// Builds a bridge for the initial connect AND for every reconnect attempt. Production is
    /// <see cref="LocalSessionBridge.TryCreateAsync"/> — the reconnect-or-spawn path (discovery
    /// file → connect to the surviving daemon → spawn a fresh one under the spawn lock), which is
    /// exactly what a reconnect wants: a daemon that merely restarted is REJOINED, not duplicated.
    /// Tests replace it.
    /// </summary>
    internal Func<CancellationToken, Task<ISessionBridge?>>? BridgeFactory { get; set; }

    /// <summary>
    /// Attach-only: the production factory connects to a running daemon and never starts one
    /// (<see cref="LocalSessionBridge.TryAttachAsync"/>); with none running, a request fails with
    /// <see cref="LocalDaemonNotRunningException"/>. Set by a backend that must not start the daemon where it runs
    /// (the web host in session 0 or elevated, <see cref="LocalDaemonPlacement"/>).
    /// </summary>
    public bool AttachOnly { get; init; }

    /// <summary>
    /// How often a server may be lost before this manager stops starting another: a server that goes down soon after
    /// every start (a damaged install, security software ending it, state it cannot read) was started again about once a
    /// second, for as long as the window was open, with nothing said. This many losses within
    /// <see cref="RestartWindow"/> and it is left stopped and said so, until the user asks
    /// (<see cref="TriggerReconnect"/>) or <see cref="RestartCoolDown"/> has passed.
    /// </summary>
    internal const int MaxRestarts = 5;
    internal static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan RestartCoolDown = TimeSpan.FromMinutes(10);

    /// <summary>The clock the restart bound is measured on. Settable for tests.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    private readonly object _lossLock = new();
    private readonly Queue<long> _losses = new();
    private long? _leftStoppedAt;

    /// <summary>Servers are no longer started by this manager: the last ones kept stopping.</summary>
    internal bool KeepsStopping
    {
        get
        {
            lock (_lossLock)
            {
                if (_leftStoppedAt is { } at && Clock.GetElapsedTime(at) >= RestartCoolDown) ForgetLossesLocked();
                return _leftStoppedAt is not null;
            }
        }
    }

    /// <summary>Counts a lost server. True when it is one too many, and no other is to be started by itself.</summary>
    private bool NoteLoss()
    {
        lock (_lossLock)
        {
            var now = Clock.GetTimestamp();
            while (_losses.TryPeek(out var oldest) && Clock.GetElapsedTime(oldest, now) > RestartWindow) _losses.Dequeue();
            _losses.Enqueue(now);
            if (_losses.Count < MaxRestarts) return false;
            _leftStoppedAt ??= now;
            return true;
        }
    }

    private void ForgetLosses() { lock (_lossLock) ForgetLossesLocked(); }

    private void ForgetLossesLocked()
    {
        _losses.Clear();
        _leftStoppedAt = null;
    }

    /// <summary>
    /// "Start it again" (or Reconnect on a local tab): the user asked, so the restart bound starts over and a reconnect
    /// runs at once. With a live bridge there is nothing to do but say so. Always this manager's for its own key.
    /// </summary>
    public bool TriggerReconnect(string connectionKey)
    {
        if (!string.Equals(connectionKey, LocalKey, StringComparison.Ordinal) || Volatile.Read(ref _disposed) == 1) return false;
        ForgetLosses();
        bool live;
        lock (_sayLock)
        {
            live = IsAvailable;
            // What replaces the lost bridge is announced whoever builds it, as after any drop.
            if (!live) _dropPending = true;
            _toSay.Enqueue(() => RaiseState(live ? ConnectionStateKind.Connected : ConnectionStateKind.Reconnecting));
        }
        Say();
        if (live) return true;
        StartReconnect(LocalKey, new IOException("Local session server not running"), immediately: true);
        return true;
    }

    /// <summary>Where this manager's log lines go; tests capture them.</summary>
    internal Action<string> Log { get; set; } = m => DiagnosticLog.Log(m);

    /// <summary>
    /// The holder of the local socket this process refused to use (an elevated daemon, or one it cannot identify),
    /// or null. Cleared by a successful connect. What the window's banner shows (<c>connection:localHolder</c>).
    /// </summary>
    internal LocalDaemonHolder? RefusedHolder => Volatile.Read(ref _refusedHolder);

    private LocalDaemonHolder? _refusedHolder;
    private LocalDaemonHeldElsewhereException? _lastRefusal;

    // The holder last written to the log, by key: the refusal is logged once per holder, not on every retry.
    private string? _loggedHolderKey;
    private string? _loggedOtherSessionKey;

    /// <summary>
    /// Raised when the refused holder changes: a new one (the banner appears) or none (a connect succeeded, it goes).
    /// Once per change, never per retry.
    /// </summary>
    internal event EventHandler<LocalDaemonHolder?>? RefusedHolderChanged;

    private ISessionBridge? _bridge;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private int _disposed;

    // One reconnect loop per key, published-then-released so two concurrent losses cannot each
    // start one (same shape as RemoteConnectionManagerBase.StartReconnect). The CTS registry is
    // removed BY VALUE in the loop's finally: a by-key removal would evict a successor loop that
    // had already replaced this one.
    private readonly ConcurrentDictionary<string, Task> _reconnectTasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    // Loops that are ending (about to publish, or raising their success events) and whose task has not
    // completed yet. A drop from there on (the new bridge dies while BridgeReconnected subscribers are
    // re-attaching, or sooner) would otherwise find that finishing task, conclude a loop was
    // already running, and start none: a lost wakeup, and that key never reconnects again.
    private readonly ConcurrentDictionary<Task, byte> _finishingReconnects = new();
    private readonly CancellationTokenSource _disposeCts = new();

    /// <summary>
    /// Instance id of the daemon we lost, captured before the dead bridge is dropped, so a
    /// successful reconnect can say whether it landed on the SAME daemon or a restarted one.
    /// </summary>
    private string? _lostDaemonInstanceId;

    /// <summary>
    /// True while a LIVE bridge has been dropped and no replacement has been announced yet. Under
    /// <see cref="_sayLock"/>. Whoever
    /// publishes the replacement — the reconnect loop OR an RPC that went through
    /// <see cref="TryInitializeAsync"/> during the loop's backoff — claims it (<see cref="AnnounceIfOwed"/>) and
    /// raises <see cref="BridgeReconnected"/>, so the restart is surfaced exactly once no matter
    /// who built the bridge. Before this, an RPC that won the race published silently and the loop,
    /// losing its CAS, returned without raising anything: the daemon restart was never surfaced.
    /// </summary>
    private bool _dropPending;

    /// <summary>
    /// What the window is still to be told about the connection, in the order it happened. A loss is queued in the
    /// step that takes the bridge away, a replacement only while it is still the published bridge, both under
    /// <see cref="_sayLock"/>, and one thread at a time tells (<see cref="Say"/>). Each thread used to raise its own events: a server lost while a reconnect
    /// was about to say "connected" had its "left stopped" told first, and the window kept showing a connection.
    /// Model: tests/Statewalk/models/checked/local-connection-said-in-order.kdl.
    /// </summary>
    private readonly Queue<Action> _toSay = new();
    private readonly Lock _sayLock = new();
    private bool _saying;

    /// <summary>
    /// Tells what is queued. Never call it under a lock: the listeners run here. If another thread is telling already (or this
    /// one, from inside a listener), that one tells the rest, so what was queued may be told after this returns.
    /// </summary>
    private void Say()
    {
        lock (_sayLock)
        {
            if (_saying) return;
            _saying = true;
        }
        while (true)
        {
            Action? next;
            lock (_sayLock)
            {
                if (!_toSay.TryDequeue(out next))
                {
                    _saying = false;
                    return;
                }
            }
            // A listener that fails must not keep the others from the rest.
            try { next(); }
            catch (Exception ex) { DiagnosticLog.Log($"[LocalSessionBridgeManager] A listener to the connection's state failed: {ex}"); }
        }
    }

    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;
    public event EventHandler<SessionBridgeConnectedEventArgs>? BridgeConnected;

    /// <summary>
    /// Fired when a LIVE bridge is dropped, before the reconnect loop starts. The remote managers
    /// report this as their <c>reconnecting</c> connection state; local must too, or the frontend's
    /// reconnect tracker never sees the key lost and never rebinds it after the daemon respawns.
    /// </summary>
    public event EventHandler<SessionBridgeDroppedEventArgs>? BridgeDropped;

    /// <summary>
    /// The local daemon's connection state, in the vocabulary the remote managers use: a dropped
    /// bridge is <c>Reconnecting</c>, a replacement is <c>Connected</c>, an exhausted reconnect is
    /// <c>Failed</c>. Raised here so the local daemon is one more manager to a subscriber — this
    /// translation used to live in <c>EventBridge</c> as a third, hand-written copy of the
    /// forwarder it already had for SSH and for WSL.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    // Allowlisted text only: the raw exception (socket paths, spawn command lines) stays in the
    // log, exactly as the remote managers do it.
    private void RaiseState(ConnectionStateKind state, Exception? cause = null)
        => ConnectionStateChanged?.Invoke(this, new ConnectionStateChangedEventArgs(
            LocalKey, state, error: cause is null ? null : ErrorSanitizer.ForClient(cause)));

    /// <summary>
    /// True when a local bridge has been successfully created and is available.
    /// </summary>
    public bool IsAvailable => Volatile.Read(ref _bridge) is not null;

    public ISessionBridge? CurrentBridge => Volatile.Read(ref _bridge);

    /// <summary>
    /// Attempts to start the local SessionServer and create the bridge.
    /// Returns true on success, false if the server could not be started.
    /// </summary>
    public async Task<bool> TryInitializeAsync(CancellationToken ct = default)
    {
        for (var tries = 1; ; tries++)
        {
            var (available, lost) = await InitializeOnceAsync(ct);
            if (lost is null) return available;
            // Outside the create lock: the loss is announced, and starts a reconnect that needs a bridge of its own.
            OnBridgeDisconnected(lost, LostBeforeHeard());
            if (tries == MaxReconnectAttempts) return false;
        }
    }

    /// <summary>
    /// A server lost between answering the connect and this manager listening to its bridge. Its loss was raised to
    /// nobody, or before the bridge was the published one: the window then kept a dead bridge for good, every request on
    /// it failed, and "Restart it" found no process to end.
    /// </summary>
    private static TransportDisconnectedEventArgs LostBeforeHeard() => new("the local session server went away as it was connected");

    /// <summary>One attempt. <c>Lost</c> is the bridge it published, when that one had already ended.</summary>
    private async Task<(bool Available, ISessionBridge? Lost)> InitializeOnceAsync(CancellationToken ct)
    {
        ISessionBridge? announce = null;
        await _createLock.WaitAsync(ct);
        try
        {
            if (_bridge is not null)
                return (true, null);

            var bridge = await CreateBridgeAsync(ct);
            if (bridge is null)
            {
                // Null is "no daemon and none could be spawned": the binary is not next to the app, which is the
                // one case CreateBridge reports by returning nothing (attach-only waits are told apart above it).
                if (!AttachOnly && LocalSessionBridge.FindServerBinary() is null)
                    Volatile.Write(ref _lastStartFailure, LocalServerUnavailableException.BinaryMissing());
                return (false, null);
            }
            Volatile.Write(ref _lastStartFailure, null);

            bridge.Disconnected += OnBridgeDisconnected;
            // CAS, not assignment: a reconnect loop may be publishing concurrently. Whoever loses
            // releases its bridge rather than orphaning the published one.
            if (Interlocked.CompareExchange(ref _bridge, bridge, null) is not null)
            {
                bridge.Disconnected -= OnBridgeDisconnected;
                bridge.Dispose();
                return (true, null);
            }
            if (bridge.IsClosed) return (false, bridge);

            DiagnosticLog.Log("[LocalSessionBridgeManager] Local bridge initialized");
            NoteConnected(bridge);

            announce = bridge;
            return (true, null);
        }
        catch (LocalDaemonHeldElsewhereException held)
        {
            NoteRefused(held);
            return (false, null);
        }
        catch (LocalDaemonNotRunningException)
        {
            return (false, null); // attach-only and nothing to attach to yet: the caller waits, and says so on its pages
        }
        catch (LocalServerUnavailableException stopped) when (KeepsStopping)
        {
            // Every request of the window asks while it is left stopped; NoteLoss logged why, once.
            Volatile.Write(ref _lastStartFailure, stopped);
            return (false, null);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridgeManager] Initialization failed: {ex}");
            if (ex is LocalDaemonNotAnsweringException silent) SetNotAnswering(new Silent(silent.Pid));
            // A request that stopped waiting while the server waits too: what it waits for is the answer.
            Volatile.Write(ref _lastStartFailure, ex is OperationCanceledException && ServerStart.Problem is { } waits
                ? LocalServerUnavailableException.Because(waits) : LocalServerUnavailableException.From(ex));
            return (false, null);
        }
        finally
        {
            _createLock.Release();
            // Raised OUTSIDE the create lock: a handler whose fresh bridge dies again re-enters
            // GetOrCreateBridgeAsync → TryInitializeAsync, and SemaphoreSlim is not reentrant.
            if (announce is not null)
                AnnounceIfOwed(announce, "an on-demand connect");
        }
    }

    /// <summary>
    /// Tells that <paramref name="bridge"/> replaces a dropped one, if nobody has yet: the reconnect loop and an on-demand
    /// connect both ask, and exactly one of them tells. A bridge that is lost already is not the way back: the
    /// announcement is for the one that replaces it.
    /// </summary>
    private void AnnounceIfOwed(ISessionBridge bridge, string by)
    {
        lock (_sayLock)
        {
            if (!ReferenceEquals(Volatile.Read(ref _bridge), bridge) || !_dropPending) return;
            _dropPending = false;
            _toSay.Enqueue(() => AnnounceReconnected(bridge, by));
        }
        Say();
    }

    private void AnnounceReconnected(ISessionBridge bridge, string by)
    {
        var newInstance = (bridge as LocalSessionBridge)?.DaemonInstanceId;
        DiagnosticLog.Log(
            $"[LocalSessionBridgeManager] Reconnected to {LocalKey} via {by} " +
            $"(lost daemon instance {_lostDaemonInstanceId ?? "unknown"}, " +
            $"now {newInstance ?? "unknown"}" +
            (_lostDaemonInstanceId is not null && newInstance is not null
                && !string.Equals(_lostDaemonInstanceId, newInstance, StringComparison.Ordinal)
                ? " — a different daemon: a live upgrade or a restart, which the reconnect report decides from its lineage)"
                : ")"));

        RaiseState(ConnectionStateKind.Connected);
        // Lost while it waited its turn: nobody is handed a dead bridge. Its loss is queued, and what replaces it is told.
        if (ReferenceEquals(Volatile.Read(ref _bridge), bridge))
            BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(LocalKey, bridge));
    }

    public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(LocalSessionBridgeManager));

        var bridge = Volatile.Read(ref _bridge);
        if (bridge is not null)
            return bridge;

        // Get-OR-CREATE: actually create the bridge if absent (matches the WSL/Workspace
        // manager contract). Previously this threw, so the first local session failed unless
        // someone had separately called TryInitializeAsync.
        if (await TryInitializeAsync(ct))
        {
            bridge = Volatile.Read(ref _bridge);
            if (bridge is not null)
                return bridge;
        }

        // Said for the user when there is something to say: the holder it refused, or (attach-only) that BeagleTerm
        // is not running yet. Both messages are composed for the client (ErrorSanitizer allowlists the types).
        if (RefusedHolder is not null && Volatile.Read(ref _lastRefusal) is { } refusal)
            throw new LocalDaemonHeldElsewhereException(refusal.Holder, refusal.Verdict);
        if (AttachOnly)
            throw new LocalDaemonNotRunningException();
        // Which part failed and what to do, never the bare "not available" this used to say.
        throw Volatile.Read(ref _lastStartFailure) ?? LocalServerUnavailableException.From(null);
    }

    /// <summary>The server this window is starting, for <c>LocalServerBar</c>. Settable for tests.</summary>
    internal LocalServerStart ServerStart { get; set; } = LocalSessionBridge.Starts;

    /// <summary>"Restart it" for a server that has been starting too long: ends that one and starts another. Null, or why not.</summary>
    internal string? RestartStarting()
    {
        if (ServerStart.EndAtTheUsersRequest() is { } why) return why;
        Log("[LocalSessionBridgeManager] Ended a session server that had not answered yet, at the user's request; starting another");
        TriggerReconnect(LocalKey);
        return null;
    }

    /// <summary>Why the last attempt to start or reach the local session server failed, for the user.</summary>
    private LocalServerUnavailableException? _lastStartFailure;

    public bool CanReportConnectedBridge => true;

    /// <summary>The published bridge, if any. Never starts or rejoins a daemon.</summary>
    public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => Volatile.Read(ref _bridge);

    public void RemoveBridge(TransportConfig config)
    {
        // A deliberate removal is not a drop; the next initialize is a fresh connect.
        ISessionBridge? bridge;
        lock (_sayLock)
        {
            _dropPending = false;
            bridge = Interlocked.Exchange(ref _bridge, null);
        }
        if (bridge is not null)
        {
            bridge.Disconnected -= OnBridgeDisconnected;
            bridge.Dispose();
        }
    }

    /// <summary>
    /// Bridge loss is the START of a reconnect, not its verdict.
    ///
    /// <para>This used to drop the bridge and fire <see cref="BridgeReconnectFailed"/> immediately
    /// — reporting exhaustion without ever attempting anything, so <see cref="BridgeReconnected"/>
    /// could not fire and the WorkspacePtyTransport reattach path (and the EventBridge "connected"
    /// state) had no trigger. Every local session was declared unrecoverable the instant the
    /// daemon blinked, while the very next RPC quietly spawned a fresh daemon behind the user's
    /// back.</para>
    /// </summary>
    private void OnBridgeDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        DiagnosticLog.Log($"[LocalSessionBridgeManager] Bridge disconnected: {e.Reason}");

        // Drop by REFERENCE: a late Disconnected from an already-replaced bridge must not evict
        // the live one a reconnect just published.
        var dead = sender as ISessionBridge;
        ISessionBridge? removed;
        bool stale;
        bool disposed;
        LocalServerUnavailableException? stopped = null;
        lock (_sayLock)
        {
            var current = Volatile.Read(ref _bridge);
            stale = dead is not null && !ReferenceEquals(current, dead);
            removed = stale ? null : Interlocked.CompareExchange(ref _bridge, null, current);
            if (removed is not null)
            {
                _lostDaemonInstanceId = (removed as LocalSessionBridge)?.DaemonInstanceId;
                _dropPending = true;
            }
            disposed = Volatile.Read(ref _disposed) == 1;
            // One loss can be reported twice, by the bridge itself and by the connect that found it closed. Whoever
            // took it out goes on; counted twice, a single crash would use up two of the restarts.
            if (!stale && !disposed && (dead is null || removed is not null))
            {
                // A live bridge is gone and recovery is starting: the key is told lost BEFORE any successful
                // reconnect, so a listener can tell that reconnect from a first connect.
                _toSay.Enqueue(() =>
                {
                    RaiseState(ConnectionStateKind.Reconnecting, e.Exception);
                    BridgeDropped?.Invoke(this, new SessionBridgeDroppedEventArgs(LocalKey, e.Exception));
                });
                if (NoteLoss())
                {
                    stopped = LocalServerUnavailableException.KeepsStopping(MaxRestarts, RestartWindow);
                    Volatile.Write(ref _lastStartFailure, stopped);
                    SayFailedLocked(LocalKey, stopped);
                }
            }
        }

        if (stale)
        {
            dead!.Disconnected -= OnBridgeDisconnected;
            dead.Dispose();
            return; // stale bridge; the live one is fine
        }
        if (removed is not null)
        {
            removed.Disconnected -= OnBridgeDisconnected;
            removed.Dispose();
        }
        else if (dead is not null) return; // Dispose or RemoveBridge took it
        if (disposed) return;

        SetNotAnswering(null); // gone, which is not the same as silent: the reconnect says the rest
        if (stopped is not null)
            Log($"[LocalSessionBridgeManager] The local session server was lost {MaxRestarts} times within " +
                $"{RestartWindow.TotalMinutes:0} minutes; not starting another by itself for {RestartCoolDown.TotalMinutes:0} minutes");
        Say();
        if (stopped is null) StartReconnect(LocalKey, e.Exception ?? new IOException("Local bridge disconnected"));
    }

    /// <summary>Queues that the connection is given up. Under <see cref="_sayLock"/>.</summary>
    private void SayFailedLocked(string key, Exception why) => _toSay.Enqueue(() =>
    {
        RaiseState(ConnectionStateKind.Failed, why);
        BridgeReconnectFailed?.Invoke(this, new SessionBridgeReconnectFailedEventArgs(key, why));
    });

    private Task<ISessionBridge?> CreateBridgeAsync(CancellationToken ct)
    {
        // Every request would otherwise start one more: the bound holds for them too, not only for the reconnect loop.
        if (KeepsStopping) throw LocalServerUnavailableException.KeepsStopping(MaxRestarts, RestartWindow);
        return BridgeFactory is { } factory ? factory(ct) : CreateLocalBridgeAsync(ct);
    }

    private async Task<ISessionBridge?> CreateLocalBridgeAsync(CancellationToken ct)
    {
        if (!AttachOnly) return await LocalSessionBridge.TryCreateAsync(ct).ConfigureAwait(false);
        return await LocalSessionBridge.TryAttachAsync(ct).ConfigureAwait(false)
            ?? throw new LocalDaemonNotRunningException();
    }

    /// <summary>
    /// A refusal: logged once per holder with everything that identifies it (pid, session, elevation), and the
    /// banner raised once. The window used to log "Lost the spawn race" / "could not be discovered or reached" every
    /// ~13s for as long as it ran, and show nothing at all.
    /// </summary>
    private void NoteRefused(LocalDaemonHeldElsewhereException held)
    {
        var holder = held.Holder;
        if (!string.Equals(Interlocked.Exchange(ref _loggedHolderKey, holder.Key), holder.Key, StringComparison.Ordinal))
        {
            var self = LocalProcessIdentity.Current();
            Log($"[LocalSessionBridgeManager] The local session server socket is held by a daemon this process will not use " +
                $"({held.Verdict}): {holder.Describe()}; socket {holder.SocketPath}. This process: session " +
                $"{self.SessionId?.ToString() ?? "n/a"}, elevated: {(self.Elevated ? "yes" : "no")}. " +
                "Offering to stop it and start fresh; not logged again for this holder.");
        }
        Volatile.Write(ref _lastRefusal, held);
        var prior = Interlocked.Exchange(ref _refusedHolder, holder);
        if (prior is null || prior.Key != holder.Key)
            RefusedHolderChanged?.Invoke(this, holder);
    }

    private void NoteConnected(ISessionBridge bridge)
    {
        SetNotAnswering(null);
        ServerStart.Served();
        _ = WatchAnsweringAsync(bridge, _disposeCts.Token);
        CheckForOlderDaemon(bridge);
        Volatile.Write(ref _loggedHolderKey, null);
        if (Interlocked.Exchange(ref _refusedHolder, null) is not null)
            RefusedHolderChanged?.Invoke(this, null);
        if ((bridge as LocalSessionBridge)?.AttachedHolder is { } other
            && !string.Equals(Interlocked.Exchange(ref _loggedOtherSessionKey, other.Key), other.Key, StringComparison.Ordinal))
        {
            Log($"[LocalSessionBridgeManager] Attached to a local session server in another Windows session ({other.Describe()}); " +
                "its terminals run in that session.");
        }
        // Last, and a listener's fault is not the connection's.
        try { BridgeConnected?.Invoke(this, new SessionBridgeConnectedEventArgs(new LocalTransportConfig(), bridge)); }
        catch (Exception ex) { Log($"[LocalSessionBridgeManager] A BridgeConnected listener failed: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// "Stop it and start fresh": asks the refused holder to shut down over its socket (<c>server.shutdown</c> — the
    /// one way to reach a daemon this process can neither see nor kill), then kills it if it is ours to kill, then
    /// connects (starting this process's own daemon). The pid in the request must be the holder's: a click on a stale
    /// banner stops nothing. Returns what happened, in words for the user.
    /// </summary>
    public async Task<LocalHolderStopOutcome> StopRefusedHolderAndStartFreshAsync(int? expectedPid, CancellationToken ct)
    {
        if (RefusedHolder is not { } holder)
            return new(true, "Nothing holds the socket any more.", await TryInitializeAsync(ct).ConfigureAwait(false));
        if (holder.Pid != expectedPid)
            return new(false, "The session server changed since this was shown; look again.", false);

        var stopped = await Task.Run(() =>
        {
            if (BeagleTerm.Utilities.LocalServerDiscovery.RequestShutdownAt(holder.SocketPath,
                    "replaced by the BeagleTerm window (it could not use this session server)", TimeSpan.FromSeconds(10)))
                return true;
            if (holder.Pid is not { } pid) return false;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                return p.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }, ct).ConfigureAwait(false);

        Log($"[LocalSessionBridgeManager] Stop requested for the refused holder ({holder.Describe()}): " +
            (stopped ? "it stopped" : "it did not stop"));
        if (!stopped)
            return new(false, holder.Elevated is false
                ? "It did not stop. End it in Task Manager, then try again."
                : "It did not stop, and it runs elevated: end it from an administrator prompt or Task Manager (as administrator), then try again.",
                false);

        Volatile.Write(ref _refusedHolder, null);
        var connected = await TryInitializeAsync(ct).ConfigureAwait(false);
        if (connected) return new(true, "Stopped it; BeagleTerm started its own session server.", true);
        return new(true, "Stopped it, but the new session server did not start. See the diagnostic log.", false);
    }

    /// <summary>
    /// Starts the reconnect loop for <paramref name="key"/> unless one already owns it. The loop
    /// is built, published, and only THEN released, so two concurrent losses cannot both conclude
    /// "no loop is running" and start one.
    /// </summary>
    private void StartReconnect(string key, Exception cause, bool immediately = false)
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? self = null;
        self = RunReleasedLoopAsync();

        while (true)
        {
            if (_reconnectTasks.TryAdd(key, self))
            {
                release.TrySetResult(true);
                return;
            }

            if (_reconnectTasks.TryGetValue(key, out var existing)
                && !existing.IsCompleted
                && !_finishingReconnects.ContainsKey(existing))
            {
                // Still registered AFTER it was seen not finishing, or it is no proof: a loop ending in between left both
                // registries before the second read, and this loss was left to a loop that was gone. An ending loop
                // leaves the registry before it drops its finishing mark, so one still here is not on its way out.
                if (_reconnectTasks.TryGetValue(key, out var still) && ReferenceEquals(still, existing))
                {
                    release.TrySetResult(false); // a live loop owns this key
                    return;
                }
                continue;
            }

            if (existing is not null)
                ((ICollection<KeyValuePair<string, Task>>)_reconnectTasks)
                    .Remove(new KeyValuePair<string, Task>(key, existing));
        }

        async Task RunReleasedLoopAsync()
        {
            if (!await release.Task.ConfigureAwait(false)) return;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _reconnectCts[key] = cts;
            try
            {
                await ReconnectLoopAsync(key, cause, immediately, self!, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                // Finishing until it is no longer registered, never the other way round: a loss that found this loop
                // still registered but no longer finishing took it for a live loop that would reconnect, left the
                // reconnect to it, and this loop was already on its way out — nobody reconnected. Marked here too for
                // the exits that did not mark it (cancellation, a throwing handler).
                _finishingReconnects[self!] = 0;
                // By VALUE on both registries — a successor loop already owns the key.
                ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
                    .Remove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
                cts.Dispose();
                ((ICollection<KeyValuePair<string, Task>>)_reconnectTasks)
                    .Remove(new KeyValuePair<string, Task>(key, self!));
                _finishingReconnects.TryRemove(self!, out _);
            }
        }
    }

    // ---- An older local daemon: upgraded live when nothing would be cut off, asked about otherwise ----------------

    /// <inheritdoc cref="ISessionBridgeManager.ReplacementConfirmer"/>
    /// <remarks>
    /// Asked only about an upgrade that would cut something off (<see cref="AutoLiveUpgrade"/>): the local daemon is
    /// this app's own, and a connect to it never replaces it. Null (nobody wired) — and any confirmer that cannot ask
    /// that question — leaves an older local daemon alone, as before.
    /// </remarks>
    public Utilities.IServerReplacementConfirmer? ReplacementConfirmer
    {
        get => Volatile.Read(ref _replacementConfirmer);
        set
        {
            Volatile.Write(ref _replacementConfirmer, value);
            // The window wires its confirmer after the local bridge is usually already up: check that bridge now.
            if (Volatile.Read(ref _bridge) is { } bridge) CheckForOlderDaemon(bridge);
        }
    }

    private Utilities.IServerReplacementConfirmer? _replacementConfirmer;

    /// <inheritdoc cref="ISessionBridgeManager.LiveUpgradeStatusChanged"/>
    public event EventHandler<LiveUpgradeStatusEventArgs>? LiveUpgradeStatusChanged;

    /// <summary>The build this app would start (test seam; production reads the server binary).</summary>
    internal Func<string?> ExpectedServerVersion { get; set; } = LocalSessionBridge.ExpectedServerVersion;

    /// <summary>The command line an upgrade asks the daemon to become (test seam).</summary>
    internal Func<string[]?> SuccessorProgram { get; set; } = LocalSessionBridge.SuccessorProgram;

    /// <summary>How long a live upgrade's reconnect to the successor is waited for.</summary>
    internal TimeSpan UpgradeReconnectWait { get; set; } = TimeSpan.FromSeconds(30);

    private int _versionCheck;

    /// <summary>
    /// The server that was asked to hand over to a build, when that did not (or may not) work. Neither it nor a successor of it that
    /// still runs another build is asked again for that build: each try can cost the connection, and the next one's check would try again,
    /// without an end.
    /// </summary>
    private sealed record TriedUpgrade(string Donor, string Build);

    private TriedUpgrade? _tried;

    internal const string TriedAlready = "an upgrade to this version was tried on it and had no effect";

    /// <summary>The in-flight check, for tests to await.</summary>
    internal Task? VersionCheck { get; private set; }

    /// <summary>
    /// Compares the daemon this bridge reached with the build this app would start. A different build (it predates this
    /// app's install, or a dev tree moved on) runs <see cref="AutoLiveUpgrade"/>: live and silent when nothing would be
    /// cut off, a question when something would. One check at a time; an attach-only backend never replaces anything.
    /// </summary>
    private void CheckForOlderDaemon(ISessionBridge bridge)
    {
        if (AttachOnly || ReplacementConfirmer is not { AutoUpgradesLive: true } confirmer) return;
        StartVersionCheck(bridge, () => CheckOlderDaemonAsync(bridge, confirmer, _disposeCts.Token));
    }

    private void StartVersionCheck(ISessionBridge bridge, Func<Task> check)
    {
        if (Interlocked.CompareExchange(ref _versionCheck, 1, 0) != 0) return;
        VersionCheck = Task.Run(async () =>
        {
            try { await check().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log($"[LocalSessionBridgeManager] Checking the local session server's build failed: {ex.Message}"); }
            finally { Volatile.Write(ref _versionCheck, 0); }
            // Replaced meanwhile: the new bridge's own check found this one still at work, and left it to it.
            if (Volatile.Read(ref _bridge) is { } now && !ReferenceEquals(now, bridge)) CheckForOlderDaemon(now);
        });
    }

    private async Task CheckOlderDaemonAsync(ISessionBridge bridge, Utilities.IServerReplacementConfirmer confirmer, CancellationToken ct)
    {
        var expected = ExpectedServerVersion();
        if (string.IsNullOrEmpty(expected)) return;
        string? running;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var caps = await bridge.SendRequestAsync("server.capabilities", null, timeout.Token).ConfigureAwait(false);
            running = !caps.IsError && caps.Result is { ValueKind: System.Text.Json.JsonValueKind.Object } r
                && r.TryGetProperty("version", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        }
        // A daemon that cannot say what it runs (one from before server.capabilities) proves nothing: left alone.
        if (string.IsNullOrEmpty(running) || string.Equals(running, expected, StringComparison.Ordinal)) return;
        Log($"[LocalSessionBridgeManager] The local session server runs {running}; this app's build is {expected}");

        void Status(LiveUpgradePhase phase, string? detail)
        {
            try { LiveUpgradeStatusChanged?.Invoke(this, new LiveUpgradeStatusEventArgs(LocalKey, phase, running, expected, detail)); }
            catch (Exception ex) { Log($"[LocalSessionBridgeManager] LiveUpgradeStatusChanged handler failed: {ex.Message}"); }
        }

        if (Volatile.Read(ref _tried) is { } tried && tried.Build == expected
            && await LineageAsync(bridge, ct).ConfigureAwait(false) is { } line && (line.Instance == tried.Donor || line.Before.Contains(tried.Donor)))
        {
            Log($"[LocalSessionBridgeManager] The local session server stays on {running}: {TriedAlready}");
            // The upgrade that failed may have left its plan, which holds the chats' queues.
            try
            {
                await ShutdownNegotiation.GiveUpAsync((m, a, t) => bridge.SendRequestAsync(m, a, t), null, "the upgrade does not come now", ct)
                    .ConfigureAwait(false);
            }
            finally { Status(LiveUpgradePhase.Failed, TriedAlready); }
            return;
        }

        var replaced = false;
        string? plan = null; // the one this upgrade started on the daemon
        AutoLiveUpgradeSteps? steps = null;
        steps = new AutoLiveUpgradeSteps(
            LocalKey, "this computer", running, expected,
            Preview: (live, c) => PreviewAsync(bridge, live, c),
            UpgradeLiveOnly: c => TryUpgradeLiveAsync(bridge, expected, c),
            Replace: (_mode, liveOnly) =>
            {
                // The retry is a check like the first one, so that no second one runs beside it.
                _ = Task.Run(() => ReplaceAsync(bridge, expected, liveOnly, Status, id => plan = id, () => StartVersionCheck(bridge,
                    () => AutoLiveUpgrade.RetryAfterRefusalAsync(steps!, ct)), ct));
                return true;
            },
            Later: () => Log("[LocalSessionBridgeManager] Keeping the local session server on its older build for now"),
            Confirmer: confirmer,
            Status: Status,
            Log: m => Log($"[LocalSessionBridgeManager] {m}"),
            AlwaysAsk: !Utilities.LiveUpgradePolicy.AutoUpgradeEnabled)
        {
            WaitForChats = (askAfter, c) => WaitForChatsAsync(bridge, askAfter, id => plan = id, c),
            CancelPlan = async c =>
            {
                var id = Volatile.Read(ref plan);
                await ShutdownNegotiation.GiveUpAsync((m, a, t) => bridge.SendRequestAsync(m, a, t), id, "the upgrade does not come now", c)
                    .ConfigureAwait(false);
                Interlocked.CompareExchange(ref plan, null, id); // only now: one that failed is told again
            },
            StillOlder = () => !(replaced |= !ReferenceEquals(Volatile.Read(ref _bridge), bridge)),
        };
        await AutoLiveUpgrade.RunAsync(steps, ct).ConfigureAwait(false);
    }

    /// <summary>The bridge an automatic upgrade is waiting on for working chats, while it waits: what "Upgrade now" tells.</summary>
    private ISessionBridge? _waitingForChats;

    /// <summary>
    /// An automatic upgrade waiting for working chats (<see cref="AutoLiveUpgradeSteps.WaitForChats"/>): the daemon's
    /// until-idle live plan. It replaces nothing itself; the automatic upgrade does, after checking again.
    /// </summary>
    private async Task<ShutdownNegotiation.IdleWaitOutcome> WaitForChatsAsync(ISessionBridge bridge, TimeSpan askAfter, Action<string> onPlan,
        CancellationToken ct)
    {
        Volatile.Write(ref _waitingForChats, bridge);
        try
        {
            return await ShutdownNegotiation.WaitUntilIdleAsync((m, a, t) => bridge.SendRequestAsync(m, a, t),
                ShutdownNegotiation.AutomaticReason, null,
                m => Log($"[LocalSessionBridgeManager] {m}"), ct,
                liveUpgrade: RemoteConnectionBase.LiveUpgradeEnabled, askAfter: askAfter, onPlan: onPlan).ConfigureAwait(false);
        }
        finally { Interlocked.CompareExchange(ref _waitingForChats, null, bridge); }
    }

    /// <summary>
    /// "Upgrade now" on this computer's tag while an automatic upgrade waits for working chats: the daemon's plan proceeds
    /// at once, and the waiting upgrade carries it out (one path, not two racing replaces). Nothing else to replace here:
    /// the local server's other replaces are the automatic upgrade's own.
    /// </summary>
    public bool ReplaceOlderServer(string connectionKey, ServerReplaceMode mode = ServerReplaceMode.Warned)
    {
        if (connectionKey != LocalKey || mode == ServerReplaceMode.WhenIdle || Volatile.Read(ref _waitingForChats) is not { } bridge)
            return false;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await bridge.SendRequestAsync("server.announceShutdown",
                    new { action = "replace", reason = "upgrading to a newer build", immediately = true,
                        liveUpgrade = RemoteConnectionBase.LiveUpgradeEnabled }, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Log($"[LocalSessionBridgeManager] Upgrade now failed: {ex.GetType().Name}"); }
        });
        return true;
    }

    private static async Task<System.Text.Json.JsonElement?> PreviewAsync(ISessionBridge bridge, bool live, CancellationToken ct)
    {
        var reply = await bridge.SendRequestAsync("server.shutdownPreview", new { liveUpgrade = live && RemoteConnectionBase.LiveUpgradeEnabled }, ct)
            .ConfigureAwait(false);
        return !reply.IsError && reply.Result is { } preview ? preview.Clone() : null;
    }

    /// <summary>The live upgrade, remembered unless it was refused (<see cref="TriedUpgrade"/>), also when the user agreed to it.</summary>
    private async Task<LiveUpgradeAttempt> TryUpgradeLiveAsync(ISessionBridge bridge, string expected, CancellationToken ct)
    {
        var donor = (await LineageAsync(bridge, ct).ConfigureAwait(false))?.Instance ?? (bridge as LocalSessionBridge)?.DaemonInstanceId;
        Volatile.Write(ref _tried, donor is null ? null : new TriedUpgrade(donor, expected));
        var attempt = await UpgradeLiveAsync(bridge, donor, ct).ConfigureAwait(false);
        // Refused: it answered and goes on serving. Asking again is the caller's to decide.
        if (attempt.Outcome == LiveUpgradeAttemptOutcome.Refused) Volatile.Write(ref _tried, null);
        return attempt;
    }

    /// <summary>
    /// Asks the running daemon to hand everything to this app's server binary (<c>server.upgrade {program}</c>). A refusal
    /// leaves it serving, untouched. The reply can be lost with the donor's exit; then the successor's lineage decides.
    /// </summary>
    private async Task<LiveUpgradeAttempt> UpgradeLiveAsync(ISessionBridge bridge, string? donor, CancellationToken ct)
    {
        if (SuccessorProgram() is not { } program)
            return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed, "this app's session server could not be found");
        bool? upgraded;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var reply = await bridge.SendRequestAsync("server.upgrade", new { program }, timeout.Token).ConfigureAwait(false);
            upgraded = !reply.IsError && reply.Result is { ValueKind: System.Text.Json.JsonValueKind.Object } r
                && r.TryGetProperty("upgraded", out var u) && u.ValueKind == System.Text.Json.JsonValueKind.True;
            if (upgraded == false && !reply.IsError && reply.Result is { } why)
                Log($"[LocalSessionBridgeManager] The live upgrade was refused: {why}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            upgraded = null; // the link went with the donor: the successor's lineage says
        }

        if (upgraded == false)
        {
            return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Refused, "the session server could not be upgraded live, so it was kept running");
        }

        // Upgraded (or not known): the donor exits, the bridge drops, and the reconnect loop reaches the successor.
        var successor = await WaitForNewBridgeAsync(bridge, ct).ConfigureAwait(false);
        if (upgraded == true) return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Upgraded);
        if (successor is not null && donor is not null
            && await LineageAsync(successor, ct).ConfigureAwait(false) is { } line && line.Before.Contains(donor))
            return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Upgraded);
        return new LiveUpgradeAttempt(LiveUpgradeAttemptOutcome.Failed, "the session server did not come back from the upgrade");
    }

    private async Task<ISessionBridge?> WaitForNewBridgeAsync(ISessionBridge old, CancellationToken ct)
    {
        var until = DateTime.UtcNow + UpgradeReconnectWait;
        while (DateTime.UtcNow < until)
        {
            if (Volatile.Read(ref _bridge) is { } now && !ReferenceEquals(now, old)) return now;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>Which server this is and which it took over from, or null when it does not say.</summary>
    private static async Task<(string Instance, IReadOnlyList<string> Before)?> LineageAsync(ISessionBridge bridge, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var health = await bridge.SendRequestAsync("health", null, timeout.Token).ConfigureAwait(false);
            if (health.IsError || health.Result is not { ValueKind: System.Text.Json.JsonValueKind.Object } h
                || !h.TryGetProperty("instanceId", out var id) || id.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            string[] before = h.TryGetProperty("predecessorInstanceIds", out var ids) && ids.ValueKind == System.Text.Json.JsonValueKind.Array
                ? [.. ids.EnumerateArray().Where(i => i.ValueKind == System.Text.Json.JsonValueKind.String).Select(i => i.GetString()!)] : [];
            return (id.GetString()!, before);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>
    /// The user's "Upgrade now" (or "Restart now" after a refusal): the daemon warns what would be cut off and says when
    /// to go (<see cref="ShutdownNegotiation"/>), then the daemon is upgraded live — or, when the user agreed to a
    /// restart, stopped gracefully (the shutdown ledger records what it ends) and the reconnect starts this app's build.
    /// </summary>
    private async Task ReplaceAsync(ISessionBridge bridge, string expected, bool liveOnly, Action<LiveUpgradePhase, string?> status, Action<string> onPlan,
        Action afterRefusal, CancellationToken ct)
    {
        try
        {
            if (!await ShutdownNegotiation.WaitForGoAheadAsync(bridge, "replaced by a newer build", null,
                    m => Log($"[LocalSessionBridgeManager] {m}"), ct, liveUpgrade: liveOnly, onPlan: onPlan).ConfigureAwait(false))
                return;
            if (liveOnly)
            {
                status(LiveUpgradePhase.Upgrading, null);
                var attempt = await TryUpgradeLiveAsync(bridge, expected, ct).ConfigureAwait(false);
                // Asked about once already: a refusal now is reported, never turned into a restart nobody agreed to.
                status(attempt.Outcome == LiveUpgradeAttemptOutcome.Upgraded ? LiveUpgradePhase.Upgraded : LiveUpgradePhase.Failed, attempt.Why);
                if (attempt.Outcome == LiveUpgradeAttemptOutcome.Refused) afterRefusal();
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await bridge.SendRequestAsync("server.shutdown", new { immediately = true, reason = "replaced by a newer build" }, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log($"[LocalSessionBridgeManager] Replacing the local session server failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Bounded reconnect. Each attempt is the full reconnect-or-spawn path, so a daemon that
    /// merely restarted is rejoined rather than duplicated. A DIFFERENT instance id is still a
    /// success — the GUI's restore proves the restart from <c>daemonInstanceId</c> and keeps the
    /// casualties as interruptions; failing here instead would hand the user nothing at all.
    /// </summary>
    private async Task ReconnectLoopAsync(string key, Exception cause, bool immediately, Task self, CancellationToken ct)
    {
        var lastException = cause;

        for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
        {
            if (ct.IsCancellationRequested) break;

            var delayMs = immediately && attempt == 1 ? 0 : BackoffMs[Math.Min(attempt, BackoffMs.Length) - 1];
            DiagnosticLog.Log(
                $"[LocalSessionBridgeManager] Reconnect attempt {attempt}/{MaxReconnectAttempts} for {key} in {delayMs}ms");

            try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            if (ct.IsCancellationRequested) break;

            // An RPC may have rebuilt the bridge (GetOrCreateBridgeAsync → TryInitializeAsync)
            // during the backoff. Do not spawn a second one beside it — stand down, and make sure
            // the restart is announced by exactly one of us (see _dropPending).
            if (Volatile.Read(ref _bridge) is { } alreadyLive)
            {
                // Said before it is relied on: losing it from here on starts a loop of its own. Lost just before that, the
                // loss was left to this loop, which goes on.
                _finishingReconnects[self] = 0;
                if (ReferenceEquals(Volatile.Read(ref _bridge), alreadyLive))
                {
                    AnnounceIfOwed(alreadyLive, "a concurrent connect");
                    return;
                }
                _finishingReconnects.TryRemove(self, out _);
            }

            ISessionBridge? bridge;
            try
            {
                bridge = await CreateBridgeAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (LocalDaemonHeldElsewhereException held)
            {
                lastException = held;
                NoteRefused(held);
                continue;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (ex is LocalDaemonNotAnsweringException silent) SetNotAnswering(new Silent(silent.Pid));
                DiagnosticLog.Log(
                    $"[LocalSessionBridgeManager] Reconnect attempt {attempt} failed: {ex.Message}");
                continue;
            }

            if (bridge is null)
            {
                lastException = new IOException("Local SessionServer could not be started");
                continue;
            }

            bridge.Disconnected += OnBridgeDisconnected;

            // This loop ends here whoever publishes. Before the bridge is published, not after: one lost in between found this
            // loop still running, left the reconnect to it, and nobody reconnected.
            _finishingReconnects[self] = 0;
            if (Interlocked.CompareExchange(ref _bridge, bridge, null) is { } winner)
            {
                // Someone (a concurrent GetOrCreate) published first — theirs wins, ours goes.
                // Theirs still REPLACES the dropped bridge, so it still has to be announced.
                bridge.Disconnected -= OnBridgeDisconnected;
                bridge.Dispose();
                AnnounceIfOwed(winner, "a concurrent connect");
                return;
            }
            if (bridge.IsClosed)
            {
                OnBridgeDisconnected(bridge, LostBeforeHeard()); // a loss like any other: a loop of its own follows
                return;
            }

            NoteConnected(bridge);

            AnnounceIfOwed(bridge, $"reconnect attempt {attempt}");
            return;
        }

        // Exhausted — unless an on-demand connect published a bridge after our last check, in
        // which case the verdict is its success, not our failure.
        _finishingReconnects[self] = 0;
        ISessionBridge? lateWinner;
        lock (_sayLock)
        {
            lateWinner = ct.IsCancellationRequested ? null : Volatile.Read(ref _bridge);
            if (lateWinner is null) SayFailedLocked(key, lastException);
        }
        if (lateWinner is not null)
        {
            AnnounceIfOwed(lateWinner, "a concurrent connect");
            return;
        }

        DiagnosticLog.Log(
            $"[LocalSessionBridgeManager] Reconnect exhausted for {key} " +
            $"(cancelled={ct.IsCancellationRequested}) — giving up");
        Say();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }

        foreach (var (_, cts) in _reconnectCts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var bridge = Interlocked.Exchange(ref _bridge, null);
        if (bridge is not null)
        {
            bridge.Disconnected -= OnBridgeDisconnected;
            bridge.Dispose();
        }

        _createLock.Dispose();
        _disposeCts.Dispose();
    }
}

/// <summary>The answer to "Stop it and start fresh" (<see cref="LocalSessionBridgeManager.StopRefusedHolderAndStartFreshAsync"/>).</summary>
public sealed record LocalHolderStopOutcome(bool Stopped, string Message, bool Connected);
