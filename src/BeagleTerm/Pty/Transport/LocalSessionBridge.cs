using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Utilities;
using BeagleTerm.App;
using BeagleTerm.Services.Diagnostics;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// ISessionBridge over a local SessionServer running in --local mode, connected via an owner-only
/// Unix domain socket (not a loopback TCP port — that was reachable by any local process). The
/// daemon is persistent and tmux-like: it records its socket path+pid to a discovery file, so a
/// restarted GUI RECONNECTS to the surviving daemon (preserving session state) instead of spawning
/// a fresh one, and Dispose detaches WITHOUT killing it. Falls back gracefully if the server binary
/// cannot be found or started.
/// </summary>
internal sealed class LocalSessionBridge : ISessionBridge, ITreeUploader, ITreeDownloader
{
    /// <summary>
    /// The local host is this machine: a folder download is a recursive copy that keeps symbolic
    /// links as links (<see cref="LocalTreeDownload"/>). Off the dispatch thread: the walk is synchronous I/O.
    /// </summary>
    public Task<TreeDownloadResult> DownloadTreeAsync(
        string remotePath, TreeDownloadTarget target,
        IProgress<TreeDownloadProgress>? progress, CancellationToken ct)
        => Task.Run(() => LocalTreeDownload.CopyAsync(remotePath, target, progress, ct), ct);

    /// <summary>
    /// The local host is this machine: a dropped tree is copied, no transport involved. The
    /// same contract the remote transports implement, so the handler asking is transport-blind.
    /// </summary>
    public Task<TreeUploadResult> UploadTreeAsync(
        IReadOnlyList<string> localPaths, string remoteDir,
        IProgress<TreeUploadProgress>? progress, CancellationToken ct)
        => LocalTreeCopy.CopyAsync(localPaths, remoteDir, progress, ct);

    // How long one attempt listens for a new server's first word. Not a limit on the server: LocalServerStart leaves it
    // starting and the next attempt goes on listening to the same one.
    private static readonly TimeSpan StartSilence = TimeSpan.FromSeconds(45);
    internal static readonly LocalServerStart Starts = new(() => StartServerProcess(
        FindServerBinary() ?? throw LocalServerUnavailableException.BinaryMissing()));

    // 15s (not 5s) to survive a cold PowerShell runspace open on a freshly-spawned or just-woken
    // daemon — the same cold-runspace slowness that forced the WSL bridge verify timeout to 15s.
    // A too-tight budget here reads a merely-slow daemon as dead.
    private const int HealthCheckTimeoutMs = 15_000;

    // How long a launching GUI waits for another GUI's spawn to finish before giving up on the
    // guard and spawning unguarded. Generous: the critical section includes a cold daemon start
    // and its first health probe.
    private const int SpawnLockTimeoutMs = 20_000;

    // Exclusive lock FILE guarding the "probe-for-existing → spawn-fresh" critical section across
    // concurrently launching GUIs, so two processes can't both miss the discovery file and each
    // spawn a daemon (the second would orphan the first). It lives beside the discovery file, so it
    // is scoped to the same per-user, per-instance runtime namespace the daemon is.
    //
    // This replaced a named Mutex. A Mutex has thread affinity: it was WaitOne'd on one thread and
    // then the critical section `await`ed, resuming on another, so ReleaseMutex threw (swallowed)
    // and the mutex stayed held until the process exited. A second GUI then blocked for the full
    // timeout and spawned unguarded anyway. A FileStream opened with FileShare.None has no thread
    // affinity and is released by disposing it, whichever thread does so.
    private static string SpawnLockPath =>
        Path.ChangeExtension(BeagleTerm.Utilities.LocalServerDiscovery.FilePath, ".spawn.lock");

    // Null when we ATTACHED to a pre-existing daemon rather than spawning one ourselves.
    private readonly DetachedProcess? _serverProcess;
    private readonly Socket _socket;
    private readonly SessionBridge _bridge;
    private int _disposed;

    public string Host => "local";

    /// <inheritdoc />
    public string? ClientId => _bridge?.ClientId;

    /// <summary>
    /// The daemon's per-process id, learned from the health probe. A RESTART is not an exit, and
    /// this is what proves the difference: a reconnect that lands on a different instance id
    /// reached a NEW daemon, so nothing it holds is what we left behind. Null when the probe did
    /// not report one (a pre-migration daemon), which means "cannot prove a restart".
    /// </summary>
    public string? DaemonInstanceId { get; private set; }

    /// <summary>The daemon's process id, from the same probe.</summary>
    internal int? DaemonPid { get; private set; }

    /// <summary>
    /// The daemon this bridge attached to when it runs in ANOTHER Windows session (usable, but worth saying once:
    /// its terminals are in that session). Null otherwise.
    /// </summary>
    public LocalDaemonHolder? AttachedHolder { get; private init; }

    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <inheritdoc cref="ISessionBridge.IsClosed"/>
    public bool IsClosed => _bridge.IsClosed;

    private LocalSessionBridge(DetachedProcess? serverProcess, Socket socket, SessionBridge bridge)
    {
        _serverProcess = serverProcess;
        _socket = socket;
        _bridge = bridge;
        _bridge.NotificationReceived += OnBridgeNotification;
        _bridge.Disconnected += OnBridgeDisconnected;
    }

    /// <summary>Connects a client Unix domain socket to the daemon and wraps it in a stream.</summary>
    /// <remarks>
    /// Refuses (<see cref="UnsafeDaemonSocketException"/>) a socket whose directory is not private, and a connection whose
    /// listener the kernel says is another user's: what goes over it is every keystroke and file of this window, so the
    /// path is not taken at its word (<see cref="LocalDaemonProof"/>).
    /// </remarks>
    private static async Task<(Socket Socket, NetworkStream Stream)> ConnectUdsAsync(
        string socketPath, CancellationToken ct)
    {
        if (LocalDaemonProof.WhyNotSafeToConnect(socketPath) is { } unsafeWhy)
            throw new UnsafeDaemonSocketException(socketPath, unsafeWhy);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            if (LocalDaemonProof.WhyNotSamePeer(socket, socketPath) is { } peerWhy)
                throw new UnsafeDaemonSocketException(socketPath, peerWhy);
            return (socket, LocalSocketStream.Over(socket, ownsSocket: true));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Spawns a local SessionServer process and connects to it via TCP.
    /// Returns null if the server binary cannot be found.
    /// Throws if the server starts but the bridge cannot connect.
    /// </summary>
    public static async Task<LocalSessionBridge?> TryCreateAsync(CancellationToken ct = default)
    {
        // Same op names as the WSL/SSH stage timer, so local startup sits on one axis with
        // the remote transports rather than needing its own report.
        var totalStart = PerfTrace.Now();
        try
        {
            return await TryCreateCoreAsync(ct);
        }
        finally
        {
            PerfTrace.RecordSince("connect.total", totalStart, "local");
        }
    }

    /// <summary>
    /// Attach-only: connects to the running local daemon and never starts one. Null when none is running. For a
    /// backend that must not start the daemon where it runs (the web host in session 0 or elevated —
    /// <see cref="LocalDaemonPlacement"/>): it waits for the window's.
    /// </summary>
    public static async Task<LocalSessionBridge?> TryAttachAsync(CancellationToken ct = default)
    {
        var totalStart = PerfTrace.Now();
        try
        {
            return await TryConnectExistingAsync(ct, mayClearStaleEntry: false);
        }
        finally
        {
            PerfTrace.RecordSince("connect.total", totalStart, "local");
        }
    }

    private static async Task<LocalSessionBridge?> TryCreateCoreAsync(CancellationToken ct)
    {
        // One this window started and has not heard from yet: it is the one to wait for. Asked before discovery, which
        // can see its socket before it serves and would call it somebody else's.
        if (Starts.Pending is { } starting)
            return await ConnectToStartedAsync(starting, ct);

        // tmux-like reconnect: if a local daemon from a previous GUI run is still alive,
        // attach to it (preserving its session state) instead of spawning a fresh server.
        var probeStart = PerfTrace.Now();
        // This probe runs OUTSIDE the spawn lock, so it may be reading an entry another GUI is
        // mid-way through replacing. It must therefore not delete the discovery file on a failed
        // connect: GUI B, reading a stale entry, would delete the file GUI A's freshly spawned
        // daemon had just written, orphaning that daemon from discovery and from --stop-local.
        // Clearing is left to the re-probe under the lock, where "this entry is stale" is a
        // conclusion no concurrent spawn can invalidate.
        var existing = await TryConnectExistingAsync(ct, mayClearStaleEntry: false);
        PerfTrace.RecordSince("connect.stage", probeStart, "local:probe");
        if (existing is not null)
            return existing;

        // Serialize probe+spawn across concurrently launching GUIs so we don't spawn duplicate
        // daemons. Best-effort: if the lock can't be acquired (contention timeout, unwritable
        // runtime dir), fall through and spawn — correctness never depends on it.
        var lockStart = PerfTrace.Now();
        using var spawnLock = await AcquireSpawnLockAsync(ct);
        PerfTrace.RecordSince("connect.stage", lockStart, "local:spawnlock");

        if (spawnLock is not null)
        {
            // Re-probe under the lock: another GUI may have spawned the daemon while we waited.
            var raceStart = PerfTrace.Now();
            var raced = await TryConnectExistingAsync(ct, mayClearStaleEntry: true);
            PerfTrace.RecordSince("connect.stage", raceStart, "local:reprobe");
            if (raced is not null)
                return raced;
        }

        // Something serves the socket, and it did not answer as a daemon this process can use: a daemon started now
        // would only be refused the bind (exit 3) and leave the same question. Ask the incumbent again instead, and
        // say who holds the socket if it still does not answer — never start a daemon into a live socket. Each caller
        // used to: after a live upgrade the window started five, one every ~13s, all refused.
        if (BeagleTerm.Utilities.LocalServerDiscovery.IsServed(BeagleTerm.Utilities.LocalServerDiscovery.SocketPath))
        {
            DiagnosticLog.Log("[LocalSessionBridge] The local socket is served by a daemon discovery could not name; connecting to it instead of starting another");
            return await ConnectToIncumbentAsync(ct);
        }

        return await SpawnFreshAsync(ct);
    }

    /// <summary>
    /// Connects to the daemon that holds the local socket — the one a spawn lost the bind to, or one serving it when
    /// this process looked — retrying while it publishes itself. Throws <see cref="LocalDaemonHeldElsewhereException"/>
    /// when it never answers as a daemon this process can use.
    /// </summary>
    private static async Task<LocalSessionBridge> ConnectToIncumbentAsync(CancellationToken ct)
    {
        // mayClearStaleEntry stays false: the entry we are reading is the WINNER's, and the
        // only reason we might not see it yet is that it has not been written. Deleting it
        // would orphan the daemon we are trying to reach.
        var incumbent = await RetryAsync(
            c => TryConnectExistingAsync(c, mayClearStaleEntry: false),
            IncumbentRetryAttempts, IncumbentRetryDelayMs, ct);

        if (incumbent is not null)
            return incumbent;

        // Neither discovery nor the socket itself named a daemon after the incumbent had every chance. NOW it is a
        // genuine failure and the caller should hear about it. Typed, so the window can say so and offer to stop it
        // (over the socket, the one way to reach a holder it cannot see or kill) instead of retrying the same race forever.
        throw new LocalDaemonHeldElsewhereException(
            new LocalDaemonHolder(null, null, null, BeagleTerm.Utilities.LocalServerDiscovery.SocketPath),
            LocalDaemonHolderVerdict.Unverifiable);
    }

    /// <summary>
    /// Takes the exclusive spawn lock file, retrying while another process holds it, for up to
    /// <see cref="SpawnLockTimeoutMs"/>. Returns the open stream (dispose to release) or null when
    /// the guard is unavailable and the caller should proceed unguarded. A process that dies
    /// mid-spawn releases the lock with its handles, so there is no abandoned-lock state to
    /// recover from.
    /// </summary>
    /// <remarks>
    /// The lock file is deliberately NOT opened with <see cref="FileOptions.DeleteOnClose"/>. On
    /// Unix the exclusivity is an advisory <c>flock</c> on the INODE, and delete-on-close unlinks
    /// the NAME when the holder closes. A waiter that had already opened the (now unlinked) inode
    /// but not yet won its flock then wins a lock on a file no later launcher can reach, while a
    /// third launcher creates a fresh inode under the same name and locks that: two guarded
    /// spawners, two daemons — the exact race the guard exists to prevent. A stale, empty lock
    /// file left behind is harmless; it is what every launcher opens and locks next time.
    /// </remarks>
    private static async Task<FileStream?> AcquireSpawnLockAsync(CancellationToken ct)
    {
        string path;
        try
        {
            path = SpawnLockPath;
            // As the server will: made here with what the parent grants, it was open to others until the server narrowed it.
            PrivateDirectory.EnsureSocketDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridge] Spawn guard unavailable ({ex.Message}); spawning unguarded");
            return null;
        }

        return await AcquireSpawnLockAsync(path, SpawnLockTimeoutMs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Path-explicit core of <see cref="AcquireSpawnLockAsync(CancellationToken)"/>, so the retry
    /// and give-up policy can be tested against a temp file.
    /// </summary>
    internal static async Task<FileStream?> AcquireSpawnLockAsync(string path, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1);
            }
            catch (Exception ex) when (IsSpawnLockContention(ex) && Environment.TickCount64 < deadline)
            {
                // Held by another launching GUI (sharing violation / advisory lock). Wait for it.
                await Task.Delay(100, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Log($"[LocalSessionBridge] Spawn guard not acquired ({ex.Message}); spawning unguarded");
                return null;
            }
        }
    }

    /// <summary>
    /// Whether a failed open of the lock file means "another launcher holds it" (retry) rather than
    /// "the guard cannot work here" (give up now and spawn unguarded). Windows reports a held
    /// lock as an <see cref="IOException"/> for ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION;
    /// .NET on Unix maps a failed non-blocking <c>flock</c> (EWOULDBLOCK) to the same plain
    /// <see cref="IOException"/>. The IOException SUBTYPES that name a path problem — and
    /// <see cref="UnauthorizedAccessException"/>, which is not an IOException at all — will not
    /// clear up by waiting; retrying them burnt the whole 20s budget on every launch from an
    /// unwritable or missing runtime directory before falling through to the same answer.
    /// </summary>
    internal static bool IsSpawnLockContention(Exception ex) =>
        ex is IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException);

    /// <summary>Spawns a fresh local SessionServer daemon and connects a bridge to it.</summary>
    private static async Task<LocalSessionBridge?> SpawnFreshAsync(CancellationToken ct)
    {
        var serverPath = FindServerBinary();
        if (serverPath is null)
        {
            DiagnosticLog.Log("[LocalSessionBridge] Server binary not found, falling back to in-process");
            return null;
        }

        return await ConnectToStartedAsync(Starts.GetOrStart(), ct);
    }

    /// <summary>Waits for a server this window started, as long as it takes over as many attempts as it takes, and connects to it.</summary>
    private static async Task<LocalSessionBridge?> ConnectToStartedAsync(LocalServerStart.Starting starting, CancellationToken ct)
    {
        DetachedProcess? process = null;
        Socket? socket = null;

        try
        {
            var spawnStart = PerfTrace.Now();
            var (line, mine) = await Starts.WaitAsync(starting, StartSilence, ct);
            // Another caller was waiting for it too and has it: it serves by now, so it is found as any running one is.
            if (!mine) return await ConnectToIncumbentAsync(ct);
            process = starting.Process;
            var socketPath = SocketPathOf(process, line, starting.Said.Problem);
            // Cold .NET start of the daemon lives here. Measured at ~150ms on Windows, which is
            // NOT the dominant local stage — this comment used to claim it was, and optimising
            // here would have bought nothing. The real cost is the PowerShell SDK coming up
            // inside the daemon (~1.5s one-time, ~0.6s per further session); see
            // tests/BeagleTerm.Tests/Perf/LocalStartupCostProbe.cs for the breakdown, and
            // Program.WarmPowerShellInBackground for where that is now paid instead.
            PerfTrace.RecordSince("connect.stage", spawnStart, "local:spawn");

            DiagnosticLog.Log(
                $"[LocalSessionBridge] Server started on socket {socketPath} (pid {process.Id})");

            NetworkStream stream;
            var udsStart = PerfTrace.Now();
            (socket, stream) = await ConnectUdsAsync(socketPath, ct);
            PerfTrace.RecordSince("connect.stage", udsStart, "local:socket");

            var reader = new StreamReader(stream, bufferSize: 65536);
            var writer = new StreamWriter(stream) { AutoFlush = true };

            var bridge = new SessionBridge(reader, writer, "local");
            // Do NOT link the connect token into the read loop: the read loop must outlive the
            // connect operation (matching WSL/Workspace, which call StartReading() with no token).
            // Linking ct means a later-firing/disposed connect token silently tears down the live
            // bridge. The read loop's lifetime is owned by SessionBridge.Dispose (via LocalSessionBridge.Dispose).
            bridge.StartReading();

            var localBridge = new LocalSessionBridge(process, socket, bridge);
            process = null; // the bridge releases the handle from here on
            // First RPC against a cold runspace — the known slow spot on un-pre-warmed hosts.
            var verifyStart = PerfTrace.Now();
            await localBridge.VerifyHealthAsync(ct);
            PerfTrace.RecordSince("connect.stage", verifyStart, "local:verify");

            return localBridge;
        }
        catch (SpawnRaceLostException)
        {
            // We lost, which means somebody else WON: there is a live daemon on that socket right
            // now. Reporting a broken bridge here is how a healthy daemon came to be described as
            // "Local SessionServer bridge is not available" — the GUI would refuse every local
            // session while the sessions it wanted were sitting in the incumbent.
            //
            // Our own process is already gone (that is what exit 3 means), so only the handle
            // needs releasing; the catch-all below would try to kill it.
            process?.Dispose();
            process = null;
            socket?.Dispose();

            DiagnosticLog.Log(
                "[LocalSessionBridge] Lost the spawn race; connecting to the daemon that won");

            return await ConnectToIncumbentAsync(ct);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridge] Failed to create: {ex.Message}");
            socket?.Dispose();
            // The handle only, never the process: it said where it serves, so the next attempt finds it there, and it may
            // hold terminals it took over from a crashed server. One that is still starting stays with Starts.
            process?.Dispose();
            throw;
        }
    }

    public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
        => _bridge.SendRequestAsync(method, @params, ct);

    public Task SendNotificationAsync(string method, object? @params = null,
        CancellationToken ct = default)
        => _bridge.SendNotificationAsync(method, @params, ct);

    /// <summary>How long a window waits for a running, recorded daemon to bind its socket again before starting one.</summary>
    internal static TimeSpan RecordedRestoreWait { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>True once <paramref name="endpoint"/>'s socket file is back; false when the wait ends or its daemon is gone.</summary>
    internal static async Task<bool> WaitForSocketAsync(BeagleTerm.Utilities.LocalServerDiscovery.Endpoint endpoint, TimeSpan wait, CancellationToken ct)
    {
        if (!BeagleTerm.Utilities.LocalServerDiscovery.IsAlive(endpoint)) return false;
        DiagnosticLog.Log($"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) runs but has no socket at {endpoint.SocketPath}; " +
            $"waiting up to {wait.TotalSeconds:0}s for it to bind the path again");
        var until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        while (Environment.TickCount64 < until)
        {
            if (File.Exists(endpoint.SocketPath)) return true;
            if (!BeagleTerm.Utilities.LocalServerDiscovery.IsAlive(endpoint)) return false;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        return File.Exists(endpoint.SocketPath);
    }

    /// <summary>
    /// Attempts to reconnect to a local daemon recorded by a previous run. Returns the bridge
    /// on success, or null when there is no live daemon (so the caller spawns a fresh one).
    /// A connect + health probe authenticates the endpoint against PID reuse; on any failure
    /// the stale discovery entry is cleared so the caller falls back to a clean spawn.
    /// </summary>
    /// <param name="mayClearStaleEntry">
    /// False for the probe that runs before the spawn lock is held. Deleting the discovery file
    /// there is a write decided from a read that a concurrent spawn can invalidate between the
    /// two — and the file it deletes may be the one that spawn just wrote. Only the re-probe
    /// under the lock, and the "the recorded PID is provably gone" path below, may clear.
    /// </param>
    private static async Task<LocalSessionBridge?> TryConnectExistingAsync(
        CancellationToken ct, bool mayClearStaleEntry)
    {
        var endpoint = BeagleTerm.Utilities.LocalServerDiscovery.ReadLive();
        if (endpoint is null)
        {
            // No entry names a live daemon — but one may still be serving the socket: its entry was not written, or
            // names the donor of a live upgrade. The socket is the authority, so it is asked who serves it. Taking
            // "no entry" for "no daemon" is what started a daemon every ~13s against a live one after an upgrade.
            endpoint = await BeagleTerm.Utilities.LocalServerDiscovery.AskSocketAsync(
                BeagleTerm.Utilities.LocalServerDiscovery.SocketPath, ct);
            if (endpoint is null)
                return null;
            DiagnosticLog.Log(
                $"[LocalSessionBridge] Discovery names no live daemon, but pid {endpoint.Pid} answers on {endpoint.SocketPath}; connecting to it");
        }

        // A socket file that is not there while the recorded daemon runs is not conclusive any more: its directory can be
        // cleaned under it (%TEMP% on Windows), and the daemon binds the path again within seconds
        // (SessionServer.CheckEndpointAsync). Spawning at once is what put a second daemon beside the first on a tablet,
        // the first unreachable with a terminal in it. So the first probe waits for it, briefly.
        if (!File.Exists(endpoint.SocketPath) && !mayClearStaleEntry
            && await WaitForSocketAsync(endpoint, RecordedRestoreWait, ct).ConfigureAwait(false))
            DiagnosticLog.Log($"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) bound {endpoint.SocketPath} again");

        // A socket that is still not there, or that nothing is listening on, is conclusive: whatever
        // the recorded PID is doing, it is not serving this endpoint. Clear the entry so the caller
        // spawns fresh instead of failing every launch until someone deletes the file by hand.
        if (!File.Exists(endpoint.SocketPath))
        {
            DiagnosticLog.Log(
                $"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) has no socket at {endpoint.SocketPath}");
            if (mayClearStaleEntry)
                BeagleTerm.Utilities.LocalServerDiscovery.Clear();
            return null;
        }

        // Who holds it, and may this process use it? Asked BEFORE connecting: a connect to an elevated
        // daemon succeeds (the socket's ACL is the user's), and attaching would run every terminal of this
        // window elevated, in whatever session that daemon was started in. Refused with a typed exception
        // the window turns into a banner (LocalSessionBridgeManager.HolderRefused).
        var holder = LocalDaemonHolderPolicy.Describe(endpoint.Pid, endpoint.SocketPath);
        var verdict = LocalDaemonHolderPolicy.Classify(holder, LocalProcessIdentity.Current(), OperatingSystem.IsWindows());
        if (LocalDaemonHolderPolicy.Refuses(verdict))
            throw new LocalDaemonHeldElsewhereException(holder, verdict);

        Socket? socket = null;
        try
        {
            NetworkStream stream;
            try
            {
                (socket, stream) = await ConnectUdsAsync(endpoint.SocketPath, ct);
            }
            catch (SocketException ex) when (IsNobodyListening(ex))
            {
                DiagnosticLog.Log(
                    $"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) refused the connection ({ex.SocketErrorCode})");
                // Only clear when this decision cannot be racing a concurrent spawn, or when the
                // recorded process is provably gone — ECONNREFUSED alone can also mean "a daemon
                // is starting and has not bound yet", and deleting its entry orphans it.
                if (mayClearStaleEntry || IsGone(endpoint))
                {
                    BeagleTerm.Utilities.LocalServerDiscovery.Clear();
                }
                return null;
            }

            var reader = new StreamReader(stream, bufferSize: 65536);
            var writer = new StreamWriter(stream) { AutoFlush = true };

            var bridge = new SessionBridge(reader, writer, "local");
            // Read loop must outlive the connect token — see the note in SpawnFreshAsync.
            bridge.StartReading();

            // serverProcess is null — we did NOT spawn this daemon, so we must not own its lifetime.
            var localBridge = new LocalSessionBridge(null, socket, bridge)
            {
                AttachedHolder = verdict == LocalDaemonHolderVerdict.OtherSession ? holder : null,
            };
            await localBridge.VerifyHealthAsync(ct);

            DiagnosticLog.Log(
                $"[LocalSessionBridge] Reconnected to existing local daemon (pid {endpoint.Pid}, socket {endpoint.SocketPath})");
            return localBridge;
        }
        catch (UnsafeDaemonSocketException ex)
        {
            // Not a daemon's health either: a socket nothing proves is ours. Spawning beside it cannot help (the daemon
            // refuses to bind there too), and clearing the entry would only hide it. Say so.
            socket?.Dispose();
            DiagnosticLog.Log($"[LocalSessionBridge] {ex.Message}");
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The CALLER cancelled — this says nothing about the daemon's health. Leave the
            // discovery entry intact and propagate; wiping it here would strand a live daemon's
            // sessions as an undiscoverable orphan (violating the tmux persistence contract).
            socket?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            socket?.Dispose();

            // Distinguish "daemon is dead" from "daemon is alive but we couldn't reach it in time".
            // ReadLive re-checks the recorded PID AND its start time: if it's gone, or the PID now
            // belongs to some other process, the entry is truly stale — clear it so the caller
            // spawns fresh. If the recorded process is still alive, the daemon is merely BUSY (e.g.
            // a slow health probe against a cold/loaded runspace); clearing here would orphan its
            // sessions (undiscoverable, invisible to --stop-local) AND let the caller spawn a
            // duplicate daemon. Surface the transient failure instead of silently spawning.
            if (IsGone(endpoint))
            {
                DiagnosticLog.Log(
                    $"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) is gone: {ex.Message}; spawning fresh");
                BeagleTerm.Utilities.LocalServerDiscovery.Clear();
                return null;
            }

            DiagnosticLog.Log(
                $"[LocalSessionBridge] Local daemon (pid {endpoint.Pid}) is alive but unreachable: {ex.Message}; " +
                "leaving discovery intact to avoid orphaning its sessions");
            throw new LocalDaemonNotAnsweringException(endpoint.Pid, ex);
        }
    }

    /// <summary>
    /// Whether the daemon <paramref name="endpoint"/> named is gone: discovery names no live daemon AND that process no
    /// longer runs. Both, because the endpoint may have come from asking the socket rather than from the file, and a
    /// file that names nobody says nothing about a daemon found that way.
    /// </summary>
    private static bool IsGone(BeagleTerm.Utilities.LocalServerDiscovery.Endpoint endpoint)
        => BeagleTerm.Utilities.LocalServerDiscovery.ReadLive() is null
           && !BeagleTerm.Utilities.LocalServerDiscovery.IsAlive(endpoint);

    /// <summary>
    /// A connect failure that proves nothing is serving the socket, as opposed to one that says
    /// nothing about the daemon (a cancelled or timed-out connect). ECONNREFUSED is a socket file
    /// with no listener; ENOENT (surfaced as AddressNotAvailable) is the file vanishing between
    /// the existence check and the connect.
    /// </summary>
    private static bool IsNobodyListening(SocketException ex)
        => ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable;

    /// <summary>
    /// Build configurations to probe under the sibling SessionServer's <c>bin</c>, the one this
    /// binary was built with first. A Debug GUI beside a stale Release daemon build (or the
    /// reverse) used to pick Debug unconditionally, so a Release run could spawn a daemon from
    /// a different, older build than the GUI it was serving.
    /// </summary>
    private static readonly string[] DevConfigProbeOrder =
#if DEBUG
        ["Debug", "Release"];
#else
        ["Release", "Debug"];
#endif

    /// <summary>
    /// Locates the SessionServer binary relative to the app directory.
    /// Checks (in order):
    ///   1. Sibling SessionServer project's build output (dev: avoids assembly conflicts),
    ///      this binary's own configuration first
    ///   2. Self-contained apphost in app directory (production)
    ///   3. Framework-dependent DLL in app directory (production)
    /// </summary>
    internal static string? FindServerBinary()
    {
        var baseDir = AppContext.BaseDirectory;

        // Dev mode: look in the SessionServer project's own build output.
        // This avoids assembly conflicts that occur when copying the DLL
        // into the main app's output directory (both projects share Core/Services
        // dependencies and dotnet exec picks up the wrong versions).
        var devDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..",
            "BeagleTerm.SessionServer", "bin"));
        if (Directory.Exists(devDir))
        {
            foreach (var config in DevConfigProbeOrder)
            {
                var devDll = Path.Combine(devDir, config, "net10.0",
                    "BeagleTerm.SessionServer.dll");
                if (File.Exists(devDll))
                {
                    DiagnosticLog.Log($"[LocalSessionBridge] Found server in dev path: {devDll}");
                    return devDll;
                }
            }
        }

        // Production: DLL alongside the main binary — on Windows, started from the install's server image
        // (ServerImage): a daemon run from the install directory pins it, and an install could then never swap
        // it with the daemon running, which is what a live upgrade needs. A Windows package carries the runtime too:
        // ServerImage then names the image's BeagleTerm.SessionServer.exe instead of the dll.
        var dll = Path.Combine(baseDir, "BeagleTerm.SessionServer.dll");
        var apphost = Path.Combine(baseDir, "BeagleTerm.SessionServer");

        // A self-contained Linux/macOS package (the release archives) carries the runtime and the machine may
        // have no `dotnet` at all: start the server through its apphost, which runs on the runtime beside it.
        if (!OperatingSystem.IsWindows() && File.Exists(apphost) && IsSelfContained(baseDir))
            return apphost;

        if (File.Exists(dll))
            return ServerImage.DaemonPathFor(baseDir, m => DiagnosticLog.Log($"[LocalSessionBridge] {m}"));

        // Self-contained apphost (Linux)
        if (File.Exists(apphost))
            return apphost;

        // Self-contained apphost (Windows)
        var exePath = Path.Combine(baseDir, "BeagleTerm.SessionServer.exe");
        if (File.Exists(exePath))
            return exePath;

        return null;
    }

    /// <summary>
    /// Whether this app runs on a runtime that ships inside <paramref name="baseDir"/> (a self-contained publish)
    /// rather than an installed shared framework: the core library was loaded from the app's own directory.
    /// </summary>
    internal static bool IsSelfContained(string baseDir)
    {
        var coreLib = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(coreLib)) return false;
        var coreDir = Path.GetDirectoryName(Path.GetFullPath(coreLib));
        return coreDir is not null && string.Equals(
            coreDir.TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// The build this app would start as its local daemon: the informational version (version + commit) of the server
    /// binary <see cref="FindServerBinary"/> finds — the same string the daemon reports as <c>server.capabilities</c>'s
    /// <c>version</c>. Null when there is no binary or it carries no version.
    /// </summary>
    internal static string? ExpectedServerVersion()
    {
        try
        {
            // The dll beside an apphost: only the dll carries a version on every platform.
            return FindServerBinary() is { } path
                ? System.Diagnostics.FileVersionInfo.GetVersionInfo(VersionedFile(path)).ProductVersion is { Length: > 0 } v ? v : null
                : null;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridge] Could not read the local server's version: {ex.Message}");
            return null;
        }
    }

    /// <summary>The file that says which version the server at <paramref name="serverPath"/> is: its dll, when there is one.</summary>
    internal static string VersionedFile(string serverPath)
    {
        var dll = Path.Combine(Path.GetDirectoryName(serverPath) ?? "", "BeagleTerm.SessionServer.dll");
        return File.Exists(dll) ? dll : serverPath;
    }

    /// <summary>
    /// The head of the command line a live upgrade asks the running local daemon to become (<c>server.upgrade
    /// {program}</c>; it appends its own arguments): this app's server binary, run as <see cref="BuildServerStartInfo"/>
    /// runs it. Null when there is none.
    /// </summary>
    internal static string[]? SuccessorProgram()
        => FindServerBinary() is not { } path ? null
            : path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? ["dotnet", "exec", path] : [path];

    /// <summary>
    /// Builds the start info for the local daemon. Separated from <see cref="StartServerProcess"/>
    /// so the inheritance-sensitive flags can be pinned by a test without spawning a daemon.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>All three std streams are redirected, and the daemon inherits nothing else.</b> This
    /// daemon deliberately OUTLIVES its creator (<see cref="Dispose"/> detaches, it does not kill
    /// — the tmux contract), so any handle it keeps is held open forever in a process nobody is
    /// waiting on, and whoever owns the other end of that pipe waits for an EOF that never comes.
    /// Two observed consequences: a <c>dotnet test</c> run that spawned a daemon appeared to hang
    /// for minutes after the tests had passed, and a supervisor (tman) that hands the dev backend
    /// its stdout pipe never sees EOF when the backend exits.
    /// </para>
    /// <para>
    /// Redirection alone does NOT achieve that, which is what an earlier round of this fix got
    /// wrong. <c>Process.Start</c> on Windows calls <c>CreateProcess</c> with
    /// <c>bInheritHandles: TRUE</c> hardcoded — redirecting only decides which handles become the
    /// child's <i>std</i> handles; every OTHER inheritable handle we own is duplicated in
    /// regardless, including the supervisor's pipes above. So on Windows the spawn goes through
    /// <see cref="DetachedProcessLauncher"/>, which creates the three pipes itself and passes a
    /// <c>STARTUPINFOEX</c> whose <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c> names exactly those
    /// three child ends: <c>bInheritHandles</c> stays TRUE (the list requires it) but stops
    /// meaning "everything". On Unix .NET's own spawn already closes descriptors above stderr, so
    /// this start info is used with <c>Process.Start</c> unchanged there.
    /// </para>
    /// <para>
    /// A closed stdin is safe because <c>--local</c> never reads it: <c>Program.RunLocalAsync</c>
    /// touches <c>Console.Error</c>/<c>Console.Out</c> only, and the sole stdin reader in the
    /// server is <c>StdioBridge</c>, reached exclusively by <c>--attach</c>.
    /// </para>
    /// <para>
    /// Do not "simplify" this by clearing <c>HANDLE_FLAG_INHERIT</c> on this process's own std
    /// handles: that is process-global and would break any other child spawned without
    /// redirection while it was cleared.
    /// </para>
    /// </remarks>
    internal static ProcessStartInfo BuildServerStartInfo(string serverPath)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Outside every user project, from its first instruction: a tool that claims processes by
            // working directory must never see the daemon under ~ (LaunchDirectory.ForDaemon).
            WorkingDirectory = LaunchDirectory.ForDaemon(),
        };

        // Set PSHOME for the child process (PS SDK needs it to find assemblies)
        // — the daemon's own directory, which is the server image's rather than this install's on Windows.
        psi.Environment["PSHOME"] = Path.GetDirectoryName(Path.GetFullPath(serverPath)) ?? AppContext.BaseDirectory;
        // On Unix the daemon's runtime endpoints go to the private runtime temp directory, not the shared $TMPDIR;
        // the daemon gives its terminals the user's TMPDIR back at startup (RuntimeTempDirectory).
        RuntimeTempDirectory.ApplyTo(psi.Environment, PathSettings.Current);

        if (serverPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "dotnet";
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(serverPath);
        }
        else
        {
            psi.FileName = serverPath;
        }

        psi.ArgumentList.Add("--local");

        // Opt-in idle self-shutdown via env var: the spawned daemon exits after N seconds with
        // no clients. Unset ⇒ the daemon persists indefinitely (tmux-style). Tests/CI set a short
        // window so daemons don't linger; the app can set a long window as an orphan guard.
        var idle = Environment.GetEnvironmentVariable("BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS");
        if (int.TryParse(idle, out var idleSeconds) && idleSeconds > 0)
        {
            psi.ArgumentList.Add("--idle-shutdown");
            psi.ArgumentList.Add(idleSeconds.ToString());
        }

        return psi;
    }

    private static DetachedProcess StartServerProcess(string serverPath)
    {
        // NOT Process.Start on Windows. Its CreateProcess call passes bInheritHandles: TRUE
        // unconditionally, which costs us a duplicate — inside a daemon that outlives us and that
        // nobody waits on — of every inheritable handle we hold, the supervisor's stdout pipe
        // included. DetachedProcessLauncher makes the three pipes itself and names only their child
        // ends in a PROC_THREAD_ATTRIBUTE_HANDLE_LIST, which is what narrows that TRUE to three
        // handles. Our end of the daemon's stdin goes at once inside the launcher, so its stdin is
        // at EOF (unobservable: --local never reads stdin); stdout/stderr stay open here for the
        // socket-path handshake and the stderr drain below.
        var process = DetachedProcessLauncher.Start(BuildServerStartInfo(serverPath));

        // Drain stderr asynchronously for diagnostics
        _ = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                    DiagnosticLog.Log($"[LocalSessionServer] {line}");
            }
            catch { }
        });

        return process;
    }

    /// <summary>The socket path a started server printed, or why there is none.</summary>
    internal static string SocketPathOf(DetachedProcess process, string? line, string? problem)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            // Give the exit a bounded moment to land before deciding WHY there was no socket
            // path. EOF on stdout arrives microseconds before the process is reportedly gone, so
            // asking HasExited right now usually gets "still running" from a daemon that is
            // already exiting — and losing the bind race then surfaced as the generic failure
            // below instead of the retry onto the incumbent. See DetachedProcess.WaitForExit.
            process.WaitForExit(ExitObservationMs);

            if (process.HasExited && process.ExitCode == SpawnRaceLostExitCode)
                throw new SpawnRaceLostException();
            if (problem is not null) throw LocalServerUnavailableException.Because(problem);

            var exitInfo = process.HasExited ? $" (exited with code {process.ExitCode})" : "";
            throw new InvalidOperationException(
                $"SessionServer did not report a socket path (got: '{line}'){exitInfo}");
        }

        return line.Trim();
    }

    /// <summary>
    /// The daemon's exit code for "another live daemon already owns this socket" (see
    /// <c>Program.RunLocalAsync</c> / <c>SocketInUseException</c>). It refuses to bind rather than
    /// unlinking the incumbent's socket, which is the whole point — the incumbent keeps its PTYs,
    /// agent chats and runspaces, and we go and connect to it.
    /// </summary>
    private const int SpawnRaceLostExitCode = 3;

    /// <summary>
    /// How long to let a child that produced no socket path finish exiting before its exit code
    /// is read. Short: the process has already written its refusal and closed stdout, so this is
    /// the tail of a teardown, not a wait for work.
    /// </summary>
    private const int ExitObservationMs = 2000;

    /// <summary>
    /// Losing the spawn race is not a failure, so it is a distinct exception rather than the
    /// generic "did not report a socket path". Reported generically, it surfaced to the user as
    /// "Initialization failed" / "Local SessionServer bridge is not available" — with a perfectly
    /// healthy daemon running the whole time.
    /// </summary>
    private sealed class SpawnRaceLostException()
        : InvalidOperationException("Another local SessionServer bound the socket first.");

    /// <summary>
    /// How many times, and how fast, we re-run discovery after losing the race. The incumbent has
    /// bound its socket — and is answering health probes on it — well before it publishes itself
    /// to the discovery file, so a re-probe can legitimately find nothing for as long as that gap
    /// lasts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The gap is seconds, not "one file write".</b> That is what the earlier budget of 10 x
    /// 200ms assumed, and it is wrong. In <c>SessionServer/Program.cs</c>'s <c>RunLocalAsync</c>
    /// the daemon prints its socket path to stdout (our handshake), starts the PowerShell prewarm
    /// thread, and only THEN calls <c>LocalServerDiscovery.Write</c> — whose
    /// <c>ProcessStartTicks</c> is a cold <c>Process.GetProcessById</c>, running against a machine
    /// the prewarm thread has just put under an assembly-loading storm. Measured on this codebase
    /// (GUI diagnostic log, 2026-09-04): 11.1s between our reading the socket path and the daemon's
    /// following "listening on ..." stderr line, which is emitted immediately after that write. A
    /// 2s budget cannot cover that, and the failure it produces is the worst kind — a hard
    /// "could not be discovered or reached" thrown at a daemon that is alive, bound and healthy.
    /// </para>
    /// <para>
    /// This budget is only ever spent on a path whose alternative is throwing, so it costs nothing
    /// on any successful launch. It is a backstop, not the fix: the real repair is for the daemon
    /// to publish discovery BEFORE it announces its socket path on stdout, so that "the parent has
    /// the path" implies "discovery has it too".
    /// </para>
    /// </remarks>
    private const int IncumbentRetryAttempts = 60;
    private const int IncumbentRetryDelayMs = 200;

    /// <summary>
    /// Retries <paramref name="attempt"/> until it yields a value, up to <paramref name="attempts"/>
    /// times with <paramref name="delayMs"/> between tries. A throwing attempt counts as a miss and
    /// is retried — "the daemon is alive but did not answer in time" is exactly the transient this
    /// loop exists to ride out — but cancellation propagates, because a cancelled caller is not
    /// waiting for anything any more.
    /// </summary>
    internal static async Task<T?> RetryAsync<T>(Func<CancellationToken, Task<T?>> attempt,
        int attempts, int delayMs, CancellationToken ct) where T : class
    {
        for (var i = 0; i < attempts; i++)
        {
            ct.ThrowIfCancellationRequested();

            if (i > 0)
                await Task.Delay(delayMs, ct);

            try
            {
                if (await attempt(ct) is { } result)
                    return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (LocalDaemonHeldElsewhereException)
            {
                throw; // a verdict, not a transient: waiting does not change who holds the socket
            }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[LocalSessionBridge] Retry {i + 1}/{attempts} failed: {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// Throws a typed <see cref="DaemonHealthRefusedException"/> for any reply other than ready —
    /// a not-ready status and an unknown health shape alike — never a JSON parse exception.
    /// </summary>
    internal static void ThrowUnlessReady(DaemonHealthReply health)
    {
        switch (health.Verdict)
        {
            case DaemonHealthVerdict.Ready:
                return;
            case DaemonHealthVerdict.NotReady:
                throw new DaemonHealthRefusedException(health,
                    $"SessionServer is not ready (status: {health.Status}, reason: {health.Reason})");
            default:
                throw new DaemonHealthRefusedException(health,
                    "SessionServer answered health with an unrecognised reply");
        }
    }

    private async Task VerifyHealthAsync(CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HealthCheckTimeoutMs);

        var response = await _bridge.SendRequestAsync("health", null, timeoutCts.Token);

        if (response.Error is not null)
            throw new InvalidOperationException(
                $"SessionServer health check failed: {response.Error}");

        var health = DaemonHealthReply.Read(response.Result);
        ThrowUnlessReady(health);
        if (health.InstanceId is not null)
            DaemonInstanceId = health.InstanceId;
        if (response.Result is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var id))
            DaemonPid = id;

        DiagnosticLog.Log(
            $"[LocalSessionBridge] Health check passed (status: ok, instance: {DaemonInstanceId ?? "unknown"})");
    }

    private void OnBridgeNotification(object? sender, WorkspaceNotificationEventArgs e)
        => NotificationReceived?.Invoke(this, e);

    private void OnBridgeDisconnected(object? sender, TransportDisconnectedEventArgs e)
    {
        DiagnosticLog.Log($"[LocalSessionBridge] Bridge disconnected: {e.Reason}");
        Disconnected?.Invoke(this, e);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _bridge.NotificationReceived -= OnBridgeNotification;
        _bridge.Disconnected -= OnBridgeDisconnected;
        _bridge.Dispose();

        _socket.Dispose();

        // Detach only — do NOT kill the daemon. It is persistent so a future GUI launch can
        // reconnect to its live sessions (the tmux contract). The daemon was spawned detached
        // and outlives this process; idle session managers are pruned by its own sweep. We only
        // release our handle to it here.
        _serverProcess?.Dispose();

        DiagnosticLog.Log("[LocalSessionBridge] Disposed (daemon left running for reconnect)");

        try { Closed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { DiagnosticLog.Log($"[LocalSessionBridge] Closed handler threw: {ex.Message}"); }
    }

    /// <inheritdoc cref="ISessionBridge.Closed"/>
    public event EventHandler? Closed;
}
