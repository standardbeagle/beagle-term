using System.Text;
using BeagleTerm.Utilities;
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
public sealed class WorkspaceConnection : RemoteConnectionBase, ITreeUploader, ITreeDownloader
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
                var drain = DrainAsync(process, deadline.Token);
                try
                {
                    TreeUploadResult result;
                    var stdin = process.StandardInputStream;
                    try
                    {
                        result = await TarTreeStreamer.WriteAsync(localPaths, stdin, progress, deadline.Token,
                            onBytesWritten: deadline.Touch);
                    }
                    catch
                    {
                        // A local failure (an item vanished, a read error, a cancel) closes the
                        // CHANNEL rather than sending EOF: the host must see the stream cut, never
                        // an ending it could take for a whole tree. Its trap discards the staging.
                        process.Dispose();
                        throw;
                    }
                    await stdin.DisposeAsync(); // EOF: the tree is complete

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
                catch
                {
                    // The drain was left unawaited on every failure, and a closed channel faults it.
                    drain.ObserveFault();
                    throw;
                }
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
    /// An SSH host cannot see this disk, so the folder travels as one gzip tar on the connection the
    /// session already holds: a measure script first (existence, entries, bytes — checked against the
    /// bounds and the free space here before a byte moves), then <c>tar czf - .</c> streamed straight
    /// into <see cref="SafeTarExtractor"/>, which writes the staging directory and trusts no entry.
    /// Symbolic links are never created on this side; they are reported in the result.
    /// </summary>
    /// <remarks>
    /// Under a <see cref="SilenceDeadline"/> like the upload: every entry and every block that arrives
    /// restarts it, so a large folder that keeps moving is never cut off, while a host that stops
    /// sending fails after <see cref="TreeUploadSilenceTimeout"/>. Cancelling disposes the channel,
    /// which is what stops the remote tar.
    /// </remarks>
    public async Task<TreeDownloadResult> DownloadTreeAsync(
        string remotePath, TreeDownloadTarget target,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException(NotConnectedMessage);
        using var deadline = new SilenceDeadline(TreeUploadSilenceTimeout, ct);
        try
        {
            TreeDownloadEstimate estimate;
            using (var measure = await client.ExecuteAsync(SshTreeDownloadCommand.BuildMeasure(remotePath), deadline.Token))
            {
                // Read as it arrives: the host says WAIT while it counts, and each word restarts the deadline.
                using var said = new MemoryStream();
                var stream = new SshProcessStream(measure);
                var block = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(block, deadline.Token)) > 0)
                {
                    deadline.Touch();
                    said.Write(block, 0, read);
                    if (said.Length > MaxMeasureOutput) throw new TreeDownloadException(TreeDownloadFailure.HostFailed);
                }
                estimate = TreeMeasureScript.Parse(Encoding.UTF8.GetString(said.GetBuffer(), 0, (int)said.Length));
            }
            target.Admit(estimate);
            progress?.Report(new TreeDownloadProgress(0, estimate.Bytes, 0, null));
            deadline.Touch();

            var process = await client.ExecuteAsync(SshTreeDownloadCommand.Build(remotePath), deadline.Token);
            using (process)
            using (deadline.Token.Register(static p => ((RemoteProcess)p!).Dispose(), process))
            {
                var stderr = new StringBuilder();
                var stream = new SshProcessStream(process, captureStderr: stderr);
                var result = await SafeTarExtractor.ExtractAsync(stream, target, estimate.Bytes, progress,
                    deadline.Token, onActivity: deadline.Touch);
                // The archive's end-of-archive blocks are in; tar pads its last record and gzip adds a
                // trailer. Read to EOF (bounded: anything more is not tar's padding), then the exit
                // status, which proves the host's tar finished rather than the channel being cut.
                deadline.Rearm(TimeSpan.FromSeconds(30));
                var tail = new byte[64 * 1024];
                long trailing = 0;
                int n;
                while ((n = await stream.ReadAsync(tail, deadline.Token)) > 0)
                {
                    trailing += n;
                    if (trailing > 1024 * 1024) throw new TreeDownloadException(TreeDownloadFailure.Damaged);
                }
                var exitCode = await process.GetExitCodeAsync(deadline.Token);
                if (exitCode == 1 && stderr.ToString().Contains("changed as we read", StringComparison.Ordinal))
                {
                    // GNU tar: "some files differ" (a file changed as it was read). The archive is whole; the result names them.
                    result = result.WithChanged(stderr.ToString());
                    Log($"{Host}: tree download: tar exited 1: {stderr.ToString().Trim()}");
                }
                else if (exitCode != 0)
                {
                    Log($"{Host}: tree download: tar exited {exitCode}: {stderr.ToString().Trim()}");
                    throw new TreeDownloadException(TreeDownloadFailure.ReadFailed);
                }
                return result;
            }
        }
        catch (Exception ex) when (deadline.Expired)
        {
            Log($"{Host}: tree download made no progress for {deadline.Silence.TotalSeconds:0}s; channel closed");
            throw new ConnectionFailedException(ConnectionFailureReason.Timeout,
                detail: $"folder download from {Host} made no progress for {deadline.Silence.TotalSeconds:0}s",
                inner: ex, stage: "download", host: Host);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not TreeDownloadException
                                       and not ConnectionFailedException and not InvalidOperationException)
        {
            Log($"{Host}: tree download failed: {ex.GetType().Name}: {ex.Message}");
            throw new TreeDownloadException(TreeDownloadFailure.HostFailed, inner: ex);
        }
    }

    /// <summary>The measure script says a few words and one WAIT every ten seconds; this much is days of them.</summary>
    private const int MaxMeasureOutput = 256 * 1024;

    /// <summary>
    /// Reads both streams to the end of a process that may be DISPOSED meanwhile (a deadline or a
    /// failed write closes the channel). Not <c>ReadToEndAsStringAsync</c>: its buffers come from the
    /// shared pool and <c>Dispose</c> returns them under the read (Tmds.Ssh 0.90.2), so the next
    /// renter would share them. This overload owns its buffer for the length of the read.
    /// </summary>
    private static async Task<(string Stdout, string Stderr)> DrainAsync(RemoteProcess process, CancellationToken ct)
    {
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        await process.ReadToEndAsync(stdout, stderr, ct);
        return (Encoding.UTF8.GetString(stdout.GetBuffer(), 0, (int)stdout.Length),
            Encoding.UTF8.GetString(stderr.GetBuffer(), 0, (int)stderr.Length));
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

    // Per instance (RemoteHostLayout): the default instance's are the historical ~/.beagle-term/….
    private static string RemoteServerDir => RemoteServerDirName;
    private const string RemoteServerBinary = "workspace-server";
    private const string RemoteServerDll = "BeagleTerm.SessionServer.dll";
    private static string RemoteServerPath => $"~/{RemoteServerDir}/{RemoteServerBinary}";

    /// <summary>
    /// The prefix uploads had when they went INTO the install directory; the staged deploy sweeps
    /// any a build before it left there (<see cref="StagedDeploy.LegacyUploadPrefix"/>).
    /// </summary>
    internal const string UploadNamePrefix = StagedDeploy.LegacyUploadPrefix;

    /// <summary>
    /// The payload upload's file name, unique to one lock owner, BESIDE the install directory
    /// (<see cref="RemoteHostLayout.UploadFileName"/>). It was one fixed name for every deployer: a
    /// contender that judged a slow upload's lock stale wrote its own payload into the very file
    /// the first was still uploading and about to unpack. It went inside the install directory
    /// until the upgrade became staged, and the install is now renamed aside whole.
    /// </summary>
    internal static string UploadFileName(DeployLockOwner owner) =>
        RemoteHostLayout.Current.UploadFileName(owner.Token);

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
    /// Timeout for the stage-and-verify exec of an upgrade (<see cref="StagedDeploy.PrepareScript"/>):
    /// unpacking the payload beside the install and running its <c>--version</c> (itself capped at
    /// <see cref="StagedDeploy.VersionCheckSeconds"/>). Nothing running is touched in it, so running
    /// out of time costs the upgrade, never the working server.
    /// </summary>
    private const int StageTimeoutMs = 60_000;

    /// <summary>
    /// The same for an archive of only the changed files, which also copies and hashes the whole payload. Longer, because
    /// running out of time here is not answered with the whole archive (the script may still be working in the staging
    /// directory), so a slow host must not run out of it on every connect.
    /// </summary>
    private const int ChangedStageTimeoutMs = 3 * StageTimeoutMs;

    /// <summary>Timeout for the free-space preflight that runs before anything is uploaded.</summary>
    private const int PreflightTimeoutMs = 15_000;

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
    /// The prompt that can offer "Remember this password" and report the choice
    /// (<see cref="CredentialPromptService.CreateQuestionProvider"/>). Null: no remembering.
    /// </summary>
    internal Func<CredentialQuestion, CancellationToken, Task<CredentialAnswer>>? QuestionProvider { get; set; }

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

    public override string? HostLabel => _config.HostLabel;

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
    /// Opens a duplex stream to <paramref name="remoteHost"/>:<paramref name="remotePort"/> as the
    /// host sees it. Used by auto port-forwarding to tunnel a locally-bound socket through to a
    /// service listening on the remote host's loopback ("localhost": the service binds the remote's
    /// own loopback / wildcard). Half-close the result with <see cref="ShutdownForwardedWrite"/>.
    ///
    /// <para>
    /// An SSH <c>direct-tcpip</c> channel first. A host whose sshd says <c>AllowTcpForwarding no</c>
    /// refuses that channel while still running exec channels, and every forwarded port on it — a
    /// dev server, a CLI's sign-in callback on localhost — used to fail with nothing logged. So a
    /// refused channel falls back to running <c>workspace-server --tcp-relay</c> over an exec channel,
    /// which reaches the same loopback port; once the relay has worked where the channel failed,
    /// this connection goes straight to the relay. The sshd setting is the host owner's, and is
    /// never changed.
    /// </para>
    /// </summary>
    public async Task<Stream> OpenForwardedStreamAsync(string remoteHost, int remotePort,
        CancellationToken ct = default)
    {
        var client = _client ?? throw new InvalidOperationException(
            $"SSH client for {Host} is not connected; cannot open forwarded stream");

        // The relay reaches this host's loopback and nothing else, so only a loopback target can use it.
        if (!IsLoopbackName(remoteHost))
            return await client.OpenTcpConnectionAsync(remoteHost, remotePort, ct);
        if (Volatile.Read(ref _tcpForwardingRefused) != 0)
            return await OpenRelayStreamAsync(client, remotePort, ct);

        SshException channelFailure;
        try
        {
            return await client.OpenTcpConnectionAsync(remoteHost, remotePort, ct);
        }
        catch (SshException ex) when (ex is not SshConnectionException && !ct.IsCancellationRequested)
        {
            channelFailure = ex;
        }

        Stream relay;
        try
        {
            relay = await OpenRelayStreamAsync(client, remotePort, ct);
        }
        catch (ForwardRelayException relayFailure) when (relayFailure.Unsupported)
        {
            // An older server on the host has no relay mode: the channel's own refusal is the answer.
            throw new IOException(
                $"{Host} refused a forwarding channel to port {remotePort} ({channelFailure.Message}), " +
                "and its session server is too old to relay instead", channelFailure);
        }

        if (Interlocked.Exchange(ref _tcpForwardingRefused, 1) == 0)
            Log($"{Host}: the SSH server refused a forwarding channel ({channelFailure.Message}); " +
                "forwarding through the session server's relay instead (sshd AllowTcpForwarding is likely off)");
        return relay;
    }

    /// <summary>Sends EOF on a stream <see cref="OpenForwardedStreamAsync"/> returned.</summary>
    public static void ShutdownForwardedWrite(Stream forwarded)
    {
        switch (forwarded)
        {
            case SshDataStream channel: channel.WriteEof(); break;
            case DuplexStream relay: relay.ShutdownWrite(); break;
        }
    }

    private int _tcpForwardingRefused;

    private static bool IsLoopbackName(string host)
        => host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    /// <summary>
    /// Runs <c>--tcp-relay &lt;port&gt;</c> on the host over an exec channel and reads its greeting.
    /// Throws <see cref="ForwardRelayException"/> naming what the relay said (or that it said
    /// nothing, the mark of a server without the mode).
    /// </summary>
    private async Task<Stream> OpenRelayStreamAsync(SshClient client, int remotePort, CancellationToken ct)
    {
        var command = RemoteHostLayout.FromNeutralDirectory(
            $"exec {RemoteHostLayout.Current.WithInstance(RemoteServerCommand)} " +
            $"{TcpRelayHandshake.Mode} {remotePort.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        RemoteProcess? process = await client.ExecuteAsync(command, ct);
        Stream? stdout = null;
        try
        {
            // Only WriteAsync(ReadOnlyMemory<byte>) and WriteEof may be used beside ReadAsStream
            // (Tmds.Ssh's read/write access modes; see StartBridgeAsync).
            stdout = process!.ReadAsStream(StderrHandler.Ignore);
            string? greeting;
            using (var greetingTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                greetingTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                greeting = await TcpRelayHandshake.ReadLineAsync(stdout, greetingTimeout.Token);
            }

            if (greeting == TcpRelayHandshake.Connected)
            {
                var opened = process!;
                var stream = new DuplexStream(stdout,
                    (bytes, token) => opened.WriteAsync(bytes, token),
                    () => opened.WriteEof(),
                    opened);
                stdout = null;
                process = null;
                return stream;
            }

            if (greeting is not null && greeting.StartsWith(TcpRelayHandshake.FailedPrefix, StringComparison.Ordinal))
                throw new ForwardRelayException(greeting[TcpRelayHandshake.FailedPrefix.Length..], unsupported: false);
            throw new ForwardRelayException($"the session server on {Host} cannot relay a forward", unsupported: true);
        }
        finally
        {
            stdout?.Dispose();
            process?.Dispose();
        }
    }

    /// <summary>The <c>--tcp-relay</c> fallback did not connect; <see cref="Unsupported"/> when the host's server lacks the mode.</summary>
    public sealed class ForwardRelayException(string message, bool unsupported) : IOException(message)
    {
        public bool Unsupported { get; } = unsupported;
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
            // An attach-only connect never asks anyone: a key that needs a passphrase, or a host that
            // wants a password, fails the auth (AuthFailed) instead of putting a question anywhere.
            var prompter = AttachOnly ? null : CredentialPrompter.Create(
                PasswordProvider, CancellablePasswordProvider, CredentialPromptTimeoutMs,
                sshConnectDeadline, ConnectDeadline);
            // A remembered login password (SshLoginPasswords): offered on the password prompt only
            // when the dialog can say whether it was ticked, and saved only after the login works.
            var loginPasswords = prompter is not null && QuestionProvider is not null
                ? SshLoginPasswords.SessionFor(_config.ConnectionKey)
                : null;
            if (prompter is not null)
            {
                prompter.QuestionProvider = QuestionProvider;
                prompter.LoginPasswords = loginPasswords;
            }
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
            // Logged in: the password the person asked to remember was the one that worked.
            if (loginPasswords is not null)
                await loginPasswords.CommitAsync(ct).ConfigureAwait(false);

            phase = "bootstrap";
            await RunBootstrapSequenceAsync(progress, ct);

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
        catch (Exception ex) when (WrapWithPhaseContext(ex, phase, out var wrapped, Host, _hostKeyGate?.RefusalHint()))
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
        string? host = null, string? hostKeyHint = null)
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

        // A server that refused a newer build's database is not a generic start failure: the fix
        // is updating this app, and Replace (which starts this same build) cannot help.
        if (ConnectionFailedException.ServerData(ex, stage: phase, host: host) is { } newer)
        {
            wrapped = newer;
            return true;
        }

        // A config this client cannot apply is not an unreachable host: say what to change.
        if (DescribeUnsupportedConfig(ex) is { } config)
        {
            wrapped = ConnectionFailedException.SshConfigUnsupported(
                config.Directive, config.File, ex, stage: phase, host: host);
            return true;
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
            inner: ex, stage: phase, host: host,
            hint: reason switch
            {
                ConnectionFailureReason.AuthFailed => SshAuthOutcome.DescribeWithAdvice(ex),
                ConnectionFailureReason.HostKeyNotTrusted => hostKeyHint,
                _ => null,
            });
        return true;
    }

    /// <summary>
    /// Recognises a failure that is the SSH CONFIG's, not the host's: what
    /// <see cref="SshConfigPreprocessor"/> refused, or Tmds.Ssh's own "Unsupported …: X" (a
    /// <see cref="NotImplementedException"/> / <see cref="NotSupportedException"/> from its config
    /// parser, which surfaces wrapped in a connect failure). Returns the directive and, when it
    /// can be found in the config files this connect read, the file that uses it.
    /// </summary>
    internal static (string Directive, string? File)? DescribeUnsupportedConfig(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is SshConfigException config)
                return (config.Directive, config.File);

            if (e is NotImplementedException or NotSupportedException
                && System.Text.RegularExpressions.Regex.Match(e.Message, @"^Unsupported [^:]*:\s*(\S+)") is { Success: true } m)
            {
                var directive = m.Groups[1].Value.Trim('\'', '"', '.');
                return (directive, SshConfigPreprocessor.LocateDirective(SshSettingsBuilder.ConfigFilePaths(), directive));
            }
        }
        return null;
    }

    /// <summary>
    /// What an SSH connect's failure was, when its cause says so precisely: the socket's own error (refused, name not
    /// found, network or host unreachable) or a host key this computer does not trust. Every one of these used to
    /// read "the host could not be reached", which sends the user to check a VPN for a typo'd host name or a
    /// stopped sshd. Null when the cause is not one of them.
    /// </summary>
    internal static ConnectionFailureReason? ClassifySshConnect(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException socket)
            {
                switch (socket.SocketErrorCode)
                {
                    case System.Net.Sockets.SocketError.ConnectionRefused:
                        return ConnectionFailureReason.ConnectionRefused;
                    case System.Net.Sockets.SocketError.HostNotFound:
                    case System.Net.Sockets.SocketError.NoData:
                    case System.Net.Sockets.SocketError.TryAgain:
                        return ConnectionFailureReason.HostNotFound;
                    case System.Net.Sockets.SocketError.NetworkUnreachable:
                    case System.Net.Sockets.SocketError.HostUnreachable:
                    case System.Net.Sockets.SocketError.NetworkDown:
                    case System.Net.Sockets.SocketError.TimedOut:
                        return ConnectionFailureReason.HostUnreachable;
                }
            }
            var msg = e.Message;
            if (msg.Contains("is not trusted", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("host key", StringComparison.OrdinalIgnoreCase)
                   && (msg.Contains("changed", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("mismatch", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("revoked", StringComparison.OrdinalIgnoreCase))
                || e.GetType().GetProperty("Reason")?.GetValue(e)?.ToString() == "UntrustedPeer")
                return ConnectionFailureReason.HostKeyNotTrusted;
        }
        return null;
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
            if (ClassifySshConnect(ex) is { } specific) return specific;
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

    private Task<SshClient> CreateSshClientAsync(CredentialPrompter? prompter, CancellationToken ct,
        SshTcpConnectWatch? tcpWatch = null)
    {
        _hostKeyGate = SshSettingsBuilder.HostKeyGateFor(_config);
        return SshSettingsBuilder.CreateClientAsync(_config, prompter, ct, tcpWatch, _hostKeyGate);
    }

    /// <summary>The host-key decision of the latest client built; names a refused key in the failure.</summary>
    private HostKeyGate? _hostKeyGate;

    /// <summary>What a failure adds after its reason: the login outcome with advice, or the refused host key.</summary>
    private string? HintFor(ConnectionFailureReason reason, Exception ex) => reason switch
    {
        ConnectionFailureReason.AuthFailed => SshAuthOutcome.DescribeWithAdvice(ex),
        ConnectionFailureReason.HostKeyNotTrusted => _hostKeyGate?.RefusalHint(),
        _ => null,
    };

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
        bool DaemonProcessAlive = false,
        Utilities.EarlyBuildMark? EarlyBuild = null);

    // --- The bootstrap: RemoteConnectionBase.RunBootstrapSequenceAsync, with SSH's hooks ---
    //
    // Call 1 — probe: arch, dotnet, home, versions, socket status. Then, only if deploying, an
    // SFTP upload of the pre-built tar; call 2 — deploy + start in one exec, only if needed.

    // The remote home the probe reported; the payload is uploaded and extracted under it.
    private string _remoteHome = "~";

    /// <summary>
    /// Where the payload tarball goes on the host: under the home the probe reported, which must
    /// be absolute. The probe reports "" when it read no HOME, and the path became
    /// <c>/&lt;file&gt;</c> — an upload into the filesystem root, failing as a permissions error that
    /// named the wrong problem (or, as root, littering <c>/</c>). The path is quoted on the host,
    /// so a <c>~</c> would be a literal directory named "~", not the home either.
    /// </summary>
    internal static string RemoteUploadPath(string home, string fileName)
    {
        if (string.IsNullOrEmpty(home) || home[0] != '/')
            throw new InvalidOperationException(
                $"the host reported no usable home directory ('{home}'), so the server payload has nowhere to go");
        return home.TrimEnd('/') + "/" + fileName;
    }

    private static BootstrapProbe ToBootstrapProbe(SshProbeResult probe) => new(
        MapArchToRid(probe.Arch), probe.DotnetVersion, probe.VersionSc, probe.VersionFd,
        probe.SocketRunning, probe.BinaryExists, probe.DaemonProcessAlive, probe.EarlyBuild);

    private protected override TransportConfig? HostConfig => _config;

    private protected override string DeployStage => "bootstrap:deploy";

    private protected override string HostNoun => "host";

    private protected override async Task<BootstrapProbe> ProbeForBootstrapAsync(
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        Log($"Phase: Probing remote environment on {Host}");
        progress?.Report(new ConnectionProgress("bootstrap:probe", "Probing remote environment..."));
        // Before any script, and first on the connection. cmd does not honour the single quotes our scripts are sent
        // in: it splits them at && and | and runs the pieces. And a Windows sshd answers every later command of a
        // connection with the first one's result (Win32-OpenSSH 10.0, measured on two computers), so a question asked
        // after a failed probe is answered with that failure.
        if (await IsWindowsAsync(ct).ConfigureAwait(false))
            throw SetupNeeded(HostSetup.Windows(HostConfig), "the host answered as Windows before anything was run there", "bootstrap:probe");
        var probe = await RunWithStageTimeoutAsync(ct, ProbeTimeoutMs, "bootstrap:probe",
            c => ProbeSshAsync(c));
        Log($"Phase: Probe complete — arch={probe.Arch}, dotnet={probe.DotnetVersion}, " +
            $"binary={probe.BinaryExists}, socket={probe.SocketRunning}");

        BootstrapProbe bootstrapProbe;
        try { bootstrapProbe = ToBootstrapProbe(probe); }
        catch (PlatformNotSupportedException ex)
        {
            throw SetupNeeded(HostSetup.Architecture(probe.Arch), ex.Message, "bootstrap:probe");
        }
        _remoteRid = bootstrapProbe.Rid;
        _dotnetPath = probe.DotnetPath;
        _remoteHome = probe.Home;
        return bootstrapProbe;
    }

    /// <summary>Whether the host is Windows (<see cref="HostPreflight.WindowsQuestion"/>). A host that cannot be asked is not: its own failure is reported.</summary>
    private async Task<bool> IsWindowsAsync(CancellationToken ct)
    {
        try
        {
            var answer = await RunWithStageTimeoutAsync(ct, ProbeTimeoutMs, "bootstrap:probe", async c =>
            {
                using var process = await _client!.ExecuteAsync(HostPreflight.WindowsQuestion, c).ConfigureAwait(false);
                return (await process.ReadToEndAsStringAsync(readStdout: true, readStderr: false, c).ConfigureAwait(false)).StandardOutput;
            }).ConfigureAwait(false);
            var windows = HostPreflight.AnswersWindows(answer);
            Log($"{Host}: asked which system it runs: {(windows ? "Windows" : "not Windows")} ({answer.Length} characters)");
            return windows;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log($"{Host}: could not ask which system it runs: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private protected override async Task<BootstrapProbe> ReprobeForBootstrapAsync(CancellationToken ct)
        => ToBootstrapProbe(await RunWithStageTimeoutAsync(ct, ProbeTimeoutMs, "bootstrap:probe",
            c => ProbeSshAsync(c)).ConfigureAwait(false));

    // Prefer a smaller framework-dependent build when .NET >= 10 is on the remote PATH — decided
    // by ServerDeployment.SelectEmbeddedServer in the shared sequence.
    private protected override void UseServerFlavor(bool frameworkDependent) => _useFd = frameworkDependent;

    private protected override bool AsksBeforeFirstInstall => true;

    private protected override long? InstallSizeMb(SelectedServer server) =>
        Utilities.ServerDeployment.FindEmbeddedServerTar(server.Rid, server.UseFd) is { } tar
            ? new FileInfo(tar).Length / 1024 / 1024 : null;

    private protected override Exception ServerNotFound(string rid) => new FileNotFoundException(
        $"Workspace server not found at {RemoteServerPath} on {Host} " +
        $"and no embedded server binaries for {rid} found in app directory. " +
        "Run scripts/build.sh && scripts/deploy.sh first.");

    // Budget: the script's own bounded wait plus room for the round trip.
    private protected override async Task<string?> RunHostScriptAsync(string script, CancellationToken ct)
        => await RunWithStageTimeoutAsync(ct, (DeployLockWaitSeconds + 15) * 1000, "bootstrap:deploy",
            c => RunCommandAsync(script, c)).ConfigureAwait(false);

    private protected override async Task RunHostCleanupAsync(string script, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        await RunCommandAsync(script, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the daemon, or — when the decision needs a new payload — runs the staged upgrade
    /// (<see cref="DeployStagedAsync"/>).
    /// </summary>
    private protected override async Task DeployAndStartAsync(DeployStep step, CancellationToken ct)
    {
        if (step.Decision.NeedsDeploy)
        {
            await DeployStagedAsync(step, ct).ConfigureAwait(false);
            return;
        }

        await StopOrphanDaemonsSshAsync(ct).ConfigureAwait(false);
        step.Progress?.Report(new ConnectionProgress(DeployStage, "Starting session daemon..."));
        await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bootstrap:deploy",
            async c =>
            {
                ThrowUnlessDaemonStarted(await RunCommandAsync(RemoteSocketPathPrologue + "; " + BuildDaemonStart(), c));
                return true;
            });
    }

    /// <summary>
    /// The staged upgrade over SSH (<see cref="StagedDeploy"/>), in four execs so each has its own
    /// budget and a failure names its step:
    /// <list type="number">
    ///   <item>preflight — sweep leftovers, check there is room for the upload AND the unpacked payload;</item>
    ///   <item>SFTP upload beside the install, of only the files the host lacks when its install has most of them
    ///     (<see cref="ChangedFilesUpload"/>, after one more exec that asks it), of the whole archive otherwise;</item>
    ///   <item>stage and verify — nothing running is touched;</item>
    ///   <item>swap and start — stop the old daemon, swap by rename (rolled back on failure), start.</item>
    /// </list>
    /// Any failure before the swap leaves the old daemon serving: the connect attaches to it (or
    /// starts the previous install when nothing was running) and the connection reports the failed
    /// upgrade (<see cref="RemoteConnectionBase.RecordFailedUpgrade"/>). A swap that was rolled back
    /// starts the restored install. Only a host left with no runnable install fails the connect.
    /// </summary>
    private async Task DeployStagedAsync(DeployStep step, CancellationToken ct)
    {
        var server = step.Server;
        var layout = RemoteHostLayout.Current;
        var token = step.Lock.Token;
        var remoteTar = RemoteUploadPath(_remoteHome, layout.UploadFileName(token));
        var tarWord = PosixShell.Quote(remoteTar);

        StagedDeploy.SweepLocalTempTars(LocalTempTarPrefix, LogDeploy);

        var (localTar, tempTar) = await ResolveLocalTarAsync(server.EmbeddedDir!, ct).ConfigureAwait(false);
        (string Path, long Unpacked)? changed = null;
        try
        {
            var unpacked = StagedDeploy.MeasureUnpackedBytes(server.EmbeddedDir!);
            var tarBytes = new FileInfo(localTar).Length;

            // 1. Room for the upload and the staged copy, before a byte is sent.
            step.Progress?.Report(new ConnectionProgress(DeployStage, "Checking space for the session server..."));
            var preflight = StagedDeploy.Parse(await RunWithStageTimeoutAsync(ct, PreflightTimeoutMs, "bootstrap:deploy",
                c => RunCommandAsync(StagedDeploy.PreflightScript(layout, token,
                    StagedDeploy.RequiredKb(unpacked, tarBytes), tarWord), c)).ConfigureAwait(false));
            LogReport("preflight", preflight);
            if (!preflight.SpaceOk)
            {
                await KeepPreviousServerAsync(step, preflight.Failed ? preflight : Failure("space", "no report"), ct)
                    .ConfigureAwait(false);
                return;
            }

            // 2 and 3. Upload beside the install, stage and verify: only the files the host lacks when it has most of them,
            // and the whole archive when it does not, or when what it has could not be proven to add up.
            changed = await TryBuildChangedFilesAsync(server, localTar, tarBytes, ct).ConfigureAwait(false);
            StagedDeploy.Report? staged = null;
            if (changed is { } sent)
            {
                staged = await UploadAndStageAsync(step, sent.Path, remoteTar, unpacked + sent.Unpacked, changedOnly: true, ct).ConfigureAwait(false);
                if (staged is null) return;
                if (ChangedFilesUpload.NeedsWholeArchive(staged))
                {
                    LogDeploy($"{Host}: the changed files did not make the new version ({staged.FailedStage ?? "no report"}: {staged.FailedDetail}); sending all of it");
                    staged = null;
                }
            }
            staged ??= await UploadAndStageAsync(step, localTar, remoteTar, unpacked, changedOnly: false, ct).ConfigureAwait(false);
            if (staged is null) return;
            if (!staged.Staged)
            {
                await KeepPreviousServerAsync(step, staged.Failed ? staged : Failure("extract", "no report"), ct)
                    .ConfigureAwait(false);
                return;
            }

            // 4. Swap and start.
            await StopOrphanDaemonsSshAsync(ct).ConfigureAwait(false);
            // A stage of its own: from here on a cancel no longer keeps the server off the host.
            step.Progress?.Report(new ConnectionProgress("bootstrap:start", "Deploying session server..."));
            var result = await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bootstrap:deploy",
                c => RunCommandAsync(BuildSwapAndStartScript(layout, token, tarWord, server.UseFd, BuildDaemonStart(),
                    LiveUpgradeEnabled ? StagedDeploy.LiveUpgradeCommand(layout, server.UseFd, PosixShell.Quote(_dotnetPath ?? "dotnet")) : null,
                    LiveUpgradeOnly), c))
                .ConfigureAwait(false);
            var swapped = StagedDeploy.Parse(result);
            LogReport("swap", swapped);
            if (swapped.Upgraded)
                Log($"Deploy on {Host}: the session server was replaced live; no terminal was stopped");

            if (swapped.Installed)
            {
                ThrowUnlessDaemonStarted(result);
                return;
            }

            var startFailure = DaemonStartFailure(result, DaemonSocketWaitSeconds);
            if (swapped.Rollback == "kept" && startFailure is null)
            {
                RecordFailedUpgrade(server.LocalHash, swapped.UserPhrase(), swapped.LiveUpgradeRefused);
                return;
            }
            throw new ConnectionFailedException(ConnectionFailureReason.DeployFailed,
                detail: $"Staged upgrade on {Host} failed at the swap ({swapped.FailedDetail}; rollback " +
                        $"{swapped.Rollback ?? "unknown"}): {startFailure ?? "no daemon"}",
                stage: "bootstrap:deploy", host: Host, hint: swapped.UserPhrase());
        }
        finally
        {
            DeleteLocalPayload(tempTar);
            DeleteLocalPayload(changed?.Path);
        }
    }

    private static void DeleteLocalPayload(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) { LogDeploy($"could not remove the local payload {Path.GetFileName(path)}: {ex.Message}"); }
    }

    /// <summary>
    /// Steps 2 and 3 of the staged upgrade: upload the archive beside the install, then stage and verify it there. Null when
    /// an exec or the upload itself threw and the previous server was kept (the connect goes on with it); a cancelled connect
    /// and a host with nothing to keep throw.
    /// </summary>
    private async Task<StagedDeploy.Report?> UploadAndStageAsync(DeployStep step, string archive, string remoteTar, long unpacked,
        bool changedOnly, CancellationToken ct)
    {
        var server = step.Server;
        var layout = RemoteHostLayout.Current;
        var token = step.Lock.Token;
        var tarWord = PosixShell.Quote(remoteTar);

        // Named for this lock's owner, so even a deployer that did steal the lock could never write
        // into the file being unpacked here.
        step.Progress?.Report(new ConnectionProgress("bootstrap:upload", "Uploading session server..."));
        try
        {
            await RunUploadWithInactivityTimeoutAsync(ct, ComputeUploadTimeoutMs(),
                async c =>
                {
                    await UploadTarAsync(archive, remoteTar, c.Progress, c.CancellationToken);
                    return true;
                },
                step.Progress);
        }
        catch (Exception ex)
        {
            // A cancelled or failed upload leaves a partial payload of up to ~100 MB; remove
            // it on the cleanup budget, which still works once the connect is cancelled.
            // (The next deploy also sweeps any upload left untouched for ten minutes.)
            await CleanupHostAsync($"rm -f {tarWord}", "a partial upload").ConfigureAwait(false);
            if (ex is OperationCanceledException || ct.IsCancellationRequested) throw;
            LogDeploy($"{Host}: upload failed: {ex}");
            if (!await TryKeepPreviousServerAsync(step, Failure("upload", ex.Message), ct).ConfigureAwait(false))
                throw;
            return null;
        }

        step.Progress?.Report(new ConnectionProgress(DeployStage, "Unpacking session server..."));
        try
        {
            var staged = StagedDeploy.Parse(await RunWithStageTimeoutAsync(ct, changedOnly ? ChangedStageTimeoutMs : StageTimeoutMs, "bootstrap:deploy",
                c => RunCommandAsync(BuildPrepareScript(layout, token, tarWord, server.UseFd, server.LocalHash,
                    StagedDeploy.RequiredKb(unpacked), _dotnetPath, changedOnly), c)).ConfigureAwait(false));
            LogReport("stage", staged);
            return staged;
        }
        catch (Exception ex)
        {
            await CleanupHostAsync(
                $"{StagedDeploy.PathsScript(layout, token)}; rm -rf \"$_ST\"; rm -f {tarWord}",
                "the staging directory and upload").ConfigureAwait(false);
            if (ex is OperationCanceledException || ct.IsCancellationRequested) throw;
            LogDeploy($"{Host}: staging failed: {ex}");
            if (!await TryKeepPreviousServerAsync(step, Failure("extract", ex.Message), ct).ConfigureAwait(false))
                throw;
            return null;
        }
    }

    /// <summary>
    /// A local archive of only the files the host's install lacks (<see cref="ChangedFilesUpload"/>), which the caller deletes,
    /// or null when the whole one must be sent. Never fails the deploy: only a cancelled connect throws.
    /// </summary>
    private async Task<(string Path, long Unpacked)?> TryBuildChangedFilesAsync(SelectedServer server, string localTar, long tarBytes, CancellationToken ct)
    {
        if (server.LocalHash is null) return null;
        var target = Path.Combine(Path.GetTempPath(), $"{LocalTempTarPrefix}{Guid.NewGuid():N}.tar.gz");
        try
        {
            var inventory = ChangedFilesUpload.InventoryScript(RemoteHostLayout.Current,
                Utilities.ServerVersionHash.EnumerateManifestFiles(server.EmbeddedDir!).Select(f => f.Relative));
            if (inventory is not null)
            {
                var have = ChangedFilesUpload.ParseInventory(await RunWithStageTimeoutAsync(ct, PreflightTimeoutMs, "bootstrap:deploy",
                    c => RunCommandAsync(inventory, c)).ConfigureAwait(false));
                if (await ChangedFilesUpload.BuildAsync(localTar, server.LocalHash, have, target, ct).ConfigureAwait(false) is { } built)
                {
                    LogDeploy(FormattableString.Invariant(
                        $"{Host}: sending {built.Sent} changed files, {built.Bytes / 1e6:F1} of {tarBytes / 1e6:F1} MB; {built.Kept} are on the host"));
                    return (target, built.UnpackedBytes);
                }
            }
        }
        catch (Exception ex)
        {
            DeleteLocalPayload(target);
            if (ct.IsCancellationRequested) throw;
            LogDeploy($"{Host}: could not work out the changed files, sending all of them: {ex.Message}");
            return null;
        }
        DeleteLocalPayload(target);
        return null;
    }

    /// <summary>The local temp tars a dev-tree connect builds; swept when a crash left one behind.</summary>
    internal const string LocalTempTarPrefix = "beagle-deploy-";

    /// <summary>The shipped tar, or one built now from the payload directory (dev tree) that the caller deletes.</summary>
    private async Task<(string LocalTar, string? TempTar)> ResolveLocalTarAsync(string embeddedDir, CancellationToken ct)
    {
        var localTar = Utilities.ServerDeployment.FindEmbeddedServerTar(_remoteRid!, _useFd);
        if (localTar is not null) return (localTar, null);

        var tempTar = Path.Combine(Path.GetTempPath(), $"{LocalTempTarPrefix}{Guid.NewGuid():N}.tar.gz");
        try
        {
            await Utilities.ServerDeployment.CreateTarGzAsync(embeddedDir, tempTar, ct);
        }
        catch
        {
            try { File.Delete(tempTar); } catch (Exception ex) { LogDeploy($"could not remove a partial local payload: {ex.Message}"); }
            throw;
        }
        return (tempTar, tempTar);
    }

    /// <summary>A failure the GUI observed itself (an exec that threw), in the scripts' report shape.</summary>
    private static StagedDeploy.Report Failure(string stage, string detail) =>
        new(null, stage, detail, null, null, null, null, Array.Empty<string>());

    /// <summary>
    /// The upgrade failed before anything running was stopped: keep the previous server — attach to
    /// it if it serves, start it if it does not — and say so; or, with no runnable previous install,
    /// fail the connect naming why.
    /// </summary>
    private protected override async Task KeepPreviousServerAsync(DeployStep step, StagedDeploy.Report failure, CancellationToken ct)
    {
        if (!await TryKeepPreviousServerAsync(step, failure, ct).ConfigureAwait(false))
            throw DeployFailed(failure,
                $"Staged upgrade on {Host} failed at {failure.FailedStage}: {failure.FailedDetail}; " +
                "no previous session server of this flavor to keep");
    }

    private async Task<bool> TryKeepPreviousServerAsync(DeployStep step, StagedDeploy.Report failure, CancellationToken ct)
    {
        // Only an install of THIS flavor (its marker was there) can be started or attached with
        // this flavor's command.
        if (LastKnownRemoteVersion is null) return false;

        string result;
        try
        {
            result = await RunWithStageTimeoutAsync(ct, DaemonStartTimeoutMs, "bootstrap:deploy",
                c => RunCommandAsync(RemoteSocketPathPrologue + "; " +
                    StagedDeploy.StartPreviousScript(RemoteHostLayout.Current, _useFd, BuildDaemonStart()), c))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogDeploy($"{Host}: could not start the previous session server after a failed upgrade: {ex.Message}");
            return false;
        }

        if (DaemonStartFailure(result, DaemonSocketWaitSeconds) is { } why)
        {
            LogDeploy($"{Host}: the previous session server did not start after a failed upgrade: {why}");
            return false;
        }

        RecordFailedUpgrade(step.Server.LocalHash, failure.UserPhrase());
        return true;
    }

    /// <summary>Runs a cleanup on the cleanup budget; a failure is logged, never thrown.</summary>
    private async Task CleanupHostAsync(string script, string what)
    {
        try { await RunHostCleanupAsync(script + "; exit 0", CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { LogDeploy($"{Host}: could not remove {what}: {ex.Message}"); }
    }

    private void LogReport(string step, StagedDeploy.Report report)
    {
        foreach (var warning in report.Warnings) LogDeploy($"{Host}: deploy {step}: {warning}");
        if (report.Failed)
            LogDeploy($"{Host}: deploy {step} failed at {report.FailedStage}: {report.FailedDetail}" +
                      (report.Rollback is null ? "" : $" (rollback: {report.Rollback})"));
    }

    /// <summary>Deploy events go to the diagnostic log as well as stderr: they are what a later "why is it old" asks about.</summary>
    private static void LogDeploy(string message)
    {
        Log(message);
        BeagleTerm.App.DiagnosticLog.Log($"[WorkspaceConnection] {message}");
    }

    /// <summary>
    /// Single SSH call that probes the remote environment and returns all bootstrap-relevant info.
    /// </summary>
    private async Task<SshProbeResult> ProbeSshAsync(CancellationToken ct)
    {
        var output = await RunCommandAsync(ProbeScriptFor(ConnectPolicy), ct);
        return ParseSshProbeResult(output);
    }

    /// <summary>
    /// The bootstrap probe, as a testable constant: it must stay survivable (see
    /// <see cref="RemoteConnectionBase.RemoteProbePrologue"/>) and must never spell the daemon's
    /// own file names, so a <c>pkill</c> aimed at the daemon cannot reach the probe asking about it.
    /// </summary>
    internal static string ProbeScript => ProbeScriptFor(RemoteConnectPolicy.Full);

    /// <summary>The probe for a policy: an attach-only one removes no stale socket (<see cref="StaleSocketStep"/>).</summary>
    internal static string ProbeScriptFor(RemoteConnectPolicy policy) =>
        RemoteProbePrologue +
        "echo \"ARCH=$(uname -m)\"; " +
        RemoteDotnetProbeScript +
        "echo \"HOME=$HOME\"; " +
        $"echo \"VERSION_SC=$(cat ~/{RemoteServerDir}/.version 2>/dev/null || echo MISSING)\"; " +
        $"echo \"VERSION_FD=$(cat ~/{RemoteServerDir}/.version-fd 2>/dev/null || echo MISSING)\"; " +
        EarlyBuildProbeScript +
        // $_SRV/$_DLL come from RemoteProbePrologue — see there for why the daemon's names are
        // never spelled out inside a probe's own command line.
        $"{{ test -f ~/{RemoteServerDir}/\"$_SRV\" || test -f ~/{RemoteServerDir}/\"$_DLL\"; }} && echo \"BINARY=EXISTS\" || echo \"BINARY=MISSING\"; " +
        RemoteSocketPathPrologue + "; " +
        StaleSocketStep(policy) + "; " +
        // Reports the daemon's state; it does not act on it. The kill that used to live here
        // ended a process this same line had just proved alive — before Evaluate ran, so no
        // confirmation could ever apply to it.
        RemoteSocketStateScript +
        RemoteProbeEpilogue;

    internal static SshProbeResult ParseSshProbeResult(string output)
    {
        string arch = "x86_64", dotnetVersion = "MISSING", home = "";
        string? versionSc = null, versionFd = null, dotnetPath = null;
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

        return new SshProbeResult(arch, dotnetVersion, home, versionSc, versionFd, socketRunning,
            binaryExists, dotnetPath, daemonProcessAlive, earlyBuild);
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
    /// Uploads <paramref name="localTar"/> via SFTP to <paramref name="remoteTar"/> (beside the
    /// install directory, in the home directory, which exists) with per-chunk progress reporting.
    /// </summary>
    private async Task UploadTarAsync(string localTar, string remoteTar,
        IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        using var sftp = await _client!.OpenSftpClientAsync(ct);

        // Use progress-reporting stream wrapper so the caller sees per-chunk updates.
        // SftpClient.UploadFileAsync(Stream, ...) reads from the stream internally;
        // the ProgressStream intercepts each Read() to track bytes transferred.
        var totalBytes = new FileInfo(localTar).Length;
        using var fileStream = File.OpenRead(localTar);
        using var progressStream = new UploadProgressStream(fileStream, totalBytes, progress);

        await sftp.UploadFileAsync(progressStream, remoteTar, overwrite: true,
            cancellationToken: ct);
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
    /// The stage-and-verify exec (<see cref="StagedDeploy.PrepareScript"/>), recording its process
    /// group in the held lock first so a cancelled connect's release can end it, and clearing the
    /// record when it is done. Touches nothing the running daemon uses.
    /// </summary>
    /// <param name="tarWord">The uploaded archive as a shell word (<see cref="PosixShell.Quote"/>d: it is built from the host's reported <c>$HOME</c>).</param>
    internal static string BuildPrepareScript(RemoteHostLayout layout, string token, string tarWord, bool useFd,
        string? localHash, long requiredKb, string? dotnetPath, bool changedOnly = false) =>
        string.Join("; ",
            RecordDeployerScript,
            StagedDeploy.PrepareScript(new StagedDeploy.PrepareSpec(layout, token,
                TarSetup: $"_TAR={tarWord} && [ -f \"$_TAR\" ]", RemoveTar: true, UseFd: useFd,
                LocalHash: localHash, RequiredKb: requiredKb,
                DotnetWord: PosixShell.Quote(dotnetPath ?? "dotnet"), ChangedOnly: changedOnly)),
            ClearDeployerScript);

    /// <summary>
    /// The swap-and-start exec: stop the old daemon by its pid file and swap the staged install in
    /// (<see cref="StagedDeploy.SwapScript"/>), clear the deployer record, remove a stale gallery
    /// PsBash after a successful install, then start the daemon if there is an install of this
    /// flavor to start — the new one, or the previous one the swap put back.
    /// </summary>
    internal static string BuildSwapAndStartScript(RemoteHostLayout layout, string token, string tarWord, bool useFd,
        string startScript, string? liveUpgrade = null, bool liveOnly = false) =>
        string.Join("; ",
            RemoteSocketPathPrologue,
            RecordDeployerScript,
            StagedDeploy.SwapScript(layout, token, useFd, tarWord, liveUpgrade, liveOnly),
            ClearDeployerScript,
            // Remove any stale PSGallery PsBash install — the version-matched module ships
            // embedded in the session server and is imported by path at runspace init. A
            // leftover gallery 0.1.0 shadows it and breaks ls/cat/etc.
            $"if [ \"$_DS\" = installed ]; then {Utilities.PsBashDeployment.GetCleanupScript()}; fi",
            // Replaced live: the successor is serving the socket already, nothing to start. Refused live-only: the
            // previous server is still serving it, and is attached to as it is.
            $"if {{ [ \"${{_UPG:-}}\" = 1 ] || [ \"${{_LIVEKEPT:-}}\" = 1 ]; }} && [ -S \"$SOCK\" ]; then echo {DaemonStartedMarker}; " +
            $"elif [ \"$_DS\" = installed ] || {{ [ \"$_DS\" = kept ] && {StagedDeploy.StartableInstallTest(useFd)}; }}; " +
            $"then {startScript}; else echo '{DaemonStartFailedMarker}no session server is installed'; fi");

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
        => ThrowUnlessDaemonStarted(await RunCommandAsync(RestartDaemonScript(BuildDaemonStart()), ct));

    /// <summary>
    /// Cleans up just the bridge (not the SSH connection) for retry.
    /// </summary>
    private void CleanupBridge() => TeardownBridge();

    /// <summary>
    /// Closes the <c>--attach</c> exec channel and the pipe its output is pumped through, which
    /// ends the bridge's read (order: see TeardownBridge).
    /// </summary>
    protected override void CloseRelay()
    {
        _bridgeProcess?.Dispose();
        _bridgeProcess = null;

        // Dispose the reader AFTER the process so ReadToEndAsync unblocks the pump task
        // (closing only the pipe client end may not unblock the server-side write).
        _lineReader?.Dispose();
        _lineReader = null;
    }

    /// <summary>
    /// The <c>--attach</c> relay command for the server command <paramref name="serverCommand"/>. <c>exec</c>: with
    /// the <c>cd</c> before it the login shell no longer runs a lone command, so the relay replaces the shell
    /// explicitly, as it did implicitly before — the channel's process is the relay, never a shell waiting on it.
    /// </summary>
    internal static string BuildAttachCommand(string serverCommand) =>
        RemoteHostLayout.FromNeutralDirectory($"exec {RemoteHostLayout.Current.WithInstance(serverCommand)} --attach");

    /// <summary>
    /// Opens the bridge channel: SSH exec running workspace-server --attach.
    /// stdin/stdout of the exec channel become the JSON-RPC transport.
    /// </summary>
    private async Task StartBridgeAsync(CancellationToken ct)
    {
        // With the instance: the relay computes the daemon's socket path itself.
        // From / (RemoteHostLayout.NeutralDirectory), as the daemon: a relay in ~ is a `dotnet` under ~ too.
        var attachCmd = BuildAttachCommand(RemoteServerCommand);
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
            if (ConnectionFailedException.ServerData(ex, stage: stage, host: Host) is { } newer)
                throw newer;
            throw new ConnectionFailedException(MapPhaseToReason(stage, ex),
                detail: $"Workspace connection failed during {stage}: {ex.Message}",
                inner: ex, stage: stage, host: Host,
                hint: HintFor(MapPhaseToReason(stage, ex), ex));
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
    /// How long the start waits in-shell for the socket — inside the 30s deploy-and-start stage
    /// (<see cref="DaemonStartTimeoutMs"/>), which also covers the extract.
    /// </summary>
    internal const int DaemonSocketWaitSeconds = 10;

    /// <summary>The binary or DLL this host's daemon runs from, as its /proc cmdline names it.</summary>
    private string RemoteServerFile => _useFd ? RemoteServerDll : RemoteServerBinary;

    /// <summary>The shared daemon start (<see cref="RemoteConnectionBase.DaemonStartScript"/>), on SSH's budget.</summary>
    private string BuildDaemonStart() =>
        DaemonStartScript(RemoteServerCommand, RemoteServerFile, DaemonSocketWaitSeconds);

    /// <summary>Throws when a <see cref="RemoteConnectionBase.DaemonStartScript"/> report says the socket never bound.</summary>
    private void ThrowUnlessDaemonStarted(string output)
    {
        if (DaemonStartBoundElsewhere(output) is { } boundAt)
            Log($"Daemon start on {Host}: the daemon announced its socket at {boundAt}, not where this " +
                "connection computed it; it was left running");
        if (DaemonStartFailure(output, DaemonSocketWaitSeconds) is { } detail)
        {
            if (DaemonStartStoppedUnbound(output))
                Log($"Daemon start on {Host}: {DaemonStoppedNote}; it was stopped and its socket/pid files removed");
            throw new InvalidOperationException($"Session daemon failed to start on {Host}: {detail}");
        }
    }

    /// <summary>
    /// The SSH half of what WSL does before a deploy (<see cref="RemoteHostLayout.KillOrphanDaemonsScript"/>):
    /// when no socket of THIS instance answers, stop this instance's daemons that have no pid
    /// file — a daemon that hung before binding, from an earlier start whose shell was cut off
    /// before it could stop it — so the start about to run is not one more beside it. Runs as a
    /// command of its own: the deploy-and-start command carries the daemon's command line
    /// unbracketed, which a pattern kill in the same shell could match. Instance-scoped by the
    /// install directory, so another instance's daemon is never touched, and skipped outright
    /// when the socket exists (a live daemon, or one the stale-socket rule has to judge) or the
    /// pid file names a live process (a socketless daemon, whose replacement the user decides).
    /// Best effort: a failure here is logged and the start goes ahead as before.
    /// </summary>
    private async Task StopOrphanDaemonsSshAsync(CancellationToken ct)
    {
        try
        {
            var output = await RunCommandAsync(
                RemoteSocketPathPrologue + "; " +
                $"if [ -S \"$SOCK\" ]; then echo {RemoteHostLayout.OrphansMarker}; exit 0; fi; " +
                // A pid file naming a live process is a daemon that lost its socket (ORPHANED):
                // replacing that one is the user's call (ServerDeployment), never this sweep's.
                "_P=" + ReadPidFile + "; " +
                $"if [ -n \"$_P\" ] && kill -0 \"$_P\" 2>/dev/null; then echo {RemoteHostLayout.OrphansMarker}; exit 0; fi; " +
                RemoteHostLayout.Current.ReportAndKillOrphanDaemonsScript, ct);
            var stopped = RemoteHostLayout.ReportedOrphans(output);
            if (stopped.Length > 0)
                Log($"Stopped orphan daemon(s) of instance '{RemoteHostLayout.Current.Instance}' on {Host} " +
                    $"with no socket (pid {stopped}) before starting a new one");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"Orphan daemon check on {Host} failed ({ex.GetType().Name}: {ex.Message}); starting anyway");
        }
    }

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

        _client?.Dispose();
        _client = null;
    }

    /// <summary>Test seam: a connect answered by <paramref name="host"/> instead of a dialled host.</summary>
    internal async Task ConnectForTestAsync(Func<Task> host, IProgress<ConnectionProgress>? progress)
    {
        progress?.Report(new ConnectionProgress("ssh:auth", "Authenticating...")); // a real connect reports its stage first
        await host().ConfigureAwait(false);
        _state = WorkspaceConnectionState.Connected;
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        CleanupSsh();
        _state = WorkspaceConnectionState.Disconnected;
        RaiseClosed();
    }
}
