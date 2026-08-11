using System.Collections.Concurrent;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Singleton manager for WSL connections. One connection per distro name.
/// Implements ISessionBridgeManager for use by WorkspacePtyTransport.
/// </summary>
internal sealed class WslConnectionManager : ISessionBridgeManager, IDisposable
{
    private const int MaxBackoffMs = 30_000;
    // Bound reconnect so a dead distro eventually surfaces BridgeReconnectFailed instead of
    // retrying forever (~31s ramp + 25×30s ≈ 13min before giving up).
    private const int MaxReconnectAttempts = 30;

    private static readonly Lazy<WslConnectionManager> Instance = new(
        () => new WslConnectionManager(), LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly ConcurrentDictionary<string, WslConnection> _connections = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectLocks = new();
    private readonly ConcurrentDictionary<string, Task> _reconnectTasks = new();
    // CTS registry for in-progress initial bootstrap attempts so workspace:cancel
    // can cut an RunWithDeadlineAsync mid-connect.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inProgressCts = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public static WslConnectionManager Default => Instance.Value;

    public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;
    public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;

    /// <summary>
    /// Fired on every connection state transition for WSL connections
    /// (Connecting, Connected, Failed, Disconnected). Parallels
    /// <see cref="WorkspaceConnectionManager.ConnectionStateChanged"/>.
    /// </summary>
    public event EventHandler<ConnectionStateChangedEventArgs>? ConnectionStateChanged;

    /// <summary>
    /// Hard deadline for the initial bootstrap. Sized so every per-stage timeout
    /// (cold-boot warm-up 60s, probe 10s, deploy 30s, daemon-start 60s) can each
    /// produce a meaningful stage-specific error before this outer deadline fires —
    /// a too-tight ceiling discards the inner stage context in favour of a generic
    /// timeout. The warm-up stage exists because the first wsl.exe call against a
    /// stopped distro pays the full WSL2 + systemd boot cost (~13.5s measured, worse
    /// under load), which previously blew the probe's 10s budget on cold connects.
    /// Configurable for tests via BEAGLE_CONNECT_TIMEOUT_SECONDS env var.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; }
        = WorkspaceConnectionManager.ReadConnectTimeoutEnv(TimeSpan.FromSeconds(180));

    public async Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config,
        CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(WslConnectionManager));

        if (config is not WslTransportConfig wslConfig)
            throw new ArgumentException($"Expected WslTransportConfig, got {config.GetType().Name}");

        var key = BuildKey(wslConfig);

        // Fast path
        if (_connections.TryGetValue(key, out var existing) &&
            existing.State == WslConnectionState.Connected)
        {
            return existing;
        }

        var connectLock = _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await connectLock.WaitAsync(ct);

        try
        {
            if (_connections.TryGetValue(key, out existing) &&
                existing.State == WslConnectionState.Connected)
            {
                return existing;
            }

            if (existing is not null)
            {
                _connections.TryRemove(key, out _);
                existing.Dispose();
            }

            var connection = new WslConnection(wslConfig);
            connection.Disconnected += OnConnectionDisconnected;

            using var inProgressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _inProgressCts[key] = inProgressCts;

            // Times each named bootstrap stage (wsl:start, wsl:probe, wsl:deploy, wsl:bridge)
            // using the same op names as the SSH path, so the two are directly comparable.
            var timedProgress = PerfStageTimer.Wrap(progress, key);

            try
            {
                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: ConnectTimeout,
                    bootstrap: c => connection.ConnectAsync(c, timedProgress),
                    onState: e => ConnectionStateChanged?.Invoke(this, e),
                    ct: inProgressCts.Token).ConfigureAwait(false);

                _connections[key] = connection;
                return connection;
            }
            finally
            {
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
    /// Cancels an in-progress initial bootstrap for the given WSL connection key.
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

    public void RemoveBridge(TransportConfig config)
    {
        if (config is not WslTransportConfig wslConfig) return;
        var key = BuildKey(wslConfig);

        if (_connections.TryRemove(key, out var connection))
        {
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
    }

    private void OnConnectionDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (sender is not WslConnection connection) return;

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

        if (disconnectedKey is null || Volatile.Read(ref _disposed) == 1) return;

        var config = connection.Config;
        _ = _reconnectTasks.GetOrAdd(disconnectedKey,
            key => ReconnectAsync(key, config, _disposeCts.Token));
    }

    private async Task ReconnectAsync(string key, WslTransportConfig config, CancellationToken ct)
    {
        Exception lastException = new IOException("WSL reconnect failed");

        try
        {
            for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
            {
                if (ct.IsCancellationRequested) break;

                // Exponential backoff: 1s, 2s, 4s, 8s, 16s, 30s, 30s, ...
                var delayMs = attempt <= 5 ? 1000 * (1 << (attempt - 1)) : MaxBackoffMs;
                Console.Error.WriteLine(
                    $"[WslConnectionManager] Reconnect attempt {attempt} " +
                    $"for {key} in {delayMs}ms");

                ConnectionStateChanged?.Invoke(this,
                    new ConnectionStateChangedEventArgs(
                        key, ConnectionStateKind.Reconnecting,
                        attempt: attempt, maxAttempts: MaxReconnectAttempts));

                try { await Task.Delay(delayMs, ct); }
                catch (OperationCanceledException) { break; }

                if (ct.IsCancellationRequested) break;

                // Use the same connectLock as GetOrCreateBridgeAsync to prevent two
                // connections being established simultaneously (reconnect task + explicit
                // GetOrCreateBridgeAsync call racing after a disconnect).
                var connectLock = _connectLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                await connectLock.WaitAsync(ct);

                try
                {
                    if (_connections.TryGetValue(key, out var current) &&
                        current.State == WslConnectionState.Connected)
                    {
                        ConnectionStateChanged?.Invoke(this,
                            new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
                        BridgeReconnected?.Invoke(this,
                            new SessionBridgeReconnectedEventArgs(key, current));
                        return;
                    }

                    var newConnection = new WslConnection(config);
                    newConnection.Disconnected += OnConnectionDisconnected;

                    // Forward per-stage progress reports to the frontend so the
                    // reconnect overlay shows which phase (probe/deploy/bridge) is slow.
                    var reconnectAttempt = attempt;
                    var reconnectProgress = new Progress<ConnectionProgress>(report =>
                    {
                        ConnectionStateChanged?.Invoke(this,
                            new ConnectionStateChangedEventArgs(
                                key, ConnectionStateKind.Reconnecting,
                                attempt: reconnectAttempt, maxAttempts: MaxReconnectAttempts,
                                stage: report.Stage));
                    });

                    await newConnection.ConnectAsync(ct, reconnectProgress);

                    _connections[key] = newConnection;

                    Console.Error.WriteLine(
                        $"[WslConnectionManager] Reconnected to {key} on attempt {attempt}");

                    ConnectionStateChanged?.Invoke(this,
                        new ConnectionStateChangedEventArgs(key, ConnectionStateKind.Connected));
                    BridgeReconnected?.Invoke(this,
                        new SessionBridgeReconnectedEventArgs(key, newConnection));
                    return;
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    lastException = ex;
                    Console.Error.WriteLine(
                        $"[WslConnectionManager] Reconnect attempt {attempt} " +
                        $"failed for {key}: {ex.Message}");
                }
                finally
                {
                    connectLock.Release();
                }
            }

            // Reached on cancellation OR after exhausting MaxReconnectAttempts — fire Failed.
            Console.Error.WriteLine(
                $"[WslConnectionManager] Reconnect cancelled for {key}");

            ConnectionStateChanged?.Invoke(this,
                new ConnectionStateChangedEventArgs(
                    key, ConnectionStateKind.Failed,
                    error: lastException.Message));
            BridgeReconnectFailed?.Invoke(this,
                new SessionBridgeReconnectFailedEventArgs(key, lastException));
        }
        finally
        {
            _reconnectTasks.TryRemove(key, out _);
        }
    }

    private static string BuildKey(WslTransportConfig config)
        => config.Distro ?? "default";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _disposeCts.Cancel();

        foreach (var (_, connection) in _connections)
        {
            connection.Disconnected -= OnConnectionDisconnected;
            connection.Dispose();
        }
        _connections.Clear();

        foreach (var (_, semaphore) in _connectLocks)
            semaphore.Dispose();
        _connectLocks.Clear();

        _disposeCts.Dispose();
    }
}
