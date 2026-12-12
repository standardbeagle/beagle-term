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

    /// <summary>
    /// A user's Retry asks WSL again rather than reading a cached "not responding": the service may have been
    /// restarted a moment ago, which is exactly what the failure message told the user to do.
    /// </summary>
    public override bool TriggerReconnect(string connectionKey)
    {
        BeagleTerm.Utilities.WslHealth.Invalidate();
        return base.TriggerReconnect(connectionKey);
    }

    protected override string ReconnectFailedMessage => "WSL reconnect failed";

    protected override string BuildKey(WslTransportConfig config)
        => config.ConnectionKey!;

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
}
