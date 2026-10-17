using System.Text.Json;
using BeagleTerm.Terminal;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Connection state for a workspace SSH bridge.
/// </summary>
public enum WorkspaceConnectionState
{
    Disconnected,
    Bootstrapping,
    Connected
}

/// <summary>
/// Event args for workspace server notifications received over the bridge.
/// </summary>
public sealed class WorkspaceNotificationEventArgs : EventArgs
{
    public string Method { get; }
    public JsonElement? Params { get; }

    public WorkspaceNotificationEventArgs(string method, JsonElement? @params)
    {
        Method = method;
        Params = @params;
    }
}

/// <summary>
/// Manages an SSH connection to a remote host, bootstraps the workspace server
/// if needed, and provides a JSON-RPC channel over an SSH exec bridge.
/// Auth is resolved natively by Tmds.Ssh via ~/.ssh/config (including ProxyJump/Include).
/// </summary>
public sealed class WorkspaceConnection : RemoteConnectionBase, ITreeUploader
{
    /// <summary>
    /// An SSH host cannot see the local disk, so the tree travels as one gzip tar streamed into
    /// <c>tar xzf -</c> on the connection this session already holds: a single channel,
    /// compressed, and nothing to install on Windows (rsync is not there by default; tar is on
    /// every Unix host this app deploys to). The host unpacks into a staging directory and places
    /// the files only once the archive is complete (<see cref="SshTreeUploadCommand"/>), so a
    /// cancelled upload or a lost connection never leaves a half-written file where a whole one
    /// was. Disposing the stdin stream sends EOF, which is what ends the remote tar.
    /// </summary>
    /// <remarks>
    /// Runs under a <see cref="SilenceDeadline"/>, as the bootstrap upload does: every write the
    /// host accepts restarts it, so a large tree that keeps moving is never cut off, while a host
    /// that stops reading fails the upload after <see cref="TreeUploadSilenceTimeout"/> instead of
    /// parking it forever on the channel's flow-control window. The deadline also closes the
    /// channel — a parked write need not observe its token, and closing is what releases it (and
    /// what makes the remote script's trap discard the staging directory).
    /// </remarks>
    public async Task<TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException(NotConnectedMessage);
        using var deadline = new SilenceDeadline(TreeUploadSilenceTimeout, ct);
        try
        {
            var process = await client.ExecuteAsync(SshTreeUploadCommand.Build(remoteDir), deadline.Token);
            using (process)
            using (deadline.Token.Register(static p => ((RemoteProcess)p!).Dispose(), process))
            {
                // Drain stdout/stderr concurrently with the upload: a tar that complains enough to
                // fill its stderr pipe would otherwise stall, and the upload with it.
                var drain = process.ReadToEndAsStringAsync(readStdout: true, readStderr: true, deadline.Token);

                TreeUploadResult result;
                await using (var stdin = process.StandardInputStream)
                {
                    result = await TarTreeStreamer.WriteAsync(localPaths, stdin, progress, deadline.Token,
                        onBytesWritten: deadline.Touch);
                }

                // Everything is sent. What remains is the host unpacking the tail and placing the
                // tree, which sends nothing back to measure activity by: a budget for that phase.
                deadline.Rearm(TreeUploadPlacementTimeout);
                var (_, stderr) = await drain;
                var exitCode = await process.GetExitCodeAsync(deadline.Token);
                if (exitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"upload to {Host} exited {exitCode}" + (string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr.Trim()}"));
                }
                return result;
            }
        }
        catch (Exception ex) when (deadline.Expired)
        {
            Log($"{Host}: tree upload made no progress for {deadline.Silence.TotalSeconds:0}s; channel closed");
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                detail: $"tree upload to {Host} made no progress for {deadline.Silence.TotalSeconds:0}s",
                inner: ex, stage: "upload", host: Host);
        }
    }

    /// <summary>
    /// How long the tree upload may go without the host accepting a byte. Generous because the
    /// streamer walks the local tree before its first write (warm by then: the transfer handler
    /// has just measured it), and gzip of a very compressible file emits sparsely.
    /// </summary>
    internal static readonly TimeSpan TreeUploadSilenceTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After the last byte is sent: the host finishes unpacking and renames every entry into
    /// place, one <c>mv</c> per file, with nothing coming back to restart a silence clock.
    /// </summary>
    internal static readonly TimeSpan TreeUploadPlacementTimeout = TimeSpan.FromMinutes(10);

    private const string RemoteServerDir = ".beagle-term";
    private const string RemoteServerBinary = "workspace-server";
    private const string RemoteServerDll = "BeagleTerm.SessionServer.dll";
    private const string RemoteServerPath = $"~/{RemoteServerDir}/{RemoteServerBinary}";

    /// <summary>Name prefix of the payload upload inside the server directory.</summary>
    internal const string UploadNamePrefix = ".workspace-server-deploy";

    /// <summary>
    /// The payload upload's file name, unique to one lock owner. It was one fixed name for every
    /// deployer: a contender that judged a slow upload's lock stale wrote its own payload into the
    /// very file the first was still uploading and about to unpack.
    /// </summary>
    internal static string UploadFileName(DeployLockOwner owner) =>
        $"{UploadNamePrefix}.{DeployLockOwner.Sanitize(owner.Token)}.tar.gz";

    // Per-stage timeouts replace the former single outer deadline as the primary
    // timeout mechanism. The outer ConnectTimeout in WorkspaceConnectionManager is
    // now 120s and acts only as a safety ceiling; these per-stage values sum to
    // well under that so each stage's error message reaches the caller before the
    // outer deadline fires.

    /// <summary>
    /// MACHINE budget for TCP connect + SSH handshake + key auth (the ssh:connect stage).
    /// SSH handshake over a slow VPN can take several seconds; 15s covers worst-case
    /// key negotiation without letting a bad host hang indefinitely. The TCP connect inside it has
    /// its own shorter budget, <see cref="SshTcpConnectTimeoutMs"/>, so a host that never answers
    /// is reported in seconds rather than after the whole figure. It does NOT bound a person:
    /// the ssh:connect clock is suspended while a credential prompt is on screen, and the prompt
    /// is bounded by <see cref="CredentialPromptTimeoutMs"/> instead (see
    /// <see cref="CredentialPrompter"/>). <see cref="SshPtyTransport"/> uses the same pair so an
    /// ssh:// PTY and a workspace:// connection behave alike.
    /// </summary>
    internal const int SshAuthTimeoutMs = 15_000;

    /// <summary>
    /// Budget for the TCP connect alone, inside the ssh:connect stage (<see cref="SshTcpConnectWatch"/>).
    /// A host that is down, or behind a VPN that is down, drops the SYN rather than refusing it, and
    /// under the single 15s figure that read as 15.0s of "Connecting..." on every attempt. A TCP
    /// connect that will succeed answers in one round trip — milliseconds, a second or two over a
    /// congested VPN — so 5s still leaves a wide margin, and a refused connect (RST) fails at once
    /// regardless. The handshake and auth that follow keep <see cref="SshAuthTimeoutMs"/>.
    /// Override: <see cref="TcpConnectTimeoutEnvVar"/>.
    /// </summary>
    internal const int SshTcpConnectTimeoutMs = 5_000;

    /// <summary>
    /// Seconds override for <see cref="SshTcpConnectTimeoutMs"/>, read like
    /// <c>BEAGLE_CONNECT_TIMEOUT_SECONDS</c>: for a link whose round trip really is that slow, and
    /// for a test that needs an unreachable host to stay "Connecting" longer.
    /// </summary>
    internal const string TcpConnectTimeoutEnvVar = "BEAGLE_SSH_TCP_CONNECT_TIMEOUT_SECONDS";

    /// <summary>The TCP connect budget: the env override when it parses, else the default.</summary>
    internal static int ResolveTcpConnectTimeoutMs() =>
        ParseTcpConnectTimeoutMs(Environment.GetEnvironmentVariable(TcpConnectTimeoutEnvVar));

    /// <summary>
    /// Pure half of <see cref="ResolveTcpConnectTimeoutMs"/>. An override is accepted only below
    /// <see cref="SshAuthTimeoutMs"/>: the TCP connect is a part of the ssh:connect stage, and a
    /// longer sub-budget than the stage's own would never fire.
    /// </summary>
    internal static int ParseTcpConnectTimeoutMs(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 && seconds * 1000 < SshAuthTimeoutMs)
        {
            return (int)(seconds * 1000);
        }
        return SshTcpConnectTimeoutMs;
    }

    /// <summary>
    /// Timeout for the remote probe command (arch, dotnet, version, socket status).
    /// The probe script is a single short exec; 10s covers slow SSH exec channel setup.
    /// </summary>
    private const int ProbeTimeoutMs = 10_000;

    /// <summary>
    /// Minimum inactivity timeout for SFTP transfer of the session server tar.
    /// Used as the lower bound when computing a size-aware no-progress deadline.
    /// Active uploads reset this deadline whenever bytes are read by the SFTP client,
    /// so large but steadily progressing transfers are not killed mid-upload.
    /// </summary>
    private const int UploadTimeoutMs = 60_000;

    /// <summary>
    /// Assumed minimum upload rate (bytes/sec) for size-aware inactivity computation.
    /// 1 MB/s is a conservative floor that covers slow VPN links. The computed
    /// no-progress deadline is:
    /// max(UploadTimeoutMs, fileSize / MinUploadRateBytesPerSec * 1000 + 10_000).
    /// </summary>
    private const long MinUploadRateBytesPerSec = 1 * 1024 * 1024;

    /// <summary>
    /// Timeout for the deploy + daemon-start SSH call.
    /// Includes tar extraction, chmod, version file write, and waiting up to 10s
    /// for the daemon socket to appear. 30s covers cold-start JIT on first run.
    /// </summary>
    private const int DaemonStartTimeoutMs = 30_000;

    /// <summary>
    /// Timeout for opening the bridge exec channel (workspace-server --attach).
    /// The exec itself is quick; 10s allows for slow SSH channel setup on VPN.
    /// </summary>
    private const int BridgeAttachTimeoutMs = 10_000;

    /// <summary>
    /// Returns the command to invoke the session server. For framework-dependent builds,
    /// uses <c>dotnet DLL</c> instead of the native apphost, because the apphost resolves
    /// the runtime relative to its own directory rather than the system-installed .NET.
    /// </summary>
    private string RemoteServerCommand => _useFd
        ? $"{PosixShell.Quote(_dotnetPath ?? "dotnet")} ~/{RemoteServerDir}/{RemoteServerDll}"
        : RemoteServerPath;

    private readonly WorkspaceTransportConfig _config;

    private SshClient? _client;
    private RemoteProcess? _bridgeProcess;
    private SshProcessLineReader? _lineReader;

    /// <summary>
    /// Pure decision: the live bridge is presumed dead once <c>health</c> probes fail this many
    /// times in a row. Side-effect-free for unit testing. The watchdog loop on
    /// <see cref="RemoteConnectionBase"/> routes its decision through here via
    /// <see cref="IsPresumedDead"/>; WslConnection does not override that hook, so its
    /// live bridge uses the base's identical default threshold.
    /// (Not to be confused with <see cref="WslConnection.ShouldFailDaemonDead"/>, which is
    /// a different decision — the grace-period-bounded daemon <em>startup</em> readiness poll.)
    /// </summary>
    internal static bool ShouldFailBridgeDead(int consecutiveFailedProbes) =>
        consecutiveFailedProbes >= HealthWatchdogDeadThreshold;

    protected override bool IsPresumedDead(int consecutiveFailedProbes) =>
        ShouldFailBridgeDead(consecutiveFailedProbes);

    private volatile WorkspaceConnectionState _state = WorkspaceConnectionState.Disconnected;
    private int _disposed;
    private string? _remoteRid;
    private bool _useFd;
    private string? _dotnetPath;

    /// <summary>
    /// Set before calling ConnectAsync to provide a password or passphrase.
    /// The caller sets this via a TaskCompletionSource for interactive prompting.
    /// Prefer <see cref="CancellablePasswordProvider"/>; see <see cref="CredentialPrompter"/>.
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

    /// <summary>
    /// Token-aware form of <see cref="PasswordProvider"/>; preferred when both are set. The token
    /// fires when the prompt budget expires or the connect is cancelled, so the dialog can be
    /// taken down rather than left collecting an answer that has nowhere to go.
    /// </summary>
    public Func<string, CancellationToken, Task<string>>? CancellablePasswordProvider { get; set; }

    /// <summary>
    /// Budget for a PERSON to answer a credential prompt; see
    /// <see cref="CredentialPrompter.DefaultPromptTimeoutMs"/>. Settable for tests.
    /// </summary>
    internal int CredentialPromptTimeoutMs { get; set; } = CredentialPrompter.DefaultPromptTimeoutMs;

    /// <summary>The TCP connect budget (<see cref="SshTcpConnectTimeoutMs"/>). Settable for tests.</summary>
    internal int TcpConnectTimeoutMs { get; set; } = ResolveTcpConnectTimeoutMs();

    /// <summary>
    /// Ceiling on the ssh:auth stage. The stage does no network work — it builds settings and
    /// runs the credential prompts, each bounded by the prompter — so this is a backstop over the
    /// two prompts the pre-analysis path can raise (passphrase, then password), not a budget of
    /// its own.
    /// </summary>
    private int SshAuthStageCeilingMs => 2 * CredentialPromptTimeoutMs + SshAuthTimeoutMs;

    /// <summary>
    /// The transport configuration used to create this connection.
    /// </summary>
    public WorkspaceTransportConfig Config => _config;

    /// <summary>
    /// Current connection state.
    /// </summary>
    public WorkspaceConnectionState State => _state;

    /// <summary>
    /// Host identifier for this connection.
    /// </summary>
    public override string Host => _config.Username != null
        ? $"{_config.Username}@{_config.Hostname}"
        : _config.Hostname;

    /// <summary>
    /// Identity for the replace-the-server question — <c>user@host:port</c>, matching the key
    /// <see cref="WorkspaceConnectionManager.BuildKey"/> registers the connection under.
    ///
    /// <para>
    /// The base class keys this on <see cref="Host"/>, which drops the port. Two SSH targets that
    /// differ only by port — a container fixture on 2232 and one on 2223, a jump-host tunnel
    /// beside the direct route — are separate machines with separate daemons, but shared one
    /// prompt identity: a "yes, replace it" for one silently pre-approved killing the other's
    /// daemon for as long as the confirmer remembered the answer, and the dialog named a host that
    /// did not identify which of them was about to be restarted. WSL has no port and keeps the
    /// distro name.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Spelled out rather than built from <see cref="Host"/> so it is character-for-character the
    /// formula in <see cref="WorkspaceConnectionManager.BuildKey"/>,
    /// <c>SessionTransportRegistry.GetConnectionKey</c> and
    /// <c>BridgeSessionContext.ComputeConnectionKey</c> — including the <c>Environment.UserName</c>
    /// fallback, which <see cref="Host"/> does not apply. Every other connection key in the app
    /// already carried the port; this was the one that did not.
    /// </remarks>
    public override string ConnectionKey =>
        $"{_config.Username ?? Environment.UserName}@{_config.Hostname}:{_config.Port}";

    // --- RemoteConnectionBase hooks ---

    protected override bool IsConnected => _state == WorkspaceConnectionState.Connected;

    protected override string NotConnectedMessage => "Workspace connection is not connected";

    protected override string WatchdogDeadReason =>
        $"Workspace daemon on {Host} stopped responding to health probes";

    protected override string BridgeExitedImmediatelyMessage =>
        "Bridge --attach exited immediately";

    protected override void LogBridge(string message) => Log(message);

    protected override Exception BridgeVerifyFailure(string message) =>
        new InvalidOperationException(message);

    protected override bool OnDisconnecting(TransportDisconnectedEventArgs e)
    {
        // Only a connection that actually reached Connected raises Disconnected.
        var wasConnected = _state == WorkspaceConnectionState.Connected;
        _state = WorkspaceConnectionState.Disconnected;
        return wasConnected;
    }

    /// <summary>
    /// .NET RID detected on the remote host during bootstrap (e.g., "linux-x64", "linux-arm64").
    /// Null until <see cref="ConnectAsync"/> completes successfully.
    /// </summary>
    public string? RemoteRid => _remoteRid;

    /// <summary>
    /// Opens an SSH direct-tcpip channel to <paramref name="remoteHost"/>:<paramref name="remotePort"/>
    /// and returns a duplex stream. Used by auto port-forwarding to tunnel a locally-bound socket
    /// through to a service listening on the remote host's loopback. The remote host is typically
    /// "localhost" (the service binds the remote's own loopback / wildcard).
    /// </summary>
    public async Task<Stream> OpenForwardedStreamAsync(string remoteHost, int remotePort,
        CancellationToken ct = default)
    {
        var client = _client ?? throw new InvalidOperationException(
            $"SSH client for {Host} is not connected; cannot open forwarded stream");
        return await client.OpenTcpConnectionAsync(remoteHost, remotePort, ct);
    }

    public WorkspaceConnection(WorkspaceTransportConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Opens the SSH connection, bootstraps the workspace server, and starts the
    /// JSON-RPC bridge channel.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        if (_state != WorkspaceConnectionState.Disconnected)
            throw new InvalidOperationException($"Connection already in state {_state}");

        _state = WorkspaceConnectionState.Bootstrapping;
        // NOTE: the disconnect latch is armed per-bridge inside StartBridgeAsync (right before its
        // read loop starts), NOT here. Arming once at entry was a bug: a disconnect during the
        // first --attach (during bridge:verify) latched the flag, and the successful retry then
        // reached Connected without re-arming, so the next real disconnect early-returned forever.
        string phase = "initializing";

        try
        {
            // The ssh:connect machine clock is created up front, held (suspended) until that stage
            // begins, and handed to the prompter so any credential prompt — raised during ssh:auth
            // by the key pre-analysis, or during ssh:connect by Tmds.Ssh's config-path password
            // auth — stops it for as long as the person is answering.
            using var sshConnectDeadline = new ConnectDeadline(TimeSpan.FromMilliseconds(SshAuthTimeoutMs));
            var sshConnectClockHeld = sshConnectDeadline.Suspend();
            // BOTH clocks the prompt sits inside: this stage's ssh:connect budget and the
            // manager's whole-connect budget. Suspending only the stage still failed the connect
            // on the outer 120s deadline while the dialog was up, which made the 180s prompt
            // budget unreachable on this path.
            var prompter = CredentialPrompter.Create(
                PasswordProvider, CancellablePasswordProvider, CredentialPromptTimeoutMs,
                sshConnectDeadline, ConnectDeadline);
            // The TCP connect's own, shorter clock, nested inside ssh:connect. It never contains a
            // credential prompt — every prompt comes after the socket is up — so nothing suspends it.
            using var tcpWatch = new SshTcpConnectWatch(TimeSpan.FromMilliseconds(TcpConnectTimeoutMs));

            phase = "ssh:auth";
            Log($"Phase: Resolving SSH keys for {Host}");
            progress?.Report(new ConnectionProgress("ssh:auth", "Resolving SSH keys..."));
            _client = await RunWithStageTimeoutAsync(ct, SshAuthStageCeilingMs, "ssh:auth",
                c => CreateSshClientAsync(prompter, c, tcpWatch));

            phase = "ssh:connect";
            Log($"Phase: SSH connecting to {Host}");
            progress?.Report(new ConnectionProgress("ssh:connect", $"Connecting to {Host}..."));
            sshConnectClockHeld.Dispose();
            await RunWithStageDeadlineAsync(ct, sshConnectDeadline, "ssh:connect",
                c => ConnectWithinTcpBudgetAsync(_client.ConnectAsync, tcpWatch,
                    $"{_config.Hostname}:{_config.Port}", Host, c));
            Log($"Phase: SSH connected to {Host}");

            phase = "bootstrap";
            await BootstrapAsync(ct, progress);

            phase = "bridge:connect";
            Log($"Phase: Opening session bridge to {Host}");
            progress?.Report(new ConnectionProgress("bridge:connect", "Opening session bridge..."));
            await RunWithStageTimeoutAsync(ct, BridgeAttachTimeoutMs, "bridge:connect",
                c => StartBridgeAsync(c));

            // Verify the bridge is alive with a health RPC. If the daemon's socket vanished
            // between probe and --attach, --attach exits immediately and the channel is dead —
            // THAT justifies a restart. A verify that merely timed out with the channel still
            // open does not: the daemon may be warming its first runspace, and restarting it by
            // PID would destroy every session it holds. VerifyBridgeWithRetryAsync re-probes the
            // socket on a timeout, restarts only when the socket is proven gone, and otherwise
            // re-verifies in place a bounded number of times — this is the INITIAL connect, and
            // the manager's reconnect/backoff exists only for a connection that has already
            // reached Connected, so a cold daemon that missed one 5s verify used to be a hard
            // failure with nothing behind it to try again.
            Exception? restartReason;
            try
            {
                phase = "bridge:verify";
                restartReason = await VerifyBridgeWithRetryAsync(ct);
            }
            catch (Exception verifyEx) when (verifyEx is not OperationCanceledException)
            {
                // Alive and answering (Rejected), or silent past every retry: leave the daemon
                // running and surface the failure as bridge:verify (BridgeFailed).
                CleanupBridge();
                throw;
            }

            if (restartReason is not null)
            {
                Log($"Bridge verify failed, restarting daemon: {restartReason.Message}");
                CleanupBridge();
                phase = "bridge:restart";
                progress?.Report(new ConnectionProgress("bridge:restart", "Restarting session daemon..."));
                await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bridge:restart",
                    c => ForceStartDaemonSshAsync(c));
                phase = "bridge:reconnect";
                progress?.Report(new ConnectionProgress("bridge:connect", "Retrying session bridge..."));
                await RunWithStageTimeoutAsync(ct, BridgeAttachTimeoutMs, "bridge:reconnect",
                    c => StartBridgeAsync(c));
                phase = "bridge:reverify";
                // A just-restarted daemon is the cold case the in-place retry exists for. A second
                // restart is not offered: if it still cannot be verified, that is reported.
                if (await VerifyBridgeWithRetryAsync(ct) is { } stillFailing)
                    throw stillFailing;
            }

            _state = WorkspaceConnectionState.Connected;
            Log($"Phase: Connected to {Host}");

            // Now that the bridge is live, start the health watchdog so a remote daemon death
            // that doesn't close the --attach stdout (no EOF) is still surfaced as Disconnected.
            StartHealthWatchdog();
        }
        catch (OperationCanceledException)
        {
            _state = WorkspaceConnectionState.Disconnected;
            CleanupSsh();
            throw;
        }
        catch (Exception ex) when (WrapWithPhaseContext(ex, phase, out var wrapped, Host))
        {
            // WrapWithPhaseContext always returns false for OperationCanceledException
            _state = WorkspaceConnectionState.Disconnected;
            Log($"Workspace connection failed during {phase}: {ex}");
            CleanupSsh();
            throw wrapped;
        }
        catch
        {
            _state = WorkspaceConnectionState.Disconnected;
            CleanupSsh();
            throw;
        }
    }

    /// <summary>
    /// Determines whether an exception should be wrapped with phase context.
    /// Returns true (and sets <paramref name="wrapped"/>) when the original
    /// exception message lacks connection-phase context, making diagnostics harder.
    /// The wrapped exception is a <see cref="ConnectionFailedException"/> carrying
    /// a phase-derived <see cref="ConnectionFailureReason"/> so the UI can render
    /// a specific Failed state rather than a generic "connection failed".
    /// </summary>
    internal static bool WrapWithPhaseContext(Exception ex, string phase, out Exception wrapped,
        string? host = null)
    {
        // Never wrap cancellation — let it propagate as-is
        if (ex is OperationCanceledException)
        {
            wrapped = ex;
            return false;
        }

        // Already a typed failure — preserve as-is
        if (ex is ConnectionFailedException)
        {
            wrapped = ex;
            return false;
        }

        var reason = MapPhaseToReason(phase, ex);

        // Exceptions that already carry actionable context don't need wrapping
        // with a new message, but we still want a typed ConnectionFailedException
        // so the reason flows through.
        // The inner text — a deploy path, the daemon's stderr tail, a remote command line — is
        // DETAIL: it reaches the diagnostic log through the exception, never the client. The
        // message the client sees is composed by ConnectionFailedException from the reason,
        // the phase and the host, all of which the client already knows. Logged as
        // "Workspace connection failed during {phase}" by the caller.
        wrapped = new ConnectionFailedException(reason,
            detail: $"Workspace connection failed during {phase}: {ex.Message}",
            inner: ex, stage: phase, host: host);
        return true;
    }

    internal static ConnectionFailureReason MapPhaseToReason(string phase, Exception ex)
    {
        // An unanswered credential prompt is an auth failure whichever stage raised it — the
        // config-path password prompt fires inside ssh:connect, not ssh:auth.
        if (ex is CredentialPromptTimeoutException)
            return ConnectionFailureReason.AuthFailed;

        // SSH auth failures surface as Tmds.Ssh exceptions during the auth/connect
        // phases; treat name mismatches as "host unreachable" to distinguish from
        // bad keys / bad password.
        if (phase.StartsWith("ssh:auth", StringComparison.Ordinal))
            return ConnectionFailureReason.AuthFailed;
        if (phase.StartsWith("ssh:connect", StringComparison.Ordinal))
        {
            var msg = ex.Message.ToLowerInvariant();
            if (msg.Contains("auth") || msg.Contains("permission denied"))
                return ConnectionFailureReason.AuthFailed;
            return ConnectionFailureReason.HostUnreachable;
        }
        if (phase.StartsWith("bootstrap:probe", StringComparison.Ordinal))
            return ConnectionFailureReason.ProbeFailed;
        if (phase.StartsWith("bootstrap:upload", StringComparison.Ordinal))
            return ConnectionFailureReason.UploadFailed;
        if (phase.StartsWith("bootstrap:deploy", StringComparison.Ordinal))
        {
            var msg = ex.Message;
            if (msg.Contains("daemon", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("socket", StringComparison.OrdinalIgnoreCase))
                return ConnectionFailureReason.DaemonStartFailed;
            return ConnectionFailureReason.DeployFailed;
        }
        if (phase.StartsWith("bootstrap", StringComparison.Ordinal))
            return ConnectionFailureReason.BootstrapFailed;
        if (phase.StartsWith("bridge:restart", StringComparison.Ordinal) ||
            phase.StartsWith("bridge:reconnect", StringComparison.Ordinal))
            return ConnectionFailureReason.DaemonStartFailed;
        if (phase.StartsWith("bridge:", StringComparison.Ordinal))
            return ConnectionFailureReason.BridgeFailed;
        return ConnectionFailureReason.Unknown;
    }

    private static void Log(string message)
    {
        Console.Error.WriteLine($"[WorkspaceConnection] {message}");
    }

    /// <summary>Test seam: an SSH client built exactly as a connect builds one (no prompter).</summary>
    internal Task<SshClient> CreateSshClientForTestAsync(CancellationToken ct) => CreateSshClientAsync(null, ct);

    private async Task<SshClient> CreateSshClientAsync(CredentialPrompter? prompter, CancellationToken ct,
        SshTcpConnectWatch? tcpWatch = null)
    {
        var destination = SshDestinationBuilder.Build(_config);
        var explicitSettings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                _config, prompter, ct)
            .ConfigureAwait(false);
        if (explicitSettings is not null)
            return new SshClient(explicitSettings, tcpWatch);

        var configSettings = SshSettingsBuilder.Build(_config, prompter);
        return new SshClient(destination, configSettings, tcpWatch);
    }

    /// <summary>
    /// Runs the SSH connect with <paramref name="tcpWatch"/>'s TCP budget folded into its token, and
    /// reports a connect that never got a TCP answer as what it is: the host is not responding.
    /// That is <see cref="ConnectionFailureReason.HostUnreachable"/>, not
    /// <see cref="ConnectionFailureReason.Timeout"/> — under the single 15s budget it surfaced as a
    /// generic stage timeout, indistinguishable from a handshake that stalled on a live server.
    /// A refused connect is untouched: the socket error arrives long before the budget.
    /// </summary>
    /// <param name="target">host:port as dialled, for the diagnostic log.</param>
    /// <param name="host">The host the client asked for, named in the user-facing message.</param>
    /// <param name="ct">The ssh:connect stage token; its own expiry or a caller cancel is not translated.</param>
    internal static async Task ConnectWithinTcpBudgetAsync(
        Func<CancellationToken, Task> connect, SshTcpConnectWatch tcpWatch, string target, string host,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, tcpWatch.Expired);
        try
        {
            await connect(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (tcpWatch.HasExpired && !ct.IsCancellationRequested)
        {
            throw new ConnectionFailedException(ConnectionFailureReason.HostUnreachable,
                detail: $"{target} did not answer the TCP connect within {tcpWatch.Budget.TotalSeconds:0.#}s: " +
                        "the host is not responding (it is down, or the network or VPN that reaches it is)",
                inner: ex, stage: "ssh:connect", host: host);
        }
        finally
        {
            tcpWatch.Stop();
        }
    }

    /// <summary>
    /// Result of the single SSH probe call.
    /// </summary>
    internal sealed record SshProbeResult(
        string Arch,
        string DotnetVersion,
        string Home,
        string? VersionSc,
        string? VersionFd,
        bool SocketRunning,
        bool BinaryExists,
        string? DotnetPath = null,
        // A daemon process the probe found alive WITHOUT a socket. Not attachable, not dead, and
        // not the probe's to resolve — see RemoteConnectionBase.RemoteSocketStateScript.
        bool DaemonProcessAlive = false);

    /// <summary>
    /// Bootstraps the workspace server on the remote host:
    /// Call 1 — Probe: detect arch, dotnet, home, versions, socket status
    /// SFTP — Upload pre-built tar (only if deploying)
    /// Call 2 — Deploy + Start: extract, set perms, start daemon (only if needed)
    /// </summary>
    private async Task BootstrapAsync(CancellationToken ct, IProgress<ConnectionProgress>? progress = null)
    {
        Log($"Phase: Probing remote environment on {Host}");
        progress?.Report(new ConnectionProgress("bootstrap:probe", "Probing remote environment..."));
        var probe = await RunWithStageTimeoutAsync(ct, ProbeTimeoutMs, "bootstrap:probe",
            c => ProbeSshAsync(c));
        Log($"Phase: Probe complete — arch={probe.Arch}, dotnet={probe.DotnetVersion}, " +
            $"binary={probe.BinaryExists}, socket={probe.SocketRunning}");

        _remoteRid = MapArchToRid(probe.Arch);
        _dotnetPath = probe.DotnetPath;

        // Prefer a smaller framework-dependent build when .NET >= 10 is on the remote PATH.
        var (embeddedDir, useFd) =
            Utilities.ServerDeployment.SelectEmbeddedServer(_remoteRid, probe.DotnetVersion);
        _useFd = useFd;

        var remoteDir = $"{probe.Home}/{RemoteServerDir}";
        var versionFile = $"{remoteDir}/" + (useFd ? ".version-fd" : ".version");

        // Compute local version hash — prefer pre-built .hash file, fall back to runtime compute
        string? localHash = null;
        if (embeddedDir is not null)
        {
            localHash = Utilities.ServerDeployment.ResolveLocalVersionHash(_remoteRid, useFd);
        }

        // One judge for both transports — see ServerDeployment.Evaluate.
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var decision = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, remoteHash, probe.SocketRunning, probe.DaemonProcessAlive);
        Log($"Phase: deploy decision — needsDeploy={decision.NeedsDeploy} " +
            $"needsDaemonStart={decision.NeedsDaemonStart} " +
            $"local={localHash?[..Math.Min(8, localHash.Length)]} " +
            $"remote={remoteHash?[..Math.Min(8, remoteHash.Length)]}");

        // If no embedded dir and no remote binary/socket, fail
        if (embeddedDir is null && !probe.BinaryExists && !probe.SocketRunning)
        {
            throw new FileNotFoundException(
                $"Workspace server not found at {RemoteServerPath} on {Host} " +
                $"and no embedded server binaries for {_remoteRid} found in app directory. " +
                "Run scripts/build.sh && scripts/deploy.sh first.");
        }

        if (decision.IsNoOp)
            return; // 1 SSH call total

        // A newer build is available but the daemon is SERVING. Restarting it ends every PTY
        // session and agent chat it holds, so the user decides — not the version comparison.
        // Shared with WSL via RemoteConnectionBase; this path used to skip the question.
        // The approval is re-checked against a fresh probe before it is spent: it was given about
        // a snapshot taken before a wait on a PERSON, and the host does not hold still for that.
        async Task<RemoteServerState> Reprobe(CancellationToken c)
        {
            var again = await RunWithStageTimeoutAsync(c, ProbeTimeoutMs, "bootstrap:probe",
                cc => ProbeSshAsync(cc));
            return new RemoteServerState(
                useFd ? again.VersionFd : again.VersionSc,
                again.SocketRunning,
                again.DaemonProcessAlive);
        }

        var approved = await ConfirmAndRevalidateDeploymentAsync(
            decision, embeddedDir, localHash, remoteHash, Reprobe, ct).ConfigureAwait(false);

        if (approved is not { } finalDecision)
        {
            progress?.Report(new ConnectionProgress("bootstrap:deploy",
                "Keeping the running session server"));
            return;
        }

        // Everything from here — kill, extract, start — mutates state that a second GUI process on
        // this machine (the dev backend beside the installed app, or another checkout) can be
        // mutating at the same moment. Nothing arbitrated that: one could rm -rf the server
        // directory while the other was extracting into it, and each one's watchdog then replaced
        // the other's daemon. The lock is host-side because the two processes share nothing else.
        var deployLock = await AcquireDeployLockAsync(ct).ConfigureAwait(false);
        if (deployLock is null)
        {
            await HandleDeployLockContentionAsync(embeddedDir, localHash, useFd, progress, ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            // Decided again now that nobody else can be deploying: the snapshot above predates the
            // lock, and the other window may have installed and started this very build meanwhile.
            if (await RevalidateUnderDeployLockAsync(finalDecision, embeddedDir, localHash, Reprobe, ct)
                    .ConfigureAwait(false) is not { } lockedDecision)
            {
                progress?.Report(new ConnectionProgress("bootstrap:deploy",
                    "Another window already deployed the session server"));
                return;
            }

            var needsDeploy = lockedDecision.NeedsDeploy;
            var needsDaemonStart = lockedDecision.NeedsDaemonStart;

            // The upload can outlast the stale bound on a slow link; renewed, it is never judged
            // abandoned and stolen while it is still being written.
            await using var renewal = StartDeployLockRenewal(deployLock, RunDeployLockCleanupAsync,
                message => Log($"{Host}: {message}"));

            // Upload pre-built tar via SFTP if deploying. Named for this lock's owner, so even a
            // deployer that did steal the lock could never write into the file being unpacked here.
            string? remoteTar = null;
            if (needsDeploy)
            {
                remoteTar = $"{remoteDir}/{UploadFileName(deployLock)}";
                progress?.Report(new ConnectionProgress("bootstrap:upload", "Uploading session server..."));
                var uploadInactivityTimeoutMs = ComputeUploadTimeoutMs();
                try
                {
                    await RunUploadWithInactivityTimeoutAsync(ct, uploadInactivityTimeoutMs,
                        c => UploadTarAsync(embeddedDir!, remoteDir, remoteTar, c.Progress, c.CancellationToken),
                        progress);
                }
                catch
                {
                    // A cancelled or failed upload leaves a partial payload of up to ~100 MB; remove
                    // it on the cleanup budget, which still works once the connect is cancelled.
                    // (The next deploy also sweeps any upload left untouched for ten minutes.)
                    try { await RunDeployLockCleanupAsync($"rm -f {PosixShell.Quote(remoteTar)}; exit 0").ConfigureAwait(false); }
                    catch (Exception cleanupEx) { Log($"{Host}: could not remove a partial upload: {cleanupEx.Message}"); }
                    throw;
                }
            }

            // Deploy + Start daemon in a single SSH call
            progress?.Report(new ConnectionProgress("bootstrap:deploy",
                needsDeploy ? "Deploying session server..." : "Starting session daemon..."));
            await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bootstrap:deploy",
                c => DeployAndStartDaemonSshAsync(needsDeploy, needsDaemonStart, remoteDir,
                    remoteTar, versionFile, localHash, c));
        }
        finally
        {
            await ReleaseDeployLockAsync(deployLock, RunDeployLockCleanupAsync, Log).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the host-side deploy lock — see <see cref="RemoteConnectionBase.TakeDeployLockAsync"/>.</summary>
    private Task<DeployLockOwner?> AcquireDeployLockAsync(CancellationToken ct) =>
        TakeDeployLockAsync(
            // Budget: the script's own bounded wait plus room for the round trip.
            async script => await RunWithStageTimeoutAsync(ct,
                (DeployLockWaitSeconds + 15) * 1000, "bootstrap:deploy",
                c => RunCommandAsync(script, c)).ConfigureAwait(false),
            RunDeployLockCleanupAsync,
            message => Log($"{Host}: {message}"));

    private async Task RunDeployLockCleanupAsync(string script)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await RunCommandAsync(script, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Another process is deploying to this host. Re-probe rather than deploy: on the far side of
    /// the wait it has usually installed the very build this connect wanted, and a daemon that is
    /// up is worth more than the newest bytes. Only a host with nothing serving fails the connect,
    /// and the manager's backoff retries that.
    /// </summary>
    private async Task HandleDeployLockContentionAsync(
        string? embeddedDir, string? localHash, bool useFd,
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new ConnectionProgress("bootstrap:deploy",
            "Another window is deploying to this host — waiting"));

        var again = await RunWithStageTimeoutAsync(ct, ProbeTimeoutMs, "bootstrap:probe",
            c => ProbeSshAsync(c));
        var revised = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, useFd ? again.VersionFd : again.VersionSc,
            again.SocketRunning, again.DaemonProcessAlive);

        if (revised.IsNoOp || again.SocketRunning)
        {
            Log($"Deploy lock on {Host} is held elsewhere and a daemon is serving — attaching to it");
            return;
        }

        throw new InvalidOperationException(
            $"Another deploy is in progress on {Host} and no session server is running yet.");
    }

    /// <summary>
    /// Single SSH call that probes the remote environment and returns all bootstrap-relevant info.
    /// </summary>
    private async Task<SshProbeResult> ProbeSshAsync(CancellationToken ct)
    {
        var output = await RunCommandAsync(ProbeScript, ct);
        return ParseSshProbeResult(output);
    }

    /// <summary>
    /// The bootstrap probe, as a testable constant: it must stay survivable (see
    /// <see cref="RemoteConnectionBase.RemoteProbePrologue"/>) and must never spell the daemon's
    /// own file names, so a <c>pkill</c> aimed at the daemon cannot reach the probe asking about it.
    /// </summary>
    internal static string ProbeScript =>
        RemoteProbePrologue +
        "echo \"ARCH=$(uname -m)\"; " +
        RemoteDotnetProbeScript +
        "echo \"HOME=$HOME\"; " +
        $"echo \"VERSION_SC=$(cat ~/{RemoteServerDir}/.version 2>/dev/null || echo MISSING)\"; " +
        $"echo \"VERSION_FD=$(cat ~/{RemoteServerDir}/.version-fd 2>/dev/null || echo MISSING)\"; " +
        // $_SRV/$_DLL come from RemoteProbePrologue — see there for why the daemon's names are
        // never spelled out inside a probe's own command line.
        $"{{ test -f ~/{RemoteServerDir}/\"$_SRV\" || test -f ~/{RemoteServerDir}/\"$_DLL\"; }} && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
        RemoteSocketPathPrologue + "; " +
        RemoteStaleSocketCleanupScript + "; " +
        // Reports the daemon's state; it does not act on it. The kill that used to live here
        // ended a process this same line had just proved alive — before Evaluate ran, so no
        // confirmation could ever apply to it.
        RemoteSocketStateScript +
        RemoteProbeEpilogue;

    internal static SshProbeResult ParseSshProbeResult(string output)
    {
        string arch = "x86_64", dotnetVersion = "MISSING", home = "";
        string? versionSc = null, versionFd = null, dotnetPath = null;
        bool socketRunning = false, binaryExists = false, daemonProcessAlive = false;

        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var eqIdx = line.IndexOf('=');
            if (eqIdx < 0) continue;

            var key = line[..eqIdx];
            var val = line[(eqIdx + 1)..];

            switch (key)
            {
                case "ARCH":
                    arch = val;
                    break;
                case "DOTNET_PATH":
                    dotnetPath = val == "MISSING" ? null : val;
                    break;
                case "DOTNET_VERSION":
                    dotnetVersion = val;
                    break;
                case "HOME":
                    home = val;
                    break;
                case "VERSION_SC":
                    versionSc = val == "MISSING" ? null : val;
                    break;
                case "VERSION_FD":
                    versionFd = val == "MISSING" ? null : val;
                    break;
                case "SOCKET":
                    socketRunning = val == "RUNNING";
                    // ORPHANED: a live session-server process with no socket. Attaching is
                    // impossible, but it is still holding sessions, so it counts as running for
                    // the purposes of the confirmation gate — never as "free to kill".
                    daemonProcessAlive = socketRunning || val == "ORPHANED";
                    break;
                case "BINARY":
                    binaryExists = val == "EXISTS";
                    break;
            }
        }

        return new SshProbeResult(arch, dotnetVersion, home, versionSc, versionFd, socketRunning,
            binaryExists, dotnetPath, daemonProcessAlive);
    }

    /// <summary>
    /// Computes a size-aware upload inactivity timeout that scales with the local tar file size.
    /// Returns at least <see cref="UploadTimeoutMs"/> to cover fast links.
    /// </summary>
    internal int ComputeUploadTimeoutMs()
    {
        var tarPath = Utilities.ServerDeployment.FindEmbeddedServerTar(_remoteRid!, _useFd);
        if (tarPath is null) return UploadTimeoutMs;

        var fileSize = new FileInfo(tarPath).Length;
        // Keep the whole computation in long and cast once at the end — the previous
        // `(int)(fileSize / rate) * 1000` cast before the *1000, risking int overflow on
        // large tars.
        var sizeBasedMs = (int)Math.Min(int.MaxValue,
            fileSize / MinUploadRateBytesPerSec * 1000 + 10_000);
        return Math.Max(UploadTimeoutMs, sizeBasedMs);
    }

    private readonly record struct UploadTimeoutContext(
        IProgress<ConnectionProgress>? Progress,
        CancellationToken CancellationToken);

    /// <summary>
    /// Uploads the pre-built tar.gz via SFTP with per-chunk progress reporting.
    /// Falls back to runtime tar creation in dev mode.
    /// Returns the remote path of the uploaded tar.
    /// </summary>
    private async Task<string> UploadTarAsync(string embeddedDir, string remoteDir, string remoteTar,
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        // Prefer pre-built tar, fall back to runtime creation
        var localTar = Utilities.ServerDeployment.FindEmbeddedServerTar(_remoteRid!, _useFd);
        string? tempTar = null;

        if (localTar is null)
        {
            // Dev mode fallback: create tar at runtime
            tempTar = Path.Combine(Path.GetTempPath(), $"beagle-deploy-{Guid.NewGuid():N}.tar.gz");
            await Utilities.ServerDeployment.CreateTarGzAsync(embeddedDir, tempTar, ct);
            localTar = tempTar;
        }

        try
        {
            using var sftp = await _client!.OpenSftpClientAsync(ct);

            // Ensure remote directory exists
            var attrs = await sftp.GetAttributesAsync(remoteDir, followLinks: true, ct);
            if (attrs is null)
                await sftp.CreateDirectoryAsync(remoteDir, createParents: true, cancellationToken: ct);

            // Use progress-reporting stream wrapper so the caller sees per-chunk updates.
            // SftpClient.UploadFileAsync(Stream, ...) reads from the stream internally;
            // the ProgressStream intercepts each Read() to track bytes transferred.
            var totalBytes = new FileInfo(localTar).Length;
            using var fileStream = File.OpenRead(localTar);
            using var progressStream = new UploadProgressStream(fileStream, totalBytes, progress);

            await sftp.UploadFileAsync(progressStream, remoteTar, overwrite: true,
                cancellationToken: ct);
        }
        finally
        {
            if (tempTar is not null)
            {
                try { File.Delete(tempTar); } catch { /* best effort */ }
            }
        }

        return remoteTar;
    }

    /// <summary>
    /// A read-only stream wrapper that intercepts each Read/ReadAsync call to
    /// report upload progress via <see cref="IProgress{T}"/>.
    /// </summary>
    private sealed class UploadProgressStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _totalBytes;
        private readonly IProgress<ConnectionProgress>? _progress;
        private long _bytesRead;

        public UploadProgressStream(Stream inner, long totalBytes, IProgress<ConnectionProgress>? progress)
        {
            _inner = inner;
            _totalBytes = totalBytes;
            _progress = progress;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _totalBytes;
        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            if (n > 0) ReportProgress(n);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken ct)
        {
            var n = await _inner.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
            if (n > 0) ReportProgress(n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await _inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n > 0) ReportProgress(n);
            return n;
        }

        private void ReportProgress(int bytesJustRead)
        {
            _bytesRead += bytesJustRead;
            if (_progress is null) return;

            var mb = _bytesRead / 1024 / 1024;
            var totalMb = _totalBytes / 1024 / 1024;
            var pct = _totalBytes > 0
                ? (int)(_bytesRead * 100L / _totalBytes)
                : 0;

            _progress.Report(new ConnectionProgress("bootstrap:upload",
                $"Uploading session server... {mb}MB / {totalMb}MB ({pct}%)"));
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// The deploy step that unpacks the uploaded payload over <paramref name="remoteDir"/>.
    ///
    /// <para><paramref name="remoteDir"/> and <paramref name="versionFile"/> are built from the
    /// host's reported <c>$HOME</c>, so they are <see cref="PosixShell.Quote"/>d rather than
    /// interpolated raw (a home directory with a space or an apostrophe split or ended the
    /// command). The step is one <c>&amp;&amp;</c> chain: it used to be
    /// <c>... &amp;&amp; mv ...; chmod ... &amp;&amp; echo hash &gt; .version</c>, and the
    /// <c>;</c> restarted the chain, so a failed extraction still wrote the NEW version hash
    /// over whatever was on disk — the next connect then trusted a payload that never landed.
    /// Any failure now exits non-zero (reported by <c>RunCommandAsync</c>) before the marker.</para>
    ///
    /// <para>The old payload is CLEARED before the new one is unpacked, markers included — the
    /// WSL deploy has always replaced its directory whole, and this one only removed the binary.
    /// Unpacking over the old directory left the other flavor's version marker behind: an FD
    /// deploy wrote <c>.version-fd</c>, a later SC deploy (dotnet gone) overwrote the FD
    /// <c>deps.json</c> with the SC one, and when dotnet came back the FD marker still matched, so
    /// nothing was redeployed and every daemon died with "Could not resolve CoreCLR path" for good.
    /// A stale payload's leftover modules were the same hazard in a quieter form. Kept: logs (the
    /// daemon writes <c>server.log</c> here) and deploy uploads, of which this connect's own is
    /// one; uploads abandoned by a cancelled connect are swept once they have sat untouched for
    /// ten minutes (a file still being written has a fresh mtime).</para>
    /// </summary>
    internal static string BuildExtractScript(string remoteDir, string tarName, string? localHash, string versionFile)
    {
        var tar = PosixShell.Quote(tarName);
        return
            $"{{ cd {PosixShell.Quote(remoteDir)} && " +
            $"find . -mindepth 1 -maxdepth 1 ! -name '*.log' ! -name '{UploadNamePrefix}*' -exec rm -rf {{}} + && " +
            $"tar xzf {tar} && " +
            $"{{ if [ -f BeagleTerm.SessionServer ]; then mv BeagleTerm.SessionServer {RemoteServerBinary}; fi; }} && " +
            $"chmod +x {RemoteServerBinary} && " +
            $"rm -f {tar} *.pdb && " +
            $"find . -maxdepth 1 -name '{UploadNamePrefix}*' -mmin +10 -exec rm -f {{}} + && " +
            // Written beside the marker and renamed over it: atomic, so a reader never sees half a
            // hash, and it replaces a marker the deploying user cannot write in place (a stray
            // root-owned one) because only the DIRECTORY needs to be writable for a rename.
            $"echo {PosixShell.Quote(localHash ?? string.Empty)} > {PosixShell.Quote(versionFile + ".tmp")} && " +
            $"mv -f {PosixShell.Quote(versionFile + ".tmp")} {PosixShell.Quote(versionFile)}; }} " +
            "|| { echo 'beagle-term: deploying the session server failed' >&2; exit 1; }";
    }

    /// <summary>
    /// Single SSH call that conditionally deploys and/or starts the daemon.
    /// </summary>
    private async Task DeployAndStartDaemonSshAsync(
        bool deploy, bool startDaemon, string remoteDir,
        string? remoteTar, string versionFile, string? localHash, CancellationToken ct)
    {
        var parts = new List<string>();

        // Socket path setup
        parts.Add(RemoteSocketPathPrologue);

        if (deploy && remoteTar is not null)
        {
            var tarName = System.IO.Path.GetFileName(remoteTar);

            // So a cancelled deploy can be ended by the lock's release (see RecordDeployerScript).
            parts.Add(RecordDeployerScript);

            // Kill existing daemon via PID file
            parts.Add(
                KillDaemonByPidFileScript);

            // Extract tar, rename binary, set permissions, write version file, clean up
            parts.Add(BuildExtractScript(remoteDir, tarName, localHash, versionFile));

            // Remove any stale PSGallery PsBash install — the version-matched module
            // ships embedded in the session server and is imported by path at runspace
            // init. A leftover gallery 0.1.0 shadows it and breaks ls/cat/etc.
            parts.Add(Utilities.PsBashDeployment.GetCleanupScript());

            // The writing is done; nothing past here needs ending by a release.
            parts.Add(ClearDeployerScript);
        }

        if (startDaemon)
        {
            // Start daemon and wait for socket.
            // setsid creates a new session/process group so the daemon survives both
            // SIGHUP (sent by some SSH servers on channel close) and SIGTERM (sent by
            // WSL2/systemd). nohup blocks only SIGHUP and is insufficient on those hosts.
            parts.Add(BuildDaemonStartSnippet(RemoteServerCommand));
        }

        var result = (await RunCommandAsync(string.Join("; ", parts), ct)).Trim();

        if (startDaemon && !result.EndsWith("RUNNING"))
        {
            var detail = result.Contains("FAILED: ")
                ? result[(result.LastIndexOf("FAILED: ") + "FAILED: ".Length)..]
                : "Socket did not appear within 10s";
            throw new InvalidOperationException(
                $"Session daemon failed to start on {Host}: {detail}");
        }
    }

    /// <summary>
    /// Timeout for the health RPC probe used to verify the bridge is alive.
    /// Default 5s allows for slow VPN connections where 500ms was insufficient.
    /// Deliberately tighter than the WSL transport's 15s — see RemoteConnectionBase.
    /// </summary>
    protected override int BridgeVerifyTimeoutMs => 5_000;

    /// <summary>
    /// Verifies the bridge is alive by sending a lightweight <c>health</c> RPC probe.
    /// The response proves the JSON-RPC channel is functional end-to-end.
    /// </summary>
    internal Task VerifyBridgeAliveAsync(CancellationToken ct)
        => VerifyBridgeAliveCoreAsync(ct);

    /// <summary>
    /// Re-checks the daemon socket after a verify timeout. Runs under the probe budget; any
    /// failure of the probe itself is "unknown" (null), never "gone".
    /// </summary>
    protected override async Task<bool?> ProbeSocketAliveAsync(CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(ProbeTimeoutMs);
        try
        {
            var output = await RunCommandAsync(SocketLivenessScript, probeCts.Token).ConfigureAwait(false);
            return ParseSocketLiveness(output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a FRESH <c>--attach</c> exec channel over the existing SSH client, replacing a relay
    /// that died while the daemon behind it kept answering its socket. A new pipe is the whole fix
    /// for a broken pipe; the alternative the connect used to take was killing the daemon by PID,
    /// which ends every session it holds in order to repair a channel.
    /// </summary>
    protected override async Task<bool> TryReattachBridgeAsync(CancellationToken ct)
    {
        if (_client is null || Volatile.Read(ref _disposed) == 1) return false;

        try
        {
            CleanupBridge();
            await RunWithStageTimeoutAsync(ct, BridgeAttachTimeoutMs, "bridge:reattach",
                c => StartBridgeAsync(c));
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not fatal here: the caller asks the person whether to restart instead.
            Log($"Re-attach after a closed relay failed on {Host}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Unconditionally kills any existing daemon and starts a fresh one.
    /// Used as a retry when the probe found a socket that disappeared before --attach.
    /// </summary>
    private async Task ForceStartDaemonSshAsync(CancellationToken ct)
    {
        var result = (await RunCommandAsync(
            RemoteSocketPathPrologue + "; " +
            KillDaemonByPidFileScript + "; " +
            BuildDaemonStartSnippet(RemoteServerCommand), ct)).Trim();

        if (!result.EndsWith("RUNNING"))
        {
            var detail = result.Contains("FAILED: ")
                ? result[(result.LastIndexOf("FAILED: ") + "FAILED: ".Length)..]
                : "Socket did not appear within 10s";
            throw new InvalidOperationException(
                $"Session daemon failed to start on {Host}: {detail}");
        }
    }

    /// <summary>
    /// Cleans up just the bridge (not the SSH connection) for retry.
    /// </summary>
    private void CleanupBridge()
    {
        TeardownBridge();

        _bridgeProcess?.Dispose();
        _bridgeProcess = null;

        // Dispose the reader AFTER the process so ReadToEndAsync unblocks the pump task
        // (closing only the pipe client end may not unblock the server-side write).
        _lineReader?.Dispose();
        _lineReader = null;
    }

    /// <summary>
    /// Opens the bridge channel: SSH exec running workspace-server --attach.
    /// stdin/stdout of the exec channel become the JSON-RPC transport.
    /// </summary>
    private async Task StartBridgeAsync(CancellationToken ct)
    {
        var attachCmd = $"{RemoteServerCommand} --attach";
        Log($"Phase: Executing bridge command: {attachCmd}");

        try
        {
            _bridgeProcess = await _client!.ExecuteAsync(attachCmd, ct);
        }
        catch (Exception ex)
        {
            Log($"Phase: Bridge exec failed: {ex.GetType().Name}: {ex.Message}");
            throw new InvalidOperationException(
                $"Failed to start bridge process on {Host} " +
                $"(command: {attachCmd}): {ex.Message}", ex);
        }

        // Tmds.Ssh 0.19 enforces mutual exclusivity between read/write access modes.
        // All char/string write methods (WriteAsync(string), WriteLineAsync) internally
        // access StandardInputWriter, which triggers CheckReadMode conflicts with read
        // methods. Only WriteAsync(ReadOnlyMemory<byte>) bypasses StandardInputWriter
        // and writes directly to the channel.
        //
        // Reading: SshProcessLineReader pipes stdout through ReadToEndAsync(Stream, Stream)
        // Writing: Encode JSON-RPC lines to UTF-8 bytes and use WriteAsync(ReadOnlyMemory<byte>)
        var process = _bridgeProcess;
        // Dispose any prior reader (reconnect / bridge-verify retry) before replacing it —
        // its pipe streams + pump task would otherwise leak on every reattach.
        _lineReader?.Dispose();
        var lineReader = new SshProcessLineReader(process);
        _lineReader = lineReader;
        Func<CancellationToken, Task<string?>> readLine = lineReader.ReadLineAsync;
        Func<string, CancellationToken, Task> writeLine = async (line, token) =>
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            await process.WriteAsync(bytes.AsMemory(), token);
        };

        // WireBridge arms the disconnect latch for THIS fresh bridge (each --attach — the initial
        // one and the post-restart retry — gets its own armed latch) and starts the read loop.
        WireBridge(new SessionBridge(readLine, writeLine, Host));
        Log($"Phase: Bridge started, reading loop active for {Host}");

        // Note: We intentionally do NOT poll the bridge process exit status here
        // (e.g. via RemoteProcess.GetExitStatusAsync). GetExitStatusAsync internally
        // calls ReadToEndAsync(null, null, null, null) which sets _skippingStdout on the
        // channel, causing SshProcessLineReader's ReadToEndAsync(stdout, stderr) to fail
        // with "Standard output is being skipped". Disconnect detection relies on
        // SessionBridge.ReadLoopAsync seeing EOF; clean SIGKILL/OOM detection (where no
        // EOF arrives) is the job of the bridge health watchdog, not exit-status polling.
    }

    /// <summary>
    /// Runs <paramref name="operation"/> with a linked <see cref="CancellationTokenSource"/>
    /// that fires after <paramref name="timeoutMs"/> milliseconds. On timeout, throws
    /// <see cref="ConnectionFailedException"/> with <see cref="ConnectionFailureReason.Timeout"/>
    /// and the stage name in the message so callers can surface an actionable error.
    /// The outer <paramref name="ct"/> is still respected — if the caller cancels, the
    /// <see cref="OperationCanceledException"/> propagates unchanged.
    /// </summary>
    private async Task<T> RunWithStageTimeoutAsync<T>(
        CancellationToken ct, int timeoutMs, string stage, Func<CancellationToken, Task<T>> operation)
    {
        using var deadline = new ConnectDeadline(TimeSpan.FromMilliseconds(timeoutMs));
        return await RunWithStageDeadlineAsync(ct, deadline, stage, operation).ConfigureAwait(false);
    }

    /// <summary>
    /// As <see cref="RunWithStageTimeoutAsync{T}(CancellationToken,int,string,Func{CancellationToken,Task{T}})"/>,
    /// against a caller-owned <see cref="ConnectDeadline"/> — so a stage whose clock must be
    /// suspended while a person answers a prompt (ssh:connect) can share the deadline with the
    /// prompter that suspends it. The caller disposes the deadline.
    /// </summary>
    private async Task<T> RunWithStageDeadlineAsync<T>(
        CancellationToken ct, ConnectDeadline deadline, string stage, Func<CancellationToken, Task<T>> operation)
    {
        using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        try
        {
            return await operation(stageCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ShouldTranslateStageTimeout(
            ex, deadline.Token, ct, stageCts.Token))
        {
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                detail: $"SSH bootstrap timed out during {stage} after {(int)deadline.Budget.TotalSeconds}s on {Host}",
                stage: stage, host: Host);
        }
        catch (OperationCanceledException)
        {
            // Provider- or caller-originated cancellation is not a stage timeout.
            throw;
        }
        catch (ConnectionFailedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConnectionFailedException(MapPhaseToReason(stage, ex),
                detail: $"Workspace connection failed during {stage}: {ex.Message}",
                inner: ex, stage: stage, host: Host);
        }
    }

    /// <summary>
    /// Returns true only when cancellation was caused by this stage's linked deadline token.
    /// Timer state alone is insufficient: a provider may throw its own cancellation concurrently
    /// with the timer firing, and that provider cancellation must retain its original meaning.
    /// </summary>
    internal static bool ShouldTranslateStageTimeout(
        OperationCanceledException exception,
        CancellationToken timeoutToken,
        CancellationToken callerToken,
        CancellationToken stageToken) =>
        timeoutToken.IsCancellationRequested &&
        !callerToken.IsCancellationRequested &&
        exception.CancellationToken == stageToken;

    /// <summary>
    /// Non-generic overload for operations that return no value.
    /// </summary>
    private Task RunWithStageTimeoutAsync(
        CancellationToken ct, int timeoutMs, string stage, Func<CancellationToken, Task> operation)
        => RunWithStageTimeoutAsync<object?>(ct, timeoutMs, stage,
            async c => { await operation(c).ConfigureAwait(false); return null; });

    private Task RunWithStageDeadlineAsync(
        CancellationToken ct, ConnectDeadline deadline, string stage, Func<CancellationToken, Task> operation)
        => RunWithStageDeadlineAsync<object?>(ct, deadline, stage,
            async c => { await operation(c).ConfigureAwait(false); return null; });

    /// <summary>
    /// Runs an upload with a no-progress timeout instead of an absolute deadline.
    /// The timeout is reset on each progress event, so active transfers can exceed
    /// the initial deadline while stalled transfers still fail promptly.
    /// </summary>
    private async Task<T> RunUploadWithInactivityTimeoutAsync<T>(
        CancellationToken ct,
        int inactivityTimeoutMs,
        Func<UploadTimeoutContext, Task<T>> operation,
        IProgress<ConnectionProgress>? progress)
    {
        using var deadline = new SilenceDeadline(TimeSpan.FromMilliseconds(inactivityTimeoutMs), ct);

        var progressWithTimeoutReset = new InlineProgress(update =>
        {
            deadline.Touch();
            progress?.Report(update);
        });

        try
        {
            return await operation(new UploadTimeoutContext(
                progressWithTimeoutReset, deadline.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                detail: $"SSH bootstrap upload stalled for {inactivityTimeoutMs / 1000}s on {Host}",
                stage: "bootstrap:upload", host: Host);
        }
        catch (ConnectionFailedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConnectionFailedException(ConnectionFailureReason.UploadFailed,
                detail: $"Workspace connection failed during bootstrap:upload: {ex.Message}",
                inner: ex, stage: "bootstrap:upload", host: Host);
        }
    }

    private sealed class InlineProgress : IProgress<ConnectionProgress>
    {
        private readonly Action<ConnectionProgress> _report;

        public InlineProgress(Action<ConnectionProgress> report)
        {
            _report = report;
        }

        public void Report(ConnectionProgress value) => _report(value);
    }

    /// <summary>
    /// The exec request for a bootstrap script. sshd hands an exec to the account's LOGIN shell,
    /// which need not be POSIX: the scripts here use <c>trap ''</c>, <c>VAR=…;</c> and
    /// <c>${VAR:+…}</c>, none of which fish or tcsh parse, so on such a host every connect failed
    /// as "host could not be inspected". Same wrap as <see cref="TreeUpload"/> and as WSL's
    /// <c>-e sh -c</c>.
    /// </summary>
    internal static string WrapForLoginShell(string script) => "sh -c " + PosixShell.Quote(script);

    private async Task<string> RunCommandAsync(string commandText, CancellationToken ct)
    {
        RemoteProcess process;
        try
        {
            process = await _client!.ExecuteAsync(WrapForLoginShell(commandText), ct);
        }
        catch (Exception ex)
        {
            Log($"SSH exec failed for command on {Host}: {ex.GetType().Name}: {ex.Message}");
            throw new InvalidOperationException(
                $"SSH exec failed on {Host}: {ex.Message}", ex);
        }

        using (process)
        {
            string stdout;
            try
            {
                (stdout, _) = await process.ReadToEndAsStringAsync(readStdout: true, readStderr: false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log($"SSH read failed on {Host}: {ex.GetType().Name}: {ex.Message}");
                throw new InvalidOperationException(
                    $"Failed to read SSH command output on {Host} " +
                    $"(process may have exited prematurely): {ex.Message}", ex);
            }

            var exitCode = await process.GetExitCodeAsync(ct);

            if (exitCode != 0)
                throw new InvalidOperationException(
                    $"SSH command failed on {Host} (exit {exitCode}): {stdout}");

            return stdout;
        }
    }

    /// <summary>
    /// Maps a uname -m architecture string to a .NET Runtime Identifier (RID).
    /// Only Linux architectures are supported (workspace server is Linux-only).
    /// </summary>
    /// <summary>
    /// Builds the shell snippet that starts the daemon with <c>setsid</c>, waits for
    /// the Unix socket, and emits RUNNING or FAILED.
    /// <para>
    /// <c>setsid</c> creates a new session and process group, making the daemon immune
    /// to both SIGHUP (sent by some SSH servers on channel close) and SIGTERM (sent by
    /// WSL2/systemd on session exit). <c>nohup</c> only blocks SIGHUP and is therefore
    /// insufficient on systems that send SIGTERM.
    /// </para>
    /// <para>
    /// A full daemon-survival E2E test (verifying the process outlives the SSH channel)
    /// requires live SSH infrastructure and is deferred to integration test scope outside
    /// this loop iteration.
    /// </para>
    /// </summary>
    /// <param name="serverCommand">Full command to invoke the session server binary.</param>
    internal static string BuildDaemonStartSnippet(string serverCommand) =>
        $"_LOG=$(mktemp /tmp/beagle-daemon-XXXXXX.log); " +
        $"setsid {serverCommand} --daemon > \"$_LOG\" 2>&1 & " +
        "i=0; while [ $i -lt 20 ] && [ ! -S \"$SOCK\" ]; do sleep 0.5; i=$((i+1)); done; " +
        "if [ -S \"$SOCK\" ]; then echo RUNNING; else echo \"FAILED: $(cat \"$_LOG\" 2>/dev/null | head -5)\"; fi; " +
        "rm -f \"$_LOG\"";

    internal static string MapArchToRid(string unameArch) => unameArch switch
    {
        "x86_64" => "linux-x64",
        "aarch64" => "linux-arm64",
        _ => throw new PlatformNotSupportedException(
            $"Remote architecture '{unameArch}' is not supported. " +
            "Supported architectures: x86_64 (linux-x64), aarch64 (linux-arm64).")
    };

    private void CleanupSsh()
    {
        TeardownBridge();

        _bridgeProcess?.Dispose();
        _bridgeProcess = null;

        // Dispose the reader AFTER the process so ReadToEndAsync unblocks the pump task.
        _lineReader?.Dispose();
        _lineReader = null;

        _client?.Dispose();
        _client = null;
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        CleanupSsh();
        _state = WorkspaceConnectionState.Disconnected;
    }
}
