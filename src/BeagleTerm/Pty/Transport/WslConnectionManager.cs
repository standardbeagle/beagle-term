namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Singleton manager for WSL connections. One connection per distro name.
/// Implements ISessionBridgeManager for use by WorkspacePtyTransport.
///
/// The registries, connect-lock discipline, backoff schedule, attempt ceiling, and reconnect
/// event ordering live in <see cref="RemoteConnectionManagerBase{TConn,TConfig}"/>. This
/// transport is deliberately the LEAN side of that base: no bootstrap-failure diagnostics event,
/// no interactive auth, no manual reconnect controls, and therefore no reconnect-CTS registry —
/// see <see cref="WorkspaceConnectionManager"/> for the SSH surplus and why it is not mirrored
/// here.
/// </summary>
internal sealed class WslConnectionManager
    : RemoteConnectionManagerBase<WslConnection, WslTransportConfig>
{
    private static readonly Lazy<WslConnectionManager> Instance = new(
        () => new WslConnectionManager(), LazyThreadSafetyMode.ExecutionAndPublication);

    public static WslConnectionManager Default => Instance.Value;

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
    ///
    /// Deliberately longer than <see cref="WorkspaceConnectionManager.ConnectTimeout"/> (120s):
    /// an SSH host is already booted, a stopped WSL2 distro is not.
    /// </summary>
    public override TimeSpan ConnectTimeout { get; set; }
        = ReadConnectTimeoutEnv(TimeSpan.FromSeconds(180));

    protected override string LogPrefix => nameof(WslConnectionManager);

    protected override string ReconnectFailedMessage => "WSL reconnect failed";

    protected override string BuildKey(WslTransportConfig config)
        => config.Distro ?? "default";

    protected override WslConnection CreateConnection(string key, WslTransportConfig config)
    {
        var connection = new WslConnection(config);
        connection.ReplacementConfirmer = EffectiveReplacementConfirmer;
        connection.Disconnected += OnConnectionDisconnected;
        return connection;
    }

    protected override Task BootstrapAsync(WslConnection connection, CancellationToken ct,
        IProgress<ConnectionProgress>? progress)
        => connection.ConnectAsync(ct, progress);

    protected override bool IsConnected(WslConnection connection)
        => connection.State == WslConnectionState.Connected;

    protected override WslTransportConfig GetConfig(WslConnection connection)
        => connection.Config;

    protected override void RaiseConnectionStateChanged(ConnectionStateChangedEventArgs e)
        => ConnectionStateChanged?.Invoke(this, e);

    protected override async Task<WslConnection?> TryReconnectAttemptAsync(
        string key, WslTransportConfig config, int attempt, CancellationToken ct)
    {
        // Use the same connectLock as GetOrCreateAsync to prevent two connections being
        // established simultaneously (reconnect task + explicit get-or-create racing after a
        // disconnect). SSH instead takes this lock only to publish, because its attempt runs
        // through the deadline wrapper and must not hold the lock for the whole bootstrap.
        var connectLock = GetConnectLock(key);
        await connectLock.WaitAsync(ct);

        try
        {
            if (Connections.TryGetValue(key, out var current) && IsConnected(current))
                return current;

            // The shared guard owns the two things this path used to lack: the attempt runs under
            // the manager's connect budget (it was bounded only by the SUM of its stage timeouts
            // — cold-boot 60s + probe 15s + deploy 30s + daemon-start 60s + verify retries, ~3.5
            // min — while holding the per-key connect lock, so every GetOrCreateAsync for the
            // distro queued behind it with no ceiling), and a connection that never reaches the
            // registry is unsubscribed and disposed instead of being leaked once per attempt.
            return await RunReconnectAttemptAsync(key, config, async (connection, deadline, token) =>
            {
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

                await ConnectionTimeout.RunWithDeadlineAsync(
                    connectionKey: key,
                    deadline: deadline,
                    bootstrap: c => connection.ConnectAsync(c, reconnectProgress),
                    // The loop owns this key's Reconnecting/Connected/Failed events; the wrapper's
                    // own transitions would duplicate them. WSL stays lean here — SSH remaps them
                    // (MapReconnectAttemptState) because it reports per-attempt detail.
                    onState: _ => { },
                    ct: token).ConfigureAwait(false);

                Connections[key] = connection;
                return connection;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            connectLock.Release();
        }
    }
}
