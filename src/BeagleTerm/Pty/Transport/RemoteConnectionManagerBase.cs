using System.Collections.Concurrent;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Shared connection-manager skeleton for the remote transports
/// (<see cref="WorkspaceConnectionManager"/> over SSH, <see cref="WslConnectionManager"/> over
/// wsl.exe). Sibling of <see cref="RemoteConnectionBase"/>, which does the same job one layer
/// down for the connections themselves.
///
/// Owns the bookkeeping that was duplicated between the two managers: the connection /
/// connect-lock / reconnect-task / in-progress-CTS registries, the get-or-create connect-lock
/// double-check dance, <see cref="CancelConnect"/>, the exponential-backoff reconnect loop
/// (1s, 2s, 4s, 8s, 16s, then <see cref="MaxBackoffMs"/>, bounded by
/// <see cref="MaxReconnectAttempts"/>), the disconnect → reconnect trigger, and disposal.
///
/// <para><b>The two transports are NOT feature-equivalent, and this class must not level them
/// down.</b> SSH has a strictly richer reconnect path (BeagleTrace emits, a publish-under-the-
/// connect-lock race guard, a per-attempt Failed→Reconnecting remap, a BootstrapFailed event, its
/// own reconnect-CTS registry with own-bookkeeping-only teardown, PasswordProvider, and manual
/// CancelReconnect/TriggerReconnect/Disconnect). WSL is deliberately leaner. Every one of those
/// extras is reached through a <c>virtual</c> hook below whose default is the lean behaviour, so
/// SSH overrides what it needs and WSL inherits nothing it did not already have. Characterized by
/// <c>RemoteConnectionManagerAsymmetryTests</c>.</para>
///
/// <para>Conversely, the invariants that MUST hold for both — the backoff schedule, the attempt
/// ceiling, the ordering of the reconnect-success events, the connect-lock discipline — are side
/// effects of single methods here, so neither subclass can drift from them by editing itself.</para>
/// </summary>
/// <typeparam name="TConn">The transport's connection type.</typeparam>
/// <typeparam name="TConfig">The transport's config record.</typeparam>
public abstract class RemoteConnectionManagerBase<TConn, TConfig> : ISessionBridgeManager, IDisposable
    where TConn : RemoteConnectionBase
    where TConfig : TransportConfig
{
    /// <summary>Ceiling for the exponential reconnect backoff.</summary>
    protected const int MaxBackoffMs = 30_000;

    /// <summary>
    /// Bound reconnect so a dead host/distro eventually surfaces a terminal failure instead of
    /// retrying forever. Generous for a VPN-first product: ~31s ramp + 25×30s ≈ 13min.
    /// </summary>
    protected const int MaxReconnectAttempts = 30;

    /// <summary>
    /// The one definition of the reconnect backoff schedule: 1s, 2s, 4s, 8s, 16s, then capped
    /// at <see cref="MaxBackoffMs"/>. Both transports run on this; neither redefines it.
    /// </summary>
    internal static int BackoffDelayMs(int attempt) =>
        attempt <= 5 ? 1000 * (1 << (attempt - 1)) : MaxBackoffMs;

    /// <summary>
    /// Reads the <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c> override, falling back to the caller's
    /// per-transport default. The env var is shared; the fallbacks are NOT (see
    /// <see cref="ConnectTimeout"/>).
    /// </summary>
    internal static TimeSpan ReadConnectTimeoutEnv(TimeSpan fallback)
    {
        var raw = Environment.GetEnvironmentVariable("BEAGLE_CONNECT_TIMEOUT_SECONDS");
        if (!string.IsNullOrEmpty(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 && seconds < 600)
        {
            return TimeSpan.FromSeconds(seconds);
        }
        return fallback;
    }

    /// <summary>Live connections, keyed by <see cref="BuildKey"/>.</summary>
    protected ConcurrentDictionary<string, TConn> Connections { get; } = new();

    /// <summary>In-flight reconnect loops, keyed by connection key.</summary>
    protected ConcurrentDictionary<string, Task> ReconnectTasks { get; } = new();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectLocks = new();

    // CTS registry for in-progress initial bootstrap attempts so a cancel message can cut a
    // RunWithDeadlineAsync mid-connect. Key cleared on exit of GetOrCreateAsync.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inProgressCts = new();

    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    /// <summary>True once <see cref="Dispose"/> has run.</summary>
    protected bool IsDisposed => Volatile.Read(ref _disposed) == 1;

    /// <summary>Cancelled when the manager is disposed; every reconnect loop links to it.</summary>
    protected CancellationToken DisposeToken => _disposeCts.Token;

    /// <summary>Fired when a connection is re-established after a drop.</summary>
    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;

    /// <summary>Fired when all reconnect attempts are exhausted.</summary>
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    // --- Required transport hooks -------------------------------------------

    /// <summary>Prefix used in the shared Console.Error diagnostics (the manager's type name).</summary>
    protected abstract string LogPrefix { get; }

    /// <summary>
    /// Hard deadline for the initial bootstrap. Deliberately NOT unified — the defaults differ
    /// per transport (SSH 120s, WSL 180s) because a cold WSL2 distro pays a full systemd boot
    /// before its first stage can even start. Both read the same
    /// <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c> override via <see cref="ReadConnectTimeoutEnv"/>.
    /// See the overrides for the per-transport stage budgets they have to cover.
    /// </summary>
    public abstract TimeSpan ConnectTimeout { get; set; }

    /// <summary>Message for the <see cref="IOException"/> used when no attempt ever failed loudly.</summary>
    protected abstract string ReconnectFailedMessage { get; }

    /// <summary>Stable per-connection identity (SSH "user@host:port", WSL distro name).</summary>
    protected abstract string BuildKey(TConfig config);

    /// <summary>
    /// Builds a connection for the initial-connect path AND wires its
    /// <c>Disconnected</c> handler to <see cref="OnConnectionDisconnected"/>.
    /// The subscription is deliberately left in the subclass: the event-subscription lint
    /// (<c>tools/lint/event-subscription-allowlist.txt</c>) is keyed on file + normalized
    /// subscription text, and these per-connection subscriptions are already allowlisted there
    /// against their own transport's file with a paired <c>-=</c>.
    /// </summary>
    protected abstract TConn CreateConnection(string key, TConfig config);

    /// <summary>Runs the transport's bootstrap. Wrapped by the shared deadline + stage timer.</summary>
    protected abstract Task BootstrapAsync(TConn connection, CancellationToken ct,
        IProgress<ConnectionProgress>? progress);

    /// <summary>True when the connection's own state enum says it is usable.</summary>
    protected abstract bool IsConnected(TConn connection);

    /// <summary>The config a connection was built from (used to drive its reconnect loop).</summary>
    protected abstract TConfig GetConfig(TConn connection);

    /// <summary>Raises the transport's own <c>ConnectionStateChanged</c> event.</summary>
    protected abstract void RaiseConnectionStateChanged(ConnectionStateChangedEventArgs e);

    /// <summary>
    /// One reconnect attempt. Returns the now-live connection (which may be one another caller
    /// published concurrently) or null to keep retrying; throws to record an attempt failure.
    /// The surrounding loop — backoff, attempt ceiling, cancellation, and the success/failure
    /// event ordering — belongs to <see cref="ReconnectAsync"/> and is not the subclass's to vary.
    /// </summary>
    protected abstract Task<TConn?> TryReconnectAttemptAsync(string key, TConfig config,
        int attempt, CancellationToken ct);

    // --- Optional hooks (defaults = the lean/WSL behaviour) -----------------

    /// <summary>Wraps the caller's progress reporter before the stage timer sees it.</summary>
    protected virtual IProgress<ConnectionProgress>? WrapConnectProgress(
        string key, IProgress<ConnectionProgress>? progress) => progress;

    /// <summary>State transitions emitted by the initial bootstrap's deadline wrapper.</summary>
    protected virtual void OnBootstrapStateChanged(ConnectionStateChangedEventArgs e)
        => RaiseConnectionStateChanged(e);

    /// <summary>Called after a successful initial bootstrap has been published.</summary>
    protected virtual void OnConnectionEstablished(string key, TConfig config, TConn connection) { }

    /// <summary>
    /// Called when the initial bootstrap fails and the caller did not cancel. SSH uses this for
    /// its BootstrapFailed diagnostics event; WSL has none.
    /// </summary>
    protected virtual void OnBootstrapFailed(string key, TConfig config, Exception ex) { }

    /// <summary>Called right after a dropped connection is evicted from the registry.</summary>
    protected virtual void OnConnectionDropped(string? key, TConn connection) { }

    /// <summary>Called after eviction, before the reconnect loop is started.</summary>
    protected virtual void OnBeforeReconnect(string key, TConn connection) { }

    /// <summary>Called at the top of every reconnect attempt, before the state event.</summary>
    protected virtual void OnReconnectAttemptStarting(string key, int attempt) { }

    /// <summary>
    /// Creates the CTS governing one reconnect loop. Always linked to <see cref="DisposeToken"/>;
    /// SSH additionally registers it so <c>CancelReconnect</c> can reach it.
    /// </summary>
    protected virtual CancellationTokenSource CreateReconnectCts(string key)
        => CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);

    /// <summary>
    /// Records an attempt failure. Return the exception to remember as the loop's last failure,
    /// or null to stop retrying (treated as cancellation).
    /// </summary>
    protected virtual Exception? ClassifyAttemptFailure(string key, int attempt, Exception ex)
    {
        if (ex is OperationCanceledException) return null;

        Console.Error.WriteLine(
            $"[{LogPrefix}] Reconnect attempt {attempt} failed for {key}: {ex.Message}");
        return ex;
    }

    /// <summary>Transport-specific extra fired on reconnect success, before BridgeReconnected.</summary>
    protected virtual void OnReconnected(string key, TConn connection) { }

    /// <summary>Transport-specific extra fired on reconnect exhaustion, before BridgeReconnectFailed.</summary>
    protected virtual void OnReconnectFailed(string key, Exception lastException) { }

    /// <summary>Tears down this loop's bookkeeping. Runs in the loop's <c>finally</c>.</summary>
    protected virtual void OnReconnectLoopEnded(string key, CancellationTokenSource cts)
    {
        ReconnectTasks.TryRemove(key, out _);
        cts.Dispose();
    }

    /// <summary>Extra disposal work, run after <see cref="DisposeToken"/> is cancelled.</summary>
    protected virtual void OnDisposing() { }

    // --- Shared plumbing ----------------------------------------------------

    /// <summary>The per-key connect lock. One bootstrap per connection key at a time.</summary>
    protected SemaphoreSlim GetConnectLock(string key)
        => _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// Gets or creates the connection for <paramref name="config"/>. Connections are shared per
    /// key. Thread-safe: the slow path serializes on the per-key connect lock and re-checks.
    /// </summary>
    public async Task<TConn> GetOrCreateAsync(TConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        if (IsDisposed) throw new ObjectDisposedException(GetType().Name);

        var key = BuildKey(config);

        // Fast path: already connected.
        if (Connections.TryGetValue(key, out var existing) && IsConnected(existing))
            return existing;

        // Slow path: need to connect (one at a time per key).
        var connectLock = GetConnectLock(key);
        await connectLock.WaitAsync(ct);

        try
        {
            // Double-check after acquiring the lock.
            if (Connections.TryGetValue(key, out existing) && IsConnected(existing))
                return existing;

            // Remove stale connection if any.
            if (existing is not null)
            {
                Connections.TryRemove(key, out _);
                existing.Dispose();
            }

            var connection = CreateConnection(key, config);

            // Register an in-progress CTS so a cancel message can interrupt mid-bootstrap.
            using var inProgressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _inProgressCts[key] = inProgressCts;

            // Times each named bootstrap stage, using the same op names on both transports so
            // SSH and WSL connects stay directly comparable.
            var timedProgress = PerfStageTimer.Wrap(WrapConnectProgress(key, progress), key);

            try
            {
                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: ConnectTimeout,
                    bootstrap: c => BootstrapAsync(connection, c, timedProgress),
                    onState: OnBootstrapStateChanged,
                    ct: inProgressCts.Token).ConfigureAwait(false);

                Connections[key] = connection;
                OnConnectionEstablished(key, config, connection);
                return connection;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Skip when the caller cancelled — no point diagnosing an intentional abort.
                OnBootstrapFailed(key, config, ex);
                throw;
            }
            finally
            {
                // Closes the final stage and records connect.total, for successes and failures
                // alike — a slow failure is as interesting as a slow success.
                PerfStageTimer.DisposeIfTimer(timedProgress);
                _inProgressCts.TryRemove(key, out _);
            }
        }
        finally
        {
            connectLock.Release();
        }
    }

    /// <summary>
    /// Cancels an in-progress initial bootstrap for the given connection key.
    /// Fires Failed(Cancelled) via RunWithDeadlineAsync's cancellation path.
    /// Returns true if a bootstrap was in flight and was cancelled.
    /// </summary>
    public bool CancelConnect(string connectionKey)
    {
        if (string.IsNullOrEmpty(connectionKey)) return false;

        if (_inProgressCts.TryGetValue(connectionKey, out var cts))
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { /* raced with bootstrap exit */ }
            return true;
        }

        return false;
    }

    /// <summary>Removes, unsubscribes, and disposes the connection for <paramref name="key"/>.</summary>
    /// <param name="beforeDispose">Runs after eviction, before disposal (tracing hook).</param>
    protected bool RemoveConnection(string key, Action? beforeDispose = null)
    {
        if (!Connections.TryRemove(key, out var connection)) return false;

        beforeDispose?.Invoke();
        connection.Disconnected -= OnConnectionDisconnected;
        connection.Dispose();
        return true;
    }

    /// <summary>Removes and disposes the connection for the given config, if one exists.</summary>
    public virtual void Remove(TConfig config) => RemoveConnection(BuildKey(config));

    // --- ISessionBridgeManager ----------------------------------------------

    public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (config is not TConfig typed)
            throw new ArgumentException(
                $"Expected {typeof(TConfig).Name}, got {config.GetType().Name}");

        return await GetOrCreateAsync(typed, ct, progress).ConfigureAwait(false);
    }

    public void RemoveBridge(TransportConfig config)
    {
        if (config is TConfig typed) Remove(typed);
    }

    // --- Disconnect → reconnect ---------------------------------------------

    /// <summary>
    /// Evicts a dropped connection and starts its reconnect loop. Shared handler for every
    /// connection this manager owns; the paired <c>-=</c> lives here and in
    /// <see cref="RemoveConnection"/> / <see cref="Dispose"/>.
    /// </summary>
    protected void OnConnectionDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (sender is not TConn connection) return;

        // Find and remove the disconnected connection by reference.
        string? disconnectedKey = null;
        foreach (var (key, existing) in Connections)
        {
            if (ReferenceEquals(existing, connection))
            {
                Connections.TryRemove(key, out _);
                connection.Disconnected -= OnConnectionDisconnected;
                disconnectedKey = key;
                break;
            }
        }

        OnConnectionDropped(disconnectedKey, connection);

        if (disconnectedKey is null || IsDisposed) return;

        OnBeforeReconnect(disconnectedKey, connection);
        StartReconnect(disconnectedKey, GetConfig(connection));
    }

    /// <summary>Starts a reconnect loop for the key unless one is already running.</summary>
    protected void StartReconnect(string key, TConfig config)
    {
        _ = ReconnectTasks.GetOrAdd(key, k => ReconnectAsync(k, config, CreateReconnectCts(k)));
    }

    /// <summary>
    /// The reconnect loop. Owns the backoff schedule, the attempt ceiling, the cancellation
    /// checks, and — critically — the event ordering on both exits, so neither transport can
    /// drift: success is always Connected → transport extra → BridgeReconnected, and exhaustion
    /// is always Failed → transport extra → BridgeReconnectFailed.
    /// </summary>
    protected async Task ReconnectAsync(string key, TConfig config, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        Exception lastException = new IOException(ReconnectFailedMessage);

        try
        {
            for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
            {
                if (ct.IsCancellationRequested) break;

                OnReconnectAttemptStarting(key, attempt);

                RaiseConnectionStateChanged(new ConnectionStateChangedEventArgs(
                    key, ConnectionStateKind.Reconnecting,
                    attempt: attempt, maxAttempts: MaxReconnectAttempts));

                var delayMs = BackoffDelayMs(attempt);
                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnect attempt {attempt} for {key} in {delayMs}ms");

                try { await Task.Delay(delayMs, ct); }
                catch (OperationCanceledException) { break; }

                if (ct.IsCancellationRequested) break;

                TConn? reconnected;
                try
                {
                    reconnected = await TryReconnectAttemptAsync(key, config, attempt, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    var recorded = ClassifyAttemptFailure(key, attempt, ex);
                    if (recorded is null) break;
                    lastException = recorded;
                    continue;
                }

                if (reconnected is null) continue;

                Console.Error.WriteLine(
                    $"[{LogPrefix}] Reconnected to {key} on attempt {attempt}");

                RaiseConnectionStateChanged(new ConnectionStateChangedEventArgs(
                    key, ConnectionStateKind.Connected));
                OnReconnected(key, reconnected);
                BridgeReconnected?.Invoke(this,
                    new SessionBridgeReconnectedEventArgs(key, reconnected));
                return;
            }

            // Reached on cancellation OR after exhausting MaxReconnectAttempts — fire Failed.
            Console.Error.WriteLine(
                $"[{LogPrefix}] Reconnect ended for {key} " +
                $"(cancelled={ct.IsCancellationRequested}) — giving up");

            RaiseConnectionStateChanged(new ConnectionStateChangedEventArgs(
                key, ConnectionStateKind.Failed, error: lastException.Message));
            OnReconnectFailed(key, lastException);
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, lastException));
        }
        finally
        {
            OnReconnectLoopEnded(key, cts);
        }
    }

    // --- Disposal -----------------------------------------------------------

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _disposeCts.Cancel();
        OnDisposing();

        foreach (var (_, connection) in Connections)
        {
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
        Connections.Clear();

        foreach (var (_, semaphore) in _connectLocks)
            semaphore.Dispose();
        _connectLocks.Clear();

        _disposeCts.Dispose();
    }
}
