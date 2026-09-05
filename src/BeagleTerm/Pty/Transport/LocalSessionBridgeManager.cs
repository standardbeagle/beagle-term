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
    /// <summary>The one connection key this manager owns; matches the transports' "local".</summary>
    internal const string LocalKey = "local";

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

    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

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
        }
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

    public void RemoveBridge(TransportConfig config)
    {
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

            if (Interlocked.CompareExchange(ref _bridge, bridge, null) is not null)
            {
                // Someone (a concurrent GetOrCreate) published first — theirs wins, ours goes.
                bridge.Disconnected -= OnBridgeDisconnected;
                bridge.Dispose();
                return;
            }

            // From here this loop only raises events. A drop inside those handlers must be able to
            // start a NEW loop rather than finding this one and deferring to it.
            _finishingReconnects[key] = 0;

            var newInstance = (bridge as LocalSessionBridge)?.DaemonInstanceId;
            DiagnosticLog.Log(
                $"[LocalSessionBridgeManager] Reconnected to {key} on attempt {attempt} " +
                $"(lost daemon instance {_lostDaemonInstanceId ?? "unknown"}, " +
                $"now {newInstance ?? "unknown"}" +
                (_lostDaemonInstanceId is not null && newInstance is not null
                    && !string.Equals(_lostDaemonInstanceId, newInstance, StringComparison.Ordinal)
                    ? " — the daemon RESTARTED; its previous sessions are gone)"
                    : ")"));

            BridgeReconnected?.Invoke(this, new SessionBridgeReconnectedEventArgs(key, bridge));
            return;
        }

        DiagnosticLog.Log(
            $"[LocalSessionBridgeManager] Reconnect exhausted for {key} " +
            $"(cancelled={ct.IsCancellationRequested}) — giving up");

        BridgeReconnectFailed?.Invoke(this,
            new SessionBridgeReconnectFailedEventArgs(key, lastException));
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
