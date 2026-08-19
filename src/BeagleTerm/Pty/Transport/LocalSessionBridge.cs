using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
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
internal sealed class LocalSessionBridge : ISessionBridge
{
    private const int StartTimeoutMs = 10_000;
    // 15s (not 5s) to survive a cold PowerShell runspace open on a freshly-spawned or just-woken
    // daemon — the same cold-runspace slowness that forced the WSL bridge verify timeout to 15s.
    // A too-tight budget here reads a merely-slow daemon as dead.
    private const int HealthCheckTimeoutMs = 15_000;

    // System-wide (per-user) name for the spawn guard mutex. Serializes the
    // "probe-for-existing → spawn-fresh" critical section across concurrently launching GUIs so
    // two processes can't both miss the discovery file and each spawn a daemon (the second would
    // orphan the first). Named mutexes are cross-process on Windows (the primary GUI platform);
    // on other platforms this degrades to a process-local guard, which is harmless.
    private static readonly string SpawnMutexName =
        $"beagle-term-local-daemon-spawn-{Environment.UserName}";

    // Null when we ATTACHED to a pre-existing daemon rather than spawning one ourselves.
    private readonly Process? _serverProcess;
    private readonly Socket _socket;
    private readonly SessionBridge _bridge;
    private int _disposed;

    public string Host => "local";

    public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
    public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    private LocalSessionBridge(Process? serverProcess, Socket socket, SessionBridge bridge)
    {
        _serverProcess = serverProcess;
        _socket = socket;
        _bridge = bridge;
        _bridge.NotificationReceived += OnBridgeNotification;
        _bridge.Disconnected += OnBridgeDisconnected;
    }

    /// <summary>Connects a client Unix domain socket to the daemon and wraps it in a stream.</summary>
    private static async Task<(Socket Socket, NetworkStream Stream)> ConnectUdsAsync(
        string socketPath, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            return (socket, new NetworkStream(socket, ownsSocket: true));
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

    private static async Task<LocalSessionBridge?> TryCreateCoreAsync(CancellationToken ct)
    {
        // tmux-like reconnect: if a local daemon from a previous GUI run is still alive,
        // attach to it (preserving its session state) instead of spawning a fresh server.
        var probeStart = PerfTrace.Now();
        var existing = await TryConnectExistingAsync(ct);
        PerfTrace.RecordSince("connect.stage", probeStart, "local:probe");
        if (existing is not null)
            return existing;

        // Serialize probe+spawn across concurrently launching GUIs so we don't spawn duplicate
        // daemons. Best-effort: if the mutex can't be acquired (contention timeout, platform
        // limitation, abandoned mutex), fall through and spawn — correctness never depends on it.
        Mutex? spawnMutex = null;
        var holdsMutex = false;
        try
        {
            spawnMutex = new Mutex(initiallyOwned: false, SpawnMutexName);
            var mutexStart = PerfTrace.Now();
            try { holdsMutex = spawnMutex.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (AbandonedMutexException) { holdsMutex = true; } // prior owner died mid-spawn; we own it now
            PerfTrace.RecordSince("connect.stage", mutexStart, "local:spawnlock");

            if (holdsMutex)
            {
                // Re-probe under the lock: another GUI may have spawned the daemon while we waited.
                var raceStart = PerfTrace.Now();
                var raced = await TryConnectExistingAsync(ct);
                PerfTrace.RecordSince("connect.stage", raceStart, "local:reprobe");
                if (raced is not null)
                    return raced;
            }

            return await SpawnFreshAsync(ct);
        }
        finally
        {
            if (holdsMutex)
            {
                try { spawnMutex!.ReleaseMutex(); } catch { /* best effort */ }
            }
            spawnMutex?.Dispose();
        }
    }

    /// <summary>Spawns a fresh local SessionServer daemon and connects a bridge to it.</summary>
    private static async Task<LocalSessionBridge?> SpawnFreshAsync(CancellationToken ct)
    {
        var serverPath = FindServerBinary();
        if (serverPath is null)
        {
            DiagnosticLog.Log("[LocalSessionBridge] Server binary not found, falling back to in-process");
            return null;
        }

        Process? process = null;
        Socket? socket = null;

        try
        {
            var spawnStart = PerfTrace.Now();
            process = StartServerProcess(serverPath);
            var socketPath = await ReadSocketPathFromStdoutAsync(process, ct);
            // Cold .NET start of the daemon lives here. Measured at ~150ms on Windows, which is
            // NOT the dominant local stage — this comment used to claim it was, and optimising
            // here would have bought nothing. The real cost is the PowerShell SDK coming up
            // inside the daemon (~1.5s one-time, ~0.6s per further session); see
            // tests/BeagleTerm.Tests/Perf/LocalStartupCostProbe.cs for the breakdown, and
            // Program.WarmPowerShellInBackground for where that is now paid instead.
            PerfTrace.RecordSince("connect.stage", spawnStart, "local:spawn");

            DiagnosticLog.Log($"[LocalSessionBridge] Server started on socket {socketPath} (pid {process.Id})");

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
            // First RPC against a cold runspace — the known slow spot on un-pre-warmed hosts.
            var verifyStart = PerfTrace.Now();
            await localBridge.VerifyHealthAsync(ct);
            PerfTrace.RecordSince("connect.stage", verifyStart, "local:verify");

            return localBridge;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[LocalSessionBridge] Failed to create: {ex.Message}");
            socket?.Dispose();
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(); } catch { }
                process.Dispose();
            }
            throw;
        }
    }

    public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null,
        CancellationToken ct = default)
        => _bridge.SendRequestAsync(method, @params, ct);

    public Task SendNotificationAsync(string method, object? @params = null,
        CancellationToken ct = default)
        => _bridge.SendNotificationAsync(method, @params, ct);

    /// <summary>
    /// Attempts to reconnect to a local daemon recorded by a previous run. Returns the bridge
    /// on success, or null when there is no live daemon (so the caller spawns a fresh one).
    /// A connect + health probe authenticates the endpoint against PID reuse; on any failure
    /// the stale discovery entry is cleared so the caller falls back to a clean spawn.
    /// </summary>
    private static async Task<LocalSessionBridge?> TryConnectExistingAsync(CancellationToken ct)
    {
        var endpoint = BeagleTerm.Utilities.LocalServerDiscovery.ReadLive();
        if (endpoint is null)
            return null;

        Socket? socket = null;
        try
        {
            NetworkStream stream;
            (socket, stream) = await ConnectUdsAsync(endpoint.SocketPath, ct);

            var reader = new StreamReader(stream, bufferSize: 65536);
            var writer = new StreamWriter(stream) { AutoFlush = true };

            var bridge = new SessionBridge(reader, writer, "local");
            // Read loop must outlive the connect token — see the note in SpawnFreshAsync.
            bridge.StartReading();

            // serverProcess is null — we did NOT spawn this daemon, so we must not own its lifetime.
            var localBridge = new LocalSessionBridge(null, socket, bridge);
            await localBridge.VerifyHealthAsync(ct);

            DiagnosticLog.Log(
                $"[LocalSessionBridge] Reconnected to existing local daemon (pid {endpoint.Pid}, socket {endpoint.SocketPath})");
            return localBridge;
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
            // ReadLive re-checks the recorded PID: if it's gone, the entry is truly stale — clear it
            // so the caller spawns fresh. If the PID is still alive, the daemon is merely BUSY (e.g. a
            // slow health probe against a cold/loaded runspace); clearing here would orphan its
            // sessions (undiscoverable, invisible to --stop-local) AND let the caller spawn a
            // duplicate daemon. Surface the transient failure instead of silently spawning.
            if (BeagleTerm.Utilities.LocalServerDiscovery.ReadLive() is null)
            {
                DiagnosticLog.Log(
                    $"[LocalSessionBridge] Recorded local daemon (pid {endpoint.Pid}) is gone: {ex.Message}; spawning fresh");
                BeagleTerm.Utilities.LocalServerDiscovery.Clear();
                return null;
            }

            DiagnosticLog.Log(
                $"[LocalSessionBridge] Local daemon (pid {endpoint.Pid}) is alive but unreachable: {ex.Message}; " +
                "leaving discovery intact to avoid orphaning its sessions");
            throw new InvalidOperationException(
                $"Local session daemon (pid {endpoint.Pid}) is alive but did not respond in time.", ex);
        }
    }

    /// <summary>
    /// Locates the SessionServer binary relative to the app directory.
    /// Checks (in order):
    ///   1. Sibling SessionServer project's build output (dev: avoids assembly conflicts)
    ///   2. Framework-dependent DLL in app directory (production)
    ///   3. Self-contained apphost in app directory (production)
    /// </summary>
    private static string? FindServerBinary()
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
            foreach (var config in new[] { "Debug", "Release" })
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

        // Production: DLL alongside the main binary
        var dll = Path.Combine(baseDir, "BeagleTerm.SessionServer.dll");
        if (File.Exists(dll))
            return dll;

        // Self-contained apphost (Linux)
        var apphost = Path.Combine(baseDir, "BeagleTerm.SessionServer");
        if (File.Exists(apphost))
            return apphost;

        // Self-contained apphost (Windows)
        var exePath = Path.Combine(baseDir, "BeagleTerm.SessionServer.exe");
        if (File.Exists(exePath))
            return exePath;

        return null;
    }

    private static Process StartServerProcess(string serverPath)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // Set PSHOME for the child process (PS SDK needs it to find assemblies)
        psi.Environment["PSHOME"] = AppContext.BaseDirectory;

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

        var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start local SessionServer process");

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

    private static async Task<string> ReadSocketPathFromStdoutAsync(Process process, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(StartTimeoutMs);

        var line = await process.StandardOutput.ReadLineAsync(timeoutCts.Token);

        if (string.IsNullOrWhiteSpace(line))
        {
            var exitInfo = process.HasExited ? $" (exited with code {process.ExitCode})" : "";
            throw new InvalidOperationException(
                $"SessionServer did not report a socket path (got: '{line}'){exitInfo}");
        }

        return line.Trim();
    }

    private async Task VerifyHealthAsync(CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HealthCheckTimeoutMs);

        var response = await _bridge.SendRequestAsync("health", null, timeoutCts.Token);

        if (response.Error is not null)
            throw new InvalidOperationException(
                $"SessionServer health check failed: {response.Error}");

        var status = response.Result?.GetProperty("status").GetString();
        if (status != "ok")
        {
            var reason = response.Result?.TryGetProperty("reason", out var r) == true
                ? r.GetString()
                : "unknown";
            throw new InvalidOperationException(
                $"SessionServer is not ready (status: {status}, reason: {reason})");
        }

        DiagnosticLog.Log("[LocalSessionBridge] Health check passed (status: ok)");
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
    }
}
