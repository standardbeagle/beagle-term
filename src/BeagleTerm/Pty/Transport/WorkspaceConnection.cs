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
public sealed class WorkspaceConnection : RemoteConnectionBase
{
    private const string RemoteServerDir = ".beagle-term";
    private const string RemoteServerBinary = "workspace-server";
    private const string RemoteServerDll = "BeagleTerm.SessionServer.dll";
    private const string RemoteServerPath = $"~/{RemoteServerDir}/{RemoteServerBinary}";

    // Per-stage timeouts replace the former single outer deadline as the primary
    // timeout mechanism. The outer ConnectTimeout in WorkspaceConnectionManager is
    // now 120s and acts only as a safety ceiling; these per-stage values sum to
    // well under that so each stage's error message reaches the caller before the
    // outer deadline fires.

    /// <summary>
    /// Timeout for TCP connect + SSH handshake + key auth combined.
    /// SSH handshake over a slow VPN can take several seconds; 15s covers worst-case
    /// key negotiation without letting a bad host hang indefinitely.
    /// </summary>
    private const int SshAuthTimeoutMs = 15_000;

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
        ? $"{_dotnetPath ?? "dotnet"} ~/{RemoteServerDir}/{RemoteServerDll}"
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
    /// </summary>
    public Func<string, Task<string>>? PasswordProvider { get; set; }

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
            phase = "ssh:auth";
            Log($"Phase: Resolving SSH keys for {Host}");
            progress?.Report(new ConnectionProgress("ssh:auth", "Resolving SSH keys..."));
            _client = await RunWithStageTimeoutAsync(ct, SshAuthTimeoutMs, "ssh:auth",
                CreateSshClientAsync);

            phase = "ssh:connect";
            Log($"Phase: SSH connecting to {Host}");
            progress?.Report(new ConnectionProgress("ssh:connect", $"Connecting to {Host}..."));
            await RunWithStageTimeoutAsync(ct, SshAuthTimeoutMs, "ssh:connect",
                c => _client.ConnectAsync(c));
            Log($"Phase: SSH connected to {Host}");

            phase = "bootstrap";
            await BootstrapAsync(ct, progress);

            phase = "bridge:connect";
            Log($"Phase: Opening session bridge to {Host}");
            progress?.Report(new ConnectionProgress("bridge:connect", "Opening session bridge..."));
            await RunWithStageTimeoutAsync(ct, BridgeAttachTimeoutMs, "bridge:connect",
                c => StartBridgeAsync(c));

            // Verify the bridge is alive: read the first few bytes with a short timeout.
            // If the daemon's socket vanished between probe and --attach, --attach exits
            // immediately and the bridge stream is dead.
            try
            {
                phase = "bridge:verify";
                await VerifyBridgeAliveAsync(ct);
            }
            catch (Exception verifyEx)
            {
                Log($"Bridge verify failed, retrying: {verifyEx.Message}");
                // Socket may have vanished between probe and --attach — force restart.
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
                await VerifyBridgeAliveAsync(ct);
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
        catch (Exception ex) when (WrapWithPhaseContext(ex, phase, out var wrapped))
        {
            // WrapWithPhaseContext always returns false for OperationCanceledException
            _state = WorkspaceConnectionState.Disconnected;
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
    internal static bool WrapWithPhaseContext(Exception ex, string phase, out Exception wrapped)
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
        if (ex is FileNotFoundException ||
            ex.Message.Contains("Session daemon failed") ||
            ex.Message.Contains("Workspace server not found"))
        {
            wrapped = new ConnectionFailedException(reason, ex.Message, ex);
            return true;
        }

        // Wrap generic/opaque errors with the phase they occurred in
        wrapped = new ConnectionFailedException(reason,
            $"Workspace connection failed during {phase}: {ex.Message}", ex);
        return true;
    }

    internal static ConnectionFailureReason MapPhaseToReason(string phase, Exception ex)
    {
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

    private async Task<SshClient> CreateSshClientAsync(CancellationToken ct)
    {
        var destination = SshDestinationBuilder.Build(_config);
        var explicitSettings = await SshSettingsBuilder.BuildExplicitClientSettingsIfNeededAsync(
                _config, PasswordProvider, ct)
            .ConfigureAwait(false);
        if (explicitSettings is not null)
            return new SshClient(explicitSettings);

        var configSettings = SshSettingsBuilder.Build(_config, PasswordProvider);
        return new SshClient(destination, configSettings);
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
        string? DotnetPath = null);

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
            embeddedDir, localHash, remoteHash, probe.SocketRunning);
        var needsDeploy = decision.NeedsDeploy;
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

        var needsDaemonStart = decision.NeedsDaemonStart;

        if (decision.IsNoOp)
            return; // 1 SSH call total

        // Upload pre-built tar via SFTP if deploying
        string? remoteTar = null;
        if (needsDeploy)
        {
            progress?.Report(new ConnectionProgress("bootstrap:upload", "Uploading session server..."));
            var uploadInactivityTimeoutMs = ComputeUploadTimeoutMs();
            remoteTar = await RunUploadWithInactivityTimeoutAsync(ct, uploadInactivityTimeoutMs,
                c => UploadTarAsync(embeddedDir!, remoteDir, c.Progress, c.CancellationToken),
                progress);
        }

        // Deploy + Start daemon in a single SSH call
        progress?.Report(new ConnectionProgress("bootstrap:deploy",
            needsDeploy ? "Deploying session server..." : "Starting session daemon..."));
        await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bootstrap:deploy",
            c => DeployAndStartDaemonSshAsync(needsDeploy, needsDaemonStart, remoteDir,
                remoteTar, versionFile, localHash, c));
    }

    /// <summary>
    /// Single SSH call that probes the remote environment and returns all bootstrap-relevant info.
    /// </summary>
    private async Task<SshProbeResult> ProbeSshAsync(CancellationToken ct)
    {
        var script =
            "echo \"ARCH=$(uname -m)\"; " +
            // Check common dotnet install locations when PATH is sparse in SSH exec sessions.
            "_DOTNET=$(command -v dotnet 2>/dev/null || ls /usr/local/bin/dotnet /usr/bin/dotnet /usr/share/dotnet/dotnet 2>/dev/null | head -1 || true); " +
            "[ -n \"$_DOTNET\" ] && echo \"DOTNET_PATH=$_DOTNET\" || echo \"DOTNET_PATH=MISSING\"; " +
            "echo \"DOTNET_VERSION=$($_DOTNET --version 2>/dev/null || echo MISSING)\"; " +
            "echo \"HOME=$HOME\"; " +
            $"echo \"VERSION_SC=$(cat ~/{RemoteServerDir}/.version 2>/dev/null || echo MISSING)\"; " +
            $"echo \"VERSION_FD=$(cat ~/{RemoteServerDir}/.version-fd 2>/dev/null || echo MISSING)\"; " +
            $"{{ test -f ~/{RemoteServerDir}/{RemoteServerBinary} || test -f ~/{RemoteServerDir}/{RemoteServerDll}; }} && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; _BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; SOCK=\"$_BD/session-server.sock\"; " +
            "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
            // Stale socket: PID file missing or PID not running
            "if [ -S \"$SOCK\" ] && { [ -z \"$_PID\" ] || ! kill -0 \"$_PID\" 2>/dev/null; }; then rm -f \"$SOCK\"; fi; " +
            // Stale socket: PID reused by a different process (cmdline check)
            "if [ -S \"$SOCK\" ] && [ -n \"$_PID\" ] && ! grep -q 'workspace-server\\|SessionServer' /proc/$_PID/cmdline 2>/dev/null; then rm -f \"$SOCK\"; fi; " +
            // Stale daemon: alive but its socket was cleaned up — kill it so next start is clean
            "if ! [ -S \"$SOCK\" ] && [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null; then kill \"$_PID\" 2>/dev/null; sleep 0.5; fi; " +
            "[ -S \"$SOCK\" ] && echo \"SOCKET=RUNNING\" || echo \"SOCKET=STOPPED\"";

        var output = await RunCommandAsync(script, ct);
        return ParseSshProbeResult(output);
    }

    internal static SshProbeResult ParseSshProbeResult(string output)
    {
        string arch = "x86_64", dotnetVersion = "MISSING", home = "";
        string? versionSc = null, versionFd = null, dotnetPath = null;
        bool socketRunning = false, binaryExists = false;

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
                    break;
                case "BINARY":
                    binaryExists = val == "EXISTS";
                    break;
            }
        }

        return new SshProbeResult(arch, dotnetVersion, home, versionSc, versionFd, socketRunning, binaryExists, dotnetPath);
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
    private async Task<string> UploadTarAsync(string embeddedDir, string remoteDir,
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        var tarName = ".workspace-server-deploy.tar.gz";
        var remoteTar = $"{remoteDir}/{tarName}";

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
    /// Single SSH call that conditionally deploys and/or starts the daemon.
    /// </summary>
    private async Task DeployAndStartDaemonSshAsync(
        bool deploy, bool startDaemon, string remoteDir,
        string? remoteTar, string versionFile, string? localHash, CancellationToken ct)
    {
        var parts = new List<string>();

        // Socket path setup
        parts.Add(
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
            "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
            "SOCK=\"$_BD/session-server.sock\"");

        if (deploy && remoteTar is not null)
        {
            var tarName = System.IO.Path.GetFileName(remoteTar);

            // Kill existing daemon via PID file
            parts.Add(
                "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
                "[ -n \"$_PID\" ] && kill \"$_PID\" 2>/dev/null; " +
                "rm -f \"$SOCK\" \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; " +
                "sleep 0.3");

            // Extract tar, rename binary, set permissions, write version file, clean up
            parts.Add(
                $"cd {remoteDir} && " +
                $"rm -f {RemoteServerBinary} && " +
                $"tar xzf {tarName} && " +
                $"[ -f BeagleTerm.SessionServer ] && mv BeagleTerm.SessionServer {RemoteServerBinary}; " +
                $"chmod +x {RemoteServerBinary} && " +
                $"rm -f {tarName} *.pdb && " +
                $"echo '{localHash}' > {versionFile}");

            // Remove any stale PSGallery PsBash install — the version-matched module
            // ships embedded in the session server and is imported by path at runspace
            // init. A leftover gallery 0.1.0 shadows it and breaks ls/cat/etc.
            parts.Add(Utilities.PsBashDeployment.GetCleanupScript());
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
    /// Unconditionally kills any existing daemon and starts a fresh one.
    /// Used as a retry when the probe found a socket that disappeared before --attach.
    /// </summary>
    private async Task ForceStartDaemonSshAsync(CancellationToken ct)
    {
        var result = (await RunCommandAsync(
            "_BD=\"${XDG_RUNTIME_DIR:+${XDG_RUNTIME_DIR}/beagle-term}\"; " +
            "_BD=\"${_BD:-/tmp/beagle-term-$(id -un)}\"; " +
            "SOCK=\"$_BD/session-server.sock\"; " +
            "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
            "[ -n \"$_PID\" ] && kill \"$_PID\" 2>/dev/null; " +
            "rm -f \"$SOCK\" \"${SOCK%.sock}.pid\" \"${SOCK%.sock}.sock.key\"; " +
            "sleep 0.3; " +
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
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var stageCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            return await operation(stageCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ShouldTranslateStageTimeout(
            ex, timeoutCts.Token, ct, stageCts.Token))
        {
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                $"SSH bootstrap timed out during {stage} after {timeoutMs / 1000}s on {Host}");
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
                $"Workspace connection failed during {stage}: {ex.Message}", ex);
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
        using var inactivityCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        inactivityCts.CancelAfter(inactivityTimeoutMs);

        var progressWithTimeoutReset = new InlineProgress(update =>
        {
            if (!inactivityCts.IsCancellationRequested)
                inactivityCts.CancelAfter(inactivityTimeoutMs);
            progress?.Report(update);
        });

        try
        {
            return await operation(new UploadTimeoutContext(
                progressWithTimeoutReset, inactivityCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                $"SSH bootstrap upload stalled for {inactivityTimeoutMs / 1000}s on {Host}");
        }
        catch (ConnectionFailedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ConnectionFailedException(ConnectionFailureReason.UploadFailed,
                $"Workspace connection failed during bootstrap:upload: {ex.Message}", ex);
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

    private async Task<string> RunCommandAsync(string commandText, CancellationToken ct)
    {
        RemoteProcess process;
        try
        {
            process = await _client!.ExecuteAsync(commandText, ct);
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
