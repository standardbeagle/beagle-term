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
    /// The id this connection's daemon gave it. Stated here because the interface's own answer is null, which a caller
    /// reads as "not known yet": nothing would then name this connection to the host as ours once its link is gone.
    /// </summary>
    public string? ClientId => _bridge?.ClientId;

    /// <summary>
    /// What this connect may do to the host (<see cref="RemoteConnectPolicy"/>). Set by the manager that
    /// builds the connection, before it connects; <see cref="RemoteConnectPolicy.AttachOnly"/> attaches to a
    /// running daemon and changes nothing on the host. Applied here, in the one bootstrap
    /// (<see cref="RunBootstrapSequenceAsync"/>), the one restart decision (<see cref="DecideForceRestartAsync"/>)
    /// and the probe's stale-socket step (<see cref="StaleSocketStep"/>), so neither transport can drift.
    /// </summary>
    public RemoteConnectPolicy ConnectPolicy { get; internal set; } = RemoteConnectPolicy.Full;

    /// <summary>The stage of an attach-only connect that asked the host itself (a host not asked fails earlier).</summary>
    internal const string AttachProbeStage = "attach:probe";

    /// <summary>True for <see cref="RemoteConnectPolicy.AttachOnly"/>.</summary>
    protected bool AttachOnly => ConnectPolicy == RemoteConnectPolicy.AttachOnly;

    /// <summary>
    /// The failure of an attach-only connect that found nothing to attach to. Its message is the fixed
    /// phrase for <see cref="ConnectionFailureReason.DaemonNotRunning"/>; <paramref name="detail"/> reaches
    /// the log only.
    /// </summary>
    private protected ConnectionFailedException NoDaemonToAttach(string stage, string detail) =>
        new(ConnectionFailureReason.DaemonNotRunning, detail: $"{Host}: {detail}", stage: stage, host: Host);

    /// <summary>
    /// Attach-only, before anything runs on the host: can it be serving at all? A transport whose host has
    /// to be BOOTED to be asked (a stopped WSL distro boots on the first wsl.exe call against it) answers
    /// here without booting it, and a host that is not up has no daemon to attach to. The default (SSH:
    /// the machine is up or the TCP connect fails) is yes.
    /// </summary>
    private protected virtual Task<bool> HostMayBeServingAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>
    /// Asked before a connect restarts a session server that is currently SERVING, ending the
    /// PTY sessions and agent chats it holds. The GUI assigns one that asks the user (through the
    /// same frontend dialog path credential prompts use); with nobody wired the answer is NO —
    /// the running daemon is kept and the client attaches to the older build — because a default
    /// of "yes" in front of a real user is the silent restart the question exists to prevent.
    /// A headless caller that wants the historical auto-approve assigns
    /// <see cref="Utilities.AllowServerReplacement.Instance"/> explicitly.
    /// </summary>
    public Utilities.IServerReplacementConfirmer ReplacementConfirmer { get; set; }
        = Utilities.RefuseServerReplacement.Instance;

    /// <summary>Stable identity for this connection, used when asking about replacement.</summary>
    public virtual string ConnectionKey => Host;

    /// <summary>The host's display name (its config's <c>HostLabel</c>), named in a question to the user.</summary>
    public virtual string? HostLabel => null;

    /// <summary>
    /// The manager's connect budget for the initial bootstrap, handed in for the duration of
    /// that connect so steps that wait on a PERSON can stop its clock
    /// (<see cref="ConfirmDeploymentAsync"/>). Null outside a managed connect (tests, a direct
    /// <c>ConnectAsync</c>), in which case nothing is suspended and nothing needs to be.
    /// </summary>
    internal ConnectDeadline? ConnectDeadline { get; set; }

    /// <summary>Fired when a notification arrives from the session server.</summary>
    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;

    /// <summary>Fired when the bridge connection is lost. Raised at most once per bridge.</summary>
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <inheritdoc cref="ISessionBridge.Closed"/>
    public event EventHandler? Closed;

    private int _closedRaised;

    /// <summary>
    /// Raises <see cref="Closed"/> at most once. Each subclass's <see cref="Dispose"/> calls it
    /// last, after its own teardown — a deliberate teardown unsubscribes the read loop first, so
    /// <see cref="Disconnected"/> is never raised for it and this is the only signal it ends.
    /// </summary>
    protected void RaiseClosed()
    {
        if (Interlocked.Exchange(ref _closedRaised, 1) != 0) return;
        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { BeagleTerm.App.DiagnosticLog.Log($"[{GetType().Name}] Closed handler threw: {ex.Message}"); }
    }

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

    /// <summary>
    /// True when the live bridge's read loop has already ended (its fail-fast flag is set) even
    /// though <see cref="IsConnected"/> has not yet been transitioned to a disconnected state.
    ///
    /// <para>
    /// The window is real and load-bearing: <see cref="SessionBridge"/>'s read loop sets its
    /// <c>_pendingClosed</c> flag and fails every in-flight request BEFORE it raises
    /// <c>Disconnected</c> — and <c>Disconnected</c> is what runs <see cref="OnDisconnecting"/> and
    /// transitions the transport's state. A manager reading only the state in that window hands
    /// out a bridge whose next request throws immediately. Consulting this closes the window: the
    /// connection is treated as not connected and rebuilt.
    /// </para>
    /// </summary>
    internal virtual bool IsBridgeClosed => _bridge?.IsClosed ?? false;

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
    // internal: SessionBridge is internal, so this hook is assembly-internal too. Internal rather
    // than private protected so tests can wire a scripted bridge and drive the verify path
    // without reflection.
    internal void WireBridge(SessionBridge bridge)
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
    /// Closes the transport's <c>--attach</c> relay — the process, channel and pipes the current
    /// bridge reads and writes through — and forgets it. Called only by
    /// <see cref="TeardownBridge"/>, at the one point in the teardown where it is safe and useful.
    /// Must tolerate being called with no relay open. The default has nothing to close.
    /// </summary>
    protected virtual void CloseRelay() { }

    /// <summary>
    /// Tears down the current bridge AND its relay, in the one order that is both quiet and quick.
    /// Safe to call repeatedly and when no bridge was ever wired.
    /// <list type="number">
    ///   <item>Stop the watchdog and unsubscribe from the bridge: closing the relay ends its read
    ///     loop, and a subscribed connection would take that EOF for a DROP — Disconnected, an
    ///     eviction, a reconnect loop — for a teardown it is doing on purpose.</item>
    ///   <item>Shut the bridge down (<see cref="SessionBridge.Shutdown"/>): no new request, every
    ///     pending one cancelled. Non-blocking.</item>
    ///   <item>Close the relay (<see cref="CloseRelay"/>). This is what ends the read loop: a read
    ///     on a relay pipe does not observe its token.</item>
    ///   <item>Dispose the bridge, whose join now finds the loop already over.</item>
    /// </list>
    /// Each transport used to dispose the bridge FIRST and close its relay after, so every
    /// dispose, reattach and restart waited out SessionBridge's 2s join on a read that could not
    /// end while the relay it was reading was still open.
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

        var bridge = _bridge;
        _bridge = null;
        bridge?.Shutdown();

        try { CloseRelay(); }
        catch (Exception ex) { LogBridge($"Closing the relay to {Host} failed: {ex.Message}"); }

        bridge?.Dispose();
    }

    /// <summary>
    /// Ends this connection ON PURPOSE because a successor replaces it (the doctor's restart /
    /// redeploy): raises <see cref="Disconnected"/> to whoever is attached — exactly what a drop
    /// would tell them, so every PTY pane and session context takes its usual path (forget the
    /// dead bridge, remember its client id for the takeover, wait for the manager's
    /// <c>BridgeReconnected</c>). The manager detaches its own handler first, since for it this is
    /// a replacement, not a drop to reconnect from; it disposes the connection after.
    ///
    /// <para>
    /// A replacement used to be silent: the manager unsubscribed and disposed, the teardown
    /// unsubscribed before closing, and the fresh connection came up through the initial-connect
    /// path, which raises no <c>BridgeReconnected</c>. Every pane kept a disposed connection and
    /// nothing ever re-attached it.
    /// </para>
    /// </summary>
    internal void EndForReplacement(string reason)
        => OnBridgeDisconnected(this, new TransportDisconnectedEventArgs(reason));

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

    // --- Deploy confirmation ------------------------------------------------

    /// <summary>
    /// The one place a connect asks before restarting a SERVING daemon. A deploy that flags
    /// <see cref="DeploymentDecision.ReplacesRunningServer"/> ends every PTY session and agent
    /// chat the daemon holds, so the user decides — not the version comparison. Returns true
    /// when the deploy may proceed (nothing running is replaced, or the user agreed) and false
    /// when the caller should attach to the running daemon as-is.
    /// </summary>
    /// <remarks>
    /// Shared here because the SSH path once skipped the question entirely while the WSL path
    /// asked it: identical hash mismatch, one transport silently killed the daemon, the other
    /// prompted. Both bootstraps now route through this.
    /// </remarks>
    internal async Task<bool> ConfirmDeploymentAsync(
        DeploymentDecision decision, string? localHash, string? remoteHash, CancellationToken ct)
    {
        if (!decision.ReplacesRunningServer)
            return true;

        // This is a question to a person, asked from inside the manager's connect budget — a
        // budget sized for machines (120s SSH / 180s WSL). Left running, a slow answer failed a
        // perfectly healthy daemon with Timeout. Stop the clock while the dialog is up; the
        // remaining budget resumes with the answer. The caller's own token still cancels.
        using var suspension = ConnectDeadline?.Suspend();

        // An upgrade that impacts nothing just happens (LiveUpgradePolicy). Nobody is asked HERE: the connect attaches
        // to the running server, and its manager reads the daemon's upgrade preview over that bridge — upgrading live
        // and silently when nothing would be cut off, asking when something would. Only for a confirmer that can ask
        // that second question (the GUI's), with live upgrade on and BEAGLE_UPGRADE_ASK not "always".
        if (ReplacementConfirmer.AutoUpgradesLive && LiveUpgradeEnabled && Utilities.LiveUpgradePolicy.AutoUpgradeEnabled)
        {
            LogBridge($"The session server on {Host} runs an older build ({ShortHash(remoteHash)}, this build " +
                      $"{ShortHash(localHash)}) — attaching first; it is upgraded live if nothing would be cut off");
            OlderServer = new Utilities.OlderServerNotice(localHash, remoteHash, Utilities.ServerReplacementAnswer.UpgradeLiveIfNoImpact);
            return false;
        }

        var answer = await ReplacementConfirmer
            .AskReplaceAsync(
                ConnectionKey,
                new ServerReplacementContext(localHash, remoteHash, HostLabel: HostLabel),
                ct)
            .ConfigureAwait(false);

        if (answer == Utilities.ServerReplacementAnswer.Approved)
            return true;

        // Keeping the daemon is not a failed connect. It is up and its sessions are intact, so the
        // caller attaches to what is already there and carries on against the OLDER build. Whose
        // choice that was matters, and it used to be lost: a prompt nobody answered within its
        // budget was logged "declined by user", and the user — who had never seen the question —
        // was left on a stale daemon with nothing saying so. The connection now records it
        // (OlderServer) and its manager reports it, with a way to replace the server later.
        LogBridge(answer == Utilities.ServerReplacementAnswer.Unanswered
            ? $"Nobody answered whether to replace the session server on {Host} " +
              $"(running {ShortHash(remoteHash)}, this build {ShortHash(localHash)}) — attaching to the " +
              "OLDER running server; it can be replaced later from the connection's notice"
            : answer is Utilities.ServerReplacementAnswer.ReplaceWhenIdle or Utilities.ServerReplacementAnswer.ReplaceAfterWarning
            ? $"Replace chosen ({answer}) — attaching to the running session server on {Host} first " +
              $"(running {ShortHash(remoteHash)}, this build {ShortHash(localHash)}); its daemon decides when the replace runs"
            : $"Deploy declined by user — attaching to the running session server on {Host} " +
              $"(running {ShortHash(remoteHash)}, this build {ShortHash(localHash)})");

        OlderServer = new Utilities.OlderServerNotice(localHash, remoteHash, answer);
        return false;
    }

    private static string ShortHash(string? hash)
        => string.IsNullOrEmpty(hash) ? "unknown" : hash[..Math.Min(8, hash.Length)];

    /// <summary>
    /// Set when this connection kept a running session server on a build other than the one this
    /// GUI ships, because nobody approved replacing it (<see cref="ConfirmDeploymentAsync"/>);
    /// null when it runs (or deployed) this GUI's build. The manager reports it once the
    /// connection is up (<c>OlderServerAttached</c>), and offers a replace that is approved for
    /// that one connect (<c>ReplaceOlderServer</c>).
    /// </summary>
    public Utilities.OlderServerNotice? OlderServer { get; private set; }

    /// <summary>
    /// The early build this connection's host serves and is marked to keep for now, or null. The manager reports it once
    /// the connection is up (<c>EarlyBuildAttached</c>), so the window says that this host runs a build of its own.
    /// </summary>
    public Utilities.EarlyBuildMark? EarlyBuild { get; private protected set; }

    /// <summary>Every probe of the bootstrap passes here: the last one is what the connection attaches to.</summary>
    private RemoteServerState NoteEarlyBuild(RemoteServerState state)
    {
        EarlyBuild = Utilities.ServerDeployment.KeepsEarlyBuild(state.RemoteHash, state.SocketRunning, state.EarlyBuild)
            ? state.EarlyBuild : null;
        return state;
    }

    /// <summary>
    /// What a probe says about the flavor that will run, which it also sets: <paramref name="chosen"/>, the window's own,
    /// unless the host serves an early build of the other one (<see cref="BootstrapProbe.FlavorFor"/>). Every probe is
    /// settled anew from the window's choice, as a mark can come or go between two of them.
    /// </summary>
    private RemoteServerState SettleFlavor(BootstrapProbe probe, bool chosen)
    {
        var useFd = probe.FlavorFor(chosen);
        UseServerFlavor(useFd);
        return NoteEarlyBuild(probe.StateFor(useFd));
    }

    /// <summary>
    /// An upgrade failed on the host and the PREVIOUS session server was kept (still serving, or
    /// started again from the restored install — <see cref="StagedDeploy"/>). The connect goes on
    /// and attaches to it; the manager reports it after <c>Connected</c> like any older server,
    /// with the reason, and its Replace now retries the upgrade.
    /// </summary>
    /// <param name="localHash">The build that failed to install.</param>
    /// <param name="userPhrase">A user-facing phrase (<see cref="StagedDeploy.Report.UserPhrase"/>), never host output.</param>
    /// <param name="liveRefused">The swap was live-only (<see cref="LiveUpgradeOnly"/>) and the daemon refused the handover: it is still serving.</param>
    private protected void RecordFailedUpgrade(string? localHash, string userPhrase, bool liveRefused = false)
    {
        LogBridge($"Upgrade on {Host} failed ({userPhrase}); the previous session server " +
                  $"({ShortHash(LastKnownRemoteVersion)}) was kept and the connect continues on it");
        OlderServer = new Utilities.OlderServerNotice(
            localHash, LastKnownRemoteVersion, Utilities.ServerReplacementAnswer.Approved, userPhrase, liveRefused);
    }

    /// <summary>What this connection reaches, for the terminal that can fix the host (<see cref="HostTerminal"/>).</summary>
    private protected virtual TransportConfig? HostConfig => null;

    /// <summary>The host cannot run the server: what it needs, and the terminal in which its user can run the command.</summary>
    private protected ConnectionFailedException SetupNeeded(HostSetupProblem problem, string? detail, string stage) =>
        ConnectionFailedException.HostSetupNeeded(
            problem.Command is null ? problem : problem with { Terminal = HostTerminal.For(HostConfig, problem.Command) }, detail, stage, Host);

    /// <summary>
    /// The failure of a deploy that left no server to use: what the host needs when that is known
    /// (<see cref="ConnectionFailureReason.HostSetupNeeded"/>), else the step that failed.
    /// </summary>
    private protected ConnectionFailedException DeployFailed(StagedDeploy.Report failure, string detail) =>
        failure.Setup is { } setup
            ? SetupNeeded(setup, detail, DeployStage)
            : new ConnectionFailedException(ConnectionFailureReason.DeployFailed, detail,
                stage: DeployStage, host: Host, hint: failure.UserPhrase());

    /// <summary>
    /// This connect's deploy may replace the serving daemon ONLY by a live upgrade: if the daemon refuses the handover
    /// at swap time, the install is put back and the daemon keeps serving (<see cref="StagedDeploy.SwapScript"/>'s
    /// <c>liveOnly</c>) instead of being stopped and restarted. Set by the manager for an upgrade the user was told
    /// keeps everything running — an automatic one, or an "Upgrade now" over a live preview — so a refusal becomes a
    /// question, never a restart nobody agreed to.
    /// </summary>
    internal bool LiveUpgradeOnly { get; set; }

    /// <summary>
    /// What a bootstrap probe reports about the daemon on the host, reduced to what the deploy
    /// decision needs: the payload hash it was started from, whether its socket is attachable, and
    /// whether a session-server PROCESS is alive regardless of the socket.
    /// </summary>
    internal readonly record struct RemoteServerState(
        string? RemoteHash, bool SocketRunning, bool DaemonProcessAlive, Utilities.EarlyBuildMark? EarlyBuild = null);

    /// <summary>
    /// Asks the deploy question and then CHECKS THE ANSWER IS STILL ABOUT THE HOST IT WAS ASKED
    /// ABOUT. Returns the decision to act on, or null when the caller must leave the running
    /// daemon alone.
    ///
    /// <para>
    /// The decision handed in was computed from a probe taken before a wait on a PERSON — up to
    /// the confirmer's whole 60s budget, and the connect clock is deliberately stopped for it, so
    /// the gap is unbounded in machine terms. Applying the approval to the stale snapshot is a
    /// TOCTOU: in that window the daemon can exit (the approval to replace a SERVING server is
    /// then being spent on nothing), another GUI can deploy a different build (the user approved
    /// replacing build X and would be replacing build Y), or the same build we were about to ship
    /// can arrive (the deploy is now a no-op that would restart a healthy daemon for nothing).
    /// </para>
    /// <para>
    /// So the host is re-probed and re-evaluated, and only three outcomes let the deploy run:
    /// nothing running is replaced any more, the running build is still the one that was approved,
    /// or the person approves the NEW build in a fresh question — fresh because the confirmer keys
    /// its remembered answers on the remote version, so a changed hash cannot be answered by the
    /// cached "yes".
    /// </para>
    /// <para>
    /// The re-probe costs one round trip and is paid ONLY when a person was actually asked; a
    /// connect that replaces nothing (the common case, and every no-op) still probes exactly once.
    /// </para>
    /// </summary>
    internal async Task<DeploymentDecision?> ConfirmAndRevalidateDeploymentAsync(
        DeploymentDecision decision,
        string? embeddedDir,
        string? localHash,
        string? remoteHash,
        Func<CancellationToken, Task<RemoteServerState>> reprobe,
        CancellationToken ct)
    {
        LastKnownRemoteVersion = remoteHash;

        // Nothing running is at risk: no question, and therefore no window to re-check.
        if (!decision.ReplacesRunningServer)
            return decision;

        if (!await ConfirmDeploymentAsync(decision, localHash, remoteHash, ct).ConfigureAwait(false))
            return null;

        var fresh = await reprobe(ct).ConfigureAwait(false);
        LastKnownRemoteVersion = fresh.RemoteHash;

        var revised = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, fresh.RemoteHash, fresh.SocketRunning, fresh.DaemonProcessAlive, fresh.EarlyBuild);

        if (revised.IsNoOp)
        {
            // Someone else installed exactly what we were going to install while the dialog was
            // up. Restarting a healthy daemon to write bytes that are already there is pure loss.
            LogBridge($"Deploy approved on {Host} but the host already runs this build — " +
                      "attaching to the running session server instead");
            return null;
        }

        if (!revised.ReplacesRunningServer)
        {
            // The daemon went away while we were asking. The approval is not needed any more, and
            // the deploy that follows destroys nothing.
            LogBridge($"Deploy approved on {Host}; the running daemon is gone — deploying freely");
            return revised;
        }

        if (fresh.RemoteHash == remoteHash)
            return revised; // Same daemon, same build: the approval is still about this host.

        LogBridge($"Deploy approved on {Host} for a build that has since changed " +
                  "(another deployer got there first) — asking again");

        return await ConfirmDeploymentAsync(revised, localHash, fresh.RemoteHash, ct)
            .ConfigureAwait(false)
            ? revised
            : (DeploymentDecision?)null;
    }

    /// <summary>
    /// Re-decides the deploy once the deploy lock is HELD, against what the host looks like now.
    /// Returns the decision to act on, or null when the caller must attach to what is running.
    ///
    /// <para>
    /// The decision handed in was computed from a probe taken BEFORE the lock was taken, and taking
    /// it can mean waiting out another deployer (up to <see cref="DeployLockWaitSeconds"/>) — or
    /// none at all, when that deployer finished and released between this connect's probe and its
    /// <c>mkdir</c>. Either way the other GUI has usually just installed and started a daemon, and
    /// acting on the stale snapshot ran <see cref="KillDaemonByPidFileScript"/> against it: the
    /// winner of the lock killed the daemon the loser had just deployed, every PTY session and
    /// agent chat on it with it, and redeployed bytes that were already there. Only the contended
    /// path used to re-probe, and only when it LOST.
    /// </para>
    /// <para>
    /// Paid on every deploy, contended or not — one probe, on a path that already uploads, kills
    /// and restarts; never on a connect that deploys nothing. <see cref="Utilities.ServerDeployment.Evaluate"/>
    /// stays the sole judge. An approval to replace a serving daemon is honoured only while it is
    /// still about the build running now; anything else is a fresh question, exactly as in
    /// <see cref="ConfirmAndRevalidateDeploymentAsync"/>.
    /// </para>
    /// </summary>
    internal async Task<DeploymentDecision?> RevalidateUnderDeployLockAsync(
        DeploymentDecision decision,
        string? embeddedDir,
        string? localHash,
        Func<CancellationToken, Task<RemoteServerState>> reprobe,
        CancellationToken ct)
    {
        // What, if anything, a person already agreed to have replaced. ConfirmAndRevalidate leaves
        // LastKnownRemoteVersion naming the build its approval was about.
        var approvedReplacing = decision.ReplacesRunningServer;
        var approvedRemote = LastKnownRemoteVersion;

        var fresh = await reprobe(ct).ConfigureAwait(false);
        LastKnownRemoteVersion = fresh.RemoteHash;

        var revised = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, fresh.RemoteHash, fresh.SocketRunning, fresh.DaemonProcessAlive, fresh.EarlyBuild);

        if (revised.IsNoOp)
        {
            LogBridge($"Deploy lock taken on {Host}, but the host already serves this build — " +
                      "another deployer finished first; attaching instead of redeploying");
            return null;
        }

        if (!revised.ReplacesRunningServer)
            return revised;

        if (approvedReplacing && fresh.RemoteHash == approvedRemote)
            return revised; // the approval is still about the build that is running

        LogBridge($"Deploy lock taken on {Host}, and a session server nobody approved replacing " +
                  "is serving there now — asking before replacing it");
        return await ConfirmAndRevalidateDeploymentAsync(
            revised, embeddedDir, localHash, fresh.RemoteHash, reprobe, ct).ConfigureAwait(false);
    }

    // --- The bootstrap sequence (both transports) -------------------------------

    /// <summary>
    /// What a bootstrap probe reports, reduced to what the shared sequence decides on. Each
    /// transport's probe reads more (setsid, shell, home, dotnet path) and keeps that itself.
    /// </summary>
    internal readonly record struct BootstrapProbe(
        string Rid, string DotnetVersion, string? VersionSc, string? VersionFd,
        bool SocketRunning, bool BinaryExists, bool DaemonProcessAlive, Utilities.EarlyBuildMark? EarlyBuild = null)
    {
        /// <summary>The hash recorded for the flavor that will run.</summary>
        public string? RemoteHashFor(bool useFd) => useFd ? VersionFd : VersionSc;

        /// <summary>
        /// The flavor to attach with: the window's choice, except on a host that serves a marked early build recorded
        /// for the other one (.NET was installed there since, or this app ships only the other payload). Never the
        /// framework-dependent one on a host whose .NET cannot run it: the attach would fail for as long as the mark holds.
        /// </summary>
        public bool FlavorFor(bool chosen) =>
            !Utilities.ServerDeployment.KeepsEarlyBuild(RemoteHashFor(chosen), SocketRunning, EarlyBuild)
            && Utilities.ServerDeployment.KeepsEarlyBuild(RemoteHashFor(!chosen), SocketRunning, EarlyBuild)
            && (chosen || Utilities.ServerDeployment.IsDotNetCompatible(DotnetVersion)) ? !chosen : chosen;

        public RemoteServerState StateFor(bool useFd) =>
            new(RemoteHashFor(useFd), SocketRunning, DaemonProcessAlive, EarlyBuild);
    }

    /// <summary>The payload the sequence chose: which flavor, from where, and its hash.</summary>
    internal sealed record SelectedServer(string Rid, string? EmbeddedDir, bool UseFd, string? LocalHash);

    /// <summary>Everything a transport's deploy-and-start step is handed, decided under the lock.</summary>
    internal sealed record DeployStep(
        SelectedServer Server, DeploymentDecision Decision, DeployLockOwner Lock,
        IProgress<ConnectionProgress>? Progress);

    /// <summary>
    /// Runs the transport's environment probe (and whatever warm-up must precede it) and keeps
    /// the transport-specific findings. Reports its own progress.
    /// </summary>
    private protected virtual Task<BootstrapProbe> ProbeForBootstrapAsync(
        IProgress<ConnectionProgress>? progress, CancellationToken ct) => throw DoesNotBootstrap();

    /// <summary>The same probe again, on its own budget, for a re-decision.</summary>
    private protected virtual Task<BootstrapProbe> ReprobeForBootstrapAsync(CancellationToken ct) => throw DoesNotBootstrap();

    /// <summary>Records which flavor will run, so the start and the attach invoke it.</summary>
    private protected virtual void UseServerFlavor(bool frameworkDependent) => throw DoesNotBootstrap();

    /// <summary>The error for a host with no daemon, no binary, and nothing embedded to deploy.</summary>
    private protected virtual Exception ServerNotFound(string rid) => DoesNotBootstrap();

    /// <summary>Runs a deploy-lock acquire script within the acquire budget, under the connect's token.</summary>
    private protected virtual Task<string?> RunHostScriptAsync(string script, CancellationToken ct) => throw DoesNotBootstrap();

    /// <summary>
    /// Runs a short host script on its own budget. Must still work once the connect has been
    /// cancelled (releases, partial-upload cleanup); the token only shortens it (lock renewal).
    /// </summary>
    private protected virtual Task RunHostCleanupAsync(string script, CancellationToken ct) => throw DoesNotBootstrap();

    /// <summary>
    /// Ships the payload if the decision needs it, and starts the daemon if it needs that — the
    /// part of the sequence that is genuinely per transport (SFTP upload + one exec; or a payload
    /// the distro reads through <c>/mnt</c>). Runs with the lock held and renewed.
    /// </summary>
    private protected virtual Task DeployAndStartAsync(DeployStep step, CancellationToken ct) => throw DoesNotBootstrap();

    /// <summary>
    /// A deploy that stopped before it touched anything running: go on with the server already there, or
    /// fail the connect naming <paramref name="failure"/> (<see cref="DeployFailed"/>).
    /// </summary>
    private protected virtual Task KeepPreviousServerAsync(DeployStep step, StagedDeploy.Report failure, CancellationToken ct) =>
        throw DeployFailed(failure, $"{Host}: {failure.FailedDetail}");

    /// <summary>
    /// What the host has (<see cref="HostPreflight"/>). Never fails a connect by itself: an answer that did
    /// not come is <see cref="HostPreflight.Verdict.Unknown"/>, and the deploy's own steps then report.
    /// </summary>
    private async Task<HostPreflight.Verdict> PreflightHostAsync(bool readOnly, CancellationToken ct)
    {
        try
        {
            return HostPreflight.Judge(await RunHostScriptAsync(
                HostPreflight.Script(RemoteHostLayout.Current, readOnly), ct).ConfigureAwait(false),
                arm64: Utilities.ServerDeployment.FindEmbeddedServerDir("linux-arm64") is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogBridge($"{Host}: the host could not be checked before the deploy ({ex.GetType().Name}: {ex.Message}); going on");
            return HostPreflight.Verdict.Unknown;
        }
    }

    private static StagedDeploy.Report SetupFailure(HostSetupProblem problem) =>
        new(null, "preflight", problem.Reason, null, null, null, null, [], problem);

    /// <summary>
    /// Whether the session server may be sent to a host that has none. Set by the manager, which knows what the user
    /// chose (<see cref="ISessionBridgeManager.SetInstallAllowed"/>); null outside a managed connect, whose caller
    /// asked for the deploy itself. Only a transport that writes on somebody else's computer asks
    /// (<see cref="AsksBeforeFirstInstall"/>).
    /// </summary>
    internal Func<bool>? MayInstall { get; set; }

    /// <summary>Whether a first install waits for the user: SSH does, a distro of this computer does not.</summary>
    private protected virtual bool AsksBeforeFirstInstall => false;

    /// <summary>What a first install would send, in megabytes; null when that is not known before it is packed.</summary>
    private protected virtual long? InstallSizeMb(SelectedServer server) => null;

    /// <summary>
    /// Stops a connect that would put the session server on a host for the first time and that nobody agreed to. Runs
    /// before the deploy lock, so nothing has been written there. What the host lacks is said first: a question about
    /// a server that could not run there would be answered for nothing. No wait on a person: the connect ends, and the
    /// user's yes starts another.
    /// </summary>
    private async Task RequireInstallAllowedAsync(SelectedServer server, DeploymentDecision decision, BootstrapProbe probe, CancellationToken ct)
    {
        if (!AsksBeforeFirstInstall || !decision.NeedsDeploy) return;
        if (probe.BinaryExists || probe.SocketRunning || probe.DaemonProcessAlive) return;
        if (MayInstall is not { } allowed || allowed()) return;

        if ((await PreflightHostAsync(readOnly: true, ct).ConfigureAwait(false)).Problem is { } problem)
            throw SetupNeeded(problem, "asked before the first install", DeployStage);
        LogBridge($"{Host}: no session server there yet, and nobody agreed to send one: nothing was written");
        throw SetupNeeded(HostSetup.FirstInstall(HostConfig, InstallSizeMb(server)), "first install not agreed to", DeployStage);
    }

    /// <summary>The progress stage the deploy steps report under.</summary>
    private protected virtual string DeployStage => "bootstrap:deploy";

    /// <summary>"host" / "distro", for messages about where the deploy happens.</summary>
    private protected virtual string HostNoun => "host";

    // The hooks above are virtual rather than abstract only so a connection that never
    // bootstraps (a test double driving the bridge or the manager) need not stub them; both real
    // transports override every one.
    private NotSupportedException DoesNotBootstrap() =>
        new($"{GetType().Name} does not run the remote bootstrap sequence");

    /// <summary>
    /// Chooses the payload for <paramref name="rid"/> and the probed dotnet. A seam over the one
    /// judge (<see cref="Utilities.ServerDeployment.SelectEmbeddedServer"/> /
    /// <see cref="Utilities.ServerDeployment.ResolveLocalVersionHash"/>) so the sequence can be
    /// driven without an embedded payload; never re-decided anywhere else.
    /// </summary>
    private protected virtual SelectedServer SelectServer(string rid, string dotnetVersion)
    {
        var (embeddedDir, useFd) = Utilities.ServerDeployment.SelectEmbeddedServer(rid, dotnetVersion);
        var localHash = embeddedDir is null ? null : Utilities.ServerDeployment.ResolveLocalVersionHash(rid, useFd);
        return new SelectedServer(rid, embeddedDir, useFd, localHash);
    }

    /// <summary>
    /// THE bootstrap, for every remote transport: probe → select the payload → hash → Evaluate →
    /// confirm (and re-check the answer against a fresh probe) → take the deploy lock → re-decide
    /// under it → deploy and start, renewing the lock → release. Each transport used to carry the
    /// whole sequence, and the two copies were the same sequence written twice — with the
    /// contention handling duplicated near-verbatim and, inevitably, small drifts (the WSL deploy
    /// never recorded its deployer in the lock; their log lines and stage reports differed).
    /// What a transport varies is the hooks above: how it probes, how it runs a script, and how a
    /// payload reaches its host. Everything that decides is here.
    /// </summary>
    private protected async Task RunBootstrapSequenceAsync(
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        if (AttachOnly)
        {
            await AttachToRunningDaemonAsync(progress, ct).ConfigureAwait(false);
            return;
        }

        var probe = await ProbeForBootstrapAsync(progress, ct).ConfigureAwait(false);

        var server = SelectServer(probe.Rid, probe.DotnetVersion);

        // One judge for both transports — see ServerDeployment.Evaluate.
        var remoteHash = SettleFlavor(probe, server.UseFd).RemoteHash;
        var decision = Utilities.ServerDeployment.Evaluate(
            server.EmbeddedDir, server.LocalHash, remoteHash, probe.SocketRunning, probe.DaemonProcessAlive, probe.EarlyBuild);
        LogBridge($"{Host}: deploy decision — needsDeploy={decision.NeedsDeploy} " +
                  $"needsDaemonStart={decision.NeedsDaemonStart} " +
                  $"local={Short(server.LocalHash)} remote={Short(remoteHash)} early={Short(probe.EarlyBuild?.Build)}");

        if (server.EmbeddedDir is null && !probe.BinaryExists && !probe.SocketRunning && probe.Rid == "linux-arm64")
            throw SetupNeeded(HostSetup.Architecture("aarch64"),
                "no linux-arm64 session server is embedded in this build", DeployStage);
        if (server.EmbeddedDir is null && !probe.BinaryExists && !probe.SocketRunning)
            throw ServerNotFound(probe.Rid);

        if (decision.IsNoOp)
            return; // one probe, nothing else

        await RequireInstallAllowedAsync(server, decision, probe, ct).ConfigureAwait(false);

        // A newer build is available but the daemon is SERVING. Restarting it ends every PTY
        // session and agent chat it holds, so the user decides — not the version comparison. The
        // approval is re-checked against a fresh probe before it is spent: it was given about a
        // snapshot taken before a wait on a PERSON, and the host does not hold still for that.
        async Task<RemoteServerState> Reprobe(CancellationToken c) =>
            SettleFlavor(await ReprobeForBootstrapAsync(c).ConfigureAwait(false), server.UseFd);

        var approved = await ConfirmAndRevalidateDeploymentAsync(
            decision, server.EmbeddedDir, server.LocalHash, remoteHash, Reprobe, ct).ConfigureAwait(false);
        if (approved is not { } finalDecision)
        {
            progress?.Report(new ConnectionProgress(DeployStage, "Keeping the running session server"));
            return;
        }

        // Everything from here — kill, extract, start — mutates state that a second GUI process on
        // this machine (the dev backend beside the installed app, or another checkout) can be
        // mutating at the same moment. Nothing arbitrated that: one could rm -rf the server
        // directory while the other was extracting into it, and each one's watchdog then replaced
        // the other's daemon. The lock is host-side because the two processes share nothing else.
        void Log(string message) => LogBridge($"{Host}: {message}");
        Task RunCleanup(string script) => RunHostCleanupAsync(script, CancellationToken.None);

        var deployLock = await TakeDeployLockAsync(
            script => RunHostScriptAsync(script, ct), RunCleanup, Log).ConfigureAwait(false);
        if (deployLock is null)
        {
            await WaitOutAnotherDeployerAsync(server, progress, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            // Decided again now that nobody else can be deploying: the snapshot above predates the
            // lock, and the other window may have installed and started this very build meanwhile.
            if (await RevalidateUnderDeployLockAsync(finalDecision, server.EmbeddedDir, server.LocalHash, Reprobe, ct)
                    .ConfigureAwait(false) is not { } lockedDecision)
            {
                progress?.Report(new ConnectionProgress(DeployStage,
                    "Another window already deployed the session server"));
                return;
            }

            // A stage that outlasts the stale bound (an upload over a slow link) must not have its
            // lock judged abandoned and stolen while it is still being written.
            await using var renewal = StartDeployLockRenewal(deployLock, RunHostCleanupAsync, Log);
            var step = new DeployStep(server, lockedDecision, deployLock, progress);

            // Before tens of MB go anywhere: a host that cannot run the server says so now, in words.
            if (lockedDecision.NeedsDeploy)
            {
                progress?.Report(new ConnectionProgress(DeployStage, "Checking what the host has..."));
                var host = await PreflightHostAsync(readOnly: false, ct).ConfigureAwait(false);
                foreach (var limit in host.Limits) Log($"{limit.Name} not found: {limit.Effect}");
                if (host.Problem is { } problem)
                {
                    await KeepPreviousServerAsync(step, SetupFailure(problem), ct).ConfigureAwait(false);
                    return;
                }
            }

            try
            {
                await DeployAndStartAsync(step, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested
                && ex is not ConnectionFailedException
                { Reason: ConnectionFailureReason.HostSetupNeeded or ConnectionFailureReason.ServerDataNewer or ConnectionFailureReason.ServerDataUnavailable or ConnectionFailureReason.Timeout })
            {
                // A start that failed on an install from before something was removed: ask the host why.
                if ((await PreflightHostAsync(readOnly: false, ct).ConfigureAwait(false)).Problem is { } problem)
                    throw SetupNeeded(problem, ex.ToString(), DeployStage);
                throw;
            }

            // The approval did its job; it does not outlive the server it was about. Another GUI
            // putting its build back is a new question (IServerReplacementConfirmer.ReplacementPerformed).
            if (lockedDecision.ReplacesRunningServer)
                ReplacementConfirmer.ReplacementPerformed(
                    ConnectionKey, Utilities.ServerReplacementQuestion.VersionMismatch);
        }
        finally
        {
            await ReleaseDeployLockAsync(deployLock, RunCleanup, Log).ConfigureAwait(false);
        }

        static string? Short(string? hash) => hash?[..Math.Min(8, hash.Length)];
    }

    /// <summary>
    /// The attach-only bootstrap (<see cref="RemoteConnectPolicy.AttachOnly"/>): one read-only probe, then
    /// either the flavor to attach with or <see cref="ConnectionFailureReason.DaemonNotRunning"/>. Nothing
    /// is evaluated against this build — a daemon on another build is attached to as it is, because the
    /// alternative (replacing it) is the user's decision at the computer, never a phone's — so no question
    /// is asked, no lock is taken and nothing is deployed or started.
    /// </summary>
    private async Task AttachToRunningDaemonAsync(IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        if (!await HostMayBeServingAsync(ct).ConfigureAwait(false))
            throw NoDaemonToAttach("attach:host", "the host is not running, so no session server can be");

        var probe = await ProbeForBootstrapAsync(progress, ct).ConfigureAwait(false);
        if (!probe.SocketRunning && !probe.DaemonProcessAlive
            && (await PreflightHostAsync(readOnly: true, ct).ConfigureAwait(false)).Problem is { } problem)
            throw SetupNeeded(problem, "attach-only: the host cannot run the session server", AttachProbeStage);
        if (!probe.SocketRunning)
            throw NoDaemonToAttach(AttachProbeStage, probe.DaemonProcessAlive
                ? "a session server process is alive without its socket; attaching needs the socket"
                : "no session server socket for this instance");

        // The --attach relay runs the installed server binary: the flavor the host HAS, preferring the one
        // this build would pick. Selecting reads only this machine's embedded payloads.
        var useFd = SelectServer(probe.Rid, probe.DotnetVersion).UseFd;
        if (probe.RemoteHashFor(useFd) is null && probe.RemoteHashFor(!useFd) is not null) useFd = !useFd;
        useFd = probe.FlavorFor(useFd);
        UseServerFlavor(useFd);
        var installed = probe.RemoteHashFor(useFd);
        NoteEarlyBuild(probe.StateFor(useFd));
        LogBridge($"{Host}: attach-only — a session server is serving; attaching to it as it is " +
                  $"(flavor {(useFd ? "fd" : "sc")}, installed {(installed is null ? "unknown" : installed[..Math.Min(8, installed.Length)])})");
    }

    /// <summary>
    /// Another process holds the deploy lock. Re-probe rather than deploy: on the far side of the
    /// wait it has usually installed the very build this connect wanted, and a daemon that is up
    /// is worth more than the newest bytes. Only a host with nothing serving fails the connect,
    /// and the manager's backoff retries that.
    /// </summary>
    private async Task WaitOutAnotherDeployerAsync(
        SelectedServer server, IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new ConnectionProgress(DeployStage,
            $"Another window is deploying to this {HostNoun} — waiting"));

        var again = await ReprobeForBootstrapAsync(ct).ConfigureAwait(false);
        var state = SettleFlavor(again, server.UseFd);
        var revised = Utilities.ServerDeployment.Evaluate(
            server.EmbeddedDir, server.LocalHash, state.RemoteHash,
            again.SocketRunning, again.DaemonProcessAlive, again.EarlyBuild);

        if (revised.IsNoOp || again.SocketRunning)
        {
            LogBridge($"Deploy lock on {Host} is held elsewhere and a daemon is serving — attaching to it");
            if (revised.IsNoOp) return;
            // Still the older build: unsaid, the upgrade this connect came for would count as done.
            LastKnownRemoteVersion = state.RemoteHash;
            RecordFailedUpgrade(server.LocalHash, "another window may be installing on this host, its install lock could not be taken");
            return;
        }

        throw new InvalidOperationException(
            $"Another deploy is in progress on {Host} and no session server is running yet.");
    }

    // --- Send guards --------------------------------------------------------

    // Both guards return a FAULTED task rather than throwing synchronously. A fire-and-forget
    // caller (`_ = SendNotificationAsync(...)`) cannot catch a synchronous throw, and one such
    // call sat in WorkspacePtyTransport.Dispose: after a bridge drop, Dispose threw at the
    // detach notification and never reached the exit TCS, the pipe completion or the write
    // stream — the session then looked alive forever. An awaiting caller sees the same
    // exception either way.

    public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        var bridge = _bridge;
        if (!IsConnected || bridge is null)
            return Task.FromException<JsonRpcResponse>(new InvalidOperationException(NotConnectedMessage));

        return bridge.SendRequestAsync(method, @params, ct);
    }

    public Task SendNotificationAsync(string method, object? @params = null,
        CancellationToken ct = default)
    {
        var bridge = _bridge;
        if (!IsConnected || bridge is null)
            return Task.FromException(new InvalidOperationException(NotConnectedMessage));

        return bridge.SendNotificationAsync(method, @params, ct);
    }

    // --- Verify -------------------------------------------------------------

    /// <summary>
    /// How the most recent <see cref="VerifyBridgeAliveCoreAsync"/> failed. Read by the
    /// connect path to decide whether the failure justifies restarting the daemon.
    /// </summary>
    internal BridgeVerifyFailureKind LastVerifyFailureKind { get; private set; }

    /// <summary>
    /// Pure decision: does a failed verify justify killing the daemon by PID?
    /// <list type="bullet">
    ///   <item><see cref="BridgeVerifyFailureKind.ChannelClosed"/> — the --attach relay EOF'd or
    ///     exited. That says the RELAY died; it does not say the daemon did. This returned true
    ///     unconditionally, so a dead relay killed a live daemon by PID with no re-probe and
    ///     nobody asked — the exact loss the rest of this table exists to prevent, reached by the
    ///     one path that skipped it. Held to the same standard as the others now: only a socket
    ///     the re-probe proved GONE restarts unaided. A socket that still answers means the
    ///     daemon is alive and only the channel to it broke, which a fresh <c>--attach</c> fixes
    ///     (see <see cref="MaxRelayReattachAttempts"/>); if even that cannot attach, the person
    ///     is asked (<see cref="ServerReplacementQuestion.UnreachableRelay"/>).</item>
    ///   <item><see cref="BridgeVerifyFailureKind.Timeout"/> — the channel is still OPEN, the
    ///     daemon merely did not answer within the budget. That is silence, not death: a cold
    ///     daemon warming its first runspace looks exactly like this. Restart only when a
    ///     re-probe proved the socket gone; "alive" and "could not tell" both leave it running.</item>
    ///   <item><see cref="BridgeVerifyFailureKind.Rejected"/> — the daemon ANSWERED (error or
    ///     not-ready). An answering daemon is alive by definition.</item>
    ///   <item><see cref="BridgeVerifyFailureKind.Unknown"/> — the probe failed in a way none of
    ///     the above describes: a health reply with no <c>status</c>, a non-object result, an
    ///     exception out of the bridge itself. Treated exactly like a timeout HERE: only a socket
    ///     proven gone kills by PID. An answering daemon of an older build is alive and holding
    ///     sessions, and killing it because this client did not recognise its health shape is the
    ///     loss the confirmation gate exists to prevent. When the socket is still there (or the
    ///     probe could not tell), the caller asks — see <see cref="ShouldForceRestartAsync"/> —
    ///     and a refusal leaves the daemon running. This kind still must not be <c>None</c>:
    ///     <c>None</c> also means "verify passed", so an unclassified failure would be read as
    ///     success and the daemon left in place with nobody ever offered the choice.</item>
    /// </list>
    /// Killing on a plain timeout destroyed every session the daemon held, on every slow connect.
    /// </summary>
    internal static bool ShouldForceRestartAfterVerifyFailure(
        BridgeVerifyFailureKind kind, bool? socketAlive) => kind switch
    {
        BridgeVerifyFailureKind.ChannelClosed => socketAlive == false,
        BridgeVerifyFailureKind.Timeout => socketAlive == false,
        BridgeVerifyFailureKind.Unknown => socketAlive == false,
        _ => false,
    };

    /// <summary>
    /// How many times a failed verify may open a FRESH <c>--attach</c> channel when the socket
    /// re-probe says the daemon is still there.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="MaxVerifyRetriesOnSilence"/>, which re-verifies on the SAME
    /// channel: silence needs more time, a closed relay needs a new pipe. Bounded because a relay
    /// that dies twice in a row is not a transient — at that point the choice is a restart nobody
    /// can make for the user, so it becomes a question rather than a third attempt.
    /// </remarks>
    internal const int MaxRelayReattachAttempts = 2;

    /// <summary>
    /// How long a daemon whose channel closed AND whose socket is gone may take to come back before
    /// it counts as dead.
    /// </summary>
    /// <remarks>
    /// A daemon being replaced live (docs/design/live-upgrade.md, 5.2) looks exactly like that: it drops
    /// its connections, removes its socket, pid and key files, and its successor binds the same path
    /// a moment later, holding every terminal. A restart kills by the pid file, which by the time it
    /// runs names the successor. So the attach is tried again first; a daemon that really died costs
    /// this wait once.
    /// </remarks>
    internal TimeSpan SuccessorGrace { get; set; } = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan SuccessorPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Re-probes the socket, after a probe that found it gone, until it is served again or
    /// <see cref="SuccessorGrace"/> is over. True when some probe found it served; otherwise false —
    /// the gone that was already seen stands. A probe that failed (null) proves nothing either way, so
    /// it never turns that "gone" into "unverified": that would keep a dead daemon from the restart
    /// it needs only because the last re-probe happened to fail.
    /// </summary>
    private async Task<bool> AwaitSuccessorAsync(CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        do
        {
            await Task.Delay(SuccessorPollInterval, ct).ConfigureAwait(false);
            if (await ProbeSocketForRestartDecisionAsync(BridgeVerifyFailureKind.ChannelClosed, ct).ConfigureAwait(false) == true)
            {
                LogBridge($"The session server on {Host} went away during the attach and is serving again (replaced or restarted)");
                return true;
            }
        }
        while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < SuccessorGrace);
        return false;
    }

    /// <summary>
    /// Opens a fresh <c>--attach</c> channel and wires it as the current bridge, replacing the
    /// dead one. Returns false when this transport cannot re-attach here, which routes the
    /// failure to the confirmer — the safe answer — rather than to a silent kill.
    /// </summary>
    protected virtual Task<bool> TryReattachBridgeAsync(CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// How many times an initial connect re-runs the verify IN PLACE — same channel, no restart —
    /// after a <see cref="BridgeVerifyFailureKind.Timeout"/> that did not prove the daemon dead.
    /// </summary>
    /// <remarks>
    /// The manager's reconnect/backoff path only exists for a connection that has already reached
    /// Connected; a first <c>/workspace</c> against a cold daemon that misses the per-verify budget
    /// was a hard failure with nothing behind it to try again. Two retries keep the worst case
    /// (SSH: 3 × 5s + one socket re-probe; WSL: 3 × 15s) well inside the 120s / 180s connect
    /// budgets, and the socket re-probe that precedes each retry means a daemon that is actually
    /// gone is still restarted on the first timeout, not the third.
    /// </remarks>
    internal const int MaxVerifyRetriesOnSilence = 2;

    /// <summary>
    /// Pure decision: after a verify failed and a restart was NOT warranted, may the verify be
    /// retried on the same channel? Only silence qualifies — a closed channel has nothing to retry
    /// on, and an answering daemon (Rejected) gave a definite answer.
    /// </summary>
    internal static bool ShouldRetryVerifyInPlace(BridgeVerifyFailureKind kind, int retriesUsed) =>
        kind == BridgeVerifyFailureKind.Timeout && retriesUsed < MaxVerifyRetriesOnSilence;

    /// <summary>
    /// The initial-connect verify policy, shared by both transports: verify; on failure decide
    /// (with a socket re-probe on silence) whether the daemon must be restarted; on a timeout that
    /// did not prove it dead, verify again in place, up to <see cref="MaxVerifyRetriesOnSilence"/>.
    /// </summary>
    /// <returns>
    /// Null when the bridge verified. The verify failure when the caller should restart the
    /// daemon and attach again. Throws the verify failure when neither applies (the daemon is
    /// alive and answering, or silent past every retry, and must be left running).
    /// </returns>
    internal async Task<Exception?> VerifyBridgeWithRetryAsync(CancellationToken ct,
        Func<string?>? stderrProvider = null)
    {
        var silenceRetriesUsed = 0;
        var relayReattachesUsed = 0;

        while (true)
        {
            try
            {
                await VerifyBridgeAliveCoreAsync(ct, stderrProvider).ConfigureAwait(false);
                return null;
            }
            catch (Exception verifyEx) when (verifyEx is not OperationCanceledException)
            {
                var kind = LastVerifyFailureKind;
                var socketAlive = await ProbeSocketForRestartDecisionAsync(kind, ct)
                    .ConfigureAwait(false);
                if (kind == BridgeVerifyFailureKind.ChannelClosed && socketAlive == false)
                    socketAlive = await AwaitSuccessorAsync(ct).ConfigureAwait(false);

                // A closed relay over a LIVE socket is a broken pipe, not a dead daemon. The fix
                // for a broken pipe is a new pipe — not a kill by PID that ends every PTY session
                // and agent chat the daemon is still holding on the other side of it.
                if (kind == BridgeVerifyFailureKind.ChannelClosed
                    && socketAlive == true
                    && relayReattachesUsed < MaxRelayReattachAttempts)
                {
                    relayReattachesUsed++;
                    if (await TryReattachBridgeAsync(ct).ConfigureAwait(false))
                    {
                        LogBridge(
                            $"Bridge relay to {Host} closed with the daemon's socket still live — " +
                            $"re-attaching ({relayReattachesUsed}/{MaxRelayReattachAttempts}) " +
                            "rather than restarting a daemon that is answering");
                        continue;
                    }
                }

                if (await DecideForceRestartAsync(kind, socketAlive, ct).ConfigureAwait(false))
                    return verifyEx;

                if (!ShouldRetryVerifyInPlace(kind, silenceRetriesUsed))
                    throw;

                silenceRetriesUsed++;
                LogBridge($"Bridge verify on {Host} timed out with the daemon not provably dead — " +
                          $"re-verifying in place ({silenceRetriesUsed}/{MaxVerifyRetriesOnSilence})");
            }
        }
    }

    /// <summary>
    /// Re-checks whether the daemon's Unix socket still exists on the host (with the same
    /// stale-PID cleanup the bootstrap probe applies). True = alive, false = gone,
    /// null = the probe itself failed, which must NOT be read as "gone".
    /// </summary>
    protected abstract Task<bool?> ProbeSocketAliveAsync(CancellationToken ct);

    /// <summary>
    /// Shell prologue that resolves this instance's remote daemon socket directory and socket path
    /// into <c>$_BD</c> and <c>$SOCK</c>. The ONE copy of the remote socket layout
    /// (<see cref="RemoteHostLayout.SocketPathPrologue"/>): it mirrors <c>SocketPathBuilder</c> as
    /// the daemon runs it for this GUI's instance (<c>$XDG_RUNTIME_DIR/beagle-term[-&lt;instance&gt;]</c>,
    /// else <c>/tmp/beagle-term-&lt;user&gt;[-&lt;instance&gt;]</c>), and every script that names
    /// the socket — probe, liveness re-probe, daemon start, force-restart, socket poll — must start
    /// from here rather than spelling it out again. Three transports had three hand-copied
    /// spellings; a change to the layout in one would have left the other two probing a directory
    /// nothing binds in. The remote daemon runs as THIS GUI's instance (it is launched with
    /// <c>BEAGLETERM_INSTANCE</c>), so a dev build and the installed app never share one.
    /// </summary>
    internal static string RemoteSocketPathPrologue => RemoteHostLayout.Current.SocketPathPrologue;

    /// <summary>
    /// Shell snippet that reads the daemon PID into <c>$_PID</c> and removes a socket whose PID
    /// is PROVABLY dead or has been reused by an unrelated process. That is cleanup of a corpse,
    /// not a kill: it never touches a live daemon. Requires
    /// <see cref="RemoteSocketPathPrologue"/> to have run first.
    ///
    /// <para>
    /// The first clause used to fire on a missing <c>.pid</c> file too (<c>[ -z "$_PID" ] ||
    /// ! kill -0</c>). A live daemon whose pid file was lost — a /tmp cleaner, a partial deploy —
    /// then had its socket removed out from under it by a bootstrap that had proved nothing: the
    /// daemon kept running, holding every session, with no endpoint anyone could reach it
    /// through. Removing state is only sound on evidence that the owner is gone, and "no pid
    /// file" is the absence of evidence. It is left alone now, and the connect fails loudly
    /// instead (the liveness probe reports UNKNOWN, which restarts nothing without consent).
    /// </para>
    /// <para>
    /// The same goes for the PID-reuse clause: it removed the socket whenever <c>grep</c> on
    /// <c>/proc/$_PID/cmdline</c> FAILED — and a grep on a file that cannot be read fails just as
    /// a non-matching one does. A host with no <c>/proc</c> (macOS) or one that hides other
    /// processes' entries had the LIVE daemon's socket deleted on every connect. Only a cmdline
    /// that is readable and disagrees is evidence; this is now the same test as
    /// <see cref="SocketLivenessScript"/>'s.
    /// </para>
    /// </summary>
    internal const string RemoteStaleSocketCleanupScript =
        "_PID=" + ReadPidFile + "; " +
        // Stale socket: the PID is known AND provably not running.
        "if [ -S \"$SOCK\" ] && [ -n \"$_PID\" ] && ! kill -0 \"$_PID\" 2>/dev/null; then rm -f \"$SOCK\"; fi; " +
        // Stale socket: PID reused by a different process — only when its cmdline is READABLE and
        // names something else. An unreadable one proves nothing.
        "if [ -S \"$SOCK\" ] && [ -n \"$_PID\" ] && [ -r \"/proc/$_PID/cmdline\" ] && " +
        "! grep -q 'workspace-server\\|SessionServer' \"/proc/$_PID/cmdline\" 2>/dev/null; then rm -f \"$SOCK\"; fi";

    /// <summary>
    /// The pid in the daemon's pid file, or nothing: a shell word every script reads it with. Its directory can be a predictable
    /// name in <c>/tmp</c> that another user made first, and scripts signal what it names, so it counts only as a regular
    /// file of this user's, no link and no FIFO (which would hold the reader for ever), and only its digits.
    /// </summary>
    internal const string ReadPidFile =
        "$(_PF=\"${SOCK%.sock}.pid\"; [ -f \"$_PF\" ] && [ ! -L \"$_PF\" ] && [ -O \"$_PF\" ] && head -c 20 \"$_PF\" 2>/dev/null | tr -cd 0-9)";

    /// <summary>
    /// The read-only half of <see cref="RemoteStaleSocketCleanupScript"/>: it sets <c>$_PID</c> (which
    /// <see cref="RemoteSocketStateScript"/> reads) and removes nothing.
    /// </summary>
    internal const string RemoteSocketPidReadScript = "_PID=" + ReadPidFile;

    /// <summary>
    /// The probe's stale-socket step for a policy: the cleanup for a full connect, the read-only
    /// <see cref="RemoteSocketPidReadScript"/> for an attach-only one, which writes nothing on the host. A
    /// stale socket then reads as RUNNING, its <c>--attach</c> fails, and the verify's re-probe proves it
    /// gone (<see cref="DecideForceRestartAsync"/>): the same <see cref="ConnectionFailureReason.DaemonNotRunning"/>.
    /// </summary>
    internal static string StaleSocketStep(RemoteConnectPolicy policy) =>
        policy == RemoteConnectPolicy.AttachOnly ? RemoteSocketPidReadScript : RemoteStaleSocketCleanupScript;

    /// <summary>
    /// Probe lines that report where <c>dotnet</c> is (<c>DOTNET_PATH</c>) and what it is
    /// (<c>DOTNET_VERSION</c>), each <c>MISSING</c> when absent. PATH first, then the standard
    /// install locations: an exec session's PATH is sparse, and a host whose dotnet is off it
    /// silently takes the self-contained payload. The WSL probe was a bare <c>dotnet --version</c>
    /// for exactly that outcome while the SSH probe carried the fallback, and the doctor carried
    /// a third spelling, so it could judge the FD marker on a host the connect treats as SC.
    /// <para>
    /// <c>DOTNET_VERSION</c> is the installed <c>Microsoft.NETCore.App</c> 10.x RUNTIMES, comma
    /// separated (<c>MISSING</c> when there is none), never <c>dotnet --version</c>. That prints the
    /// SDK, and an SDK is not the runtime the FD payload asks for: the daemon targets net10.0 and
    /// default roll-forward stays inside major 10, so a host whose only dotnet is 11.x reported
    /// "compatible" and then could not start the daemon. It also ignores a <c>global.json</c> in
    /// the probe's working directory, which makes <c>--version</c> fail outright.
    /// </para>
    /// </summary>
    internal const string RemoteDotnetProbeScript =
        "_DOTNET=$(command -v dotnet 2>/dev/null || ls /usr/local/bin/dotnet /usr/bin/dotnet /usr/share/dotnet/dotnet 2>/dev/null | head -1 || true); " +
        "[ -n \"$_DOTNET\" ] && echo \"DOTNET_PATH=$_DOTNET\" || echo \"DOTNET_PATH=MISSING\"; " +
        "_DNRT=$([ -n \"$_DOTNET\" ] && \"$_DOTNET\" --list-runtimes 2>/dev/null | grep '^Microsoft[.]NETCore[.]App 10[.]' | awk '{print $2}' | paste -sd, -); " +
        "echo \"DOTNET_VERSION=${_DNRT:-MISSING}\"; ";

    /// <summary>
    /// Stops the daemon named by the pid file and removes its endpoint files, so the start that
    /// follows binds a fresh socket. By PID, never <c>pkill -f</c>: the script that runs this also
    /// carries the daemon's command line, and a pattern kill would match the shell running it.
    /// Requires <see cref="RemoteSocketPathPrologue"/> to have run first.
    /// <para>
    /// Then it waits for the signalled daemon to EXIT (<see cref="AwaitPidExitScript"/>), not for a
    /// fixed 0.3s: a daemon's graceful shutdown deletes its socket path on the way out, and one that
    /// outlived a fixed sleep could unlink the socket its successor had just bound at the same path.
    /// Waiting for the exit is both faster (a daemon gone in 50ms costs 50ms) and the actual
    /// condition. Nothing signalled, nothing to wait for.
    /// </para>
    /// </summary>
    /// <summary>
    /// Whether a redeploy replaces a running daemon live (docs/design/live-upgrade.md) before falling
    /// back to stop-and-restart. On by default; <c>BEAGLE_LIVE_UPGRADE=off</c> restores the restart.
    /// </summary>
    internal static bool LiveUpgradeEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable("BEAGLE_LIVE_UPGRADE"), "off", StringComparison.OrdinalIgnoreCase);

    internal const string KillDaemonByPidFileScript =
        "_PID=" + ReadPidFile + "; " +
        "[ -n \"$_PID\" ] && kill \"$_PID\" 2>/dev/null; " +
        "rm -f \"$SOCK\" \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; " +
        "if [ -n \"$_PID\" ]; then " + AwaitPidExitScript + "; fi";

    /// <summary>
    /// Waits, in 50ms steps and for at most 40 of them (2s), while <c>$_PID</c> is still a running
    /// process. A zombie counts as gone: it has run its exit path, and a host whose pid 1 does not
    /// reap (a bare container) would otherwise hold every kill to the full cap. A pid this user
    /// cannot signal (reused by another user's process) ends the wait at once. Bounded: a daemon
    /// that ignores SIGTERM costs the cap, never a hang. The cap is above the 0.3s fixed sleep this
    /// replaced on purpose — that sleep was never a measure of how long a shutdown takes.
    /// </summary>
    internal const string AwaitPidExitScript =
        "_w=0; while [ $_w -lt 40 ] && kill -0 \"$_PID\" 2>/dev/null && " +
        "! grep -q '^State:[[:space:]]*Z' \"/proc/$_PID/status\" 2>/dev/null; " +
        "do sleep 0.05; _w=$((_w+1)); done";

    /// <summary>
    /// This instance's install directory under the remote user's home, on every transport:
    /// <c>.beagle-term</c> for the default instance, <c>.beagle-term-&lt;instance&gt;</c> otherwise
    /// (<see cref="RemoteHostLayout"/>). The version markers live inside it, so they are per
    /// instance too.
    /// </summary>
    internal static string RemoteServerDirName => RemoteHostLayout.Current.ServerDirName;

    /// <summary>
    /// Where a daemon start captures the daemon's own startup output on the host — a SHELL
    /// EXPRESSION (it expands <c>$HOME</c>), so it is always used double-quoted. Kept after the
    /// start, so a crash can be read back (WSL's <c>TryReadDaemonLogAsync</c>) and reported.
    ///
    /// <para>In the instance's own install directory (<see cref="RemoteHostLayout.ServerDirName"/>), which only this user
    /// can write and which a redeploy clears except for its <c>*.log</c> files. It was a fixed
    /// <c>/tmp/beagle-term-daemon.log</c>, then <c>/tmp/beagle-term-daemon-&lt;uid&gt;-&lt;instance&gt;.log</c>: still a
    /// predictable name in a directory every user can write, so another user could make it first, read the startup
    /// output, or point it at a file of ours the start then appended to. The instance name is normalised to
    /// <c>[a-z0-9._-]</c>, so it is safe inside double quotes.</para>
    /// </summary>
    internal static string DaemonLogPathFor(string instanceName)
        => $"$HOME/{Utilities.BeagleTermPaths.ServerDirNameFor(instanceName)}/{DaemonStartLogFileName}";

    /// <summary>The file name of <see cref="DaemonLogPathFor"/> inside the install directory.</summary>
    internal const string DaemonStartLogFileName = "daemon-start.log";

    /// <summary>The startup log of builds before it moved into the install directory: a shell word, for the start to remove.</summary>
    private static string LegacyDaemonLog(string instance) =>
        $"\"/tmp/beagle-term-daemon-$(id -u)-{Utilities.BeagleTermPaths.Normalize(instance)}.log\"";

    /// <summary>In a failed start's report when there is no startup log to quote, because it could not be written.</summary>
    internal const string StartLogUnwritableNote = "no startup log: cannot write";

    /// <summary>This GUI instance's <see cref="DaemonLogPathFor"/>.</summary>
    internal static string DaemonLogPath => RemoteHostLayout.Current.DaemonLogPath;

    /// <summary>Printed by <see cref="DaemonStartScript"/> when the socket bound.</summary>
    internal const string DaemonStartedMarker = "RUNNING";

    /// <summary>
    /// Printed by <see cref="DaemonStartScript"/>, followed by a path, ahead of
    /// <see cref="DaemonStartedMarker"/> when the daemon announced a bound socket at a path other
    /// than the one the script computed. The daemon is left running: it is listening.
    /// </summary>
    internal const string DaemonBoundAtMarker = "BOUND_AT=";

    /// <summary>The path a <see cref="DaemonBoundAtMarker"/> line names, or null.</summary>
    internal static string? DaemonStartBoundElsewhere(string? report)
    {
        if (string.IsNullOrEmpty(report)) return null;
        foreach (var line in report.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith(DaemonBoundAtMarker, StringComparison.Ordinal) && t.Length > DaemonBoundAtMarker.Length)
                return t[DaemonBoundAtMarker.Length..];
        }
        return null;
    }

    /// <summary>Printed by <see cref="DaemonStartScript"/>, followed by the log's head, when it did not.</summary>
    internal const string DaemonStartFailedMarker = "FAILED: ";

    /// <summary>
    /// The ONE daemon start: launch, then wait in-shell for the socket, then report. Requires
    /// <see cref="RemoteSocketPathPrologue"/> to have run first. Prints
    /// <see cref="DaemonStartedMarker"/> or <see cref="DaemonStartFailedMarker"/> + the head of the
    /// daemon's log, as its last line.
    /// <list type="bullet">
    ///   <item><c>setsid</c>, so the daemon is in a session of its own: immune to the SIGHUP some
    ///     sshd send on channel close and the SIGTERM WSL2/systemd send on session exit, and never
    ///     in the deploy's process group (which a lock release may end). Where the host has no
    ///     <c>setsid</c>, a subshell that ignores TERM and HUP under <c>nohup</c> — SSH used to
    ///     fail outright there, with "setsid: not found" read back as the daemon's crash.</item>
    ///   <item><c>&lt;/dev/null</c>: an SSH launch handed the daemon the exec channel's stdin.</item>
    ///   <item>The in-shell wait is load-bearing on WSL, not an optimisation: WSL2 tears the
    ///     instance down shortly after the launching process exits, and dotnet's cold start is
    ///     slower than that, so a launcher that returned at once had its daemon killed before the
    ///     socket bound. It ends early when the daemon is confirmed gone — five consecutive ~1s
    ///     scans of <c>/proc</c> finding no process running the expected binary with
    ///     <c>--daemon</c> — so a startup crash is reported in seconds, not at the end of the
    ///     budget. Matched on the binary's ABSOLUTE path, which this script's own command line
    ///     never contains (it says <c>~</c>), so the scan cannot find the shell running it. A host
    ///     with no <c>/proc</c> just waits out the budget.</item>
    /// </list>
    /// Per-transport is only the budget (WSL 30s: a cold distro; SSH 10s, inside its 30s stage),
    /// the command, and the probed <c>setsid</c> path.
    /// </summary>
    /// <param name="serverCommand">The daemon's command line without <c>--daemon</c>; shell words, already quoted.</param>
    /// <param name="serverFile">The binary or DLL file name under <see cref="RemoteServerDirName"/>, matched in <c>/proc</c>.</param>
    /// <param name="waitSeconds">How long the shell waits for the socket.</param>
    /// <param name="setsid">The <c>setsid</c> to use, as a shell word (a probed path must be quoted).</param>
    internal static string DaemonStartScript(string serverCommand, string serverFile, int waitSeconds, string setsid = "setsid")
    {
        var layout = RemoteHostLayout.Current;
        var log = layout.DaemonLogPath;
        // The daemon is told its instance, so it binds the socket RemoteSocketPathPrologue names
        // and keeps its data under that instance (see RemoteHostLayout.WithInstance).
        var command = layout.WithInstance(serverCommand, daemon: true);
        return
            HostIcu.LaunchWordsScript($"$HOME/{layout.ServerDirName}") +
            $"_EXP=\"$(cd ~ && pwd)/{layout.ServerDirName}/{serverFile}\"; " +
            // _btd: the pids of THIS instance's daemons (its absolute install path + " --daemon")
            // that were not already running before the launch (_PRE). One fork per process to
            // rule it out: the path is a single argument, so it matches the raw NUL-separated
            // cmdline; only a candidate pays for the " --daemon" check, which spans an argument
            // boundary. Never matches this shell, whose command line says "~", not the absolute path.
            "_PRE=' '; " +
            "_btd() { [ -d /proc/self ] || return 0; for _p in /proc/[0-9]*; do " +
            "grep -aqF -- \"$_EXP\" \"$_p/cmdline\" 2>/dev/null || continue; " +
            "_c=$(tr '\\000' ' ' < \"$_p/cmdline\" 2>/dev/null || true); " +
            "printf '%s' \"$_c\" | grep -F -- ' --daemon' >/dev/null 2>&1 || continue; " +
            "_q=${_p#/proc/}; case \"$_PRE\" in *\" $_q \"*) continue;; esac; echo \"$_q\"; done; }; " +
            "_PRE=\" $(echo $(_btd)) \"; " +
            // _bat: where the daemon SAYS it is listening (its announcement on the startup log,
            // SocketPathBuilder.DaemonListeningPrefix), when that is a socket and not $SOCK. The
            // daemon's word outranks this script's computation of it: the two have disagreed
            // (WSL's XDG_RUNTIME_DIR named a directory WSLg had not made yet) and the start then
            // stopped a daemon that was serving. Empty when there is no such announcement.
            "_bat() { _b=$(sed -n " + PosixShell.Quote(
                "s/^" + Utilities.SocketPathBuilder.DaemonListeningPrefix + "\\(.*\\) (pid [0-9]*)$/\\1/p") +
            " \"$_OUT\" 2>/dev/null | tail -n 1); " +
            "[ -n \"$_b\" ] && [ \"$_b\" != \"$SOCK\" ] && [ -S \"$_b\" ] && printf '%s' \"$_b\"; return 0; }; " +
            // The previous start's output is kept as .log.1, not deleted: a restart is often the
            // answer to that daemon's failure, and its log is the evidence. One backup, so the
            // pair stays bounded by two daemons' lifetimes of startup output.
            $"if [ -f \"{log}\" ]; then mv -f \"{log}\" \"{log}.1\" 2>/dev/null || rm -f \"{log}\"; fi; " +
            // Made here, 0600, whatever the host's umask: the redirect below would make it readable by everyone on a
            // host whose ~ is open. A log that cannot be written costs the log, not the daemon: the shell opens a
            // redirect before it runs the command, so a failed one would launch nothing.
            $"_OUT=\"{log}\"; (umask 077; : >\"$_OUT\") 2>/dev/null || _OUT=/dev/null; " +
            // Where builds before kept it, readable by every user of the host. Exact names, this user's own.
            $"for _OLD in {LegacyDaemonLog(layout.Instance)}; do rm -f \"$_OLD\" \"$_OLD.1\" 2>/dev/null; done; " +
            "_DPID=; " +
            RuntimeTempLaunchScript +
            // Launched from / (RemoteHostLayout.NeutralDirectory), so the daemon never has ~ — this
            // shell's directory — as its working directory; the shell goes back after the launch.
            $"_LWD=$(pwd); cd {RemoteHostLayout.NeutralDirectory} 2>/dev/null || :; " +
            $"if command -v {setsid} >/dev/null 2>&1; then " +
            $"{setsid} {command} --daemon </dev/null >>\"$_OUT\" 2>&1 & _DPID=$!; " +
            "else " +
            $"(trap '' TERM HUP; nohup {command} --daemon </dev/null >>\"$_OUT\" 2>&1 &); " +
            "fi; " +
            "cd \"$_LWD\" 2>/dev/null || :; " +
            RuntimeTempRestoreScript +
            // The first second at 50ms: a warm daemon binds in well under a second, and a 250ms
            // tick made it wait up to a quarter second past the bind. That second is the loop's
            // first four ticks (_i starts at 4), so the budget is unchanged, and the liveness scan
            // below first runs at ~1s — a crash still ends the wait after five absent scans.
            "_f=0; while [ $_f -lt 20 ] && [ ! -S \"$SOCK\" ]; do sleep 0.05; _f=$((_f+1)); done; " +
            "_i=4; _ng=0; " +
            $"while [ $_i -lt {Math.Max(1, waitSeconds) * 4} ]; do " +
            "[ -S \"$SOCK\" ] && break; " +
            // The liveness scan, throttled to every 4th 250ms tick: the daemon THIS start launched.
            // The announcement is read on the same throttle: a daemon bound elsewhere ends the wait.
            "if [ $((_i % 4)) -eq 0 ]; then [ -n \"$(_bat)\" ] && break; fi; " +
            "if [ $((_i % 4)) -eq 0 ] && [ -d /proc/self ]; then " +
            "if [ -n \"$(_btd)\" ]; then _ng=0; else _ng=$((_ng+1)); fi; " +
            "[ $_ng -ge 5 ] && break; " +
            "fi; " +
            "_i=$((_i+1)); sleep 0.25; " +
            "done; " +
            "_BAT=; [ -S \"$SOCK\" ] || _BAT=$(_bat); " +
            $"if [ -S \"$SOCK\" ]; then echo {DaemonStartedMarker}; " +
            // Bound, at a path other than $SOCK: never stopped. Said, so the GUI can log the
            // disagreement, then reported as running — the daemon is up and listening.
            $"elif [ -n \"$_BAT\" ]; then echo \"{DaemonBoundAtMarker}$_BAT\"; echo {DaemonStartedMarker}; " +
            "else " + StopUnboundDaemonScript +
            $"[ \"$_OUT\" != /dev/null ] || _NOTE=\"$_NOTE[{StartLogUnwritableNote} {log}] \"; " +
            $"echo \"{DaemonStartFailedMarker}$_NOTE$(head -5 \"$_OUT\" 2>/dev/null)\"; fi";
    }

    /// <summary>
    /// Before the launch: points the daemon's <c>TMPDIR</c> at <c>$_BD/rt</c>, the private runtime temp directory
    /// (<see cref="RuntimeTempDirectory"/>), so the runtime's endpoints of the daemon are made there and not in the
    /// shared temp directory. The user's own value goes in <see cref="RuntimeTempDirectory.UserTempVariable"/> for
    /// the daemon to put back. It is done only when <c>$_BD/rt</c> leaves room for an endpoint name, both
    /// directories are this user's and not links, and nobody else may write in either. Otherwise nothing changes. This shell's
    /// own <c>TMPDIR</c> is restored after the launch (<see cref="RuntimeTempRestoreScript"/>).
    /// </summary>
    internal static string RuntimeTempLaunchScript =>
        "_RTX=; _OTS=${TMPDIR+x}; _OT=${TMPDIR-}; " +
        $"_RTD=\"$_BD/{RuntimeTempDirectory.DirName}\"; " +
        $"if [ \"$(printf '%s' \"$_RTD\" | wc -c)\" -le {RuntimeTempDirectory.MaxSunPathBytes - 1 - RuntimeTempDirectory.MaxEndpointNameBytes} ] && " +
        "{ [ -d \"$_BD\" ] || mkdir -m 700 \"$_BD\" 2>/dev/null; } && " +
        // The parent first, before anything is made in it: this user's, no link, and nobody else may write there, so
        // what is checked below cannot be swapped afterwards.
        "[ ! -L \"$_BD\" ] && [ -O \"$_BD\" ] && case \"$(ls -ld \"$_BD\")\" in d????-??-*) : ;; *) false ;; esac && " +
        "{ [ -d \"$_RTD\" ] || mkdir -m 700 \"$_RTD\" 2>/dev/null; } && " +
        "[ ! -L \"$_RTD\" ] && [ -O \"$_RTD\" ] && chmod 700 \"$_RTD\" 2>/dev/null; then " +
        "_RTX=1; " +
        $"if [ \"$_OTS\" = x ]; then {RuntimeTempDirectory.UserTempVariable}=\"+$_OT\"; else {RuntimeTempDirectory.UserTempVariable}={RuntimeTempDirectory.UnsetMarker}; fi; " +
        $"export {RuntimeTempDirectory.UserTempVariable}; TMPDIR=\"$_RTD\"; export TMPDIR; " +
        "fi; ";

    /// <summary>After the launch: this shell's <c>TMPDIR</c> as it was (<see cref="RuntimeTempLaunchScript"/>).</summary>
    internal static string RuntimeTempRestoreScript =>
        "if [ -n \"$_RTX\" ]; then " +
        $"unset {RuntimeTempDirectory.UserTempVariable}; " +
        "if [ \"$_OTS\" = x ]; then TMPDIR=\"$_OT\"; else unset TMPDIR; fi; " +
        "fi; ";

    /// <summary>
    /// Said in a <see cref="DaemonStartFailedMarker"/> report when the start stopped the daemon it
    /// launched because it never bound its socket.
    /// </summary>
    internal const string DaemonStoppedNote = "stopped the daemon this start launched: it never bound its socket";

    /// <summary>
    /// The tail of <see cref="DaemonStartScript"/> when the socket never appeared: stop exactly
    /// what THIS start launched, so a daemon that is alive but hung before its bind is not left
    /// running. Nothing else would stop it — the pid file is written only after the bind, so
    /// <see cref="KillDaemonByPidFileScript"/> cannot see it, and over SSH nothing pattern-kills
    /// either. Sets <c>$_NOTE</c> for the report.
    /// <para>
    /// Which process: the daemons of this instance's install path that were not running before
    /// the launch (<c>_btd</c> minus <c>_PRE</c>) — which covers both launch branches, where
    /// <c>$!</c> may be <c>setsid</c>'s own pid (when it had to fork) or not set at all (the
    /// <c>nohup</c> subshell). Only on a host without <c>/proc</c> does it fall back to
    /// <c>$!</c>, which is the daemon whenever <c>setsid</c> could exec in place. By pid, never
    /// <c>pkill -f</c>: this shell's command line carries the daemon's command.
    /// </para>
    /// <para>
    /// TERM, then KILL after <see cref="AwaitPidExitScript"/>'s bound (2s): a daemon hung early
    /// may never get as far as its signal handler, and the nohup branch launched it with TERM
    /// ignored. Then the endpoint files are removed — but only when the pid file does not name a
    /// live process, so a daemon that is serving (a different one) keeps its socket.
    /// </para>
    /// </summary>
    internal const string StopUnboundDaemonScript =
        "_NOTE=; _STOP=$(echo $(_btd)); " +
        "if [ -z \"$_STOP\" ] && [ ! -d /proc/self ] && [ -n \"$_DPID\" ] && kill -0 \"$_DPID\" 2>/dev/null; then _STOP=\"$_DPID\"; fi; " +
        "if [ -n \"$_STOP\" ]; then " +
        "for _PID in $_STOP; do kill \"$_PID\" 2>/dev/null; done; " +
        "for _PID in $_STOP; do " + AwaitPidExitScript + "; " +
        "if kill -0 \"$_PID\" 2>/dev/null && ! grep -q '^State:[[:space:]]*Z' \"/proc/$_PID/status\" 2>/dev/null; then " +
        "kill -KILL \"$_PID\" 2>/dev/null; " + AwaitPidExitScript + "; fi; done; " +
        "_P=" + ReadPidFile + "; " +
        "if [ -z \"$_P\" ] || ! kill -0 \"$_P\" 2>/dev/null; then rm -f \"$SOCK\" \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; fi; " +
        "_NOTE=\"[" + DaemonStoppedNote + " (pid $_STOP)] \"; " +
        "fi; ";

    /// <summary>Whether a <see cref="DaemonStartScript"/> report says the start stopped a daemon that never bound.</summary>
    internal static bool DaemonStartStoppedUnbound(string? report) =>
        report is not null && report.Contains(DaemonStoppedNote, StringComparison.Ordinal);

    /// <summary>
    /// The force-restart: stop the daemon named by the pid file, then <paramref name="startScript"/>
    /// (a <see cref="DaemonStartScript"/>). Self-contained: starts from the socket prologue.
    /// </summary>
    internal static string RestartDaemonScript(string startScript) =>
        RemoteSocketPathPrologue + "; " + KillDaemonByPidFileScript + "; " + startScript;

    /// <summary>
    /// Reads a <see cref="DaemonStartScript"/> report: null when the socket bound, else what to
    /// say about why it did not — the log's head when there was one.
    /// </summary>
    /// <summary>
    /// Whether a <see cref="DaemonStartScript"/> report says, unambiguously, that the socket bound:
    /// its last line is exactly <see cref="DaemonStartedMarker"/> and nothing in it is a failure
    /// report. Stricter than <see cref="DaemonStartFailure"/> (which reads a trailing marker as
    /// success), because a caller uses this to SKIP verifying the bind: anything else — no output, a
    /// failure, a log head that happens to end in the marker — is "not proven", and the caller
    /// verifies as it always did.
    /// </summary>
    internal static bool DaemonStartReportedRunning(string? output)
    {
        if (string.IsNullOrEmpty(output) ||
            output.Contains(DaemonStartFailedMarker, StringComparison.Ordinal)) return false;
        var last = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return string.Equals(last, DaemonStartedMarker, StringComparison.Ordinal);
    }

    internal static string? DaemonStartFailure(string output, int waitSeconds)
    {
        var result = output.Trim();
        if (result.EndsWith(DaemonStartedMarker, StringComparison.Ordinal)) return null;
        var at = result.LastIndexOf(DaemonStartFailedMarker, StringComparison.Ordinal);
        var detail = at >= 0 ? result[(at + DaemonStartFailedMarker.Length)..].Trim() : string.Empty;
        return detail.Length > 0 ? detail : $"Socket did not appear within {waitSeconds}s";
    }

    /// <summary>
    /// Head of every bootstrap probe. Two lines, both about surviving other people's kills.
    ///
    /// <para>
    /// <c>trap '' TERM</c>: the probe is a read-only observation and must not be collateral damage
    /// of a daemon kill. <c>pkill -f</c> matches the whole COMMAND LINE, and a probe passed to
    /// <c>sh -c</c> carries its entire script there — so anything that pkills the daemon by name
    /// also kills any probe whose text happens to mention that name. Measured: a plain
    /// <c>sh -c</c> that only mentions the name is matched by <c>pkill -f</c>, dies on SIGTERM,
    /// and <c>wsl.exe</c> reports the raw signal as the exit status — the "WSL command failed
    /// (exit 15): (no output)" that failed whole connects.
    /// </para>
    /// <para>
    /// <c>_SRV</c>/<c>_DLL</c>: the daemon's file names are ASSEMBLED here rather than written
    /// out, so this script's <c>/proc</c> cmdline never contains them as contiguous strings and
    /// <c>pkill -f BeagleTerm.SessionServer</c> cannot match it at all. Same reasoning as the
    /// <c>[w]orkspace-server</c> bracket trick in the deploy, aimed the other way: that one stops
    /// our pkill matching our own shell, this one stops SOMEONE ELSE's pkill matching our probe.
    /// The trap is kept as well — the name is only one pattern a person might pkill on.
    /// </para>
    /// </summary>
    internal const string RemoteProbePrologue =
        "trap '' TERM; " +
        "_SRV=workspace; _SRV=\"${_SRV}-server\"; " +
        "_DLL=BeagleTerm.Session; _DLL=\"${_DLL}Server.dll\"; ";

    /// <summary>
    /// Tail of every bootstrap probe: its answer is the REPORT it printed, never the exit status
    /// of whichever test happened to run last. A probe that says <c>SOCKET=STOPPED</c> has
    /// answered the question it was asked, and failing the connect because the <c>if</c> that
    /// printed it returned non-zero reports a broken host where there is none. A shell that never
    /// ran at all (bad distro, wsl.exe itself failing) still exits non-zero and still fails loudly.
    /// </summary>
    internal const string RemoteProbeEpilogue = "; exit 0";

    /// <summary>
    /// The file, in the install directory, that marks a host as trying a build of its own:
    /// <c>&lt;version hash&gt; &lt;unix time it ends&gt;</c>. A window on another build then attaches to that server as it
    /// is, without a question and without putting its own build back (<see cref="Utilities.ServerDeployment.Evaluate"/>).
    /// It lies in the install directory on purpose: the next deploy swaps the directory and the mark goes with it.
    /// </summary>
    internal const string EarlyBuildFileName = ".early-build";

    /// <summary>
    /// The furthest end a mark may name. One further away is no mark, so nothing keeps a host on an early build for good.
    /// </summary>
    internal static readonly TimeSpan EarlyBuildMaxDuration = TimeSpan.FromDays(7);

    /// <summary>
    /// Shell for the bootstrap probe: prints <c>EARLY_BUILD=&lt;hash&gt; &lt;unix time it ends&gt;</c> while the host's mark
    /// holds, and nothing otherwise. The end is judged by the host's own clock. Only a regular file (no link) of the
    /// connecting user with mode 0600 counts: nobody else on the host can keep windows from updating the server.
    /// </summary>
    internal static string EarlyBuildProbeScript =>
        $"_EF=~/{RemoteServerDirName}/{EarlyBuildFileName}; _EB=; _EU=; _EN=$(date +%s); " +
        "if [ -n \"$(find \"$_EF\" -prune -type f -user \"$(id -u)\" -perm 600 2>/dev/null)\" ]; then " +
        "{ read -r _EB _EU < \"$_EF\"; } 2>/dev/null; fi; " +
        "[ -n \"$_EB\" ] && [ \"$_EU\" -gt \"$_EN\" ] 2>/dev/null && " +
        $"[ \"$_EU\" -le \"$((_EN + {(long)EarlyBuildMaxDuration.TotalSeconds}))\" ] 2>/dev/null && echo \"EARLY_BUILD=$_EB $_EU\"; ";

    /// <summary>The value of the probe's <c>EARLY_BUILD</c> line, or null when it is not one.</summary>
    internal static Utilities.EarlyBuildMark? ParseEarlyBuild(string value)
        => value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var build, var until]
            && long.TryParse(until, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var end)
            && end <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? new Utilities.EarlyBuildMark(build, DateTimeOffset.FromUnixTimeSeconds(end))
            : null;

    /// <summary>
    /// The bootstrap probe's report on the daemon: an OBSERVATION, and only that. Emits
    /// <c>SOCKET=RUNNING</c> (attachable), <c>SOCKET=ORPHANED</c> (no socket, but a live
    /// session-server process still holds whatever it was serving) or <c>SOCKET=STOPPED</c>.
    /// Requires <see cref="RemoteSocketPathPrologue"/> and
    /// <see cref="RemoteStaleSocketCleanupScript"/> to have run first.
    ///
    /// <para>
    /// This replaced <c>if ! [ -S "$SOCK" ] &amp;&amp; kill -0 "$_PID"; then kill "$_PID"; fi</c> —
    /// a probe that killed a process it had just proved ALIVE, before any decision was computed
    /// and therefore before any confirmation could apply. A /tmp cleaner removing the socket of a
    /// healthy daemon serving another GUI was enough to have that daemon killed on sight. The
    /// state is reported instead and reaches <c>ServerDeployment.Evaluate</c> as
    /// <c>daemonProcessAlive</c>, so the kill becomes a question like every other one.
    /// </para>
    /// </summary>
    internal const string RemoteSocketStateScript =
        "if [ -S \"$SOCK\" ]; then echo \"SOCKET=RUNNING\"; " +
        "elif [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null; then echo \"SOCKET=ORPHANED\"; " +
        "else echo \"SOCKET=STOPPED\"; fi";

    /// <summary>
    /// Shell snippet for <see cref="ProbeSocketAliveAsync"/>: an OBSERVATION, never a mutation.
    /// Prints RUNNING when the socket exists and belongs to a live session-server PID, STOPPED
    /// when it is provably gone or its PID is dead/reused, and UNKNOWN when the two disagree in a
    /// way that proves nothing.
    ///
    /// <para>
    /// It deliberately does NOT reuse <see cref="RemoteStaleSocketCleanupScript"/>. That script
    /// removes the socket when the <c>.pid</c> file is merely missing — fine as bootstrap cleanup,
    /// fatal here: a live daemon that lost its pid file was reported STOPPED by a probe that had
    /// just deleted the only evidence to the contrary, then restarted, leaving the original
    /// running as a second orphaned daemon holding sessions nothing could reach. A probe whose
    /// answer depends on what the probe itself removed cannot answer the question it was asked.
    /// A missing pid file is UNKNOWN, and "could not tell" never restarts anything.
    /// </para>
    /// </summary>
    private protected static string SocketLivenessScript =>
        RemoteSocketPathPrologue + "; " +
        "_PID=" + ReadPidFile + "; " +
        // No socket is not the same as no daemon. A session-server process that is still alive
        // with its socket removed underneath it is UNREACHABLE, not gone — and "gone" is the only
        // answer that authorises killing it by PID. Reported as UNKNOWN so the caller asks
        // instead of assuming; STOPPED stays reserved for a socket with nothing behind it.
        "if [ ! -S \"$SOCK\" ]; then " +
        "  if [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null && " +
        "     { [ ! -r \"/proc/$_PID/cmdline\" ] || " +
        "       grep -q 'workspace-server\\|SessionServer' \"/proc/$_PID/cmdline\" 2>/dev/null; }; " +
        "  then echo UNKNOWN; else echo STOPPED; fi; " +
        "elif [ -z \"$_PID\" ]; then echo UNKNOWN; " +
        "elif ! kill -0 \"$_PID\" 2>/dev/null; then echo STOPPED; " +
        // PID reused by an unrelated process. Only demote when /proc is readable and actually
        // disagrees — on a host without /proc (macOS) an unreadable cmdline says nothing.
        "elif [ -r \"/proc/$_PID/cmdline\" ] && " +
        "! grep -q 'workspace-server\\|SessionServer' \"/proc/$_PID/cmdline\" 2>/dev/null; then echo STOPPED; " +
        "else echo RUNNING; fi";

    /// <summary>Test seam: <see cref="SocketLivenessScript"/> is <c>private protected</c>.</summary>
    internal static string SocketLivenessScriptForTest => SocketLivenessScript;

    /// <summary>
    /// Parses the output of <see cref="SocketLivenessScript"/>. Anything that is not a definite
    /// RUNNING or STOPPED — UNKNOWN, empty output, a transport error — is null: "could not tell",
    /// which the restart decision must never read as "gone".
    /// </summary>
    internal static bool? ParseSocketLiveness(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var last = output.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        return last switch
        {
            "RUNNING" => true,
            "STOPPED" => false,
            _ => null,
        };
    }

    // --- Cross-process deploy arbitration ------------------------------------

    /// <summary>
    /// How long a held deploy lock is honoured before it is treated as abandoned. A deployer that
    /// crashed (or whose GUI was killed) between acquire and release must not wedge the host
    /// forever. "Abandoned" is measured from the lock's last RENEWAL, not its creation: a holder
    /// touches it every <see cref="DeployLockRenewSeconds"/> for as long as it deploys
    /// (<see cref="StartDeployLockRenewal"/>), because an upload of the full self-contained payload
    /// over a slow VPN can outlast any fixed bound, and a live deploy must never be stolen from.
    /// </summary>
    internal const int DeployLockStaleSeconds = 300;

    /// <summary>How often a holder renews its lock while it deploys — well inside the stale bound.</summary>
    internal const int DeployLockRenewSeconds = 60;

    /// <summary>How long a contending deployer waits for the lock before giving up on deploying.</summary>
    internal const int DeployLockWaitSeconds = 30;

    /// <summary>Printed by <see cref="AcquireDeployLockScript"/> when the wait ran out.</summary>
    internal const string DeployLockBusyMarker = "DEPLOY_LOCK=BUSY";

    /// <summary>Printed when the lock is held by this connect.</summary>
    internal const string DeployLockHeldMarker = "DEPLOY_LOCK=HELD";

    /// <summary>
    /// Where the advisory deploy lock lives. Deliberately NOT inside the server directory the
    /// deploy writes to: the WSL deploy does <c>rm -rf ~/.beagle-term</c> before extracting, which
    /// would delete the lock mid-hold and hand the host to the very second deployer the lock
    /// exists to keep out. <c>$HOME</c> always exists, survives the payload being replaced, and is
    /// the same path for every GUI process of one INSTANCE running as this user — which is the
    /// arbitration domain: two instances deploy into two directories and have nothing to arbitrate
    /// (<see cref="RemoteHostLayout.DeployLockPathScript"/>; the default instance keeps
    /// <c>~/.beagle-term.deploy.lock</c>).
    /// </summary>
    internal static string DeployLockPathScript => RemoteHostLayout.Current.DeployLockPathScript;

    /// <summary>
    /// Takes the remote deploy lock, or reports <see cref="DeployLockBusyMarker"/>.
    ///
    /// <para>
    /// Two GUI processes on one machine — the dev backend and the installed app, or two checkouts —
    /// share a remote host and had nothing to arbitrate with: one could <c>rm -rf</c> the server
    /// directory while the other was extracting into it, and each one's watchdog then replaced the
    /// other's daemon in a loop. <c>mkdir</c> is the POSIX atomic test-and-set (unlike <c>-e</c>
    /// then <c>touch</c>, which has a window between the two), so the directory itself is the lock
    /// and the owner file inside it is only for a human reading the host later.
    /// </para>
    /// <para>
    /// A contender WAITS rather than deploying: on the far side of the wait the other deployer has
    /// usually installed the very build this one wanted, and re-probing turns the deploy into a
    /// no-op. Deploying anyway is what corrupts the directory.
    /// </para>
    /// <para>
    /// The owner line is what makes the lock answerable to (see <see cref="DeployLockOwner"/>): a
    /// contended attempt prints the holder's, so the caller can tell a deployer that is still
    /// running from one that was killed. <paramref name="waitSeconds"/> of 0 is a single attempt.
    /// </para>
    /// </summary>
    internal static string AcquireDeployLockScript(DeployLockOwner owner, int waitSeconds) =>
        DeployLockPathScript + "; _held=0; _i=0; " +
        $"while [ $_i -lt {DeployLockAttempts(waitSeconds)} ]; do " +
        "  if mkdir \"$_LOCK\" 2>/dev/null; then _held=1; break; fi; " +
        // Abandoned holder: only when its age is READABLE and past the timeout. An unreadable
        // mtime is "cannot tell", and cannot tell must not break another process's lock.
        // `stat -c %Y` is GNU coreutils; a BSD host (macOS is among the RIDs this repo publishes
        // for) has no -c and only understands `stat -f %m`. Without the fallback, `_ts` stayed
        // empty on every BSD-style remote, the stale branch never fired, and a crashed deployer's
        // lock was never reclaimed — every later contender waited out the full bound and reported
        // BUSY forever. Try GNU, then BSD, both with stderr suppressed; if NEITHER works, `_ts`
        // stays empty and the lock is correctly never treated as stale (waiting is safe, stealing
        // a live lock is not).
        "  _ts=$(stat -c %Y \"$_LOCK\" 2>/dev/null || stat -f %m \"$_LOCK\" 2>/dev/null || echo \"\"); " +
        // The steal is a RENAME, never an rm of the shared path. Two contenders that both judged
        // the lock stale used to both `rm -rf "$_LOCK"`: the second removed the lock the first
        // had just re-made, and both went on to deploy. A rename moves exactly one directory to a
        // name only this shell uses, and the moved directory is then judged AGAIN — if it is fresh,
        // this shell grabbed a lock another contender had just taken, and it is put back.
        $"  if [ -n \"$_ts\" ] && [ $(( $(date +%s) - _ts )) -gt {DeployLockStaleSeconds} ]; then " +
        "    _S=\"$_LOCK.stale.$$\"; " +
        "    if mv \"$_LOCK\" \"$_S\" 2>/dev/null; then " +
        "      _ts=$(stat -c %Y \"$_S\" 2>/dev/null || stat -f %m \"$_S\" 2>/dev/null || echo \"\"); " +
        $"      if [ -n \"$_ts\" ] && [ $(( $(date +%s) - _ts )) -gt {DeployLockStaleSeconds} ]; " +
        "      then rm -rf \"$_S\"; continue; fi; " +
        "      [ -e \"$_LOCK\" ] || mv \"$_S\" \"$_LOCK\" 2>/dev/null; rm -rf \"$_S\" 2>/dev/null; " +
        "    fi; " +
        "  fi; " +
        // Sleeps only BETWEEN attempts. After the last one there is nothing left to wait for, and
        // the single no-wait attempt TakeDeployLockAsync makes first (waitSeconds 0) used to spend
        // half a second here before it could even report who holds the lock.
        $"  _i=$((_i+1)); [ $_i -lt {DeployLockAttempts(waitSeconds)} ] && sleep 0.5; " +
        "done; " +
        "if [ $_held -eq 1 ]; then " +
        $"  printf '%s at=%s\\n' '{owner.ToOwnerLine()}' \"$(date +%s)\" > \"$_LOCK/owner\" 2>/dev/null; " +
        $"  echo \"{DeployLockHeldMarker}\"; " +
        $"else echo \"{DeployLockBusyMarker}\"; " +
        $"  printf '{DeployLockOwner.BusyOwnerPrefix}'; cat \"$_LOCK/owner\" 2>/dev/null; echo; fi";

    /// <summary>How many times <see cref="AcquireDeployLockScript"/> tries <c>mkdir</c>, 0.5s apart.</summary>
    private static int DeployLockAttempts(int waitSeconds) => Math.Max(1, waitSeconds * 2);

    /// <summary>
    /// Removes the deploy lock IF the named token holds it. Idempotent; safe when it was never
    /// taken. Release and the early break of a dead holder's lock are the same act: both may only
    /// ever remove the lock they can name, never whichever one happens to be there now.
    /// </summary>
    internal static string RemoveDeployLockScript(string token) =>
        DeployLockPathScript +
        $"; if grep -qF 'token={DeployLockOwner.Sanitize(token)} ' \"$_LOCK/owner\" 2>/dev/null; then " +
        EndRecordedDeployerScript +
        "rm -rf \"$_LOCK\" 2>/dev/null; fi; exit 0";

    /// <summary>The file in the held lock naming the deploying shell's process group.</summary>
    internal const string DeployerGroupFile = "deployer.pgid";

    /// <summary>
    /// First step of a deploy exec: records its own process group in the held lock. An SSH exec
    /// that is cancelled — the connect cancelled, the GUI gone — is not ended by the channel
    /// closing (a non-PTY command gets no SIGHUP), so the extract went on writing the server
    /// directory after the lock was released, under whatever deploy took the lock next. The
    /// release ends the recorded group first (<see cref="EndRecordedDeployerScript"/>).
    /// </summary>
    internal static string RecordDeployerScript =>
        DeployLockPathScript + "; [ -d \"$_LOCK\" ] && ps -o pgid= -p $$ 2>/dev/null | tr -d \" \" > \"$_LOCK/" +
        DeployerGroupFile + "\" 2>/dev/null";

    /// <summary>
    /// The deploy's writing is done: nothing is left to end, so the record goes. Only a deploy
    /// interrupted before this point leaves one — and its release, seconds later, ends it.
    /// </summary>
    internal static string ClearDeployerScript =>
        DeployLockPathScript + "; rm -f \"$_LOCK/" + DeployerGroupFile + "\" 2>/dev/null";

    /// <summary>
    /// Ends the deploy group recorded in the lock, if any — never this shell's own group, never
    /// a pid under 2. The daemon is started under setsid, in a session of its own, so it is never
    /// in the group. Runs only inside the release's token check: a lock this caller does not hold
    /// is never reached. `kill -s TERM -- -g`, the POSIX spelling: dash (`/bin/sh` on Debian and
    /// Ubuntu) rejects `kill -TERM -- -g` as an illegal number and, with stderr dropped, said nothing.
    /// </summary>
    private const string EndRecordedDeployerScript =
        "_g=$(cat \"$_LOCK/" + DeployerGroupFile + "\" 2>/dev/null); " +
        "if [ -n \"$_g\" ] && [ \"$_g\" -gt 1 ] 2>/dev/null && [ \"$_g\" != \"$(ps -o pgid= -p $$ 2>/dev/null | tr -d \" \")\" ]; " +
        "then kill -s TERM -- -\"$_g\" 2>/dev/null; fi; ";

    /// <summary>
    /// Refreshes the lock's age IF the named token still holds it. Never takes a lock and never
    /// renews someone else's: a holder whose lock was stolen must not keep its successor alive.
    /// <para>
    /// Never CREATES anything either: <c>touch -c</c> on a path that is still a directory. A
    /// plain <c>touch</c> that ran after the release removed the lock (the grep had passed an
    /// instant before) re-made it as a regular FILE — which no <c>mkdir</c> can take and nothing
    /// releases, so every connect to the host reported "another deploy is in progress" until the
    /// file aged past <see cref="DeployLockStaleSeconds"/>.
    /// </para>
    /// </summary>
    internal static string RenewDeployLockScript(string token) =>
        DeployLockPathScript +
        $"; if grep -qF 'token={DeployLockOwner.Sanitize(token)} ' \"$_LOCK/owner\" 2>/dev/null; " +
        "then [ -d \"$_LOCK\" ] && touch -c \"$_LOCK\" 2>/dev/null; fi; exit 0";

    /// <summary>
    /// Renews <paramref name="owner"/>'s lock every <paramref name="interval"/> (default
    /// <see cref="DeployLockRenewSeconds"/>) until disposed, so a deploy that legitimately runs
    /// longer than <see cref="DeployLockStaleSeconds"/> — a large upload over a slow link — is never
    /// judged abandoned and stolen mid-write. A failed renewal is logged and retried; the lock then
    /// ages exactly as it did before renewal existed.
    /// </summary>
    /// <param name="run">
    /// Runs a short host script on its own budget (the cleanup runner), under the renewal's token:
    /// disposing the renewal cancels a renewal still in flight, so it cannot land after the
    /// release that follows.
    /// </param>
    internal static IAsyncDisposable StartDeployLockRenewal(
        DeployLockOwner owner, Func<string, CancellationToken, Task> run, Action<string> log, TimeSpan? interval = null)
    {
        var cts = new CancellationTokenSource();
        var period = interval ?? TimeSpan.FromSeconds(DeployLockRenewSeconds);
        var loop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(period, cts.Token).ConfigureAwait(false);
                    try
                    {
                        await run(RenewDeployLockScript(owner.Token), cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cts.IsCancellationRequested)
                    {
                        log($"Could not renew the deploy lock (it keeps ageing): {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // Stopped: the deploy is over.
            }
        });
        return new DeployLockRenewal(cts, loop);
    }

    private sealed class DeployLockRenewal(CancellationTokenSource cts, Task loop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Cancels the renewal in flight too (it runs under this token), so the release that
            // follows is not raced by it. The bounded wait is only a backstop for a runner that
            // does not honour its token; the script itself never creates the lock (touch -c).
            cts.Cancel();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { /* it finishes on its own budget */ }
            if (loop.IsCompleted) cts.Dispose();
        }
    }

    /// <summary>
    /// Takes the host's deploy lock: null when another deployer holds it and the bounded wait ran
    /// out, or when the host could not be asked — proceeding as though a lock were held when it
    /// might not be is exactly the corruption the lock exists to prevent.
    /// </summary>
    /// <param name="run">
    /// Runs a host script within the acquire budget, under the connect's cancellation.
    /// </param>
    /// <param name="runCleanup">
    /// Runs a short host script on its own budget. It must still work once the connect has been
    /// cancelled: that is the case it exists for.
    /// </param>
    internal static async Task<DeployLockOwner?> TakeDeployLockAsync(
        Func<string, Task<string?>> run,
        Func<string, Task> runCleanup,
        Action<string> log,
        DeployLockOwner? self = null,
        Func<DeployLockOwner, bool>? holderIsProvablyDead = null)
    {
        var owner = self ?? DeployLockOwner.ForThisProcess();
        // Registered before the first byte goes out: the host can make the lock before a reply
        // arrives, and a lock in this process's name that is NOT registered is how a later
        // connect recognises an orphan of ours (DeployLockOwner.IsProvablyDead).
        DeployLockOwner.MarkAcquiring(owner);
        try
        {
            // One attempt first, without waiting: the uncontended deploy costs the one round
            // trip it always did, and a contended one learns WHO holds the lock before deciding
            // to wait for them.
            var first = await run(AcquireDeployLockScript(owner, waitSeconds: 0)).ConfigureAwait(false);
            if (ParseDeployLockAcquired(first)) return owner;

            var holder = DeployLockOwner.ParseBusyOutput(first);
            if (holder is not null && (holderIsProvablyDead ?? DeployLockOwner.IsProvablyDeadOnThisMachine)(holder))
            {
                log($"The deploy lock's holder (pid {holder.Pid} on this machine) is gone; releasing its lock");
                await run(RemoveDeployLockScript(holder.Token)).ConfigureAwait(false);
            }

            var output = await run(AcquireDeployLockScript(owner, DeployLockWaitSeconds)).ConfigureAwait(false);
            if (ParseDeployLockAcquired(output)) return owner;

            // The bounded wait ended BUSY on the host: nothing was taken in this name.
            DeployLockOwner.MarkReleased(owner);
            return null;
        }
        catch (Exception ex)
        {
            // The host may have made the lock before the reply was lost or the connect was
            // cancelled. Nothing above entered the caller's try/finally, so this is the only
            // release it will get short of ageing out — and it removes the lock only if it is ours.
            await ReleaseDeployLockAsync(owner, runCleanup, log).ConfigureAwait(false);
            if (ex is OperationCanceledException) throw;
            log($"Could not take the deploy lock: {ex.Message}");
            return null;
        }
    }

    /// <summary>Best effort: a lock left behind ages out after <see cref="DeployLockStaleSeconds"/>.</summary>
    internal static async Task ReleaseDeployLockAsync(DeployLockOwner owner, Func<string, Task> runCleanup, Action<string> log)
    {
        try
        {
            await runCleanup(RemoveDeployLockScript(owner.Token)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log($"Failed to release the deploy lock (it ages out): {ex.Message}");
        }
        finally
        {
            // Whatever the host still holds in this name from here on is an orphan, and the next
            // connect from this process may release it on sight.
            DeployLockOwner.MarkReleased(owner);
        }
    }

    /// <summary>
    /// True only on an explicit <see cref="DeployLockHeldMarker"/>. Anything else — BUSY, empty
    /// output, a transport error — is "not held", because acting as if a lock were held when it
    /// might not be is the corruption this whole mechanism exists to prevent.
    /// </summary>
    internal static bool ParseDeployLockAcquired(string? output) =>
        output is not null && output.Contains(DeployLockHeldMarker, StringComparison.Ordinal);

    /// <summary>
    /// Decides, after a failed verify, whether the daemon should be force-restarted. Only a
    /// timeout costs a socket re-probe; every other kind is decided from the failure alone.
    /// </summary>
    protected async Task<bool> ShouldForceRestartAsync(CancellationToken ct)
    {
        var kind = LastVerifyFailureKind;
        var socketAlive = await ProbeSocketForRestartDecisionAsync(kind, ct).ConfigureAwait(false);
        return await DecideForceRestartAsync(kind, socketAlive, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The socket re-probe that the restart decision is entitled to. Every kind that can lead to
    /// a kill pays for it — including <see cref="BridgeVerifyFailureKind.ChannelClosed"/>, which
    /// used to skip it and kill on the relay's word alone. A probe that itself fails is null,
    /// "could not tell", never "gone".
    /// </summary>
    private async Task<bool?> ProbeSocketForRestartDecisionAsync(
        BridgeVerifyFailureKind kind, CancellationToken ct)
    {
        if (kind is not (BridgeVerifyFailureKind.ChannelClosed
            or BridgeVerifyFailureKind.Timeout
            or BridgeVerifyFailureKind.Unknown))
        {
            return null;
        }

        try
        {
            return await ProbeSocketAliveAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogBridge($"Socket re-probe after a failed verify failed on {Host}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Turns a classified verify failure plus the socket re-probe into the kill-by-PID decision,
    /// asking the person for the two kinds where the evidence says the daemon is (or may be)
    /// alive and holding work.
    /// </summary>
    private async Task<bool> DecideForceRestartAsync(
        BridgeVerifyFailureKind kind, bool? socketAlive, CancellationToken ct)
    {
        var restart = ShouldForceRestartAfterVerifyFailure(kind, socketAlive);

        // Attach-only restarts nothing and asks nobody. A daemon proved gone is the same answer the probe
        // gives for a stopped host; one that is alive but cannot be verified leaves the verify's own
        // failure to stand (the caller rethrows it, or re-verifies in place on silence).
        if (AttachOnly)
        {
            if (restart)
                throw NoDaemonToAttach("bridge:verify", $"the session server went away during the attach (kind={kind})");
            LogBridge($"Bridge verify failed on {Host} (attach-only): kind={kind} — leaving the daemon alone, asking nobody");
            return false;
        }

        // Two kinds reach here having proved the daemon is NOT dead, and for both the fix costs
        // the user something they cannot get back:
        //  - Unknown: a live daemon speaking a health shape this client does not know (an older or
        //    newer build). Every RPC after this will fail, but killing it by PID ends every PTY
        //    session and agent chat it holds.
        //  - ChannelClosed with the socket still answering (or unprovable): the relay died and a
        //    fresh --attach has already been tried and could not be established. Same cost.
        // No confirmer wired means no, which keeps the sessions; the clock is stopped while the
        // question is on screen.
        var asks = kind == BridgeVerifyFailureKind.Unknown
                   || kind == BridgeVerifyFailureKind.ChannelClosed;
        if (!restart && asks && socketAlive != false)
        {
            var question = kind == BridgeVerifyFailureKind.ChannelClosed
                ? ServerReplacementQuestion.UnreachableRelay
                : ServerReplacementQuestion.UnrecognizedHealth;

            using var suspension = ConnectDeadline?.Suspend();
            restart = await ReplacementConfirmer
                .ConfirmReplaceAsync(
                    ConnectionKey,
                    // A DIFFERENT question from the deploy one, and it must be asked as such: an
                    // answer cached against the connection key alone let "yes, deploy the newer
                    // build" stand in for "yes, kill the daemon you cannot understand".
                    // RemoteVersion is what the daemon reported at bootstrap — the confirmer keys
                    // its remembered answers on it, so an answer about the build running now
                    // cannot silently cover the one that replaces it.
                    new ServerReplacementContext(null, LastKnownRemoteVersion, question, HostLabel),
                    ct)
                .ConfigureAwait(false);
            LogBridge(restart
                ? $"{question} on {Host} — restart approved"
                : $"{question} on {Host} — leaving the running daemon alone");
        }

        LogBridge($"Bridge verify failed on {Host}: kind={kind}, " +
                  $"socketAlive={(socketAlive is null ? "unknown" : socketAlive.Value ? "yes" : "no")}, " +
                  (restart ? "restarting the daemon" : "daemon is not provably dead — leaving it running"));
        return restart;
    }

    /// <summary>
    /// The version hash the remote daemon reported at the last bootstrap probe, or null when it
    /// never said. Recorded so every question this connection asks names the build actually
    /// running — the confirmer keys remembered answers on it, and a question asked with a null
    /// version shares a cache entry with every other version.
    /// </summary>
    private protected string? LastKnownRemoteVersion { get; set; }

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
        LastVerifyFailureKind = BridgeVerifyFailureKind.None;

        var bridge = _bridge;
        if (bridge is null)
        {
            LastVerifyFailureKind = BridgeVerifyFailureKind.ChannelClosed;
            throw BridgeVerifyFailure(BridgeExitedImmediatelyMessage);
        }

        try
        {
            await VerifyBridgeAliveClassifiedAsync(bridge, ct, stderrProvider).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
                                   && LastVerifyFailureKind == BridgeVerifyFailureKind.None)
        {
            // Anything the classified path did not name. The kind MUST leave None here: None is
            // also what a passed verify reports, and a failure that reads as a pass makes the
            // restart decision take the "leave it running" branch for a daemon nobody can talk to.
            LastVerifyFailureKind = BridgeVerifyFailureKind.Unknown;
            throw BridgeVerifyFailure(
                $"Bridge health probe failed unexpectedly on {Host}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task VerifyBridgeAliveClassifiedAsync(SessionBridge bridge, CancellationToken ct,
        Func<string?>? stderrProvider)
    {
        var budgetMs = EffectiveVerifyTimeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(budgetMs);

        JsonRpcResponse response;
        try
        {
            response = await bridge.SendRequestAsync("health", null, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The deadline elapsed with the channel still open. If the relay EOF'd in the same
            // window the read loop has latched the disconnect — that is a closed channel, not
            // silence, and is classified as such.
            LastVerifyFailureKind = Volatile.Read(ref _disconnectRaised) == 1
                ? BridgeVerifyFailureKind.ChannelClosed
                : BridgeVerifyFailureKind.Timeout;
            var stderr = stderrProvider?.Invoke();
            var detail = string.IsNullOrWhiteSpace(stderr)
                ? $"Bridge health probe timed out after {budgetMs / 1000}s on {Host}"
                : $"Bridge health probe timed out after {budgetMs / 1000}s on {Host}: {stderr.Trim()}";
            throw BridgeVerifyFailure(detail);
        }
        catch (IOException ioEx)
        {
            // SessionBridge fails every pending request with IOException when its read loop
            // ends (EOF / --attach exited). The channel is provably closed.
            LastVerifyFailureKind = BridgeVerifyFailureKind.ChannelClosed;
            throw BridgeVerifyFailure($"Bridge channel closed during health probe on {Host}: {ioEx.Message}");
        }

        if (response.Error is not null)
        {
            LastVerifyFailureKind = BridgeVerifyFailureKind.Rejected;
            throw BridgeVerifyFailure($"Bridge health probe failed on {Host}: {response.Error}");
        }

        // Read through the one health reader (DaemonHealthReply): a reply with no object result,
        // or no string `status`, is a daemon speaking a health shape this client does not know —
        // Unknown, not "not ready". A non-string `reason` used to throw out of GetString().
        var health = DaemonHealthReply.Read(response.Result);
        switch (health.Verdict)
        {
            case DaemonHealthVerdict.Malformed:
                LastVerifyFailureKind = BridgeVerifyFailureKind.Unknown;
                throw BridgeVerifyFailure($"Bridge health reply on {Host} carried no status (got: {health.Raw})");
            case DaemonHealthVerdict.NotReady:
                LastVerifyFailureKind = BridgeVerifyFailureKind.Rejected;
                throw BridgeVerifyFailure(
                    $"Bridge is not ready on {Host} (status: {health.Status}, reason: {health.Reason})");
        }

        LogBridge($"Bridge health probe passed on {Host}");
    }

    /// <summary>
    /// Test seam: overrides the transport's <see cref="BridgeVerifyTimeoutMs"/> so the silence
    /// path can be driven without sleeping the real budget. Null in production.
    /// </summary>
    internal int? VerifyTimeoutOverrideMs { get; set; }

    private int EffectiveVerifyTimeoutMs => VerifyTimeoutOverrideMs ?? BridgeVerifyTimeoutMs;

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

/// <summary>
/// Why a bridge verify failed. The distinction is load-bearing for the connect path: only a
/// provably closed channel (or a socket proven gone) justifies restarting a daemon, because a
/// restart destroys every session it holds.
/// </summary>
internal enum BridgeVerifyFailureKind
{
    /// <summary>The verify passed, or has not run.</summary>
    None,

    /// <summary>The --attach relay exited or EOF'd; no channel exists to talk over.</summary>
    ChannelClosed,

    /// <summary>The channel is open but the daemon did not answer within the verify budget.</summary>
    Timeout,

    /// <summary>The daemon answered with an error or a not-ready status. It is alive.</summary>
    Rejected,

    /// <summary>
    /// The probe failed in a way none of the other kinds describes — a health reply with no
    /// <c>status</c>, a non-object result, an exception from the bridge itself. Distinct from
    /// <see cref="None"/>, which means the verify PASSED: an unclassified failure must never be
    /// mistaken for success.
    /// </summary>
    Unknown,
}
