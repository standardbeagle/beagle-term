using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Shared JSON-RPC bridge lifecycle for the remote transports
/// (<see cref="WorkspaceConnection"/> over SSH, <see cref="WslConnection"/> over wsl.exe).
///
/// Owns the pieces that were byte-for-byte duplicated between them:
/// the live <see cref="SessionBridge"/> and its event wiring, the once-only disconnect
/// latch, the live-bridge health watchdog (loop + constants), the health-RPC verify,
/// and the not-connected send guards.
///
/// Everything transport-specific — probing, deploy, daemon start, how the --attach
/// channel is opened, connection state enums, error taxonomy — stays in the subclass and
/// is reached through the small hook surface below.
/// </summary>
public abstract class RemoteConnectionBase : ISessionBridge
{
    // --- Live-bridge health watchdog ---
    // A live connection only learns of remote daemon death if the `--attach` relay closes its
    // stdout (EOF), which surfaces in SessionBridge.ReadLoopAsync. When the daemon is
    // SIGKILL/OOM-killed while `--attach` lingers (or wsl.exe stays alive while the daemon inside
    // dies), no EOF arrives and the transport-level keepalive cannot help — the shell/sshd is
    // still alive, only the daemon died. This watchdog probes the daemon with `health` over the
    // bridge and raises Disconnected after consecutive failures.
    protected const int HealthWatchdogIntervalMs = 5_000;
    protected const int HealthWatchdogProbeTimeoutMs = 5_000;
    protected const int HealthWatchdogDeadThreshold = 2;

    /// <summary>
    /// The live JSON-RPC bridge over the current --attach channel. Replaced on every
    /// (re)attach; null while disconnected.
    /// </summary>
    private protected SessionBridge? _bridge;

    // Unsubscribes the current bridge's handlers deterministically (see
    // .claude/rules/event-subscriptions.md). Recreated per bridge, disposed by TeardownBridge.
    private EventSubscriptionTracker? _bridgeSubscriptions;

    // Health-watchdog cancellation. Cancelled/disposed by TeardownBridge and by a raised disconnect.
    private CancellationTokenSource? _bridgeMonitorCts;

    // Set once when a disconnect has been raised, so the read-loop EOF path and the health
    // watchdog cannot both fire Disconnected. Armed per-bridge in WireBridge.
    private int _disconnectRaised;

    /// <summary>Display identifier for the connection (e.g. "user@host", "WSL:Ubuntu").</summary>
    public abstract string Host { get; }

    /// <summary>
    /// Asked before a connect restarts a session server that is currently SERVING, ending the
    /// PTY sessions and agent chats it holds. Defaults to allowing it, which is what a headless
    /// caller (tests, E2E) wants and what the code did before the question existed; the GUI
    /// replaces this with one that actually asks the user.
    /// </summary>
    public Utilities.IServerReplacementConfirmer ReplacementConfirmer { get; set; }
        = Utilities.AllowServerReplacement.Instance;

    /// <summary>Stable identity for this connection, used when asking about replacement.</summary>
    public virtual string ConnectionKey => Host;

    /// <summary>Fired when a notification arrives from the session server.</summary>
    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;

    /// <summary>Fired when the bridge connection is lost. Raised at most once per bridge.</summary>
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    public abstract void Dispose();

    // --- Subclass hooks -----------------------------------------------------

    /// <summary>True when the subclass's connection state permits RPC traffic.</summary>
    protected abstract bool IsConnected { get; }

    /// <summary>Message for the <see cref="InvalidOperationException"/> thrown by the send guards.</summary>
    protected abstract string NotConnectedMessage { get; }

    /// <summary>
    /// Per-transport budget for the health-RPC readiness probe. Deliberately NOT unified:
    /// a cold WSL daemon's first runspace open is far slower than an SSH host's.
    /// </summary>
    protected abstract int BridgeVerifyTimeoutMs { get; }

    /// <summary>Transport-specific diagnostic sink.</summary>
    protected abstract void LogBridge(string message);

    /// <summary>Reason text carried on the Disconnected event when the watchdog gives up.</summary>
    protected abstract string WatchdogDeadReason { get; }

    /// <summary>Message used when the bridge is missing at verify time.</summary>
    protected abstract string BridgeExitedImmediatelyMessage { get; }

    /// <summary>Builds the transport's exception type for a failed bridge verification.</summary>
    protected abstract Exception BridgeVerifyFailure(string message);

    /// <summary>
    /// Called once, under the disconnect latch, before the Disconnected event is raised.
    /// Implementations set their connection state and log. Return false to swallow the event
    /// (e.g. a connection that never reached Connected).
    /// </summary>
    protected abstract bool OnDisconnecting(TransportDisconnectedEventArgs e);

    /// <summary>
    /// Pure decision: the live bridge is presumed dead once <c>health</c> probes fail this many
    /// times in a row. Overridden where a subclass exposes the same decision as a testable static.
    /// </summary>
    protected virtual bool IsPresumedDead(int consecutiveFailedProbes) =>
        consecutiveFailedProbes >= HealthWatchdogDeadThreshold;

    // --- Bridge wiring ------------------------------------------------------

    /// <summary>
    /// Adopts a freshly-opened bridge: wires its events, arms the disconnect latch for THIS
    /// bridge, and starts its read loop.
    /// </summary>
    /// <remarks>
    /// Arming here — immediately before the read loop can fire, rather than once at ConnectAsync
    /// entry — is load-bearing. Arming at entry was a bug: a disconnect during the first --attach
    /// (during bridge:verify) latched the flag, and the successful retry then reached Connected
    /// without re-arming, so the next real disconnect early-returned forever (no event, no
    /// reconnect, all RPCs hang). Re-arming AFTER reaching Connected is the inverse bug: it can
    /// re-arm away a disconnect that already fired. Each --attach gets its own armed latch, here.
    /// </remarks>
    // private protected: SessionBridge is internal, so this hook is assembly-internal too.
    private protected void WireBridge(SessionBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);

        _bridge = bridge;

        var subscriptions = new EventSubscriptionTracker(LogBridge);
        subscriptions.Track(
            () => bridge.NotificationReceived += OnBridgeNotification,
            () => bridge.NotificationReceived -= OnBridgeNotification);
        subscriptions.Track(
            () => bridge.Disconnected += OnBridgeDisconnected,
            () => bridge.Disconnected -= OnBridgeDisconnected);
        _bridgeSubscriptions = subscriptions;

        Interlocked.Exchange(ref _disconnectRaised, 0);
        bridge.StartReading();
    }

    /// <summary>
    /// Stops the watchdog and tears down the current bridge (unsubscribe, dispose, clear).
    /// Safe to call repeatedly and when no bridge was ever wired.
    /// </summary>
    protected void TeardownBridge()
    {
        if (_bridgeMonitorCts is not null)
        {
            try { _bridgeMonitorCts.Cancel(); } catch { }
            _bridgeMonitorCts.Dispose();
            _bridgeMonitorCts = null;
        }

        _bridgeSubscriptions?.Dispose();
        _bridgeSubscriptions = null;

        _bridge?.Dispose();
        _bridge = null;
    }

    private void OnBridgeNotification(object? sender, WorkspaceNotificationEventArgs e)
    {
        NotificationReceived?.Invoke(this, e);
    }

    /// <summary>
    /// Idempotent disconnect path: the read-loop EOF path (SessionBridge.Disconnected) and the
    /// health watchdog can both reach here — only the first wins, so Disconnected fires exactly once.
    /// </summary>
    protected void OnBridgeDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0)
            return;

        var shouldRaise = OnDisconnecting(e);

        // Stop the watchdog (no-op when this IS the watchdog path).
        try { _bridgeMonitorCts?.Cancel(); }
        catch (ObjectDisposedException) { /* already torn down */ }

        if (shouldRaise)
            Disconnected?.Invoke(this, e);
    }

    // --- Send guards --------------------------------------------------------

    public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        var bridge = _bridge;
        if (!IsConnected || bridge is null)
            throw new InvalidOperationException(NotConnectedMessage);

        return bridge.SendRequestAsync(method, @params, ct);
    }

    public Task SendNotificationAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        var bridge = _bridge;
        if (!IsConnected || bridge is null)
            throw new InvalidOperationException(NotConnectedMessage);

        return bridge.SendNotificationAsync(method, @params, ct);
    }

    // --- Verify -------------------------------------------------------------

    /// <summary>
    /// Verifies the bridge is alive by sending a lightweight <c>health</c> RPC probe.
    /// The response proves the JSON-RPC channel is functional end-to-end (replacing the
    /// former hope-based fixed delay, which produced false "bridge alive" conclusions).
    /// </summary>
    /// <param name="stderrProvider">
    /// Optional accessor for already-collected --attach stderr, appended to the timeout message.
    /// </param>
    protected async Task VerifyBridgeAliveCoreAsync(CancellationToken ct,
        Func<string?>? stderrProvider = null)
    {
        var bridge = _bridge;
        if (bridge is null)
            throw BridgeVerifyFailure(BridgeExitedImmediatelyMessage);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(BridgeVerifyTimeoutMs);

        JsonRpcResponse response;
        try
        {
            response = await bridge.SendRequestAsync("health", null, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var stderr = stderrProvider?.Invoke();
            var detail = string.IsNullOrWhiteSpace(stderr)
                ? $"Bridge health probe timed out after {BridgeVerifyTimeoutMs / 1000}s on {Host}"
                : $"Bridge health probe timed out after {BridgeVerifyTimeoutMs / 1000}s on {Host}: {stderr.Trim()}";
            throw BridgeVerifyFailure(detail);
        }

        if (response.Error is not null)
            throw BridgeVerifyFailure($"Bridge health probe failed on {Host}: {response.Error}");

        var status = response.Result?.GetProperty("status").GetString();
        if (status != "ok")
        {
            var reason = response.Result?.TryGetProperty("reason", out var r) == true
                ? r.GetString()
                : "unknown";
            throw BridgeVerifyFailure(
                $"Bridge is not ready on {Host} (status: {status}, reason: {reason})");
        }

        LogBridge($"Bridge health probe passed on {Host}");
    }

    // --- Watchdog -----------------------------------------------------------

    /// <summary>
    /// Starts the live-bridge health watchdog. Cancellation is owned by the internal CTS,
    /// which <see cref="TeardownBridge"/> and a raised disconnect tear down.
    /// </summary>
    protected void StartHealthWatchdog()
    {
        _bridgeMonitorCts?.Cancel();
        _bridgeMonitorCts?.Dispose();
        _bridgeMonitorCts = new CancellationTokenSource();
        _ = HealthWatchdogLoopAsync(_bridgeMonitorCts.Token);
    }

    private async Task HealthWatchdogLoopAsync(CancellationToken ct)
    {
        var consecutiveFailures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(HealthWatchdogIntervalMs, ct);

                var bridge = _bridge;
                if (bridge is null)
                    return;

                // A busy daemon is not a dead daemon. If the bridge received any data within the
                // last interval, the daemon is alive (e.g. a long file/ps command is streaming);
                // skip the probe so a slow command can never look like a disconnect.
                if (DateTime.UtcNow - bridge.LastActivityUtc <
                    TimeSpan.FromMilliseconds(HealthWatchdogIntervalMs))
                {
                    consecutiveFailures = 0;
                    continue;
                }

                bool healthy;
                try
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probeCts.CancelAfter(HealthWatchdogProbeTimeoutMs);
                    var response = await bridge.SendRequestAsync("health", null, probeCts.Token);
                    healthy = response.Error is null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return; // disconnecting / disposed
                }
                catch
                {
                    healthy = false; // probe timed out or the channel errored
                }

                // Re-check activity: a response/notification may have arrived during the probe,
                // which also proves liveness even if our health request itself was starved.
                if (healthy ||
                    DateTime.UtcNow - bridge.LastActivityUtc <
                        TimeSpan.FromMilliseconds(HealthWatchdogProbeTimeoutMs))
                {
                    consecutiveFailures = 0;
                    continue;
                }

                consecutiveFailures++;
                LogBridge($"Health watchdog: probe failed ({consecutiveFailures}/{HealthWatchdogDeadThreshold})");

                if (IsPresumedDead(consecutiveFailures))
                {
                    LogBridge($"Health watchdog: daemon on {Host} presumed dead — raising Disconnected");
                    OnBridgeDisconnected(this, new TransportDisconnectedEventArgs(WatchdogDeadReason));
                    return;
                }
            }
        }
        catch (OperationCanceledException) { /* expected on disconnect / dispose */ }
        catch (ObjectDisposedException)
        {
            // The monitor CTS was disposed (TeardownBridge / StartHealthWatchdog Cancel()+Dispose())
            // in the narrow window between the loop observing !IsCancellationRequested and awaiting
            // Task.Delay on its token. Equivalent to cancellation — exit quietly, not as an
            // unobserved task exception.
        }
    }
}
