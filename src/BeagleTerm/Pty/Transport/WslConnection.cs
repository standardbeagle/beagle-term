using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BeagleTerm.App;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Connection state for a WSL session bridge.
/// </summary>
public enum WslConnectionState
{
    Disconnected,
    Bootstrapping,
    Connected
}

/// <summary>
/// Manages a connection to a WSL distro's workspace server via wsl.exe.
/// Windows-only: fails immediately on Linux/macOS.
/// Auto-deploys the server binary from the app's embedded session-server dir
/// into ~/.beagle-term/ inside WSL on first connect.
/// </summary>
internal sealed class WslConnection : RemoteConnectionBase, ITreeUploader, ITreeDownloader
{
    /// <summary>
    /// A WSL distro reads the Windows filesystem through its own <c>/mnt</c> view, so the
    /// whole copy runs inside the distro: <c>wslpath</c> translates the dropped Windows path,
    /// then <c>rsync -a</c> when the distro has it (delta transfer, permissions, each file
    /// renamed into place), <c>cp -a</c> into a staging directory otherwise — neither writes an
    /// existing file in place. Nothing crosses the bridge but the script and its exit status.
    /// </summary>
    public async Task<TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct)
    {
        // rsync -a / cp -a (below) already satisfy "never follow a link out of the dropped
        // tree" on their own: both copy a symlink AS a symlink rather than descending into or
        // through it, so unlike the local-copy and tar-ssh paths there is nothing here that
        // needs to skip one. Measure's SkippedLinks (which never descends into a symlinked
        // directory either) is still reported so the count reaching the frontend is uniform
        // across transports, even though the WSL script itself still transfers the link entry.
        var (files, bytes, skippedLinks) = LocalTreeInventory.Measure(localPaths, ct);
        progress?.Report(new TreeUploadProgress(0, bytes, null));

        // Budget scales with the payload: a floor for wsl.exe startup and rsync's scan, then
        // a conservative 5 MB/s through drvfs, capped so a runaway never holds the handler.
        var timeoutMs = (int)Math.Clamp(60_000 + bytes / (5L * 1024 * 1024) * 1000, 60_000, 30 * 60_000);
        var stdout = await RunWslAsync(WslTreeUploadScript.Build(localPaths, remoteDir), ct, timeoutMs, "upload");

        progress?.Report(new TreeUploadProgress(bytes, bytes, null));
        return new TreeUploadResult(files, bytes, WslTreeUploadScript.ParseMethod(stdout), skippedLinks);
    }

    /// <summary>
    /// The distro writes the Windows disk through its own <c>/mnt</c> view, so the copy runs entirely
    /// inside it: one call measures the folder (and refuses one that contains the staging directory),
    /// a second copies it with <c>rsync -a</c> or <c>cp -a</c> — symbolic links stay links — into the
    /// staging directory. Nothing crosses the bridge but the scripts and their exit status. The copy
    /// reports nothing as it runs, so its progress, its deadline (on silence, never on duration) and the
    /// free-space check all come from watching the staging directory fill on this side.
    /// </summary>
    public async Task<TreeDownloadResult> DownloadTreeAsync(
        string remotePath, TreeDownloadTarget target,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct)
    {
        var stagingWindows = Path.GetFullPath(target.StagingDir);
        TreeDownloadEstimate estimate;
        using (var deadline = new SilenceDeadline(TreeMeasureSilenceTimeout, ct))
        {
            try
            {
                estimate = TreeMeasureScript.Parse(await RunWslAsync(WslTreeDownloadScript.BuildMeasure(remotePath, stagingWindows),
                    deadline.Token, Timeout.Infinite, "download", deadline.Touch));
            }
            catch (OperationCanceledException ex) when (deadline.Expired)
            {
                throw TreeDownloadStalled(deadline.Silence, ex);
            }
        }
        target.Admit(estimate);
        progress?.Report(new TreeDownloadProgress(0, estimate.Bytes, 0, null));

        using var copy = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? stopped = null;
        var watcher = StagingWatcher.WatchAsync(target, estimate.Bytes, progress,
            ex => { stopped = ex; copy.Cancel(); }, TimeSpan.FromSeconds(1), TreeCopySilenceTimeout, TimeProvider.System, copy.Token);
        string stdout;
        try
        {
            stdout = await RunWslAsync(WslTreeDownloadScript.BuildCopy(remotePath, stagingWindows), copy.Token, Timeout.Infinite, "download");
        }
        catch (OperationCanceledException ex) when (stopped is not null && !ct.IsCancellationRequested)
        {
            throw stopped is TimeoutException ? TreeDownloadStalled(TreeCopySilenceTimeout, ex) : stopped;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TreeDownloadException and not ConnectionFailedException)
        {
            DiagnosticLog.Log($"[WslConnection] tree download copy failed: {ex}");
            if (ex.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)) throw target.Full(estimate.Bytes, ex);
            throw new TreeDownloadException(TreeDownloadFailure.ReadFailed, inner: ex);
        }
        finally
        {
            copy.Cancel();
            await watcher;
        }

        var (files, bytes, links) = await Task.Run(() => StagingWatcher.Measure(target.StagingDir, ct), ct);
        progress?.Report(new TreeDownloadProgress(bytes, bytes, files, null));
        return new TreeDownloadResult(files, bytes, WslTreeDownloadScript.ParseMethod(stdout), [], links);
    }

    /// <summary>How long a distro counting a folder may say nothing; its script speaks every ten seconds.</summary>
    private static readonly TimeSpan TreeMeasureSilenceTimeout = TimeSpan.FromMinutes(1);

    /// <summary>How long a copy may add nothing. rsync first lists the whole folder, which on a large one takes minutes.</summary>
    private static readonly TimeSpan TreeCopySilenceTimeout = TimeSpan.FromMinutes(5);

    private ConnectionFailedException TreeDownloadStalled(TimeSpan silence, Exception inner)
        => new(ConnectionFailureReason.Timeout,
            detail: $"folder download from {Host} made no progress for {silence.TotalSeconds:0}s",
            inner: inner, stage: "download", host: Host);

    // Per instance (RemoteHostLayout): the default instance's are the historical ~/.beagle-term/….
    private static string ServerDirName => RemoteServerDirName;
    private const string ServerBinaryName = "workspace-server";
    private const string ServerDllName = "BeagleTerm.SessionServer.dll";
    private static string ServerPath => $"~/{ServerDirName}/{ServerBinaryName}";
    private static string ServerDllPath => $"~/{ServerDirName}/{ServerDllName}";

    // Per-stage timeouts replace the former single BootstrapTimeoutMs constant.
    // The outer ConnectTimeout is WslConnectionManager's 180s (SSH's is 120s — deliberately not
    // unified: a cold WSL2 distro pays a full systemd boot first). The per-stage values below
    // (60 + 15 + 30 + 60 = 165s) fit under that ceiling so each stage's error message reaches
    // the caller before the outer deadline fires.

    /// <summary>
    /// Timeout for a connect's FIRST wsl.exe call — the bootstrap probe, run as the "start"
    /// stage (it used to be a separate warm-up before the probe).
    /// The FIRST wsl.exe invocation against a stopped distro must spin up the WSL2
    /// lightweight VM, boot the distro, and (on systemd distros) bring up the user
    /// session before any command runs. Measured cold-boot on a systemd Ubuntu-24.04
    /// was ~13.5s; loaded machines are worse. This stage absorbs that variable latency
    /// with a generous budget so the later probes — which can assume a warm instance —
    /// keep a tight deadline. Well under WslConnectionManager's outer 180s ConnectTimeout.
    /// </summary>
    internal const int ColdBootTimeoutMs = 60_000;

    /// <summary>
    /// Timeout for a WSL re-probe (environment detection, socket status check) once the first
    /// call (<see cref="ColdBootTimeoutMs"/>) has booted the instance and started the dotnet
    /// host: after a confirmation, under the deploy lock, after lock contention. It still spawns
    /// several subprocesses (dotnet --version, command -v, cat, test) on an instance that may
    /// still be settling its systemd user session. 15s absorbs that and transient host load
    /// without overrunning the outer ConnectTimeout (cold-boot latency proper is the first
    /// call's budget, not this one).
    /// </summary>
    internal const int ProbeTimeoutMs = 15_000;

    /// <summary>
    /// Timeout for the deploy stage (tar extraction, chmod, PsBash install, pkill).
    /// tar extraction of the session server bundle can be slow on first deploy over
    /// a cold WSL instance. 30s covers worst-case WSL 2 I/O with cold page cache.
    /// </summary>
    internal const int DeployTimeoutMs = 30_000;

    /// <summary>
    /// Timeout for the daemon-start + socket-wait stage.
    /// The shell script starts the daemon and waits in-shell (up to
    /// <see cref="DaemonSocketWaitSeconds"/>) for the socket; when it does not report the bind,
    /// .NET polls for it (<see cref="PollForSocketAsync"/>), fully subject to
    /// <see cref="CancellationToken"/>. 60s covers first-JIT cold-start overhead
    /// on loaded machines and slow WSL 2 I/O. The outer ConnectTimeout (180s) on
    /// WslConnectionManager is the hard ceiling; each stage must fit within it.
    /// </summary>
    internal const int DaemonStartTimeoutMs = 60_000;

    /// <summary>
    /// Interval between socket existence checks in <see cref="PollForSocketAsync"/>.
    /// </summary>
    private const int SocketPollIntervalMs = 500;

    /// <summary>
    /// How long the daemon-launch shell blocks waiting for the socket before returning (see
    /// <see cref="BuildDaemonStart"/>): a generous ceiling over dotnet's cold start, so the
    /// launching wsl.exe keeps the WSL2 instance alive through daemon startup. The wait ends
    /// early as soon as the socket binds (normal case, ~1-3s) or the daemon is confirmed dead.
    /// </summary>
    internal const int DaemonSocketWaitSeconds = 30;

    /// <summary>
    /// Minimum time to keep polling after daemon launch before treating missing
    /// process samples as a fatal crash. WSL can briefly report no matching
    /// process while setsid/dotnet is still forking and before the socket exists.
    /// </summary>
    private const int DaemonDeathGraceMs = 5_000;

    /// <summary>
    /// Number of consecutive DEAD samples required after <see cref="DaemonDeathGraceMs"/>
    /// before failing the connection as a daemon crash.
    /// </summary>
    private const int DaemonDeathConsecutiveThreshold = 3;

    /// <summary>
    /// Timeout for the health RPC probe used to verify the bridge is alive.
    /// The daemon's health handler opens a PowerShell runspace to confirm readiness;
    /// the FIRST runspace open on a cold daemon was measured at ~10s on WSL (≈4-5s warm),
    /// which overran the former 5s budget and surfaced as "Bridge health probe timed out
    /// after 5s" on connect/restore. The daemon now pre-warms its engine at startup, but
    /// the very first probe can still race that warm-up, so allow 15s of headroom. The
    /// daemon is already proven alive (socket bound, --attach connected) by this point,
    /// so the extra budget only costs latency in the genuinely-cold case.
    /// Deliberately larger than the SSH transport's 5s — see RemoteConnectionBase.
    /// </summary>
    protected override int BridgeVerifyTimeoutMs => 15_000;

    private readonly WslTransportConfig _config;

    private Process? _bridgeProcess;

    // --attach stderr collected by StartBridgeAsync, surfaced in the verify's timeout message.
    private TaskCompletionSource<string>? _bridgeStderr;

    // Set by ProbeWslAsync; controls how daemon/bridge are launched.
    // true → invoke via `dotnet {dll}` (framework-dependent build, smaller)
    // false → invoke the self-contained apphost directly
    private bool _useFdInvocation;

    // Full path to dotnet binary inside WSL (resolved during bootstrap).
    private string? _dotnetPath;

    // Full path to setsid inside WSL (resolved during bootstrap).
    // Falls back to "setsid" if probe can't locate it; last resort is nohup.
    private string _setsidPath = "setsid";

    // User's login shell inside WSL (resolved during bootstrap).
    // Used instead of hardcoded "bash" so users with zsh/fish get their shell's profile.
    private string _userShell = "bash";

    private volatile WslConnectionState _state = WslConnectionState.Disconnected;
    private int _disposed;

    public override string Host => _config.Distro is not null ? $"WSL:{_config.Distro}" : "WSL";

    public WslConnectionState State => _state;

    public WslTransportConfig Config => _config;

    private protected override TransportConfig? HostConfig => _config;

    public override string? HostLabel => _config.HostLabel;

    // --- RemoteConnectionBase hooks ---
    // wsl.exe stays alive (and no EOF arrives) even when the daemon inside WSL dies or the relay
    // stalls, so the read-loop EOF path alone never transitions such a connection to Disconnected;
    // the base's health watchdog covers that.
    protected override bool IsConnected => _state == WslConnectionState.Connected;

    protected override string NotConnectedMessage => "WSL connection is not connected";

    protected override string WatchdogDeadReason =>
        $"WSL daemon on {Host} stopped responding to health probes";

    protected override string BridgeExitedImmediatelyMessage =>
        $"Bridge --attach exited immediately on {Host}";

    protected override void LogBridge(string message) => DiagnosticLog.Log(message);

    protected override Exception BridgeVerifyFailure(string message) =>
        new ConnectionFailedException(ConnectionFailureReason.BridgeFailed,
            detail: message, stage: "bridge:verify", host: Host);

    protected override bool OnDisconnecting(TransportDisconnectedEventArgs e)
    {
        DiagnosticLog.Log($"Bridge DISCONNECTED: reason={e.Reason}, exception={e.Exception?.Message}");

        // Only a connection that actually reached Connected raises Disconnected — as SSH does.
        // An --attach that drops during bootstrap (bridge:verify) is ConnectAsync's to handle: it
        // retries or throws. Raising here reported the loss of a connection that never existed,
        // and the manager, finding it unpublished, disposed it underneath its own connect.
        var wasConnected = _state == WslConnectionState.Connected;
        _state = WslConnectionState.Disconnected;
        return wasConnected;
    }

    // NoOptimization prevents JIT Tier-1 recompilation which can corrupt this
    // constructor's thunk and produce COMException(0x80131239)/InvalidProgramException
    // after several hours of uptime on .NET 10 with tiered compilation.
    [MethodImpl(MethodImplOptions.NoOptimization | MethodImplOptions.NoInlining)]
    public WslConnection(WslTransportConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Bootstraps the workspace server in WSL and starts the JSON-RPC bridge.
    /// Throws PlatformNotSupportedException on non-Windows platforms.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null)
    {
        DiagnosticLog.Log($"ConnectAsync start, distro={_config.Distro}");

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "/wsl is only available on Windows. Use a local terminal or /workspace for remote sessions.");

        if (_state != WslConnectionState.Disconnected)
            throw new InvalidOperationException($"WSL connection already in state {_state}");

        _state = WslConnectionState.Bootstrapping;

        try
        {
            // WSL itself first, through its one owner (WslHealth): a hung service, a WSL that is not installed or
            // a distro that is not there is said in seconds and in so many words, instead of as a 60s "timed out
            // during start" — and a reconnect loop against it asks a cached answer instead of starting another
            // wsl.exe per attempt.
            progress?.Report(new ConnectionProgress("wsl:check", "Checking WSL..."));
            var health = await WslHealth.CheckDistroAsync(_config.Distro, ct: ct, fresh: true);
            if (ConnectionFailedException.ForWsl(health, "wsl:check", Host) is { } unusable)
                throw unusable;

            await RunBootstrapSequenceAsync(progress, ct);
            DiagnosticLog.Log("Bootstrap complete, starting bridge");
            progress?.Report(new ConnectionProgress("wsl:bridge", "Opening session bridge..."));
            await StartBridgeAsync(ct);

            // The socket may have vanished between probe and --attach (channel closed) — that
            // justifies a restart. A verify that merely TIMED OUT with the channel open does
            // not: the first runspace on a cold WSL daemon is slow, and killing it by PID
            // would destroy every session it holds. VerifyBridgeWithRetryAsync re-probes the
            // socket on a timeout, restarts only when it is proven gone, and otherwise
            // re-verifies in place a bounded number of times — this is the initial connect, and
            // the manager's backoff exists only for a connection that already reached Connected.
            // A failure that is neither (alive and answering; silent past every retry) throws
            // BridgeFailed into the catch below, which tears the process down and rethrows.
            var restartReason = await VerifyBridgeWithRetryAsync(ct, BridgeStderr);
            if (restartReason is not null)
            {
                DiagnosticLog.Log($"Bridge health probe failed (socket gone), forcing daemon restart: {restartReason.Message}");
                CleanupProcess();
                progress?.Report(new ConnectionProgress("wsl:restart", "Restarting session daemon..."));
                await ForceStartDaemonAsync(ct);
                progress?.Report(new ConnectionProgress("wsl:bridge", "Retrying session bridge..."));
                await StartBridgeAsync(ct);
                // A just-restarted daemon is the cold case the in-place retry exists for. A second
                // restart is not offered: if it still cannot be verified, that is reported.
                if (await VerifyBridgeWithRetryAsync(ct, BridgeStderr) is { } stillFailing)
                    throw stillFailing;
            }

            DiagnosticLog.Log($"Bridge started, state={_state}");
            _state = WslConnectionState.Connected;
            // Latch is armed per-bridge in StartBridgeAsync; do NOT reset it here — resetting after
            // _state=Connected can re-arm away a disconnect that already fired in the meantime.
            StartHealthWatchdog();
        }
        catch (OperationCanceledException)
        {
            _state = WslConnectionState.Disconnected;
            CleanupProcess();
            throw;
        }
        catch (ConnectionFailedException)
        {
            _state = WslConnectionState.Disconnected;
            CleanupProcess();
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"ConnectAsync FAILED: {ex}");
            _state = WslConnectionState.Disconnected;
            CleanupProcess();
            throw WrapWithReason(ex, Host);
        }
    }

    /// <summary>
    /// Maps a WSL bootstrap exception to a <see cref="ConnectionFailureReason"/>
    /// so the UI can render a specific Failed state. Look at both the exception
    /// type and message since many wsl.exe failures surface as opaque
    /// InvalidOperationException with a human-readable stderr tail.
    /// </summary>
    internal static ConnectionFailedException WrapWithReason(Exception ex, string? host = null)
    {
        if (ConnectionFailedException.ServerData(ex, host: host) is { } newer)
            return newer;

        var reason = ClassifyWslFailure(ex);
        // The wsl.exe stderr tail and the invoke command line are DETAIL for the log; the
        // client's message is composed from the reason (see ConnectionFailedException).
        return new ConnectionFailedException(reason,
            detail: $"WSL connection failed: {ex.Message}", inner: ex, host: host);
    }

    internal static ConnectionFailureReason ClassifyWslFailure(Exception ex)
    {
        if (ex is TimeoutException) return ConnectionFailureReason.Timeout;
        if (ex is FileNotFoundException) return ConnectionFailureReason.BootstrapFailed;
        if (ex is PlatformNotSupportedException) return ConnectionFailureReason.HostUnreachable;

        var msg = ex.Message ?? string.Empty;
        if (msg.Contains("no distribution", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("wsl.exe", StringComparison.OrdinalIgnoreCase) &&
            msg.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return ConnectionFailureReason.HostUnreachable;
        if (msg.Contains("daemon", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("socket", StringComparison.OrdinalIgnoreCase))
            return ConnectionFailureReason.DaemonStartFailed;
        if (msg.Contains("bootstrap", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("BeagleTerm.SessionServer", StringComparison.OrdinalIgnoreCase))
            return ConnectionFailureReason.BootstrapFailed;
        return ConnectionFailureReason.Unknown;
    }

    /// <summary>
    /// Result of the single WSL probe call.
    /// </summary>
    internal sealed record ProbeResult(
        string DotnetVersion,
        string? DotnetPath,
        string Shell,
        string? SetsidPath,
        string? VersionSc,
        string? VersionFd,
        bool SocketRunning,
        bool BinaryExists,
        // A daemon process the probe found alive WITHOUT a socket. Not attachable, not dead, and
        // not the probe's to resolve — see RemoteConnectionBase.RemoteSocketStateScript.
        bool DaemonProcessAlive = false,
        Utilities.EarlyBuildMark? EarlyBuild = null);

    // --- The bootstrap: RemoteConnectionBase.RunBootstrapSequenceAsync, with WSL's hooks ---

    /// <summary>WSL runs the host's architecture (ARM WSL needs linux-arm64).</summary>
    private static string TargetRid => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "linux-arm64",
        _ => "linux-x64"
    };

    private static BootstrapProbe ToBootstrapProbe(ProbeResult probe) => new(
        TargetRid, probe.DotnetVersion, probe.VersionSc, probe.VersionFd,
        probe.SocketRunning, probe.BinaryExists, probe.DaemonProcessAlive, probe.EarlyBuild);

    private protected override string DeployStage => "wsl:deploy";

    private protected override string HostNoun => "distro";

    private protected override async Task<BootstrapProbe> ProbeForBootstrapAsync(
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        // The first wsl.exe call against a stopped distro pays the full WSL2 VM + distro +
        // systemd-user-session boot cost (measured ~13.5s cold on systemd Ubuntu, worse under
        // load), AND the first `dotnet` invocation pays the host's own cold-start. That call is
        // the probe itself, on the cold-boot budget: it used to be a separate warm-up running
        // `dotnet --version` under ColdBootTimeoutMs followed by the probe running it AGAIN under
        // ProbeTimeoutMs — two wsl.exe round trips and two dotnet starts on every connect, warm
        // distro or not. The cold-boot guarantee is the same (the boot and the first dotnet start
        // are absorbed by a 60s budget, so a cold distro is never failed at the probe's 15s); the
        // re-probes after a confirmation or a lock wait keep the tight budget, since the instance
        // is up by then. The probe is read-only and survivable (RemoteProbePrologue), and
        // `dotnet --version` prints only the version even on a first use (no welcome banner).
        // The stage stays "wsl:start" — on a cold distro that is what the wait is.
        progress?.Report(new ConnectionProgress("wsl:start", "Starting WSL distro..."));
        var probe = await ProbeWslAsync(ct, ColdBootTimeoutMs, "start");

        _dotnetPath = probe.DotnetPath;
        // Use probed full path; fall back to common locations, then bare name.
        _setsidPath = probe.SetsidPath ?? "/usr/bin/setsid";
        _userShell = probe.Shell;
        return ToBootstrapProbe(probe);
    }

    private protected override async Task<BootstrapProbe> ReprobeForBootstrapAsync(CancellationToken ct)
        => ToBootstrapProbe(await ProbeWslAsync(ct).ConfigureAwait(false));

    /// <summary>
    /// Attach-only: a distro that is not running has no daemon, and the probe would BOOT it (the first
    /// wsl.exe call against a stopped distro starts the VM). <c>wsl --list --running</c> answers without
    /// starting anything. The default distro (no name) is looked up by its mark first: another distro running
    /// (Docker's, say) says nothing about it, and a host that is away is asked this for as long as it is needed.
    /// </summary>
    private protected override async Task<bool> HostMayBeServingAsync(CancellationToken ct)
    {
        var running = await WslCli.ListRunningDistrosAsync(ct).ConfigureAwait(false);
        if (running.Count == 0) return false;
        var distro = _config.Distro ?? await WslCli.GetDefaultDistroAsync(ct).ConfigureAwait(false);
        return distro is not null && running.Contains(distro, StringComparer.OrdinalIgnoreCase);
    }

    private protected override void UseServerFlavor(bool frameworkDependent)
        => _useFdInvocation = frameworkDependent;

    private protected override Exception ServerNotFound(string rid)
    {
        var distroHint = _config.Distro is not null ? $" ({_config.Distro})" : "";
        return new FileNotFoundException(
            $"Workspace server not found at {ServerPath}{distroHint} " +
            "and no embedded server binaries found in app directory. " +
            "Run scripts/build.sh && scripts/deploy.sh first.");
    }

    // Budget: the script's own bounded wait plus room for the round trip.
    private protected override async Task<string?> RunHostScriptAsync(string script, CancellationToken ct)
        => await RunWslAsync(script, ct, (DeployLockWaitSeconds + 15) * 1000, "deploy-lock").ConfigureAwait(false);

    private protected override async Task RunHostCleanupAsync(string script, CancellationToken ct)
        => await RunWslAsync(script, ct, 10_000, "deploy-lock").ConfigureAwait(false);

    /// <summary>
    /// The distro reads the payload through its own <c>/mnt</c> view, so nothing is uploaded:
    /// the shipped tar (or, in a dev tree, one built now) is staged beside the install and swapped
    /// in (<see cref="DeployStagedAsync"/>).
    /// </summary>
    private protected override async Task DeployAndStartAsync(DeployStep step, CancellationToken ct)
    {
        var (server, decision) = (step.Server, step.Decision);
        if (!decision.NeedsDeploy)
        {
            step.Progress?.Report(new ConnectionProgress(DeployStage, "Starting session daemon..."));
            if (decision.NeedsDaemonStart) await StartDaemonAsync(ct);
            return;
        }

        step.Progress?.Report(new ConnectionProgress(DeployStage, "Deploying session server..."));
        StagedDeploy.SweepLocalTempTars(LocalTempTarPrefix, m => DiagnosticLog.Log($"WSL deploy: {m}"));

        string? tarPath = null;
        try
        {
            // Found or built only now: whether a payload is needed at all is decided under the lock.
            tarPath = Utilities.ServerDeployment.FindEmbeddedServerTar(server.Rid, server.UseFd);
            if (tarPath is null && server.EmbeddedDir is not null)
            {
                // Dev mode fallback: create tar at runtime
                tarPath = Path.Combine(Path.GetTempPath(), $"{LocalTempTarPrefix}{Guid.NewGuid():N}.tar.gz");
                await Utilities.ServerDeployment.CreateTarGzAsync(server.EmbeddedDir, tarPath, ct);
            }

            if (tarPath is null)
            {
                // Nothing to deploy from (cannot happen while Evaluate requires an embedded dir);
                // start what is there, as before.
                if (decision.NeedsDaemonStart) await StartDaemonAsync(ct);
                return;
            }

            await DeployStagedAsync(step, tarPath, ct);
        }
        finally
        {
            DeleteRuntimeTar(tarPath, server.Rid, server.UseFd);
        }
    }

    /// <summary>The local temp tars a dev-tree connect builds; swept when a crash left one behind.</summary>
    internal const string LocalTempTarPrefix = "beagle-wsl-deploy-";

    /// <summary>Removes a tar this connect created at runtime (dev-mode fallback), never a shipped one.</summary>
    private static void DeleteRuntimeTar(string? tarPath, string targetRid, bool useFd)
    {
        if (tarPath is null) return;
        if (Utilities.ServerDeployment.FindEmbeddedServerTar(targetRid, useFd) is not null) return;
        try { File.Delete(tarPath); }
        catch (Exception ex) { DiagnosticLog.Log($"WSL deploy: could not remove the local payload {Path.GetFileName(tarPath)}: {ex.Message}"); }
    }

    /// <summary>
    /// How long the stage-and-verify call may take: unpacking the payload beside the install, over
    /// <c>/mnt</c>, and running its <c>--version</c> (capped at <see cref="StagedDeploy.VersionCheckSeconds"/>).
    /// Nothing running is touched in it, so running out of time costs the upgrade, never the server.
    /// </summary>
    internal const int StageTimeoutMs = 60_000;

    /// <summary>
    /// The staged upgrade in WSL (<see cref="StagedDeploy"/>), as three calls: stage and verify
    /// (sweep, space preflight, unpack, check — nothing running is touched), then the orphan kill
    /// (<see cref="KillOrphanDaemonsScript"/>, in a call of its own so its pattern cannot match the
    /// deploy shell), then the swap. The orphan kill ends EVERY daemon of this instance, the serving
    /// one included, so it runs only once a verified payload is waiting. A failure before it keeps
    /// the old daemon serving; a swap that was rolled back starts the restored install. Either way
    /// the connect goes on against the previous server and reports the failed upgrade.
    /// </summary>
    private async Task DeployStagedAsync(DeployStep step, string tarPath, CancellationToken ct)
    {
        var server = step.Server;
        var token = step.Lock.Token;
        var layout = RemoteHostLayout.Current;
        var unpacked = server.EmbeddedDir is not null ? StagedDeploy.MeasureUnpackedBytes(server.EmbeddedDir) : 0;

        StagedDeploy.Report staged;
        try
        {
            staged = StagedDeploy.Parse(await RunWslAsync(
                BuildPrepareScript(token, tarPath, server.UseFd, server.LocalHash, StagedDeploy.RequiredKb(unpacked), _dotnetPath),
                ct, StageTimeoutMs, "deploy"));
        }
        catch (Exception ex)
        {
            await CleanupHostAsync($"{StagedDeploy.PathsScript(layout, token)}; rm -rf \"$_ST\"", "the staging directory");
            if (ex is OperationCanceledException || ct.IsCancellationRequested) throw;
            DiagnosticLog.Log($"WSL deploy on {Host}: staging failed: {ex}");
            if (!await TryKeepPreviousServerAsync(step, Failure("extract", ex.Message), ct)) throw;
            return;
        }
        LogReport("stage", staged);
        if (!staged.Staged)
        {
            await KeepPreviousServerAsync(step, staged.Failed ? staged : Failure("extract", "no report"), ct);
            return;
        }

        // A live upgrade (docs/design/live-upgrade.md) swaps under the running daemon and asks it to hand
        // its terminals to the new build; the orphan kill would end that daemon too, so it waits until
        // the swap says whether the daemon was replaced live.
        var live = LiveUpgradeEnabled
            ? StagedDeploy.LiveUpgradeCommand(layout, server.UseFd, PosixShell.Quote(_dotnetPath ?? "dotnet"))
            : null;
        if (live is null) await StopOrphansBeforeStartAsync(ct);

        var swapped = StagedDeploy.Parse(await RunWslAsync(BuildSwapScript(token, server.UseFd, live, LiveUpgradeOnly), ct,
            live is null ? DeployTimeoutMs : LiveUpgradeSwapTimeoutMs, "deploy"));
        LogReport("swap", swapped);
        if (swapped.Upgraded)
        {
            DiagnosticLog.Log($"WSL deploy on {Host}: the session server was replaced live; no terminal was stopped");
            return;
        }
        if (swapped.Installed)
        {
            if (live is not null) await StopOrphansBeforeStartAsync(ct);
            await StartDaemonAsync(ct);
            return;
        }

        if (swapped.Rollback == "kept" && await TryKeepPreviousServerAsync(step, swapped, ct))
            return;

        throw new ConnectionFailedException(ConnectionFailureReason.DeployFailed,
            detail: $"Staged upgrade on {Host} failed at the swap ({swapped.FailedDetail}; rollback {swapped.Rollback ?? "unknown"})",
            stage: DeployStage, host: Host, hint: swapped.UserPhrase());
    }

    /// <summary>The orphan kill (<see cref="KillOrphanDaemonsScript"/>), in a call of its own.</summary>
    private async Task StopOrphansBeforeStartAsync(CancellationToken ct)
    {
        var orphans = RemoteHostLayout.ReportedOrphans(
            await RunWslAsync(RemoteHostLayout.Current.ReportAndKillOrphanDaemonsScript, ct, DeployTimeoutMs, "deploy"));
        if (orphans.Length > 0)
            DiagnosticLog.Log($"Stopped orphan daemon(s) of instance '{RemoteHostLayout.Current.Instance}' on {Host} " +
                $"with no pid file (pid {orphans}) before starting the new server");
    }

    /// <summary>
    /// The swap with a live upgrade in it: the new daemon's cold start plus the handover. Running out
    /// ends this call, never a terminal — the daemons finish (or abandon) the handover on their own.
    /// </summary>
    internal const int LiveUpgradeSwapTimeoutMs = 120_000;

    /// <summary>A failure the GUI observed itself (a call that threw), in the scripts' report shape.</summary>
    private static StagedDeploy.Report Failure(string stage, string detail) =>
        new(null, stage, detail, null, null, null, null, Array.Empty<string>());

    /// <summary>Keeps the previous server after a failed upgrade, or fails the connect naming why.</summary>
    private protected override async Task KeepPreviousServerAsync(DeployStep step, StagedDeploy.Report failure, CancellationToken ct)
    {
        if (!await TryKeepPreviousServerAsync(step, failure, ct))
            throw DeployFailed(failure,
                $"Staged upgrade on {Host} failed at {failure.FailedStage}: {failure.FailedDetail}; " +
                "no previous session server of this flavor to keep");
    }

    /// <summary>
    /// Attaches to the daemon still serving, or starts the previous install of this flavor
    /// (<see cref="StagedDeploy.StartPreviousScript"/>), and records the failed upgrade. False when
    /// there is no previous install of this flavor or it did not come up.
    /// </summary>
    private async Task<bool> TryKeepPreviousServerAsync(DeployStep step, StagedDeploy.Report failure, CancellationToken ct)
    {
        try
        {
            using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            daemonCts.CancelAfter(DaemonStartTimeoutMs);
            var report = await RunWslAsync(
                RemoteSocketPathPrologue + "; " + StagedDeploy.StartPreviousScript(RemoteHostLayout.Current, _useFdInvocation, BuildDaemonStart()),
                daemonCts.Token, DaemonStartTimeoutMs, "daemon-start");
            if (report.Contains(DaemonStartFailedMarker, StringComparison.Ordinal) &&
                report.Contains("no previous session server", StringComparison.Ordinal))
            {
                DiagnosticLog.Log($"WSL deploy on {Host}: no previous session server of this flavor to keep");
                return false;
            }
            await AwaitSocketAfterStartAsync(report, daemonCts.Token, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            DiagnosticLog.Log($"WSL deploy on {Host}: the previous session server did not start after a failed upgrade: {ex.Message}");
            return false;
        }

        RecordFailedUpgrade(step.Server.LocalHash, failure.UserPhrase(), failure.LiveUpgradeRefused);
        return true;
    }

    /// <summary>Runs a cleanup on the cleanup budget; a failure is logged, never thrown.</summary>
    private async Task CleanupHostAsync(string script, string what)
    {
        try { await RunHostCleanupAsync(script + "; exit 0", CancellationToken.None); }
        catch (Exception ex) { DiagnosticLog.Log($"WSL deploy on {Host}: could not remove {what}: {ex.Message}"); }
    }

    private void LogReport(string step, StagedDeploy.Report report)
    {
        foreach (var warning in report.Warnings) DiagnosticLog.Log($"WSL deploy on {Host}: {step}: {warning}");
        if (report.Failed)
            DiagnosticLog.Log($"WSL deploy on {Host}: {step} failed at {report.FailedStage}: {report.FailedDetail}" +
                              (report.Rollback is null ? "" : $" (rollback: {report.Rollback})"));
    }

    /// <summary>
    /// Single WSL call that probes the environment and returns all bootstrap-relevant info.
    /// </summary>
    private async Task<ProbeResult> ProbeWslAsync(CancellationToken ct,
        int timeoutMs = ProbeTimeoutMs, string stage = "probe")
    {
        var output = await RunWslAsync(ProbeScriptFor(ConnectPolicy), ct, timeoutMs, stage);
        return ParseProbeResult(output);
    }

    /// <summary>
    /// The bootstrap probe, as a testable constant: it must stay survivable (see
    /// <see cref="RemoteConnectionBase.RemoteProbePrologue"/>) and must never spell the daemon's
    /// own file names, so a <c>pkill</c> aimed at the daemon cannot reach the probe asking about it.
    /// </summary>
    internal static string ProbeScript => ProbeScriptFor(RemoteConnectPolicy.Full);

    /// <summary>The probe for a policy: an attach-only one removes no stale socket (<see cref="StaleSocketStep"/>).</summary>
    internal static string ProbeScriptFor(RemoteConnectPolicy policy) =>
        // Single script that outputs key=value pairs:
        // DOTNET_VERSION=... (or MISSING)
        // DOTNET_PATH=... (or MISSING)
        // SHELL=...
        // VERSION_SC=... (or MISSING)
        // VERSION_FD=... (or MISSING)
        // SOCKET=RUNNING | SOCKET=ORPHANED (live daemon, no socket) | SOCKET=STOPPED
        RemoteProbePrologue +
        RemoteDotnetProbeScript +
        "echo \"SETSID_PATH=$(command -v setsid 2>/dev/null || echo MISSING)\"; " +
        "echo \"SHELL=$SHELL\"; " +
        $"echo \"VERSION_SC=$(cat ~/{ServerDirName}/.version 2>/dev/null || echo MISSING)\"; " +
        $"echo \"VERSION_FD=$(cat ~/{ServerDirName}/.version-fd 2>/dev/null || echo MISSING)\"; " +
        EarlyBuildProbeScript +
        // The binary names come from $_SRV/$_DLL (RemoteProbePrologue) rather than being
        // spelled here: written out, they put "BeagleTerm.SessionServer.dll" in this probe's
        // own /proc cmdline, and any `pkill -f BeagleTerm.SessionServer` — the E2E suite's
        // daemon reset, or a person clearing a stuck daemon — then killed the probe too.
        $"{{ test -f ~/{ServerDirName}/\"$_SRV\" || test -f ~/{ServerDirName}/\"$_DLL\"; }} && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
        RemoteSocketPathPrologue + "; " +
        StaleSocketStep(policy) + "; " +
        // Reports the daemon's state; it does not act on it. The kill that used to live here
        // ended a process this same line had just proved alive — before Evaluate ran, so no
        // confirmation could ever apply to it.
        RemoteSocketStateScript +
        RemoteProbeEpilogue;

    internal static ProbeResult ParseProbeResult(string output)
    {
        string dotnetVersion = "MISSING", shell = "bash";
        string? dotnetPath = null, setsidPath = null, versionSc = null, versionFd = null;
        Utilities.EarlyBuildMark? earlyBuild = null;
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
                case "DOTNET_VERSION":
                    dotnetVersion = val;
                    break;
                case "DOTNET_PATH":
                    dotnetPath = val == "MISSING" ? null : val;
                    break;
                case "SETSID_PATH":
                    setsidPath = val == "MISSING" ? null : val;
                    break;
                case "SHELL":
                    if (!string.IsNullOrEmpty(val)) shell = val;
                    break;
                case "VERSION_SC":
                    versionSc = val == "MISSING" ? null : val;
                    break;
                case "VERSION_FD":
                    versionFd = val == "MISSING" ? null : val;
                    break;
                case "EARLY_BUILD":
                    earlyBuild = ParseEarlyBuild(val);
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

        return new ProbeResult(dotnetVersion, dotnetPath, shell, setsidPath, versionSc, versionFd,
            socketRunning, binaryExists, daemonProcessAlive, earlyBuild);
    }

    /// <summary>
    /// The shared daemon start (<see cref="RemoteConnectionBase.DaemonStartScript"/>) for this
    /// distro: the probed <c>setsid</c> (quoted: it came back from the host), the FD or SC
    /// command, and WSL's 30s in-shell budget — the wait that keeps the WSL2 instance alive
    /// through dotnet's cold start. Its report is read by <see cref="AwaitSocketAfterStartAsync"/>,
    /// which falls back to <see cref="PollForSocketAsync"/> unless the socket is reported bound.
    /// </summary>
    private string BuildDaemonStart()
    {
        var command = _useFdInvocation
            ? $"{PosixShell.Quote(_dotnetPath ?? "dotnet")} {ServerDllPath}"
            : ServerPath;
        return DaemonStartScript(command, _useFdInvocation ? ServerDllName : ServerBinaryName,
            DaemonSocketWaitSeconds, PosixShell.Quote(_setsidPath));
    }

    /// <summary>
    /// The stage-and-verify call (<see cref="StagedDeploy.PrepareScript"/>) for the payload at
    /// <paramref name="tarPath"/> (a Windows path, translated inside the distro by <c>wslpath</c>).
    ///
    /// <para>The path is <see cref="PosixShell.Quote"/>d — a Windows user name or temp dir with an
    /// apostrophe (<c>C:\Users\O'Brien\...</c>) used to end the hand-written <c>'...'</c> early —
    /// and a failed translation fails the stage before anything is unpacked (it used to go on to
    /// wipe the working install). The archive is Windows-side, so it is never removed here; the
    /// caller deletes a runtime-built one.</para>
    ///
    /// <para>The shell records its process group in the held lock first: cancelling a connect
    /// kills the Windows-side <c>wsl.exe</c>, and the <c>sh -c</c> it started inside the distro is
    /// not its child in any sense Windows can reach. The release
    /// (<see cref="RemoteConnectionBase.RemoveDeployLockScript"/>) ends the recorded group, as it
    /// always did for SSH. Measured: a <c>wsl.exe -e sh -c</c> shell leads its own session and
    /// group, apart from WSL's relay, so the group is exactly the deploy.</para>
    /// </summary>
    internal static string BuildPrepareScript(string token, string tarPath, bool useFd, string? localHash,
        long requiredKb, string? dotnetPath)
    {
        var tar = PosixShell.Quote(tarPath.Replace('\\', '/'));
        return string.Join("; ",
            RecordDeployerScript,
            StagedDeploy.PrepareScript(new StagedDeploy.PrepareSpec(RemoteHostLayout.Current, token,
                TarSetup: $"_TAR=$(wslpath {tar}) && [ -n \"$_TAR\" ] && [ -f \"$_TAR\" ]",
                RemoveTar: false, UseFd: useFd, LocalHash: localHash, RequiredKb: requiredKb,
                DotnetWord: PosixShell.Quote(dotnetPath ?? "dotnet"))),
            ClearDeployerScript);
    }

    /// <summary>
    /// The swap as one in-distro script: record this shell's process group in the held lock, stop
    /// the daemon by its pid file and swap the staged install in (<see cref="StagedDeploy.SwapScript"/>,
    /// rolled back on failure), clear the record, and remove a stale gallery PsBash after a
    /// successful install.
    /// <para>
    /// Kill by pid file, never <c>pkill -f</c>, in here: a pattern kill would end the shell
    /// mid-deploy. Orphans without a pid file are stopped by a separate call
    /// (<see cref="KillOrphanDaemonsScript"/>).
    /// </para>
    /// </summary>
    internal static string BuildSwapScript(string token, bool useFd, string? liveUpgrade = null, bool liveOnly = false) =>
        string.Join("; ",
            RemoteSocketPathPrologue,
            RecordDeployerScript,
            StagedDeploy.SwapScript(RemoteHostLayout.Current, token, useFd, tarWord: null, liveUpgrade, liveOnly),
            // The writing is done; nothing past here needs ending by a release.
            ClearDeployerScript,
            // Remove any stale PSGallery PsBash install — the version-matched module ships
            // embedded in the session server and is imported by path at runspace init. A
            // leftover gallery 0.1.0 shadows it and breaks ls/cat/etc.
            $"if [ \"$_DS\" = installed ]; then {Utilities.PsBashDeployment.GetCleanupScript()}; fi");

    /// <summary>
    /// Stops THIS instance's daemons that have no pid file, in an isolated call whose command line
    /// names no daemon path contiguously — the bracket form (<c>[.]beagle-term/…</c>) is matched by
    /// the daemon's cmdline but not by the literal <c>[.]</c> in this shell's own. Matched on the
    /// instance's install directory: the old <c>[w]orkspace-server --daemon</c> stopped every
    /// instance's daemon in the distro, so a dev build's deploy killed the installed app's.
    /// </summary>
    internal static string KillOrphanDaemonsScript => RemoteHostLayout.Current.KillOrphanDaemonsScript;

    /// <summary>
    /// Starts the daemon as its own timed call. The start backgrounds the daemon and then blocks
    /// in-shell until the socket binds — this keeps the WSL2 instance alive through dotnet's cold
    /// start (see DaemonStartScript).
    /// </summary>
    private async Task StartDaemonAsync(CancellationToken ct)
    {
        using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        daemonCts.CancelAfter(DaemonStartTimeoutMs);
        var report = await RunWslAsync(RemoteSocketPathPrologue + "; " + BuildDaemonStart(), daemonCts.Token,
            DaemonStartTimeoutMs, "daemon-start");
        await AwaitSocketAfterStartAsync(report, daemonCts.Token, ct);
    }

    /// <summary>
    /// After a <see cref="DaemonStartScript"/>: done if the script itself saw the socket bind, else
    /// <see cref="PollForSocketAsync"/>.
    ///
    /// <para>
    /// The script's own <c>[ -S "$SOCK" ]</c> on the prologue's socket path is the very test the
    /// poll makes, already passed, so a <see cref="DaemonStartedMarker"/> report needs no second
    /// look. Skipping it saves the poll's 800ms initial delay and a <c>wsl.exe</c> round trip on
    /// every cold start. Anything less than an unambiguous report (a failure, no output, a stray
    /// line) takes the poll exactly as before — it is what tells a daemon still starting from one
    /// that died, and what reads the crash log.
    /// </para>
    /// </summary>
    private async Task AwaitSocketAfterStartAsync(string report, CancellationToken ct, CancellationToken userCt)
    {
        if (DaemonStartStoppedUnbound(report))
            DiagnosticLog.Log($"WSL daemon start on {Host}: {DaemonStoppedNote}; it was stopped and its socket/pid files removed");
        if (DaemonStartBoundElsewhere(report) is { } boundAt)
            DiagnosticLog.Log($"WSL daemon start on {Host}: the daemon announced its socket at {boundAt}, not where this " +
                "connection computed it; it was left running");
        if (DaemonStartReportedRunning(report))
        {
            DiagnosticLog.Log($"WSL daemon start reported the socket bound on {Host}; skipping the socket poll");
            return;
        }
        DiagnosticLog.Log($"WSL daemon start did not report a bound socket on {Host} " +
            $"({DaemonStartFailure(report, DaemonSocketWaitSeconds)}); polling for it");
        await PollForSocketAsync(ct, userCt);
    }

    /// <summary>
    /// Re-checks the daemon socket after a verify timeout. Any failure of the probe itself is
    /// "unknown" (null), never "gone" — the caller must not kill on an unanswered question.
    /// </summary>
    protected override async Task<bool?> ProbeSocketAliveAsync(CancellationToken ct)
    {
        try
        {
            var output = await RunWslAsync(SocketLivenessScript, ct, ProbeTimeoutMs, "socket-reprobe")
                .ConfigureAwait(false);
            return ParseSocketLiveness(output);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Spawns a FRESH <c>wsl.exe ... --attach</c> relay, replacing one that died while the daemon
    /// behind it kept answering its socket. A new pipe is the whole fix for a broken pipe; the
    /// alternative the connect used to take was killing the daemon by PID, which ends every
    /// session it holds in order to repair a channel.
    /// </summary>
    protected override async Task<bool> TryReattachBridgeAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) == 1) return false;
        ct.ThrowIfCancellationRequested();

        try
        {
            CleanupProcess();
            await StartBridgeAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not fatal here: the caller asks the person whether to restart instead.
            DiagnosticLog.Log($"Re-attach after a closed relay failed on {Host}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Unconditionally kills any existing daemon and starts a fresh one.
    /// Used as a retry when the probe found a socket that disappeared before --attach.
    /// </summary>
    private async Task ForceStartDaemonAsync(CancellationToken ct)
    {
        // Kill the existing daemon, start a fresh one. The start blocks in-shell until the socket
        // binds so the WSL2 instance survives dotnet's cold start (see DaemonStartScript); its
        // report is read, and polled behind only when it does not say the socket bound.
        using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        daemonCts.CancelAfter(DaemonStartTimeoutMs);
        var report = await RunWslAsync(RestartDaemonScript(BuildDaemonStart()),
            daemonCts.Token, DaemonStartTimeoutMs, "daemon-start");
        await AwaitSocketAfterStartAsync(report, daemonCts.Token, ct);
    }

    /// <summary>
    /// Polls WSL for the session-server socket to appear, checking every
    /// <see cref="SocketPollIntervalMs"/> ms. Stops as soon as the socket exists
    /// or <paramref name="ct"/> is cancelled (e.g. by the DaemonStartTimeoutMs CTS).
    /// Each poll is a short RunWslAsync call so cancellation interrupts mid-sleep.
    /// The stale-socket detection in ProbeWslAsync handles any orphan scenario on
    /// the next reconnect attempt, so no special cleanup is needed here on cancel.
    /// </summary>
    /// <param name="userCt">The caller's original CancellationToken (not the stage-timeout CTS).
    /// Used to distinguish user cancellation from stage timeout.</param>
    private async Task PollForSocketAsync(CancellationToken ct, CancellationToken userCt = default)
    {
        var pollScript = BuildSocketPollScript(_useFdInvocation);

        // Brief initial wait before the first pgrep. setsid may fork when the calling process
        // is already a session leader — the initial PID exits immediately and the grandchild
        // (actual daemon) needs a moment to appear in /proc. Without this delay the first poll
        // often returns DEAD even though the daemon is alive.
        try { await Task.Delay(800, ct); } catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }

        var elapsed = Stopwatch.StartNew();
        var consecutiveDeadSamples = 0;

        while (!ct.IsCancellationRequested)
        {
            string result;
            try
            {
                result = await RunWslAsync(pollScript, ct, 2_000, "socket-wait");
            }
            catch (OperationCanceledException)
            {
                break; // will be handled below
            }
            catch (TimeoutException)
            {
                // Individual 2s poll timeout is normal — keep trying until ct fires.
                result = "WAIT";
            }
            catch
            {
                // Transient WSL errors during polling — keep trying until ct fires.
                result = "WAIT";
            }

            switch (result.Trim())
            {
                case "OK":
                    return;
                case "WAIT":
                    consecutiveDeadSamples = 0;
                    break;
                case "DEAD":
                    consecutiveDeadSamples++;
                    if (!ShouldFailDaemonDead(consecutiveDeadSamples, elapsed.Elapsed))
                        break;

                    var crashLog = await TryReadDaemonLogAsync();
                    var crashMsg = "WSL daemon process exited before socket was ready.";
                    if (!string.IsNullOrWhiteSpace(crashLog))
                        crashMsg += $"\nDaemon log:\n{crashLog}";
                    else
                        crashMsg += $"\n(Log empty — daemon binary may not have started. " +
                                    $"Check: binary exists? dotnet on PATH? filesystem permissions on {DaemonLogPath}?)";
                    throw new InvalidOperationException(crashMsg);
            }

            try
            {
                await Task.Delay(SocketPollIntervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Distinguish user cancellation from stage timeout so the error surfaces correctly.
        if (!userCt.IsCancellationRequested)
        {
            var timeoutLog = await TryReadDaemonLogAsync();
            var logInfo = string.IsNullOrWhiteSpace(timeoutLog) ? "" : $"\nDaemon log:\n{timeoutLog}";
            throw new TimeoutException(
                $"WSL bootstrap timed out during socket-wait stage after {DaemonStartTimeoutMs / 1000}s{logInfo}");
        }

        ct.ThrowIfCancellationRequested();
    }

    internal static bool ShouldFailDaemonDead(int consecutiveDeadSamples, TimeSpan elapsed) =>
        consecutiveDeadSamples >= DaemonDeathConsecutiveThreshold &&
        elapsed.TotalMilliseconds >= DaemonDeathGraceMs;

    /// <summary>
    /// The <c>--attach</c> relay command, run under the user's login shell. Carries the instance
    /// (<see cref="RemoteHostLayout.WithInstance"/>): the relay computes the daemon's socket path
    /// itself, and without it a named instance's relay looked in the default instance's directory.
    /// </summary>
    internal static string BuildAttachCommand(bool useFdInvocation, string? dotnetPath)
    {
        var command = useFdInvocation
            ? $"{PosixShell.Quote(dotnetPath ?? "dotnet")} {ServerDllPath}"
            : ServerPath;
        // From / (RemoteHostLayout.NeutralDirectory), as the daemon: a relay in ~ is a `dotnet` under ~ too.
        return RemoteHostLayout.FromNeutralDirectory($"exec {RemoteHostLayout.Current.WithInstance(command)} --attach");
    }

    internal static string BuildSocketPollScript(bool useFdInvocation)
    {
        var expectedFile = useFdInvocation ? ServerDllName : ServerBinaryName;

        // Only treat a process as the daemon we just launched if its cmdline points
        // at this WSL user's deployed server. A stale daemon from another home dir
        // can otherwise keep the socket wait alive until the full stage timeout.
        return
            RemoteSocketPathPrologue + "; " +
            $"_EXPECTED=\"$(cd ~ && pwd)/{ServerDirName}/{expectedFile}\"; " +
            "if [ -S \"$SOCK\" ]; then echo OK; else " +
            "_ALIVE=0; " +
            "_PID=" + ReadPidFile + "; " +
            "if [ -n \"$_PID\" ] && kill -0 \"$_PID\" 2>/dev/null; then " +
            "[ -r \"/proc/$_PID/cmdline\" ] || _PID=; " +
            "fi; " +
            "if [ -n \"$_PID\" ]; then " +
            "_CMD=$(tr '\\000' ' ' < \"/proc/$_PID/cmdline\" 2>/dev/null || true); " +
            "printf '%s' \"$_CMD\" | grep -F -- \"$_EXPECTED\" >/dev/null 2>&1 && " +
            "printf '%s' \"$_CMD\" | grep -F -- ' --daemon' >/dev/null 2>&1 && _ALIVE=1; " +
            "fi; " +
            "if [ \"$_ALIVE\" != 1 ]; then " +
            "for _P in /proc/[0-9]*; do " +
            // One fork per process to rule it out (see RemoteConnectionBase.DaemonStartScript).
            "grep -aqF -- \"$_EXPECTED\" \"$_P/cmdline\" 2>/dev/null || continue; " +
            "_CMD=$(tr '\\000' ' ' < \"$_P/cmdline\" 2>/dev/null || true); " +
            "printf '%s' \"$_CMD\" | grep -F -- ' --daemon' >/dev/null 2>&1 || continue; " +
            "_ALIVE=1; break; " +
            "done; " +
            "fi; " +
            "if [ \"$_ALIVE\" = 1 ]; then echo WAIT; else echo DEAD; fi; " +
            "fi";
    }

    /// <summary>
    /// Reads the daemon startup log for crash diagnostics. Best-effort — returns empty on failure.
    /// When the log file is missing or empty (daemon never wrote anything), appends a brief
    /// binary/dotnet diagnostic so the error message gives actionable context.
    /// Uses CancellationToken.None so it runs even after stage CTS has fired.
    /// </summary>
    private async Task<string> TryReadDaemonLogAsync()
    {
        try
        {
            // Combine log read with a binary-existence check in one WSL call.
            // If the log is empty or missing, the diagnostic lines surface what's wrong.
            var dotnet = _dotnetPath ?? "dotnet";
            var script = _useFdInvocation
                ? $"if [ -s \"{DaemonLogPath}\" ]; then cat \"{DaemonLogPath}\"; " +
                  $"elif [ -f \"{DaemonLogPath}\" ]; then echo 'LOG_EMPTY'; " +
                  $"else echo 'LOG_MISSING'; fi; " +
                  $"echo \"DOTNET_OK=$({PosixShell.Quote(dotnet)} --version 2>&1 || echo FAIL)\"; " +
                  $"[ -f {ServerDllPath} ] && echo 'DLL_EXISTS' || echo 'DLL_MISSING'"
                : $"if [ -s \"{DaemonLogPath}\" ]; then cat \"{DaemonLogPath}\"; " +
                  $"elif [ -f \"{DaemonLogPath}\" ]; then echo 'LOG_EMPTY'; " +
                  $"else echo 'LOG_MISSING'; fi; " +
                  $"[ -x {ServerPath} ] && echo 'BIN_EXISTS' || echo 'BIN_MISSING'";

            var output = await RunWslAsync(script, CancellationToken.None, 5_000, "daemon-log");
            return output.Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Starts the wsl.exe bridge: workspace-server --attach via wsl.exe stdin/stdout.
    /// Does NOT verify it — the caller runs <see cref="RemoteConnectionBase.VerifyBridgeWithRetryAsync"/>
    /// so the restart-or-retry decision lives in one place for both transports.
    /// </summary>
    /// <remarks>
    /// Takes the connect's token like every other phase. Nothing here can block for long — the
    /// spawn is synchronous and the readiness pause is 100ms — but a connect cancelled at this
    /// phase must stop HERE, not spawn a relay and go on to verify it; the verify that follows is
    /// what bounds the wait for the relay to answer.
    /// </remarks>
    private async Task StartBridgeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _bridgeProcess = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = WslCli.Executable,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        if (_config.Distro is not null)
        {
            _bridgeProcess.StartInfo.ArgumentList.Add("-d");
            _bridgeProcess.StartInfo.ArgumentList.Add(_config.Distro);
        }

        // Use the user's login shell ($SHELL -lc) so their profile is sourced.
        // This respects zsh/fish/etc. instead of hardcoding bash.
        _bridgeProcess.StartInfo.ArgumentList.Add("--");
        _bridgeProcess.StartInfo.ArgumentList.Add(_userShell);
        _bridgeProcess.StartInfo.ArgumentList.Add("-lc");
        _bridgeProcess.StartInfo.ArgumentList.Add(BuildAttachCommand(_useFdInvocation, _dotnetPath));

        try
        {
            _bridgeProcess.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _bridgeProcess.Dispose();
            _bridgeProcess = null;
            throw WslMissing(ex);
        }

        // From here the relay is running, and nothing after this point may leave it so: a cancel
        // during the readiness pause (or any other throw before the bridge is wired) used to
        // propagate past a caller — TryReattachBridgeAsync rethrows a cancel without cleanup — and
        // leave wsl.exe --attach running, holding a daemon client and a WSL instance up.
        try
        {
            // Collect stderr asynchronously for diagnostics.
            var stderrTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridgeProcess = _bridgeProcess;
            _ = Task.Run(async () =>
            {
                try
                {
                    var stderr = await bridgeProcess.StandardError.ReadToEndAsync();
                    stderrTcs.TrySetResult(stderr);
                    if (!string.IsNullOrWhiteSpace(stderr))
                        DiagnosticLog.Log($"Bridge [{Host}] --attach stderr: {stderr.Trim()}");
                    await bridgeProcess.WaitForExitAsync();
                    DiagnosticLog.Log($"Bridge [{Host}] --attach exited (code {bridgeProcess.ExitCode})");
                }
                catch (Exception ex)
                {
                    stderrTcs.TrySetResult(ex.Message);
                }
            });

            // Brief pause to give the process time to open the socket before the health RPC.
            // The health RPC (VerifyBridgeAliveAsync) provides the real readiness signal.
            await Task.Delay(100, ct);

            var reader = new StreamReader(_bridgeProcess.StandardOutput.BaseStream, bufferSize: 65536);
            var writer = new StreamWriter(_bridgeProcess.StandardInput.BaseStream) { AutoFlush = true };

            _bridgeStderr = stderrTcs;

            // WireBridge arms the per-bridge disconnect latch and starts the read loop.
            WireBridge(new SessionBridge(reader, writer, Host));
        }
        catch
        {
            CloseRelay();
            throw;
        }
    }

    /// <summary>
    /// Already-collected --attach stderr, for the verify's timeout message; null while the relay
    /// is still running (nothing to report yet).
    /// </summary>
    private string? BridgeStderr()
        => _bridgeStderr?.Task.IsCompleted == true ? _bridgeStderr.Task.Result : null;

    /// <summary>
    /// Runs a command inside WSL via wsl.exe and returns stdout.
    /// <paramref name="timeoutMs"/> is the per-call deadline; <paramref name="stage"/>
    /// names the bootstrap phase for error messages (e.g. "probe", "deploy", "daemon-start").
    /// </summary>
    /// <param name="timeoutMs"><see cref="Timeout.Infinite"/> when <paramref name="ct"/> carries a deadline on silence instead.</param>
    /// <param name="onOutput">Called for each block of stdout as it arrives.</param>
    private async Task<string> RunWslAsync(string commandText, CancellationToken ct,
        int timeoutMs, string stage, Action? onOutput = null)
    {
        // A call that goes quiet for longer than WSL ever needs to answer at all has WSL itself asked whether it is
        // alive (WslHealth, forced). A cold distro boot is silent too, but `wsl --list` still answers beside it; a
        // hung WSL service answers nothing, and the call is ended then with that said — seconds, not the stage's
        // whole budget (60s for the first call, ~3 minutes for a whole connect).
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        WslHealthReport? hung = null;
        var watchdog = timeoutMs == Timeout.Infinite || timeoutMs > QuietBeforeRecheck.TotalMilliseconds
            ? WatchForHungWslAsync(quiet, r => hung = r)
            : Task.CompletedTask;
        try
        {
            return await RunWslCoreAsync(commandText, quiet.Token, timeoutMs, stage, onOutput).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hung is not null && !ct.IsCancellationRequested)
        {
            throw ConnectionFailedException.ForWsl(hung, $"wsl:{stage}", Host)!;
        }
        finally
        {
            if (!quiet.IsCancellationRequested) quiet.Cancel();
            await watchdog.ConfigureAwait(false);
        }
    }

    /// <summary>How long a single wsl.exe call may be silent before WSL itself is asked whether it is alive.</summary>
    internal static TimeSpan QuietBeforeRecheck { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After <see cref="QuietBeforeRecheck"/>, a forced health probe; an unusable answer cancels
    /// <paramref name="call"/> and is handed to <paramref name="onHung"/>. Ends quietly when the call does.
    /// </summary>
    internal static async Task WatchForHungWslAsync(CancellationTokenSource call, Action<WslHealthReport> onHung)
    {
        try
        {
            await Task.Delay(QuietBeforeRecheck, call.Token).ConfigureAwait(false);
            var report = await WslHealth.GetAsync(force: true, call.Token).ConfigureAwait(false);
            if (report.IsUsable) return;
            onHung(report);
            call.Cancel();
        }
        catch (OperationCanceledException) { /* the call finished first */ }
        catch (ObjectDisposedException) { /* likewise */ }
    }

    /// <summary>wsl.exe could not be started at all: WSL is not installed (or not on this Windows).</summary>
    private ConnectionFailedException WslMissing(Exception ex)
        => ConnectionFailedException.ForWsl(new WslHealthReport(WslHealthState.NotInstalled, [], TimeSpan.Zero,
               WslHealth.ProbeTimeout, DateTimeOffset.UtcNow, Detail: ex.Message), "wsl:start", Host, ex)!;

    private async Task<string> RunWslCoreAsync(string commandText, CancellationToken ct,
        int timeoutMs, string stage, Action? onOutput)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var psi = new ProcessStartInfo
        {
            FileName = WslCli.Executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (_config.Distro is not null)
        {
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(_config.Distro);
        }
        // Use -e (exec) not -- (login shell). The -- flag wraps the command in a
        // login shell that pre-expands $variables before sh -c sees them, breaking
        // multi-statement scripts that set and reference variables (e.g. the
        // bootstrap daemon command).  -e passes arguments directly to the command.
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(commandText);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start wsl.exe");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw WslMissing(ex);
        }
        using var _ = process;

        return await RunProcessKillingOnCancelAsync(process, ct, timeoutMs, stage, async () =>
        {
            // Read stdout and stderr CONCURRENTLY. Reading one fully before the other
            // deadlocks when the process writes enough to the unread pipe to fill its OS
            // buffer (chatty stderr) — it blocks writing, so stdout never completes.
            // Raw bytes, decoded by WslCli. The encoding here is genuinely mixed: output from the
            // command running INSIDE the distro is UTF-8, but if wsl.exe fails before running it
            // (bad distro name, WSL not started) the message is wsl.exe's OWN and therefore
            // UTF-16LE. Decoding as UTF-8 replaced every non-ASCII character with U+FFFD, which is
            // how "There is no distribution with the supplied name" reached the log unreadable.
            using var stdoutBuffer = new MemoryStream();
            using var stderrBuffer = new MemoryStream();
            var stdoutTask = CopyOutputAsync(process.StandardOutput.BaseStream, stdoutBuffer, onOutput, timeoutCts.Token);
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderrBuffer, timeoutCts.Token);
            // WaitAsync: a read of a hung wsl.exe's pipe is not guaranteed to observe the token (see WslCli).
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(timeoutCts.Token);
            var stdout = WslCli.DecodeOutput(stdoutBuffer.ToArray());
            var stderr = WslCli.DecodeOutput(stderrBuffer.ToArray());
            await process.WaitForExitAsync(timeoutCts.Token);

            if (process.ExitCode != 0)
            {
                // A non-zero exit is a failure even when stderr is empty (many wsl.exe / sh -c
                // failures write nothing to stderr). Previously an empty-stderr non-zero exit was
                // swallowed and stdout returned as if the command succeeded, masking real bootstrap
                // failures. Fall back to stdout, then a generic message, for diagnostics.
                // Decoded through WslCli: when wsl.exe itself fails (bad distro name, WSL not
                // running) the message is its OWN output and therefore UTF-16LE, which read as
                // UTF-8 reaches the user as "T h e r e   i s   n o   d i s t r i b u t i o n".
                // Output from the command INSIDE the distro is already UTF-8 and passes through
                // untouched, so one decode is right for both.
                var detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim()
                    : !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim()
                    : "(no output)";
                // wsl.exe's OWN failure (no such distro, WSL not enabled, a service error code) is WSL's state, said
                // the way WslHealth says it; anything else failed inside the distro and stays this stage's failure.
                if (WslHealth.Classify(detail) is { } wsl)
                {
                    WslHealth.Invalidate();
                    throw ConnectionFailedException.ForWsl(new WslHealthReport(wsl.State, [], TimeSpan.Zero,
                            timeoutMs == Timeout.Infinite ? WslHealth.ProbeTimeout : TimeSpan.FromMilliseconds(timeoutMs), DateTimeOffset.UtcNow, ErrorCode: wsl.Code,
                            Distro: _config.Distro, Detail: $"exit {process.ExitCode}: {detail}"),
                        $"wsl:{stage}", Host)!;
                }
                throw new InvalidOperationException(
                    $"WSL command failed (exit {process.ExitCode}): {detail}");
            }

            return stdout;
        }).ConfigureAwait(false);
    }

    private static async Task CopyOutputAsync(Stream from, MemoryStream to, Action? onOutput, CancellationToken ct)
    {
        var block = new byte[4096];
        int n;
        while ((n = await from.ReadAsync(block, ct).ConfigureAwait(false)) > 0)
        {
            to.Write(block, 0, n);
            onOutput?.Invoke();
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> against an already-started <paramref name="process"/> and
    /// terminates that process on ANY cancellation before propagating.
    /// </summary>
    /// <remarks>
    /// The kill used to be guarded by <c>when (!ct.IsCancellationRequested)</c>, so it ran only
    /// for the inner STAGE timeout. When the CALLER cancelled — <c>CancelConnect</c>, the
    /// manager's outer connect deadline, GUI teardown — the exception propagated through
    /// <c>using var process</c>, which disposes the <see cref="Process"/> OBJECT without
    /// terminating the child. The daemon-start snippet blocks in-shell for up to 30s and the
    /// cold-boot warm-up runs tens of seconds, so a cancelled connect reliably left a live
    /// <c>wsl.exe</c>/<c>sh -c</c> behind — the orphan accumulation AGENTS.md names as the cause
    /// of the recurring build-lock and port collisions. Only the MESSAGE depends on who
    /// cancelled: a caller cancellation stays an <see cref="OperationCanceledException"/>, a
    /// stage timeout is restated as one.
    /// </remarks>
    internal static async Task<T> RunProcessKillingOnCancelAsync<T>(
        Process process, CancellationToken ct, int timeoutMs, string stage, Func<Task<T>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            WslCli.KillTree(process);

            if (ct.IsCancellationRequested) throw;

            throw new TimeoutException(
                $"WSL bootstrap timed out during {stage} stage after {timeoutMs / 1000}s");
        }
    }

    /// <summary>Tears down the bridge and its wsl.exe relay (order: see TeardownBridge).</summary>
    private void CleanupProcess() => TeardownBridge();

    /// <summary>Kills the <c>wsl.exe --attach</c> relay, which ends the bridge's pipe read.</summary>
    protected override void CloseRelay()
    {
        if (_bridgeProcess is null) return;
        // The tree: wsl.exe's children (its relay, a conhost) otherwise outlive it.
        WslCli.KillTree(_bridgeProcess);
        _bridgeProcess.Dispose();
        _bridgeProcess = null;
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _state = WslConnectionState.Disconnected;
        CleanupProcess();
        RaiseClosed();
    }
}
