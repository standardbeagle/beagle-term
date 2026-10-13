using System.Collections.Concurrent;
using BeagleTerm.App;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Manages the single local SessionServer bridge. Implements ISessionBridgeManager
/// so local sessions can be routed through the bridge using the same BridgeSessionContext
/// pattern as workspace and WSL sessions.
/// </summary>
public sealed class LocalSessionBridgeManager : ISessionBridgeManager, IDisposable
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

    private ISessionBridge? _bridge;
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private int _disposed;

    // One reconnect loop per key, published-then-released so two concurrent losses cannot each
    // start one (same shape as RemoteConnectionManagerBase.StartReconnect). The CTS registry is
    // removed BY VALUE in the loop's finally: a by-key removal would evict a successor loop that
    // had already replaced this one.
    private readonly ConcurrentDictionary<string, Task> _reconnectTasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();

    // Keys whose loop has SUCCEEDED and is raising its success events, but whose task has not
    // completed yet. A drop inside those handlers — the new bridge dies while BridgeReconnected
    // subscribers are re-attaching — would otherwise find that finishing task, conclude a loop was
    // already running, and start none: a lost wakeup, and that key never reconnects again.
    private readonly ConcurrentDictionary<string, byte> _finishingReconnects = new();
    private readonly CancellationTokenSource _disposeCts = new();

    /// <summary>
    /// Instance id of the daemon we lost, captured before the dead bridge is dropped, so a
    /// successful reconnect can say whether it landed on the SAME daemon or a restarted one.
    /// </summary>
    private string? _lostDaemonInstanceId;

    /// <summary>
    /// 1 while a LIVE bridge has been dropped and no replacement has been announced yet. Whoever
    /// publishes the replacement — the reconnect loop OR an RPC that went through
    /// <see cref="TryInitializeAsync"/> during the loop's backoff — claims it with an exchange and
    /// raises <see cref="BridgeReconnected"/>, so the restart is surfaced exactly once no matter
    /// who built the bridge. Before this, an RPC that won the race published silently and the loop,
    /// losing its CAS, returned without raising anything: the daemon restart was never surfaced.
    /// </summary>
    private int _dropPending;

    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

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
        ISessionBridge? announce = null;
        await _createLock.WaitAsync(ct);
        try
        {
            if (_bridge is not null)
                return true;

            var bridge = await CreateBridgeAsync(ct);
            if (bridge is null)
                return false;

            bridge.Disconnected += OnBridgeDisconnected;
            // CAS, not assignment: a reconnect loop may be publishing concurrently. Whoever loses
            // releases its bridge rather than orphaning the published one.
            if (Interlocked.CompareExchange(ref _bridge, bridge, null) is not null)
            {
                bridge.Disconnected -= OnBridgeDisconnected;
                bridge.Dispose();
                return true;
            }

            DiagnosticLog.Log("[LocalSessionBridgeManager] Local bridge initialized");

            // This bridge replaces a dropped one: we won the race with the reconnect loop, so we
            // own the announcement (the loop sees the published bridge and stands down).
            if (Interlocked.Exchange(ref _dropPending, 0) == 1)
                announce = bridge;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridgeManager] Initialization failed: {ex.Message}");
            return false;
        }
        finally
        {
            _createLock.Release();
            // Raised OUTSIDE the create lock: a handler whose fresh bridge dies again re-enters
            // GetOrCreateBridgeAsync → TryInitializeAsync, and SemaphoreSlim is not reentrant.
            if (announce is not null)
                AnnounceReconnected(announce, "an on-demand connect");
        }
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
                ? " — the daemon RESTARTED; its previous sessions are gone)"
                : ")"));

        RaiseState(ConnectionStateKind.Connected);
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

        throw new InvalidOperationException(
            "Local SessionServer bridge is not available (failed to start the local session server)");
    }

    public bool CanReportConnectedBridge => true;

    /// <summary>The published bridge, if any. Never starts or rejoins a daemon.</summary>
    public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => Volatile.Read(ref _bridge);

    public void RemoveBridge(TransportConfig config)
    {
        // A deliberate removal is not a drop; the next initialize is a fresh connect.
        Volatile.Write(ref _dropPending, 0);
        var bridge = Interlocked.Exchange(ref _bridge, null);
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
        var current = Volatile.Read(ref _bridge);
        if (dead is null || ReferenceEquals(current, dead))
        {
            var removed = Interlocked.CompareExchange(ref _bridge, null, current);
            if (removed is not null && (dead is null || ReferenceEquals(removed, dead)))
            {
                _lostDaemonInstanceId = (removed as LocalSessionBridge)?.DaemonInstanceId;
                Volatile.Write(ref _dropPending, 1);
                removed.Disconnected -= OnBridgeDisconnected;
                removed.Dispose();
            }
        }
        else if (dead is not null)
        {
            dead.Disconnected -= OnBridgeDisconnected;
            dead.Dispose();
            return; // stale bridge; the live one is fine
        }

        if (Volatile.Read(ref _disposed) == 1) return;

        // A live bridge is gone and recovery is starting: mark the key lost BEFORE any successful
        // reconnect, so a listener can tell that reconnect from a first connect.
        RaiseState(ConnectionStateKind.Reconnecting, e.Exception);
        BridgeDropped?.Invoke(this, new SessionBridgeDroppedEventArgs(LocalKey, e.Exception));

        StartReconnect(LocalKey, e.Exception ?? new IOException("Local bridge disconnected"));
    }

    private Task<ISessionBridge?> CreateBridgeAsync(CancellationToken ct)
        => BridgeFactory is { } factory
            ? factory(ct)
            : LocalSessionBridge.TryCreateAsync(ct).ContinueWith(
                t => (ISessionBridge?)t.GetAwaiter().GetResult(),
                ct, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>
    /// Starts the reconnect loop for <paramref name="key"/> unless one already owns it. The loop
    /// is built, published, and only THEN released, so two concurrent losses cannot both conclude
    /// "no loop is running" and start one.
    /// </summary>
    private void StartReconnect(string key, Exception cause)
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
                && !_finishingReconnects.ContainsKey(key))
            {
                release.TrySetResult(false); // a live loop owns this key
                return;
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
                await ReconnectLoopAsync(key, cause, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _finishingReconnects.TryRemove(key, out _);
                // By VALUE on both registries — a successor loop already owns the key.
                ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_reconnectCts)
                    .Remove(new KeyValuePair<string, CancellationTokenSource>(key, cts));
                cts.Dispose();
                if (self is not null)
                    ((ICollection<KeyValuePair<string, Task>>)_reconnectTasks)
                        .Remove(new KeyValuePair<string, Task>(key, self));
            }
        }
    }

    /// <summary>
    /// Bounded reconnect. Each attempt is the full reconnect-or-spawn path, so a daemon that
    /// merely restarted is rejoined rather than duplicated. A DIFFERENT instance id is still a
    /// success — the GUI's restore proves the restart from <c>daemonInstanceId</c> and keeps the
    /// casualties as interruptions; failing here instead would hand the user nothing at all.
    /// </summary>
    private async Task ReconnectLoopAsync(string key, Exception cause, CancellationToken ct)
    {
        var lastException = cause;

        for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
        {
            if (ct.IsCancellationRequested) break;

            var delayMs = BackoffMs[Math.Min(attempt, BackoffMs.Length) - 1];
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
                StandDownFor(key, alreadyLive);
                return;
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
            catch (Exception ex)
            {
                lastException = ex;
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

            if (Interlocked.CompareExchange(ref _bridge, bridge, null) is { } winner)
            {
                // Someone (a concurrent GetOrCreate) published first — theirs wins, ours goes.
                // Theirs still REPLACES the dropped bridge, so it still has to be announced.
                bridge.Disconnected -= OnBridgeDisconnected;
                bridge.Dispose();
                StandDownFor(key, winner);
                return;
            }

            // From here this loop only raises events. A drop inside those handlers must be able to
            // start a NEW loop rather than finding this one and deferring to it.
            _finishingReconnects[key] = 0;

            if (Interlocked.Exchange(ref _dropPending, 0) == 1)
                AnnounceReconnected(bridge, $"reconnect attempt {attempt}");
            return;
        }

        // Exhausted — unless an on-demand connect published a bridge after our last check, in
        // which case the verdict is its success, not our failure.
        if (!ct.IsCancellationRequested && Volatile.Read(ref _bridge) is { } lateWinner)
        {
            StandDownFor(key, lateWinner);
            return;
        }

        DiagnosticLog.Log(
            $"[LocalSessionBridgeManager] Reconnect exhausted for {key} " +
            $"(cancelled={ct.IsCancellationRequested}) — giving up");

        RaiseState(ConnectionStateKind.Failed, lastException);
        BridgeReconnectFailed?.Invoke(this,
            new SessionBridgeReconnectFailedEventArgs(key, lastException));
    }

    /// <summary>
    /// The loop found a replacement bridge published by someone else. If that publisher has not
    /// claimed the announcement yet (it published before the drop flag was raised, or it is between
    /// its CAS and its claim), the loop claims it; either way exactly one raise happens.
    /// </summary>
    private void StandDownFor(string key, ISessionBridge winner)
    {
        if (Interlocked.Exchange(ref _dropPending, 0) != 1) return;

        _finishingReconnects[key] = 0;
        AnnounceReconnected(winner, "a concurrent connect");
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
