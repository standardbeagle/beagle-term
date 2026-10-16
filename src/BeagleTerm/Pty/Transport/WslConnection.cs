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
internal sealed class WslConnection : RemoteConnectionBase, ITreeUploader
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

    private const string ServerDirName = ".beagle-term";
    private const string ServerBinaryName = "workspace-server";
    private const string ServerDllName = "BeagleTerm.SessionServer.dll";
    private const string ServerPath = $"~/{ServerDirName}/{ServerBinaryName}";
    private const string ServerDllPath = $"~/{ServerDirName}/{ServerDllName}";

    // Per-stage timeouts replace the former single BootstrapTimeoutMs constant.
    // The outer ConnectTimeout is WslConnectionManager's 180s (SSH's is 120s — deliberately not
    // unified: a cold WSL2 distro pays a full systemd boot first). The per-stage values below
    // (60 + 15 + 30 + 60 = 165s) fit under that ceiling so each stage's error message reaches
    // the caller before the outer deadline fires.

    /// <summary>
    /// Timeout for the cold-boot warm-up call that runs before the probe.
    /// The FIRST wsl.exe invocation against a stopped distro must spin up the WSL2
    /// lightweight VM, boot the distro, and (on systemd distros) bring up the user
    /// session before any command runs. Measured cold-boot on a systemd Ubuntu-24.04
    /// was ~13.5s; loaded machines are worse. This stage absorbs that variable latency
    /// with a generous budget so the probe — which assumes a warm instance — keeps a
    /// tight deadline. Well under WslConnectionManager's outer 180s ConnectTimeout.
    /// </summary>
    internal const int ColdBootTimeoutMs = 60_000;

    /// <summary>
    /// Timeout for the WSL probe call (environment detection, socket status check).
    /// The probe runs after <see cref="ColdBootTimeoutMs"/> has warmed the instance AND
    /// the dotnet host, but it still spawns several subprocesses (dotnet --version,
    /// command -v, cat, test) on an instance that may still be settling its systemd user
    /// session. 15s absorbs that and transient host load without overrunning the outer
    /// ConnectTimeout (cold-boot latency proper is the warm-up stage's job, not this one).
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
    /// The shell script starts the daemon and exits immediately; socket polling
    /// is done in .NET (<see cref="PollForSocketAsync"/>) so it is fully subject
    /// to <see cref="CancellationToken"/>. 60s covers first-JIT cold-start overhead
    /// on loaded machines and slow WSL 2 I/O. The outer ConnectTimeout (180s) on
    /// WslConnectionManager is the hard ceiling; each stage must fit within it.
    /// </summary>
    internal const int DaemonStartTimeoutMs = 60_000;

    /// <summary>
    /// Interval between socket existence checks in <see cref="PollForSocketAsync"/>.
    /// </summary>
    private const int SocketPollIntervalMs = 500;

    /// <summary>
    /// Number of 250ms ticks the daemon-launch shell blocks waiting for the socket
    /// to appear before returning (see <see cref="BuildInvokeDaemon"/>). 120 ticks
    /// = 30s, a generous ceiling over dotnet's cold-start so the launching wsl.exe
    /// keeps the WSL2 instance alive through daemon startup. The loop exits early as
    /// soon as the socket binds (normal case, ~1-3s) or the daemon is confirmed dead.
    /// </summary>
    private const int DaemonSocketWaitIterations = 120;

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
    /// Timeout for collecting stderr after the bridge process exits.
    /// 10s allows slow WSL startup or large error messages to be captured.
    /// </summary>
    private const int StderrCollectionTimeoutMs = 10_000;

    /// <summary>
    /// Path inside WSL where daemon startup output is captured — a SHELL EXPRESSION (it expands
    /// <c>$(id -u)</c>), so it is always used double-quoted. Written by invokeDaemon; read by
    /// <see cref="TryReadDaemonLogAsync"/> on crash or timeout.
    ///
    /// <para>It used to be a fixed <c>/tmp/beagle-term-daemon.log</c>, shared by every user,
    /// instance and checkout on the distro and <c>rm -f</c>'d by every daemon start: an E2E
    /// instance's start erased the crash log the dev instance was about to read (and another
    /// user's file made ours unwritable). The uid and the instance name now scope it. The instance
    /// name is normalised to <c>[a-z0-9._-]</c>, so it is safe inside double quotes.</para>
    /// </summary>
    internal static string DaemonLogPathFor(string instanceName)
        => $"/tmp/beagle-term-daemon-$(id -u)-{Utilities.BeagleTermPaths.Normalize(instanceName)}.log";

    private static string DaemonLogPath => DaemonLogPathFor(Utilities.BeagleTermPaths.InstanceName);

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
            await BootstrapAsync(ct, progress);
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
        bool DaemonProcessAlive = false);

    /// <summary>
    /// Bootstraps the workspace server:
    /// Call 1 — Probe: detect environment, versions, socket status
    /// Call 2 — Deploy + Start: only if needed
    /// </summary>
    private async Task BootstrapAsync(CancellationToken ct, IProgress<ConnectionProgress>? progress = null)
    {
        // Warm-up stage: the first wsl.exe call against a stopped distro pays the full
        // WSL2 VM + distro + systemd-user-session boot cost (measured ~13.5s cold on
        // systemd Ubuntu, worse under load), AND the first `dotnet` invocation pays the
        // host's own cold-start. Warm BOTH here under a generous deadline so the probe —
        // which runs `dotnet --version` among other things — keeps a tight budget. The
        // `|| true` keeps this a no-op success when dotnet isn't installed (the probe
        // then reports MISSING). When the instance is already up this returns sub-second.
        progress?.Report(new ConnectionProgress("wsl:start", "Starting WSL distro..."));
        await RunWslAsync(
            "command -v dotnet >/dev/null 2>&1 && dotnet --version >/dev/null 2>&1; true",
            ct, ColdBootTimeoutMs, "start");

        progress?.Report(new ConnectionProgress("wsl:probe", "Probing WSL environment..."));
        var probe = await ProbeWslAsync(ct);

        // WSL is always linux-x64 (ARM WSL would need linux-arm64)
        var targetRid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "linux-arm64",
            _ => "linux-x64"
        };

        // Decide build type: framework-dependent if dotnet >= 10 and FD binaries exist
        var (embeddedDir, useFd) =
            Utilities.ServerDeployment.SelectEmbeddedServer(targetRid, probe.DotnetVersion);

        _useFdInvocation = useFd;
        _dotnetPath = probe.DotnetPath;
        // Use probed full path; fall back to common locations, then bare name.
        _setsidPath = probe.SetsidPath ?? "/usr/bin/setsid";
        _userShell = probe.Shell;

        // Compute local version hash — prefer pre-built .hash file, fall back to runtime compute
        string? localHash = null;
        if (embeddedDir is not null)
        {
            localHash = Utilities.ServerDeployment.ResolveLocalVersionHash(targetRid, useFd);
        }

        // One judge for both transports — see ServerDeployment.Evaluate.
        var remoteHash = useFd ? probe.VersionFd : probe.VersionSc;
        var decision = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, remoteHash, probe.SocketRunning, probe.DaemonProcessAlive);
        DiagnosticLog.Log($"WSL deploy decision — needsDeploy={decision.NeedsDeploy} " +
            $"needsDaemonStart={decision.NeedsDaemonStart} " +
            $"local={localHash?[..Math.Min(8, localHash.Length)]} " +
            $"remote={remoteHash?[..Math.Min(8, remoteHash.Length)]}");

        // If no embedded dir and no remote binary/socket, fail
        if (embeddedDir is null && !probe.BinaryExists && !probe.SocketRunning)
        {
            var distroHint = _config.Distro is not null ? $" ({_config.Distro})" : "";
            throw new FileNotFoundException(
                $"Workspace server not found at {ServerPath}{distroHint} " +
                "and no embedded server binaries found in app directory. " +
                "Run scripts/build.sh && scripts/deploy.sh first.");
        }

        if (decision.IsNoOp)
        {
            DiagnosticLog.Log("WSL probe: no deploy needed, daemon running");
            return; // 1 call total
        }

        // A newer build is available but the daemon is SERVING. Restarting it ends every PTY
        // session and agent chat it holds, so the user decides — not the version comparison.
        // Shared with SSH via RemoteConnectionBase.ConfirmDeploymentAsync. The approval is
        // re-checked against a fresh probe before it is spent: it was given about a snapshot taken
        // before a wait on a PERSON, and the distro does not hold still for that.
        async Task<RemoteServerState> Reprobe(CancellationToken c)
        {
            var again = await ProbeWslAsync(c).ConfigureAwait(false);
            return new RemoteServerState(
                useFd ? again.VersionFd : again.VersionSc,
                again.SocketRunning,
                again.DaemonProcessAlive);
        }

        var approved = await ConfirmAndRevalidateDeploymentAsync(
            decision, embeddedDir, localHash, remoteHash, Reprobe, ct).ConfigureAwait(false);

        if (approved is not { } finalDecision)
        {
            progress?.Report(new ConnectionProgress("wsl:deploy",
                "Keeping the running session server"));
            return;
        }

        progress?.Report(new ConnectionProgress("wsl:deploy",
            finalDecision.NeedsDeploy ? "Deploying session server..." : "Starting session daemon..."));

        // Everything from here — kill, extract, start — mutates state that a second GUI process on
        // this machine (the dev backend beside the installed app, or another checkout) can be
        // mutating at the same moment against the SAME distro. Nothing arbitrated that: one could
        // rm -rf ~/.beagle-term while the other was extracting into it, and each one's watchdog
        // then replaced the other's daemon. The lock is distro-side because the two processes
        // share nothing else.
        var deployLock = await AcquireDeployLockAsync(ct).ConfigureAwait(false);
        if (deployLock is null)
        {
            await HandleDeployLockContentionAsync(
                embeddedDir, localHash, targetRid, useFd, progress, ct).ConfigureAwait(false);
            return;
        }

        string? tarPath = null;
        try
        {
            // Decided again now that nobody else can be deploying: the snapshot above predates the
            // lock, and the other window may have installed and started this very build meanwhile.
            if (await RevalidateUnderDeployLockAsync(finalDecision, embeddedDir, localHash, Reprobe, ct)
                    .ConfigureAwait(false) is not { } lockedDecision)
            {
                progress?.Report(new ConnectionProgress("wsl:deploy",
                    "Another window already deployed the session server"));
                return;
            }

            // Found or built only now: whether a payload is needed at all is decided under the lock.
            if (lockedDecision.NeedsDeploy)
            {
                tarPath = Utilities.ServerDeployment.FindEmbeddedServerTar(targetRid, useFd);
                if (tarPath is null && embeddedDir is not null)
                {
                    // Dev mode fallback: create tar at runtime
                    tarPath = Path.Combine(Path.GetTempPath(), $"beagle-wsl-deploy-{Guid.NewGuid():N}.tar.gz");
                    await Utilities.ServerDeployment.CreateTarGzAsync(embeddedDir, tarPath, ct);
                }
            }

            // Renewed while it runs, as on SSH: a stage that outlasts the stale bound must not have
            // its lock judged abandoned under it.
            await using var renewal = StartDeployLockRenewal(deployLock, RunDeployLockCleanupAsync,
                message => DiagnosticLog.Log($"{Host}: {message}"));
            await DeployAndStartDaemonAsync(lockedDecision.NeedsDeploy, lockedDecision.NeedsDaemonStart,
                tarPath, localHash, useFd, ct);
        }
        finally
        {
            await ReleaseDeployLockAsync(deployLock, RunDeployLockCleanupAsync,
                    message => DiagnosticLog.Log($"{Host}: {message}"))
                .ConfigureAwait(false);
            DeleteRuntimeTar(tarPath, targetRid, useFd);
        }
    }

    /// <summary>Removes a tar this connect created at runtime (dev-mode fallback), never a shipped one.</summary>
    private static void DeleteRuntimeTar(string? tarPath, string targetRid, bool useFd)
    {
        if (tarPath is null) return;
        if (Utilities.ServerDeployment.FindEmbeddedServerTar(targetRid, useFd) is not null) return;
        try { File.Delete(tarPath); } catch { /* best effort */ }
    }

    /// <summary>Takes the distro-side deploy lock — see <see cref="RemoteConnectionBase.TakeDeployLockAsync"/>.</summary>
    private Task<DeployLockOwner?> AcquireDeployLockAsync(CancellationToken ct) =>
        TakeDeployLockAsync(
            async script => await RunWslAsync(script, ct,
                (DeployLockWaitSeconds + 15) * 1000, "deploy-lock").ConfigureAwait(false),
            RunDeployLockCleanupAsync,
            message => DiagnosticLog.Log($"{Host}: {message}"));

    private Task RunDeployLockCleanupAsync(string script) =>
        RunDeployLockCleanupAsync(script, CancellationToken.None);

    private async Task RunDeployLockCleanupAsync(string script, CancellationToken ct) =>
        await RunWslAsync(script, ct, 10_000, "deploy-lock").ConfigureAwait(false);

    /// <summary>
    /// Another process is deploying to this distro. Re-probe rather than deploy: on the far side
    /// of the wait it has usually installed the very build this connect wanted, and a daemon that
    /// is up is worth more than the newest bytes. Only a distro with nothing serving fails the
    /// connect, and the manager's backoff retries that.
    /// </summary>
    private async Task HandleDeployLockContentionAsync(
        string? embeddedDir, string? localHash, string targetRid, bool useFd,
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new ConnectionProgress("wsl:deploy",
            "Another window is deploying to this distro — waiting"));

        var again = await ProbeWslAsync(ct).ConfigureAwait(false);
        var revised = Utilities.ServerDeployment.Evaluate(
            embeddedDir, localHash, useFd ? again.VersionFd : again.VersionSc,
            again.SocketRunning, again.DaemonProcessAlive);

        if (revised.IsNoOp || again.SocketRunning)
        {
            DiagnosticLog.Log(
                $"Deploy lock in {Host} is held elsewhere and a daemon is serving — attaching to it");
            return;
        }

        throw new InvalidOperationException(
            $"Another deploy is in progress in {Host} and no session server is running yet.");
    }

    /// <summary>
    /// Single WSL call that probes the environment and returns all bootstrap-relevant info.
    /// </summary>
    private async Task<ProbeResult> ProbeWslAsync(CancellationToken ct)
    {
        var output = await RunWslAsync(ProbeScript, ct, ProbeTimeoutMs, "probe");
        return ParseProbeResult(output);
    }

    /// <summary>
    /// The bootstrap probe, as a testable constant: it must stay survivable (see
    /// <see cref="RemoteConnectionBase.RemoteProbePrologue"/>) and must never spell the daemon's
    /// own file names, so a <c>pkill</c> aimed at the daemon cannot reach the probe asking about it.
    /// </summary>
    internal static string ProbeScript =>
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
        // The binary names come from $_SRV/$_DLL (RemoteProbePrologue) rather than being
        // spelled here: written out, they put "BeagleTerm.SessionServer.dll" in this probe's
        // own /proc cmdline, and any `pkill -f BeagleTerm.SessionServer` — the E2E suite's
        // daemon reset, or a person clearing a stuck daemon — then killed the probe too.
        $"{{ test -f ~/{ServerDirName}/\"$_SRV\" || test -f ~/{ServerDirName}/\"$_DLL\"; }} && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
        RemoteSocketPathPrologue + "; " +
        RemoteStaleSocketCleanupScript + "; " +
        // Reports the daemon's state; it does not act on it. The kill that used to live here
        // ended a process this same line had just proved alive — before Evaluate ran, so no
        // confirmation could ever apply to it.
        RemoteSocketStateScript +
        RemoteProbeEpilogue;

    internal static ProbeResult ParseProbeResult(string output)
    {
        string dotnetVersion = "MISSING", shell = "bash";
        string? dotnetPath = null, setsidPath = null, versionSc = null, versionFd = null;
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
            socketRunning, binaryExists, daemonProcessAlive);
    }

    /// <summary>
    /// Builds the daemon launch snippet: clear old log, daemonize the server binary,
    /// then block in-shell until the socket binds (or the daemon is confirmed dead).
    /// Uses setsid (probed full path) so the daemon outlives the launching WSL session.
    /// Falls back to nohup + SIGTERM trap when setsid is unavailable.
    /// </summary>
    /// <remarks>
    /// The in-shell socket wait is load-bearing, not an optimization. wsl.exe spins up
    /// the WSL2 instance for this call, and WSL2 tears the instance down shortly after
    /// the launching process exits. dotnet's cold start (~1-3s) is slower than that
    /// teardown, so if the shell returned immediately after backgrounding the daemon
    /// (as it did before — relying on .NET-side polling in <see cref="PollForSocketAsync"/>),
    /// the instance — and the setsid'd daemon with it — was killed before the socket
    /// bound. setsid creates a new session but does not keep the instance alive. The
    /// symptom was an empty daemon log and "process exited before socket was ready",
    /// most reliably on restore (cold instance, no other WSL activity to keep it up).
    /// Blocking here keeps a live WSL process around through startup; once the socket is
    /// bound the daemon is self-sustaining and survives subsequent wsl.exe exits.
    /// </remarks>
    private string BuildInvokeDaemon(string dotnet)
    {
        // Try setsid first (preferred: creates new session, immune to SIGHUP and SIGTERM).
        // Use probed full path (e.g. /usr/bin/setsid) to survive minimal PATH environments.
        // Fall back to: subshell that ignores SIGTERM+SIGHUP via trap, then nohup for SIGHUP.
        // Probed paths are quoted: they came back from the host, and an unquoted interpolation
        // into a shell string is a command-injection seam however unlikely the value.
        var setsid = PosixShell.Quote(_setsidPath);
        string daemonCmd = _useFdInvocation
            ? $"{PosixShell.Quote(dotnet)} {ServerDllPath} --daemon"
            : $"{ServerPath} --daemon";
        var expectedFile = _useFdInvocation ? ServerDllName : ServerBinaryName;

        return $"rm -f \"{DaemonLogPath}\"; " +
               RemoteSocketPathPrologue + "; " +
               $"if command -v {setsid} > /dev/null 2>&1; then " +
               $"  {setsid} {daemonCmd} < /dev/null >> \"{DaemonLogPath}\" 2>&1 &" +
               $" else " +
               $"  (trap '' TERM HUP; nohup {daemonCmd} < /dev/null >> \"{DaemonLogPath}\" 2>&1 &); " +
               $"fi; " +
               // Block until the socket binds (keeps the WSL2 instance alive through cold
               // start), breaking early if the daemon process is confirmed gone so a real
               // startup crash surfaces promptly via the .NET-side log read rather than
               // stalling the full wait budget. The /proc scan mirrors BuildSocketPollScript
               // and is setsid-fork tolerant (matches by cmdline, not the launch PID).
               $"_EXP=\"$(cd ~ && pwd)/{ServerDirName}/{expectedFile}\"; " +
               "_i=0; _ng=0; " +
               $"while [ $_i -lt {DaemonSocketWaitIterations} ]; do " +
               "  [ -S \"$SOCK\" ] && break; " +
               // Throttle the liveness scan to ~1s (every 4th 250ms tick) to keep it cheap.
               "  if [ $((_i % 4)) -eq 0 ]; then " +
               "    _alive=0; " +
               "    for _p in /proc/[0-9]*; do " +
               "      [ -r \"$_p/cmdline\" ] || continue; " +
               "      _c=$(tr '\\000' ' ' < \"$_p/cmdline\" 2>/dev/null || true); " +
               "      printf '%s' \"$_c\" | grep -F -- \"$_EXP\" >/dev/null 2>&1 || continue; " +
               "      printf '%s' \"$_c\" | grep -F -- ' --daemon' >/dev/null 2>&1 || continue; " +
               "      _alive=1; break; " +
               "    done; " +
               "    if [ $_alive = 1 ]; then _ng=0; else _ng=$((_ng+1)); fi; " +
               // ~5 consecutive absent scans (~5s) ⇒ daemon crashed during startup; stop.
               "    [ $_ng -ge 5 ] && break; " +
               "  fi; " +
               "  _i=$((_i+1)); sleep 0.25; " +
               "done";
    }

    /// <summary>
    /// The deploy step that replaces <c>~/.beagle-term</c> with the payload in
    /// <paramref name="tarPath"/> (a Windows path, translated inside the distro by
    /// <c>wslpath</c>).
    ///
    /// <para>Two things are load-bearing. The path is <see cref="PosixShell.Quote"/>d — a Windows
    /// user name or temp dir with an apostrophe (<c>C:\Users\O'Brien\...</c>) used to end the
    /// hand-written <c>'...'</c> early. And the whole step is ONE <c>&amp;&amp;</c> chain that
    /// starts at the translation: <c>_TAR=$(wslpath ...); rm -rf ~/.beagle-term</c> went on to
    /// wipe the working install whenever <c>wslpath</c> failed, and the old
    /// <c>[ -f X ] &amp;&amp; mv ... || true &amp;&amp; ...</c> precedence let an early failure
    /// fall through the <c>|| true</c> and still write the NEW version hash over the OLD install.
    /// Any failure now exits non-zero — which <c>RunWslAsync</c> reports as a failed deploy
    /// stage — and nothing after it runs.</para>
    /// </summary>
    internal static string BuildExtractScript(string tarPath, string? localHash, string versionFile)
    {
        var tar = PosixShell.Quote(tarPath.Replace('\\', '/'));
        var dir = $"~/{ServerDirName}";
        return
            $"{{ _TAR=$(wslpath {tar}) && [ -n \"$_TAR\" ] && [ -f \"$_TAR\" ] && " +
            $"rm -rf {dir} && " +
            $"mkdir -p {dir} && " +
            $"tar xzf \"$_TAR\" -C {dir} && " +
            $"{{ if [ -f {dir}/BeagleTerm.SessionServer ]; then mv {dir}/BeagleTerm.SessionServer {dir}/{ServerBinaryName}; fi; }} && " +
            $"chmod +x {dir}/{ServerBinaryName} && " +
            $"rm -f {dir}/*.pdb && " +
            // Temp + rename, as WorkspaceConnection.BuildExtractScript does: atomic, and it
            // replaces a marker the user cannot write in place since only the directory must be
            // writable. (versionFile stays unquoted: it is `~/…` and the tilde must expand.)
            $"echo {PosixShell.Quote(localHash ?? string.Empty)} > {versionFile}.tmp && " +
            $"mv -f {versionFile}.tmp {versionFile}; }} " +
            "|| { echo 'beagle-term: deploying the session server failed' >&2; exit 1; }";
    }

    /// <summary>
    /// Single WSL call that conditionally deploys and/or starts the daemon.
    /// </summary>
    private async Task DeployAndStartDaemonAsync(
        bool deploy, bool startDaemon, string? tarPath, string? localHash,
        bool useFd, CancellationToken ct)
    {
        var dotnet = _dotnetPath ?? "dotnet";
        var invokeDaemon = BuildInvokeDaemon(dotnet);
        var versionFile = $"~/{ServerDirName}/" + (useFd ? ".version-fd" : ".version");

        var parts = new List<string>();

        // Socket path setup (needed for both deploy kill and daemon start)
        parts.Add(RemoteSocketPathPrologue);

        if (deploy && tarPath is not null)
        {
            // Kill existing daemon via PID file (not pkill -f — pkill -f inside a sh -c
            // script that also contains the daemon binary name in the invokeDaemon string
            // would match the deploying shell itself and kill it mid-script).
            parts.Add(
                KillDaemonByPidFileScript);

            parts.Add(BuildExtractScript(tarPath, localHash, versionFile));

            // Remove any stale PSGallery PsBash install — the version-matched module
            // ships embedded in the session server and is imported by path at runspace
            // init. A leftover gallery 0.1.0 shadows it and breaks ls/cat/etc.
            parts.Add(Utilities.PsBashDeployment.GetCleanupScript());
        }

        if (startDaemon)
        {
            // invokeDaemon backgrounds the daemon and then blocks in-shell until the
            // socket binds — this keeps the WSL2 instance alive through dotnet's cold
            // start (see BuildInvokeDaemon remarks). The follow-up PollForSocketAsync
            // verifies the bind from .NET and stays cancellation-responsive.
            parts.Add(invokeDaemon);
        }

        // Kill orphan daemons (no PID file) in a SEPARATE RunWslAsync call, executed
        // before the main deploy/start script below. This avoids the pkill self-kill bug:
        // if pkill ran inside the same sh -c script as invokeDaemon, pkill -f would match
        // the deploying shell's own cmdline (which contains the daemon binary name as part
        // of the invokeDaemon string) and kill the shell mid-deploy. Running pkill in its
        // own isolated sh -c ensures the process cmdline scanned by pkill contains no
        // daemon binary references, so only actual daemon processes are killed.
        if (deploy)
        {
            await RunWslAsync(
                "pkill -f '[w]orkspace-server --daemon' 2>/dev/null; " +
                "pkill -f '[S]essionServer.dll --daemon' 2>/dev/null; " +
                "sleep 0.3; exit 0",
                ct, DeployTimeoutMs, "deploy");
        }

        // If both deploy and daemon-start are needed, split into two staged calls so each
        // phase gets its own timeout and the error message names the failing stage.
        if (startDaemon && parts.Count > 0)
        {
            // Separate the daemon-start snippet (always the last element when startDaemon=true)
            // from the deploy snippets so deploy and daemon-start have independent timeouts.
            var daemonStartIndex = parts.Count - 1; // startDaemon adds the last part
            var deployParts = parts.Take(daemonStartIndex).ToList();
            var daemonPart = parts[daemonStartIndex];

            if (deployParts.Count > 0)
                await RunWslAsync(string.Join("; ", deployParts), ct, DeployTimeoutMs, "deploy");

            // Launch daemon (exits immediately), then poll for socket in .NET so the
            // CancellationToken can interrupt the wait at any point.
            using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            daemonCts.CancelAfter(DaemonStartTimeoutMs);
            await RunWslAsync(daemonPart, daemonCts.Token, DaemonStartTimeoutMs, "daemon-start");
            await PollForSocketAsync(daemonCts.Token, ct);
        }
        else
        {
            // Only deploy (no daemon start) or only daemon start — single timed call.
            if (startDaemon)
            {
                using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                daemonCts.CancelAfter(DaemonStartTimeoutMs);
                await RunWslAsync(string.Join("; ", parts), daemonCts.Token, DaemonStartTimeoutMs, "daemon-start");
                await PollForSocketAsync(daemonCts.Token, ct);
            }
            else
            {
                await RunWslAsync(string.Join("; ", parts), ct, DeployTimeoutMs, "deploy");
            }
        }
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
        var dotnet = _dotnetPath ?? "dotnet";
        var invokeDaemon = BuildInvokeDaemon(dotnet);

        // Kill existing daemon, start fresh one. invokeDaemon blocks in-shell until the
        // socket binds so the WSL2 instance survives dotnet's cold start (see
        // BuildInvokeDaemon remarks); PollForSocketAsync then verifies from .NET and
        // stays cancellation-aware.
        using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        daemonCts.CancelAfter(DaemonStartTimeoutMs);
        await RunWslAsync(
            RemoteSocketPathPrologue + "; " +
            KillDaemonByPidFileScript + "; " +
            $"{invokeDaemon}",
            daemonCts.Token, DaemonStartTimeoutMs, "daemon-start");
        await PollForSocketAsync(daemonCts.Token, ct);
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
            "_PID=$(cat \"${SOCK%.sock}.pid\" 2>/dev/null); " +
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
            "[ -r \"$_P/cmdline\" ] || continue; " +
            "_CMD=$(tr '\\000' ' ' < \"$_P/cmdline\" 2>/dev/null || true); " +
            "printf '%s' \"$_CMD\" | grep -F -- \"$_EXPECTED\" >/dev/null 2>&1 || continue; " +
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
                FileName = "wsl.exe",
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
        var dotnet = _dotnetPath ?? "dotnet";
        var attachCmd = _useFdInvocation
            ? $"exec {PosixShell.Quote(dotnet)} {ServerDllPath} --attach"
            : $"exec {ServerPath} --attach";
        _bridgeProcess.StartInfo.ArgumentList.Add(attachCmd);

        _bridgeProcess.Start();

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
    private async Task<string> RunWslAsync(string commandText, CancellationToken ct,
        int timeoutMs, string stage)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var psi = new ProcessStartInfo
        {
            FileName = "wsl.exe",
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

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start wsl.exe");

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
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutBuffer, timeoutCts.Token);
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderrBuffer, timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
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
                throw new InvalidOperationException(
                    $"WSL command failed (exit {process.ExitCode}): {detail}");
            }

            return stdout;
        }).ConfigureAwait(false);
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
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }

            if (ct.IsCancellationRequested) throw;

            throw new TimeoutException(
                $"WSL bootstrap timed out during {stage} stage after {timeoutMs / 1000}s");
        }
    }

    private void CleanupProcess()
    {
        TeardownBridge();

        if (_bridgeProcess is not null)
        {
            try
            {
                if (!_bridgeProcess.HasExited)
                    _bridgeProcess.Kill();
            }
            catch { }
            _bridgeProcess.Dispose();
            _bridgeProcess = null;
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _state = WslConnectionState.Disconnected;
        CleanupProcess();
    }
}
