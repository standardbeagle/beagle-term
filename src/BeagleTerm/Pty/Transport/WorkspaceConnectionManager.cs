using System.Collections.Concurrent;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Event args fired when a workspace connection is re-established after a drop.
/// </summary>
public sealed class WorkspaceReconnectedEventArgs : EventArgs
{
    public string Key { get; }
    public WorkspaceConnection NewConnection { get; }

    public WorkspaceReconnectedEventArgs(string key, WorkspaceConnection newConnection)
    {
        Key = key;
        NewConnection = newConnection;
    }
}

/// <summary>
/// Event args fired when all reconnect attempts have been exhausted.
/// </summary>
public sealed class WorkspaceReconnectFailedEventArgs : EventArgs
{
    public string Key { get; }
    public Exception LastException { get; }

    public WorkspaceReconnectFailedEventArgs(string key, Exception lastException)
    {
        Key = key;
        LastException = lastException;
    }
}

/// <summary>
/// Connection state values for the connection:stateChanged event.
/// Connecting is used during the initial bootstrap attempt (before Connected);
/// Reconnecting is used by the auto-reconnect loop after a drop.
/// </summary>
public enum ConnectionStateKind
{
    Connected,
    Connecting,
    Reconnecting,
    Disconnected,
    Failed
}

/// <summary>
/// Specific, actionable failure categories surfaced to the UI so the user
/// sees something better than a generic spinner or "connection failed".
/// </summary>
public enum ConnectionFailureReason
{
    Unknown,
    Timeout,
    Cancelled,
    AuthFailed,
    HostUnreachable,
    BootstrapFailed,
    ProbeFailed,
    UploadFailed,
    DeployFailed,
    DaemonStartFailed,
    BridgeFailed,
    Disconnected
}

/// <summary>
/// Thrown when <see cref="ConnectionTimeout.RunWithDeadlineAsync{T}"/> detects
/// that the bootstrap exceeded its hard deadline. Carries the connection key,
/// deadline, and optional stage name so the UI can render a specific, actionable
/// failure state (e.g. "Timed out waiting for daemon socket" rather than just a
/// generic "Connection to X timed out after 15s").
/// </summary>
public sealed class ConnectionTimeoutException : Exception
{
    public string ConnectionKey { get; }
    public TimeSpan Deadline { get; }
    public ConnectionFailureReason Reason => ConnectionFailureReason.Timeout;

    public ConnectionTimeoutException(string connectionKey, TimeSpan deadline)
        : base($"Connection to {connectionKey} timed out after {deadline.TotalSeconds:F1}s")
    {
        ConnectionKey = connectionKey;
        Deadline = deadline;
    }
}

/// <summary>
/// Thrown by transports when they can map a bootstrap error to a specific
/// <see cref="ConnectionFailureReason"/>. The reason flows through to the
/// connection:stateChanged event so the frontend can show a tailored message.
/// </summary>
public sealed class ConnectionFailedException : Exception
{
    public ConnectionFailureReason Reason { get; }

    public ConnectionFailedException(ConnectionFailureReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    public ConnectionFailedException(ConnectionFailureReason reason, string message, Exception inner)
        : base(message, inner)
    {
        Reason = reason;
    }
}

/// <summary>
/// Helper that wraps an async bootstrap operation with a hard deadline and
/// emits state transitions (Connecting → Connected or Failed) via the given
/// callback. Pure function surface — no SSH / WSL / static state required —
/// so this is directly unit-testable.
/// </summary>
public static class ConnectionTimeout
{
    /// <summary>
    /// Runs <paramref name="bootstrap"/> with a <paramref name="deadline"/>.
    /// Emits Connecting before starting; Connected on success; Failed on any
    /// failure (including timeout and cancellation). Returns the bootstrap
    /// result on success; throws on failure.
    /// </summary>
    public static async Task<T> RunWithDeadlineAsync<T>(
        string connectionKey,
        TimeSpan deadline,
        Func<CancellationToken, Task<T>> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
    {
        onState(new ConnectionStateChangedEventArgs(
            connectionKey, ConnectionStateKind.Connecting));

        using var deadlineCts = new CancellationTokenSource(deadline);
        using var linkedCts =
            CancellationTokenSource.CreateLinkedTokenSource(ct, deadlineCts.Token);

        Task<T> bootstrapTask;
        try
        {
            bootstrapTask = bootstrap(linkedCts.Token);
        }
        catch (Exception ex)
        {
            EmitFailure(onState, connectionKey, ex, deadline,
                callerCancelled: ct.IsCancellationRequested);
            throw;
        }

        try
        {
            var result = await bootstrapTask.ConfigureAwait(false);
            onState(new ConnectionStateChangedEventArgs(
                connectionKey, ConnectionStateKind.Connected));
            return result;
        }
        catch (OperationCanceledException)
        {
            if (deadlineCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                var timeoutEx = new ConnectionTimeoutException(connectionKey, deadline);
                onState(new ConnectionStateChangedEventArgs(
                    connectionKey, ConnectionStateKind.Failed,
                    error: timeoutEx.Message,
                    failureReason: ConnectionFailureReason.Timeout));
                throw timeoutEx;
            }

            onState(new ConnectionStateChangedEventArgs(
                connectionKey, ConnectionStateKind.Failed,
                error: "Connection cancelled",
                failureReason: ConnectionFailureReason.Cancelled));
            throw;
        }
        catch (Exception ex)
        {
            EmitFailure(onState, connectionKey, ex, deadline,
                callerCancelled: ct.IsCancellationRequested);
            throw;
        }
    }

    /// <summary>
    /// Non-generic overload for bootstraps that return no value.
    /// </summary>
    public static Task RunWithDeadlineAsync(
        string connectionKey,
        TimeSpan deadline,
        Func<CancellationToken, Task> bootstrap,
        Action<ConnectionStateChangedEventArgs> onState,
        CancellationToken ct)
        => RunWithDeadlineAsync<object?>(
            connectionKey, deadline,
            async c => { await bootstrap(c).ConfigureAwait(false); return null; },
            onState, ct);

    private static void EmitFailure(
        Action<ConnectionStateChangedEventArgs> onState,
        string connectionKey,
        Exception ex,
        TimeSpan deadline,
        bool callerCancelled)
    {
        var reason = ClassifyException(ex, callerCancelled);
        onState(new ConnectionStateChangedEventArgs(
            connectionKey, ConnectionStateKind.Failed,
            error: ex.Message,
            failureReason: reason));
    }

    internal static ConnectionFailureReason ClassifyException(
        Exception ex, bool callerCancelled)
    {
        if (ex is ConnectionTimeoutException) return ConnectionFailureReason.Timeout;
        if (ex is ConnectionFailedException cfx) return cfx.Reason;
        if (ex is OperationCanceledException)
            return callerCancelled
                ? ConnectionFailureReason.Cancelled
                : ConnectionFailureReason.Timeout;
        return ConnectionFailureReason.Unknown;
    }
}

/// <summary>
/// Event args fired on every connection state transition (disconnected, reconnecting, connected, failed).
/// </summary>
public sealed class ConnectionStateChangedEventArgs : EventArgs
{
    public string ConnectionKey { get; }
    public ConnectionStateKind State { get; }
    public int? Attempt { get; }
    public int? MaxAttempts { get; }
    public string? Error { get; }

    /// <summary>
    /// Specific failure category. Only meaningful when <see cref="State"/>
    /// is <see cref="ConnectionStateKind.Failed"/>.
    /// </summary>
    public ConnectionFailureReason? FailureReason { get; }

    /// <summary>
    /// Bootstrap stage currently in progress (e.g. "bootstrap:upload", "bootstrap:probe",
    /// "bridge:connect"). Only populated during <see cref="ConnectionStateKind.Reconnecting"/>
    /// or <see cref="ConnectionStateKind.Connecting"/> progress reports;
    /// null for simple state transitions.
    /// </summary>
    public string? Stage { get; }

    /// <summary>
    /// Human-readable progress message for the current stage (e.g.
    /// "Uploading session server... 42MB / 130MB (32%)"). Only populated
    /// during per-chunk progress reports; null for simple state transitions.
    /// </summary>
    public string? StageMessage { get; }

    public ConnectionStateChangedEventArgs(
        string connectionKey,
        ConnectionStateKind state,
        int? attempt = null,
        int? maxAttempts = null,
        string? error = null,
        ConnectionFailureReason? failureReason = null,
        string? stage = null,
        string? stageMessage = null)
    {
        ConnectionKey = connectionKey;
        State = state;
        Attempt = attempt;
        MaxAttempts = maxAttempts;
        Error = error;
        FailureReason = failureReason;
        Stage = stage;
        StageMessage = stageMessage;
    }
}

/// <summary>
/// Event args fired when the initial bootstrap of a workspace connection fails.
/// Carries the connection key and config so subscribers can run diagnostics.
/// </summary>
public sealed class WorkspaceBootstrapFailedEventArgs : EventArgs
{
    public string Key { get; }
    public WorkspaceTransportConfig Config { get; }
    public Exception Exception { get; }

    public WorkspaceBootstrapFailedEventArgs(string key, WorkspaceTransportConfig config, Exception exception)
    {
        Key = key;
        Config = config;
        Exception = exception;
    }
}

/// <summary>
/// Singleton manager for workspace connections. Returns a shared connection per host,
/// creating and bootstrapping on first access. Automatically reconnects on transient
/// SSH drops with exponential backoff.
/// </summary>
public sealed class WorkspaceConnectionManager : ISessionBridgeManager, IDisposable
{
    private const int MaxBackoffMs = 30_000;
    // Bound reconnect so a dead host eventually surfaces ReconnectFailed instead of retrying
    // forever. Generous for a VPN-first product: ~31s ramp + 25×30s ≈ 13min before giving up.
    private const int MaxReconnectAttempts = 30;

    /// <summary>
    /// Hard deadline for the initial bootstrap of a new workspace connection.
    /// Raised to 120s so per-stage timeouts (probe 10s, deploy 30s, daemon-start 35s,
    /// bridge-verify 5s) can each produce a meaningful stage-specific error before this
    /// outer deadline fires. The former 15s ceiling caused the inner per-stage context
    /// ("timed out during daemon-start stage") to be discarded in favour of a generic
    /// "timed out after 15s" message. Exceeding this raises
    /// <see cref="ConnectionTimeoutException"/> and emits a Failed(Timeout) state transition.
    /// Configurable for tests; also honours the <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c>
    /// env var so E2E runners can shorten the deadline without recompiling.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = ReadConnectTimeoutEnv(TimeSpan.FromSeconds(120));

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

    private static readonly Lazy<WorkspaceConnectionManager> Instance = new(
        () => new WorkspaceConnectionManager(), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly ConcurrentDictionary<string, WorkspaceConnection> _connections = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectLocks = new();
    private readonly ConcurrentDictionary<string, Task> _reconnectTasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectCts = new();
    // CTS registry for in-progress initial bootstrap attempts so workspace:cancel
    // can cut an RunWithDeadlineAsync mid-connect. Key cleared on exit of GetOrCreateAsync.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inProgressCts = new();
    private readonly ConcurrentDictionary<string, WorkspaceTransportConfig> _lastConfigs = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    /// <summary>
    /// Gets the singleton instance.
    /// </summary>
    public static WorkspaceConnectionManager Default => Instance.Value;

    /// <summary>
    /// Set this to provide passwords for SSH connections requiring interactive auth.
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

    /// <summary>
    /// Fired when a connection is re-established after a transient drop.
    /// </summary>
    public event EventHandler<WorkspaceReconnectedEventArgs>? Reconnected;

    /// <summary>
    /// Fired when all reconnect attempts are exhausted for a connection.
    /// </summary>
    public event EventHandler<WorkspaceReconnectFailedEventArgs>? ReconnectFailed;

    /// <summary>
    /// Fired when the initial bootstrap of a new connection fails (not reconnect attempts).
    /// Subscribers can run diagnostics in the background.
    /// </summary>
    public event EventHandler<WorkspaceBootstrapFailedEventArgs>? BootstrapFailed;

    /// <summary>
    /// Fired on every connection state transition: disconnected, reconnecting, connected, failed.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    // ISessionBridgeManager implementation
    event EventHandler<SessionBridgeReconnectedEventArgs>? ISessionBridgeManager.BridgeReconnected
    {
        add => _bridgeReconnected += value;
        remove => _bridgeReconnected -= value;
    }
    private event EventHandler<SessionBridgeReconnectedEventArgs>? _bridgeReconnected;

    event EventHandler<SessionBridgeReconnectFailedEventArgs>? ISessionBridgeManager.BridgeReconnectFailed
    {
        add => _bridgeReconnectFailed += value;
        remove => _bridgeReconnectFailed -= value;
    }
    private event EventHandler<SessionBridgeReconnectFailedEventArgs>? _bridgeReconnectFailed;

    /// <summary>
    /// Gets or creates a workspace connection for the given config.
    /// Connections are shared per host:port key. Thread-safe.
    /// </summary>
    public async Task<WorkspaceConnection> GetOrCreateAsync(WorkspaceTransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(WorkspaceConnectionManager));

        var key = BuildKey(config);

        // Fast path: already connected
        if (_connections.TryGetValue(key, out var existing) &&
            existing.State == WorkspaceConnectionState.Connected)
        {
            return existing;
        }

        // Slow path: need to connect (one at a time per host)
        var connectLock = _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await connectLock.WaitAsync(ct);

        try
        {
            // Double-check after acquiring lock
            if (_connections.TryGetValue(key, out existing) &&
                existing.State == WorkspaceConnectionState.Connected)
            {
                return existing;
            }

            // Remove stale connection if any
            if (existing is not null)
            {
                _connections.TryRemove(key, out _);
                existing.Dispose();
            }

            var connection = new WorkspaceConnection(config);
            connection.PasswordProvider = PasswordProvider is null
                ? null
                : async host =>
                {
                    if (BeagleTrace.IsEnabled(BeagleTrace.Category.Auth))
                    {
                        BeagleTrace.Emit(BeagleTrace.Category.Auth, "auth_prompt", new
                        {
                            connectionKey = key,
                            host,
                        });
                    }
                    return await PasswordProvider(host).ConfigureAwait(false);
                };
            connection.Disconnected += OnConnectionDisconnected;

            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_create", new
                {
                    connectionKey = key,
                    hostname = config.Hostname,
                    port = config.Port,
                });
            }

            // Register an in-progress CTS so workspace:cancel can interrupt mid-bootstrap.
            using var inProgressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _inProgressCts[key] = inProgressCts;

            // Wrap caller's progress to also fire ConnectionStateChanged so the
            // frontend overlay shows per-stage messages during initial bootstrap.
            var connectProgress = new SyncProgress<ConnectionProgress>(report =>
            {
                progress?.Report(report);
                ConnectionStateChanged?.Invoke(this,
                    new ConnectionStateChangedEventArgs(
                        key, ConnectionStateKind.Connecting,
                        stage: report.Stage,
                        stageMessage: report.Message));
            });

            // Times each named bootstrap stage (ssh:auth, bridge:connect, bootstrap:deploy, …).
            // Wrapping here covers every workspace connect path, since SmHandler and
            // WorkspaceMessageHandler both funnel their progress reporters through this method.
            var timedProgress = PerfStageTimer.Wrap(connectProgress, key);

            try
            {
                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: ConnectTimeout,
                    bootstrap: c => connection.ConnectAsync(c, timedProgress),
                    onState: e =>
                    {
                        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
                        {
                            BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
                            {
                                connectionKey = e.ConnectionKey,
                                state = e.State.ToString(),
                                attempt = e.Attempt,
                                error = e.Error,
                                failureReason = e.FailureReason?.ToString(),
                            });
                        }
                        ConnectionStateChanged?.Invoke(this, e);
                    },
                    ct: inProgressCts.Token).ConfigureAwait(false);

                _connections[key] = connection;
                _lastConfigs[key] = config;
                return connection;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Fire BootstrapFailed so subscribers (e.g. WorkspaceMessageHandler)
                // can run diagnostics in the background. Skip when the caller cancelled
                // (user-initiated cancel — no point diagnosing an intentional abort).
                BootstrapFailed?.Invoke(this, new WorkspaceBootstrapFailedEventArgs(key, config, ex));
                throw;
            }
            finally
            {
                // Closes the final stage and records connect.total, for successes and
                // failures alike — a slow failure is as interesting as a slow success.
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
    /// Fires Failed(Cancelled) via RunWithDeadlineAsync's onCanceled path.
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

    /// <summary>
    /// ISessionBridgeManager implementation — delegates to GetOrCreateAsync.
    /// </summary>
    async Task<ISessionBridge> ISessionBridgeManager.GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct, IProgress<ConnectionProgress>? progress)
    {
        if (config is not WorkspaceTransportConfig wsConfig)
            throw new ArgumentException($"Expected WorkspaceTransportConfig, got {config.GetType().Name}");
        return await GetOrCreateAsync(wsConfig, ct, progress);
    }

    /// <summary>
    /// ISessionBridgeManager implementation — delegates to Remove.
    /// </summary>
    void ISessionBridgeManager.RemoveBridge(TransportConfig config)
    {
        if (config is WorkspaceTransportConfig wsConfig)
            Remove(wsConfig);
    }

    /// <summary>
    /// Tries to get an existing connected connection by key, without creating a new one.
    /// Returns true if a connected connection exists for the key.
    /// </summary>
    public bool TryGetConnection(string connectionKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out WorkspaceConnection? connection)
    {
        if (_connections.TryGetValue(connectionKey, out var existing) &&
            existing.State == WorkspaceConnectionState.Connected)
        {
            connection = existing;
            return true;
        }

        connection = null;
        return false;
    }

    /// <summary>
    /// Removes and disposes the connection for the given config, if one exists.
    /// </summary>
    public void Remove(WorkspaceTransportConfig config)
    {
        var key = BuildKey(config);

        if (_connections.TryRemove(key, out var connection))
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_dispose", new
                {
                    connectionKey = key,
                    reason = "remove",
                });
            }
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
    }

    /// <summary>
    /// Gracefully disconnects a connection by key. Cancels any in-progress reconnect,
    /// removes the connection from cache, disposes it, and fires Disconnected state.
    /// Does NOT trigger auto-reconnect (intentional disconnect).
    /// </summary>
    public void Disconnect(string connectionKey)
    {
        if (Volatile.Read(ref _disposed) == 1) return;

        // Cancel any in-progress reconnect first
        CancelReconnect(connectionKey);

        // Remove and dispose the connection
        if (_connections.TryRemove(connectionKey, out var connection))
        {
            if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
            {
                BeagleTrace.Emit(BeagleTrace.Category.Transport, "bridge_dispose", new
                {
                    connectionKey,
                    reason = "disconnect",
                });
            }
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }

        // Remove cached config so reconnect cannot be triggered for this key
        _lastConfigs.TryRemove(connectionKey, out _);

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
            {
                connectionKey,
                state = nameof(ConnectionStateKind.Disconnected),
                source = "disconnect",
            });
        }

        // Fire disconnected state so frontend knows
        ConnectionStateChanged?.Invoke(this,
            new ConnectionStateChangedEventArgs(connectionKey, ConnectionStateKind.Disconnected));

        Console.Error.WriteLine(
            $"[WorkspaceConnectionManager] Intentionally disconnected {connectionKey}");
    }

    /// <summary>
    /// Cancels an in-progress reconnect loop for the given connection key and fires the Failed state.
    /// </summary>
    public void CancelReconnect(string connectionKey)
    {
        if (_reconnectCts.TryRemove(connectionKey, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    /// <summary>
    /// Triggers a manual reconnect for the given connection key.
    /// Cancels any existing reconnect loop, resets backoff, and starts a fresh attempt.
    /// Returns false if no config is known for the key.
    /// </summary>
    public bool TriggerReconnect(string connectionKey)
    {
        if (Volatile.Read(ref _disposed) == 1) return false;

        // Cancel any existing reconnect loop first
        CancelReconnect(connectionKey);

        // Wait for the old reconnect task to drain
        if (_reconnectTasks.TryRemove(connectionKey, out var oldTask))
        {
            // Don't await — just let it finish in background after cancel
        }

        if (!_lastConfigs.TryGetValue(connectionKey, out var config))
            return false;

        // Remove stale connection if present
        if (_connections.TryRemove(connectionKey, out var stale))
        {
            stale.Disconnected -= OnConnectionDisconnected;
            stale.Dispose();
        }

        // Start fresh reconnect with a new CTS
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _reconnectCts[connectionKey] = cts;
        _reconnectTasks[connectionKey] = ReconnectAsync(connectionKey, config, cts);
        return true;
    }

    private void OnConnectionDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (sender is not WorkspaceConnection connection) return;

        // Find and remove the disconnected connection by reference
        string? disconnectedKey = null;
        foreach (var (key, existing) in _connections)
        {
            if (ReferenceEquals(existing, connection))
            {
                _connections.TryRemove(key, out _);
                connection.Disconnected -= OnConnectionDisconnected;
                disconnectedKey = key;
                break;
            }
        }

        // Dispose the dead connection. ReconnectAsync always builds a brand-new WorkspaceConnection
        // (it never reuses this instance), so once it's out of _connections nothing else can release
        // it. On a watchdog-declared death (no EOF), skipping Dispose leaks the SshClient, the read
        // loop, and every pending request TCS — and callers with long-lived tokens hang forever
        // because FailAllPending only runs from the read-loop's finally, which won't run here.
        connection.Dispose();

        // Start background reconnect if not disposed and we found the key
        if (disconnectedKey is null || Volatile.Read(ref _disposed) == 1) return;

        ConnectionStateChanged?.Invoke(this,
            new ConnectionStateChangedEventArgs(disconnectedKey, ConnectionStateKind.Disconnected));

        var config = connection.Config;
        _ = _reconnectTasks.GetOrAdd(disconnectedKey, key =>
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _reconnectCts[key] = cts;
            return ReconnectAsync(key, config, cts);
        });
    }

    private async Task ReconnectAsync(string key, WorkspaceTransportConfig config,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        Exception lastException = new IOException("Reconnect failed");

        try
        {
            for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
            {
                if (ct.IsCancellationRequested) break;

                if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
                {
                    BeagleTrace.Emit(BeagleTrace.Category.Transport, "connection_state", new
                    {
                        connectionKey = key,
                        state = nameof(ConnectionStateKind.Reconnecting),
                        attempt,
                    });
                }

                ConnectionStateChanged?.Invoke(this,
                    new ConnectionStateChangedEventArgs(
                        key, ConnectionStateKind.Reconnecting,
                        attempt: attempt, maxAttempts: MaxReconnectAttempts));

                // Exponential backoff: 1s, 2s, 4s, 8s, 16s, 30s, 30s, ...
                var delayMs = attempt <= 5
                    ? 1000 * (1 << (attempt - 1))
                    : MaxBackoffMs;
                Console.Error.WriteLine(
                    $"[WorkspaceConnectionManager] Reconnect attempt {attempt} " +
                    $"for {key} in {delayMs}ms");

                try
                {
                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (ct.IsCancellationRequested) break;

                WorkspaceConnection? newConnection = null;
                var connected = false;
                try
                {
                    // If someone called GetOrCreateAsync during reconnect, a new
                    // connection may already be in place. Skip reconnect in that case.
                    if (_connections.TryGetValue(key, out var current) &&
                        current.State == WorkspaceConnectionState.Connected)
                    {
                        Console.Error.WriteLine(
                            $"[WorkspaceConnectionManager] Connection for {key} " +
                            "already re-established externally, skipping reconnect");
                        ConnectionStateChanged?.Invoke(this,
                            new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
                        Reconnected?.Invoke(this,
                            new WorkspaceReconnectedEventArgs(key, current));
                        _bridgeReconnected?.Invoke(this,
                            new SessionBridgeReconnectedEventArgs(key, current));
                        return;
                    }

                    newConnection = new WorkspaceConnection(config);
                    newConnection.PasswordProvider = PasswordProvider;
                    newConnection.Disconnected += OnConnectionDisconnected;

                    // Forward per-stage progress reports to the frontend so the
                    // reconnect overlay shows which phase (ssh:auth, bootstrap:probe,
                    // bootstrap:upload, bootstrap:deploy, bridge:connect, bridge:verify)
                    // is in progress, including per-chunk upload messages.
                    var reconnectAttempt = attempt;
                    var reconnectProgress = new SyncProgress<ConnectionProgress>(report =>
                    {
                        ConnectionStateChanged?.Invoke(this,
                            new ConnectionStateChangedEventArgs(
                                key, ConnectionStateKind.Reconnecting,
                                attempt: reconnectAttempt, maxAttempts: MaxReconnectAttempts,
                                stage: report.Stage,
                                stageMessage: report.Message));
                    });

                    await ConnectionTimeout.RunWithDeadlineAsync(
                        connectionKey: key,
                        deadline: ConnectTimeout,
                        bootstrap: c => newConnection.ConnectAsync(c, reconnectProgress),
                        onState: e =>
                        {
                            var forwarded = MapReconnectAttemptState(e, key, attempt);
                            if (forwarded is null) return;
                            ConnectionStateChanged?.Invoke(this, forwarded);
                        },
                        ct: ct).ConfigureAwait(false);

                    // Publish under the per-key connect lock so we don't clobber a connection
                    // that GetOrCreateAsync established concurrently (it holds this same lock for
                    // its whole bootstrap and writes _connections[key] at the end). Without this,
                    // an unconditional overwrite here orphans that live connection. If GetOrCreate
                    // won the race, keep its connection and drop ours (the finally disposes it).
                    var connectLock = _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                    await connectLock.WaitAsync(ct).ConfigureAwait(false);
                    WorkspaceConnection published;
                    try
                    {
                        if (_connections.TryGetValue(key, out var concurrent) &&
                            concurrent.State == WorkspaceConnectionState.Connected)
                        {
                            published = concurrent;
                        }
                        else
                        {
                            _connections[key] = newConnection;
                            _lastConfigs[key] = config;
                            connected = true;
                            published = newConnection;
                        }
                    }
                    finally
                    {
                        connectLock.Release();
                    }

                    Console.Error.WriteLine(
                        $"[WorkspaceConnectionManager] Reconnected to {key} on attempt {attempt}");

                    ConnectionStateChanged?.Invoke(this,
                        new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
                    Reconnected?.Invoke(this,
                        new WorkspaceReconnectedEventArgs(key, published));
                    _bridgeReconnected?.Invoke(this,
                        new SessionBridgeReconnectedEventArgs(key, published));
                    return;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Per-attempt deadline fired via RunWithDeadlineAsync internal CTS —
                    // this branch should not be reached (RunWithDeadlineAsync converts to
                    // ConnectionTimeoutException), but guard just in case.
                    lastException = new ConnectionTimeoutException(key, ConnectTimeout);
                    Console.Error.WriteLine(
                        $"[WorkspaceConnectionManager] Reconnect attempt {attempt} " +
                        $"timed out for {key}, continuing");
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConnectionTimeoutException ex)
                {
                    lastException = ex;
                    Console.Error.WriteLine(
                        $"[WorkspaceConnectionManager] Reconnect attempt {attempt} " +
                        $"timed out for {key} after {ConnectTimeout.TotalSeconds:F1}s, continuing");
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    Console.Error.WriteLine(
                        $"[WorkspaceConnectionManager] Reconnect attempt {attempt} " +
                        $"failed for {key}: {ex.Message}");
                }
                finally
                {
                    // A failed/cancelled attempt must not leak its half-built connection (SSH
                    // socket, spawned processes, event subscription). Dispose unless it was the
                    // one published above; a full retry ramp otherwise leaks one per attempt.
                    if (newConnection is not null && !connected)
                    {
                        newConnection.Disconnected -= OnConnectionDisconnected;
                        newConnection.Dispose();
                    }
                }
            }

            // Reached on cancellation OR after exhausting MaxReconnectAttempts — fire Failed.
            Console.Error.WriteLine(
                $"[WorkspaceConnectionManager] Reconnect ended for {key} " +
                $"(cancelled={ct.IsCancellationRequested}) — giving up");

            ConnectionStateChanged?.Invoke(this,
                new ConnectionStateChangedEventArgs(
                    key, ConnectionStateKind.Failed,
                    error: lastException.Message));
            ReconnectFailed?.Invoke(this,
                new WorkspaceReconnectFailedEventArgs(key, lastException));
            _bridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, lastException));
        }
        finally
        {
            // Only tear down OUR OWN bookkeeping. A concurrent TriggerReconnect may have already
            // cancelled us and installed a fresh cts/task for this key; removing "whatever is in
            // the dict" would strip the new loop's entries and dispose its live CTS, making it
            // burn every attempt instantly and report failure on a reachable host.
            if (_reconnectCts.TryGetValue(key, out var currentCts) && ReferenceEquals(currentCts, cts))
            {
                _reconnectCts.TryRemove(key, out _);
                _reconnectTasks.TryRemove(key, out _);
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// SSH-only per-attempt state remap for the reconnect loop. Deliberately NOT shared with
    /// <see cref="WslConnectionManager"/>: only the SSH path runs its reconnect attempts through
    /// <see cref="ConnectionTimeout.RunWithDeadlineAsync{T}"/>, so only it has a per-attempt
    /// Connected/Failed stream that has to be reshaped before reaching the frontend.
    ///
    /// Returns null when the event must be swallowed (Connected — the loop fires that itself,
    /// alongside Reconnected/BridgeReconnected), a Reconnecting rewrite when the attempt failed
    /// (so the UI shows "attempt N of 30 failed" rather than a terminal Failed), and the original
    /// event otherwise.
    /// </summary>
    internal static ConnectionStateChangedEventArgs? MapReconnectAttemptState(
        ConnectionStateChangedEventArgs e, string key, int attempt)
    {
        if (e.State == ConnectionStateKind.Connected) return null;

        return e.State == ConnectionStateKind.Failed
            ? new ConnectionStateChangedEventArgs(
                key, ConnectionStateKind.Reconnecting,
                attempt: attempt, maxAttempts: MaxReconnectAttempts,
                error: e.Error, failureReason: e.FailureReason)
            : e;
    }

    private static string BuildKey(WorkspaceTransportConfig config)
    {
        var user = config.Username ?? Environment.UserName;
        return $"{user}@{config.Hostname}:{config.Port}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        if (BeagleTrace.IsEnabled(BeagleTrace.Category.Transport))
        {
            BeagleTrace.Emit(BeagleTrace.Category.Transport, "manager_dispose", new
            {
                connectionCount = _connections.Count,
            });
        }

        _disposeCts.Cancel();

        foreach (var (_, cts) in _reconnectCts)
            cts.Dispose();
        _reconnectCts.Clear();

        foreach (var (_, connection) in _connections)
        {
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
        _connections.Clear();

        foreach (var (_, semaphore) in _connectLocks)
        {
            semaphore.Dispose();
        }
        _connectLocks.Clear();

        _disposeCts.Dispose();
    }
}
