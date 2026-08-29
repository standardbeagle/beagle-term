using System.Collections.Concurrent;
using System.Management.Automation.Runspaces;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Lightweight daemon that holds PTY master fds so sessions survive GUI restarts.
/// Exposes JSON-RPC 2.0 over a Unix domain socket for GUI communication.
/// </summary>
public sealed class SessionServer : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _clientPsSessions = new();
    private readonly ConcurrentDictionary<string, string> _reattachIndex = new();

    /// <summary>
    /// Identifies THIS daemon process. Regenerated every start, because everything above is
    /// in-memory: a restart takes every PTY, runspace and agent chat with it, and leaves the
    /// reattach index empty.
    ///
    /// <para>
    /// Clients need that distinction and cannot otherwise make it. A recorded session that is not
    /// in the live list means one of two very different things — it exited on its own while the
    /// client was away (forget it), or this daemon is not the daemon that owned it (keep it, and
    /// tell the user their sessions were interrupted). Comparing instance ids separates the two.
    /// A GUID rather than the pid, because pids are recycled.
    /// </para>
    /// </summary>
    public static readonly string InstanceId = Guid.NewGuid().ToString("N");

    // Detached (reattachable) session managers are kept alive across client disconnect for
    // the tmux contract; this sweep disposes ones never reattached so runspaces don't leak.
    private static readonly TimeSpan AbandonedSessionTtl = TimeSpan.FromMinutes(10);

    // Exited PTY processes are retained this long so a GUI that was disconnected when the process
    // exited still sees the exit code on reattach; after that they are disposed so the PTY master
    // fd is released rather than held for the daemon's lifetime.
    private static readonly TimeSpan ExitedProcessTtl = TimeSpan.FromMinutes(10);
    private Timer? _abandonedSweepTimer;

    // Idle self-shutdown: when the client count has been 0 continuously for _idleShutdown, the
    // server invokes _onIdleShutdown (cancels the run loop) and exits. Guards a persistent local
    // daemon against being orphaned by a hard GUI crash, and keeps tests from leaving daemons.
    private Timer? _idleTimer;
    private TimeSpan _idleShutdown = TimeSpan.Zero;
    private Action? _onIdleShutdown;
    private long _idleSinceTicks; // UTC ticks when the server last became client-less; 0 = has clients
    private readonly AiSessionManager _aiManager = new();
    private readonly SessionRpcHandler _sessionHandler;
    private readonly PsRpcHandler _psHandler;
    private readonly FileRpcHandler _fileHandler;
    private readonly AiRpcHandler _aiHandler;
    private readonly CopilotRpcHandler _copilotHandler;
    private readonly AcpRpcHandler _acpHandler;
    private readonly ProcessRpcHandler _processHandler;
    private readonly SmRpcHandler _smHandler;
    private readonly NetRpcHandler _netHandler;
    private readonly Capabilities.CapabilityComposition _capabilities;
#pragma warning disable CS0618 // SessionServer runs on remote hosts where KDL is still the persistence layer
    private readonly SessionRegistry _registry;
#pragma warning restore CS0618
    private readonly string _socketPath;
    private readonly string _pidPath;
    private readonly string _authKeyPath;

    private Socket? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;
    private int _disposed;
    private readonly bool _localMode;
    private readonly int _requestedPort;

    public string SocketPath => _socketPath;

    /// <summary>
    /// The Unix domain socket path the server is listening on in local mode.
    /// Empty until <see cref="StartLocalAsync"/> has bound the socket.
    /// </summary>
    public string LocalSocketPath { get; private set; } = string.Empty;

    /// <summary>
    /// The authentication key that bridge clients must provide before issuing commands.
    /// In local mode this is unused because local clients are trusted.
    /// </summary>
    public string AuthKey { get; }

    public SessionServer()
    {
        _socketPath = BeagleTerm.Utilities.SocketPathBuilder.Build("session-server");
        _pidPath = Path.ChangeExtension(_socketPath, ".pid");
        _authKeyPath = _socketPath + ".key";
#pragma warning disable CS0618
        _registry = new SessionRegistry();
#pragma warning restore CS0618
        AuthKey = TerminalSocketAuth.GenerateKey();
        _psHandler = new PsRpcHandler(_sessionManagers, _clientPsSessions);
        _fileHandler = new FileRpcHandler();
        _aiHandler = new AiRpcHandler(_aiManager, _clients);
        _copilotHandler = new CopilotRpcHandler(_clients);
        _acpHandler = new AcpRpcHandler(_clients);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients);
        _smHandler = new SmRpcHandler(_sessionManagers, _clientPsSessions, _reattachIndex);
        _netHandler = new NetRpcHandler();
        _sessionHandler = new SessionRpcHandler(_sessions, _clients, _sessionManagers, _psHandler);
        _capabilities = Capabilities.CapabilityComposition.Create();
    }

    /// <summary>
    /// Creates a SessionServer in local mode. The server binds a per-user Unix domain socket
    /// (owner-only permissions) rather than a loopback TCP port, so access is gated by the OS
    /// filesystem — no other local user/process can connect — instead of trusting anyone who can
    /// reach 127.0.0.1. Authentication is unnecessary because the socket permission IS the boundary.
    /// (AF_UNIX requires Windows 10 1803+ / recent macOS &amp; Linux.)
    /// </summary>
    /// <param name="port">
    /// Socket-name seed. 0 (production) → the well-known per-user <c>local-server</c> socket that
    /// the discovery handshake reconnects to. Nonzero → an isolated <c>local-server-{port}</c>
    /// socket, so parallel in-process test daemons don't collide on a single well-known path
    /// (the OS-assigned-port isolation the prior TCP mode provided for free).
    /// </param>
    public SessionServer(int port)
    {
        _localMode = true;
        _requestedPort = port;
        _socketPath = BeagleTerm.Utilities.SocketPathBuilder.Build(
            port == 0 ? "local-server" : $"local-server-{port}");
        _pidPath = string.Empty;
        _authKeyPath = string.Empty;
#pragma warning disable CS0618
        _registry = new SessionRegistry();
#pragma warning restore CS0618
        AuthKey = string.Empty;
        _psHandler = new PsRpcHandler(_sessionManagers, _clientPsSessions);
        _fileHandler = new FileRpcHandler();
        _aiHandler = new AiRpcHandler(_aiManager, _clients);
        _copilotHandler = new CopilotRpcHandler(_clients);
        _acpHandler = new AcpRpcHandler(_clients);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients);
        _smHandler = new SmRpcHandler(_sessionManagers, _clientPsSessions, _reattachIndex);
        _netHandler = new NetRpcHandler();
        _sessionHandler = new SessionRpcHandler(_sessions, _clients, _sessionManagers, _psHandler);
        _capabilities = Capabilities.CapabilityComposition.Create();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Each step (CreateDirectory / SetUnixFileMode / Bind / WritePidFile / WriteAuthKeyFile)
        // can throw before the socket is ready; log the failing step + exception before
        // rethrowing so the failure is diagnosable instead of a silent early exit.
        try
        {
            var dir = Path.GetDirectoryName(_socketPath)!;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(dir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            if (File.Exists(_socketPath))
                File.Delete(_socketPath);

            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            _listener.Listen(10);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_socketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            WritePidFile();
            WriteAuthKeyFile();

            _acceptCts = new CancellationTokenSource();
            _acceptTask = AcceptLoopAsync(_acceptCts.Token);
            StartAbandonedSweep();
            PrewarmPowerShellEngine();

            ServerLog.Log($"StartAsync bound socket {_socketPath}, accept loop running");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"StartAsync FAILED: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Starts the server in local mode, binding a per-user Unix domain socket with owner-only
    /// permissions. Unlike the former loopback-TCP mode, the socket is reachable only by the
    /// owning user, so no other local process can issue RPCs to the daemon.
    /// </summary>
    public async Task StartLocalAsync(CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(_socketPath)!;
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (File.Exists(_socketPath))
            File.Delete(_socketPath);

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(10);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_socketPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        LocalSocketPath = _socketPath;

        _acceptCts = new CancellationTokenSource();
        _acceptTask = AcceptLoopAsync(_acceptCts.Token);
        StartAbandonedSweep();

        await Task.CompletedTask;
    }

    /// <summary>
    /// Opens (and discards) a PowerShell runspace in the background right after the
    /// socket binds, so the process-wide PowerShell engine — assembly load, type/format
    /// data, module init — is hot before the first real use. Cold first-runspace open on
    /// WSL was measured at ~10s (≈4-5s warm); paying that lazily on the first `health`
    /// probe blew the GUI's bridge-health timeout on connect/restore, and paying it on the
    /// first command made simple listings (e.g. ls) feel slow. Best-effort and fire-and-forget:
    /// failures here never affect serving, they just forfeit the warm-up.
    /// </summary>
    private void PrewarmPowerShellEngine()
    {
        _ = Task.Run(() =>
        {
            try
            {
                ServerLog.Log("PowerShell engine pre-warm starting");
                // ProbeReadiness opens+closes a runspace and caches the ("ok") result, so a
                // health probe arriving shortly after can return from cache instead of
                // opening its own cold runspace.
                var (status, _) = ProbeReadiness();
                ServerLog.Log($"PowerShell engine pre-warm complete: {status}");
            }
            catch (Exception ex)
            {
                ServerLog.Log($"PowerShell engine pre-warm failed (non-fatal): {ex.Message}");
            }
        });
    }

    /// <summary>Starts the periodic sweep that reaps detached-but-never-reattached SMs.</summary>
    private void StartAbandonedSweep()
    {
        _abandonedSweepTimer ??= new Timer(_ =>
        {
            SweepAbandonedSessionManagers();
            SweepExitedProcesses();
        }, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// Disposes session managers that have been detached longer than
    /// <see cref="AbandonedSessionTtl"/>, cleaning the URI index so reattach keys don't leak.
    /// </summary>
    internal void SweepAbandonedSessionManagers()
    {
        var cutoff = DateTime.UtcNow - AbandonedSessionTtl;
        foreach (var (id, sm) in _sessionManagers)
        {
            if (sm.DisconnectedAt is { } at && at < cutoff
                && _sessionManagers.TryRemove(id, out var dead))
            {
                // Remove by the namespaced IndexKey the session was registered under (set at
                // connect). The old raw-ConnectionUri removal missed sessionKey-keyed sessions
                // entirely, and would never match the now-namespaced keys.
                //
                // Value-conditional remove: only drop the index entry if it STILL points at this
                // swept SM. A concurrent sm.connect can rebind indexKey to a fresh live SM (SM-B)
                // between our TryRemove(id) above and here; an unconditional remove would orphan
                // SM-B from the reattach index — the next reconnect would then lose cwd/env/history
                // and spawn a third runspace. Mirrors the close path in SmRpcHandler (T-…:567).
                if (dead.IndexKey is { } reattachKey)
                    _reattachIndex.TryRemove(new KeyValuePair<string, string>(reattachKey, id));
                try { dead.Dispose(); } catch { /* best effort */ }
                ServerLog.Log($"Swept abandoned session manager {id} (detached > {AbandonedSessionTtl.TotalMinutes:F0}min)");
            }
        }
    }

    /// <summary>
    /// Disposes PTY processes that exited longer than <see cref="ExitedProcessTtl"/> ago, across
    /// every live session manager. Without this their PTY master fds stayed open for the daemon's
    /// lifetime (see <c>SessionManagerInstance.ReapExitedProcesses</c>); the TTL preserves the
    /// reattach window in which a returning GUI still learns the exit code.
    /// </summary>
    internal void SweepExitedProcesses()
    {
        var cutoff = DateTime.UtcNow - ExitedProcessTtl;
        foreach (var (id, sm) in _sessionManagers)
        {
            int reaped;
            try { reaped = sm.ReapExitedProcesses(cutoff); }
            catch (Exception ex)
            {
                // One bad session manager must not stop the sweep for the others.
                ServerLog.Log($"Exited-process sweep failed for {id}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }

            if (reaped > 0)
                ServerLog.Log($"Reaped {reaped} exited process(es) from session manager {id}");
        }

        // Backstop for index entries whose process died without an exit event reaching the
        // handler (e.g. disposed wholesale with a swept session manager).
        try
        {
            var pruned = _processHandler.PruneExitedProcesses();
            if (pruned > 0)
                ServerLog.Log($"Pruned {pruned} exited process(es) from the process index");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Process-index prune failed: {ex.GetType().Name}: {ex.Message}");
        }

        // Agent chats (ACP / Claude / Copilot) are retained past their agent's exit for the same
        // reason exited PTYs are: a GUI that was disconnected at that moment still learns of the
        // exit when it reattaches. Only the EXITED ones age out — a detached-but-running agent is
        // never swept, because reaping it is precisely the loss this retention exists to prevent.
        SweepExitedAgentSessions(cutoff);
    }

    /// <summary>
    /// Drops agent chat sessions whose agent exited before <paramref name="cutoff"/>. Each surface
    /// is isolated so one throwing handler cannot stop the others from being swept.
    /// </summary>
    internal void SweepExitedAgentSessions(DateTime cutoff)
    {
        PruneAgentSurface("acp", () => _acpHandler.PruneExitedSessions(cutoff));
        PruneAgentSurface("ai", () => _aiHandler.PruneExitedSessions(cutoff));
        PruneAgentSurface("copilot", () => _copilotHandler.PruneExitedSessions(cutoff));
    }

    private static void PruneAgentSurface(string kind, Func<int> prune)
    {
        try
        {
            var pruned = prune();
            if (pruned > 0)
                ServerLog.Log($"Pruned {pruned} exited {kind} session(s) from the agent journal");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Agent journal prune failed for {kind}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Saves all session metadata to the registry for crash recovery.
    /// </summary>
    public void SaveState()
    {
        _registry.Save(_sessionHandler.GetSessionInfos());
    }

    /// <summary>
    /// Enables idle self-shutdown: when no client has been connected for <paramref name="idle"/>,
    /// invokes <paramref name="onIdle"/> (typically to cancel the run loop). The server starts in
    /// the idle state, so a daemon that is spawned but never connected to — e.g. the GUI was hard-
    /// killed before/after connecting — reaps itself after the window. No-op when idle &lt;= 0.
    /// </summary>
    public void EnableIdleShutdown(TimeSpan idle, Action onIdle)
    {
        if (idle <= TimeSpan.Zero) return;
        _idleShutdown = idle;
        _onIdleShutdown = onIdle;
        Volatile.Write(ref _idleSinceTicks, DateTime.UtcNow.Ticks); // idle until the first client connects
        var period = TimeSpan.FromSeconds(Math.Clamp(idle.TotalSeconds / 4, 1, 5));
        _idleTimer = new Timer(_ => CheckIdle(), null, period, period);
        ServerLog.Log($"Idle self-shutdown armed: {idle.TotalSeconds:F0}s with no clients");
    }

    private void NoteClientConnected() => Volatile.Write(ref _idleSinceTicks, 0);

    private void NoteClientDisconnected()
    {
        // Only the transition to fully client-less (re)starts the idle clock.
        if (_clients.IsEmpty) Volatile.Write(ref _idleSinceTicks, DateTime.UtcNow.Ticks);
    }

    private void CheckIdle()
    {
        if (_idleShutdown <= TimeSpan.Zero || !_clients.IsEmpty) return;
        var since = Volatile.Read(ref _idleSinceTicks);
        if (since == 0) return;
        if (DateTime.UtcNow - new DateTime(since, DateTimeKind.Utc) < _idleShutdown) return;

        ServerLog.Log("Idle self-shutdown: no clients for the configured window — exiting.");
        try { _idleTimer?.Dispose(); } catch { /* best effort */ }
        _idleTimer = null;
        _onIdleShutdown?.Invoke();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var clientSocket = await _listener!.AcceptAsync(cancellationToken);
                var client = new ServerClient(clientSocket);

                if (_clients.TryAdd(client.Id, client))
                {
                    NoteClientConnected();
                    _ = HandleClientAsync(client, cancellationToken).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            Console.Error.WriteLine(
                                $"Client {client.Id} error: {t.Exception?.InnerException?.Message}");
                        }
                    }, TaskScheduler.Default);
                }
                else
                {
                    await client.DisposeAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Accept error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Registers a stream-backed client and processes it. Used by in-process test harnesses.
    /// </summary>
    internal async Task HandleStreamClientAsync(ServerClient client, CancellationToken cancellationToken)
    {
        _clients.TryAdd(client.Id, client);
        await HandleClientAsync(client, cancellationToken);
    }

    private async Task HandleClientAsync(ServerClient client, CancellationToken cancellationToken)
    {
        // Lambda, not a method group: ServerLog.Log's [CallerMemberName] parameter makes it a
        // two-arg method that no Action<string> can bind to.
        var scheduler = new ClientDispatchScheduler(msg => ServerLog.Log(msg));
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await client.ReadLineAsync(cancellationToken);
                if (line is null) break; // EOF, cancellation, faulted socket, or I/O error

                var request = JsonRpcProtocol.TryParseRequest(line);
                if (request is null)
                {
                    // A single malformed line (e.g. a truncated frame from a flaky SSH exec channel)
                    // must NOT tear down the whole connection and dispose all its session state.
                    // Reply with a JSON-RPC parse error and keep serving this client.
                    await client.WriteErrorAsync(null, JsonRpcProtocol.ParseError,
                        "Parse error", cancellationToken);
                    continue;
                }

                // NOT awaited: this loop is the only reader of the connection, so awaiting a
                // handler here made every slow request block the ones behind it — an agent turn
                // waiting on a rate-limited API held up a new tab's sm.connect until the client's
                // own deadline killed it. The scheduler keeps order where order is meaningful
                // (a PTY's keystrokes, a session's command queue, one agent conversation) and
                // lets unrelated streams proceed. See ClientDispatchScheduler.
                var orderingKey = DispatchOrdering.KeyFor(request, client.IsAuthenticated);
                scheduler.Run(orderingKey,
                    () => DispatchAsync(client, request, cancellationToken));
            }
        }
        finally
        {
            // The read loop ending no longer means the client is quiescent. Let in-flight
            // handlers finish before cleanup tears their sessions down — bounded, so one wedged
            // handler delays the cleanup rather than preventing it.
            await scheduler.DrainAsync(TimeSpan.FromSeconds(5));
            await CleanupDisconnectedClientAsync(client);
        }
    }

    /// <summary>
    /// Test seam: when set, invoked as an extra cleanup step so a test can force a faulting step
    /// and verify the rest of the sequence still runs. Production leaves this null.
    /// </summary>
    internal Action? ClientCleanupFaultHookForTest { get; set; }

    /// <summary>
    /// Lets go of everything a disconnected client owned, then deregisters and disposes it.
    ///
    /// <para>
    /// "Lets go of" is doing real work in that sentence, because the steps below split two ways
    /// and the split is the whole tmux contract:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Released, still alive</b> — PTY sessions, reattachable session managers, PTY
    /// processes, agent chats. The client reclaims them on reconnect. Closing any of these here
    /// is the bug this file has already shipped twice.</item>
    /// <item><b>Destroyed</b> — filetree watchers, DB connections, <c>net.watch</c> pollers, and
    /// non-reattachable <c>ps.*</c> session managers. These belong to the CONNECTION, have no
    /// reattach story, and leak if left.</item>
    /// </list>
    /// <para>
    /// Every step is fault-isolated. This runs from a <c>finally</c> on the most failure-prone
    /// path in the app (VPN drop, GUI crash) — precisely when a teardown is most likely to throw —
    /// and an escaping exception would skip all later steps, leaving the client in the registry
    /// with its socket undisposed and the idle-shutdown clock never restarted. It would also mask
    /// the original disconnect exception. A step that fails is logged and the sequence continues.
    /// </para>
    /// </summary>
    internal async Task CleanupDisconnectedClientAsync(ServerClient client)
    {
        // Detach from any sessions this client was attached to
        RunCleanupStep("session.detach", () => _sessionHandler.DetachClient(client.Id));

        // NOT "dispose all session managers", which is what this comment used to say: a
        // reattachable SM (one with a ConnectionUri) is kept alive and merely marked
        // disconnected, so a reconnect recovers its cwd/env/history. Only non-reattachable
        // ps.* managers are disposed. See PsRpcHandler.CleanupClient.
        RunCleanupStep("ps", () => _psHandler.CleanupClient(client.Id));

        // Release — never close — this client's agent chats. They keep running detached, exactly
        // like its PTY sessions and PTY processes, and it reclaims them with acp.attach /
        // ai.attach / copilot.attach on reconnect. See .claude/rules/tmux-architecture.md.
        RunCleanupStep("ai", () => _aiHandler.CleanupClient(client.Id));
        await RunCleanupStepAsync("copilot", () => _copilotHandler.CleanupClient(client.Id));
        RunCleanupStep("acp", () => _acpHandler.CleanupClient(client.Id));

        // Also a release, for the same reason: this drops the client's OWNERSHIP claims so a
        // later process.exited is not addressed to a dead connection, and deliberately leaves
        // the process index intact so the processes stay resolvable for process.attach.
        RunCleanupStep("process", () => _processHandler.CleanupClient(client.Id));

        // Ownership is not the whole of it: the PTY itself is still bound to this (now dead)
        // client, and while it is, the state says Running — which process.attach cannot come
        // back from. Detaching here is what makes a restored terminal reconnect instead of
        // rendering empty forever.
        RunCleanupStep("process.detach", () => _processHandler.DetachClientProcesses(client));

        // Destroyed from here down. A net.watch poller belongs to the connection that asked for
        // it — there is nothing to reattach to, and an unstopped one polls forever.
        RunCleanupStep("net", () => _netHandler.CleanupClient(client.Id));

        // Tear down any filetree watches this client opened (disposes their FileSystemWatchers
        // and event subscriptions) so a dropped connection leaks nothing.
        RunCleanupStep("filetree", () => _capabilities.FileTree.CleanupClient(client.Id));
        RunCleanupStep("db", () => _capabilities.Db.CleanupClient(client.Id));

        if (ClientCleanupFaultHookForTest is { } faultHook)
            RunCleanupStep("test-fault-hook", faultHook);

        // The deregister/dispose tail must run even when a step above failed, or the client leaks.
        RunCleanupStep("deregister", () =>
        {
            _clients.TryRemove(client.Id, out _);
            NoteClientDisconnected();
        });
        await RunCleanupStepAsync("dispose", () => client.DisposeAsync().AsTask());
    }

    private static void RunCleanupStep(string step, Action action)
    {
        try { action(); }
        catch (Exception ex) { LogCleanupFault(step, ex); }
    }

    private static async Task RunCleanupStepAsync(string step, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { LogCleanupFault(step, ex); }
    }

    private static void LogCleanupFault(string step, Exception ex) =>
        ServerLog.Log($"Client cleanup step '{step}' threw: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Test seam: when set, invoked at the top of the dispatch try-block so a test can force a
    /// handler-style fault and verify the top-level safety-net catch scrubs it. Production leaves
    /// this null (a single null-check on the dispatch path).
    /// </summary>
    internal Func<JsonRpcRequest, Task>? DispatchFaultHookForTest { get; set; }

    internal async Task DispatchAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Method is not "session.input" and not "ai.input") // Don't log high-frequency input
            ServerLog.Log($"<< {request.Method} id={request.Id} client={client.Id[..8]}");

        // In local mode all clients are trusted — auto-authenticate on first request.
        // LOAD-BEARING: this skips the auth handshake entirely, so it is only safe while the local
        // transport is reachable solely by this user (a user-private named pipe / unix socket at a
        // per-user path). If the local endpoint ever becomes a shared TCP port or a world-accessible
        // socket, this auto-auth must be gated on a peer-identity / credential check first.
        if (_localMode && !client.IsAuthenticated)
            client.SetAuthenticated();

        // Auth-first: reject all methods except "auth" and "health" before authentication
        if (!client.IsAuthenticated && request.Method is not "auth" and not "health")
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthRequired,
                    "Authentication required. Call 'auth' first.", cancellationToken);
            }
            return;
        }

        // Heartbeat for the whole dispatch, not for a list of known-slow methods: any handler can
        // block this client's request loop (dispatch is sequential per client), and a client with
        // a fixed deadline cannot otherwise distinguish that from a dead daemon.
        await using var progress = RequestProgress.Begin(client, request, cancellationToken);

        try
        {
            if (DispatchFaultHookForTest is { } faultHook) await faultHook(request);
            switch (request.Method)
            {
                case "health":
                    await HandleHealth(client, request, cancellationToken);
                    break;
                case "auth":
                    await HandleAuth(client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("session."):
                    await _sessionHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("ps."):
                    await _psHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("sm."):
                    await _smHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("capabilities."):
                    await _capabilities.Capabilities.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("file."):
                    await _fileHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("filetree."):
                    await _capabilities.FileTree.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("git."):
                    await _capabilities.Git.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("db."):
                    await _capabilities.Db.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("process."):
                    await _processHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("ai."):
                    await _aiHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("copilot."):
                    await _copilotHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("acp."):
                    await _acpHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("net."):
                    await _netHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                default:
                    if (!request.IsNotification)
                    {
                        await client.WriteErrorAsync(request.Id, JsonRpcProtocol.MethodNotFound,
                            $"Method '{request.Method}' not found", cancellationToken);
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Server shutdown or client teardown — let the read loop unwind and clean up.
            throw;
        }
        catch (Exception ex)
        {
            // A handler faulted on a single request (bad params, transient IO, a bug). Surface it
            // as a JSON-RPC error and keep the connection alive — one malformed request must not
            // tear down every session attached to this client (tmux-style detach on crash).
            ServerLog.Log($"!! dispatch error method={request.Method} id={request.Id} " +
                $"client={client.Id[..8]}: {ex.GetType().Name}: {ex.Message}");
            if (!request.IsNotification)
            {
                // Opaque public message only — raw detail (paths, IO internals) stays in ServerLog.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    RpcErrorScrub.PublicInternalError, cancellationToken);
            }
        }
    }

    private async Task HandleHealth(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IsNotification)
            return;

        var (status, reason) = ProbeReadiness();

        if (reason is not null)
        {
            await client.WriteResponseAsync(request.Id,
                new { status, reason, pid = Environment.ProcessId, instanceId = InstanceId },
                cancellationToken);
        }
        else
        {
            await client.WriteResponseAsync(request.Id,
                new { status, pid = Environment.ProcessId, instanceId = InstanceId },
                cancellationToken);
        }
    }

    private static readonly object _probeLock = new();
    private static (string Status, string? Reason)? _lastProbeResult;
    private static DateTime _lastProbeTime = DateTime.MinValue;
    private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Probes whether the server can actually create new sessions by attempting
    /// to open and immediately close a PowerShell runspace. Returns ("ok", null)
    /// when healthy, or ("degraded", reason) when the process is alive but unable
    /// to serve new sessions (e.g., runspace pool exhausted).
    /// Results are cached for 5 seconds to avoid the expensive runspace open/close
    /// on every health check call.
    /// </summary>
    internal static (string Status, string? Reason) ProbeReadiness()
    {
        lock (_probeLock)
        {
            if (_lastProbeResult.HasValue && DateTime.UtcNow - _lastProbeTime < ProbeCacheTtl)
            {
                return _lastProbeResult.Value;
            }
        }

        Runspace? probe = null;
        try
        {
            probe = RunspaceFactory.CreateRunspace();
            probe.Open();
            var result = ("ok", (string?)null);
            CacheProbeResult(result);
            return result;
        }
        catch (Exception ex)
        {
            var result = ("degraded", $"Runspace creation failed: {ex.Message}");
            CacheProbeResult(result);
            return result;
        }
        finally
        {
            if (probe is not null)
            {
                try { probe.Close(); } catch { }
                probe.Dispose();
            }
        }
    }

    private static void CacheProbeResult((string Status, string? Reason) result)
    {
        lock (_probeLock)
        {
            _lastProbeResult = result;
            _lastProbeTime = DateTime.UtcNow;
        }
    }

    private async Task HandleAuth(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var key = request.GetStringParam("key");

        if (key is null || !TerminalSocketAuth.ValidateKey(AuthKey, key))
        {
            if (!request.IsNotification)
            {
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.AuthFailed,
                    "Authentication failed", cancellationToken);
            }
            return;
        }

        client.SetAuthenticated();

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id, new { authenticated = true }, cancellationToken);
        }
    }

    private void WritePidFile()
    {
        File.WriteAllText(_pidPath, Environment.ProcessId.ToString());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_pidPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private void WriteAuthKeyFile()
    {
        File.WriteAllText(_authKeyPath, AuthKey);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_authKeyPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        _acceptCts?.Cancel();
        _abandonedSweepTimer?.Dispose();
        _idleTimer?.Dispose();

        // Save state for crash recovery before tearing down
        SaveState();

        // Dispose all sessions (kills PTY processes)
        _sessionHandler.DisposeAll();

        // Dispose all session managers
        foreach (var (_, sm) in _sessionManagers)
        {
            sm.Dispose();
        }
        _sessionManagers.Clear();

        // Dispose all AI sessions
        _aiManager.Dispose();

        // Dispose Copilot handler
        await _copilotHandler.DisposeAsync();
        await _acpHandler.DisposeAsync();

        // Dispose all filetree watches (server shutdown)
        _capabilities.Dispose();

        // Disconnect all clients
        var disconnectTasks = new List<ValueTask>();
        foreach (var (_, client) in _clients)
        {
            disconnectTasks.Add(client.DisposeAsync());
        }
        foreach (var t in disconnectTasks)
        {
            try { await t; } catch { }
        }
        _clients.Clear();

        try { _listener?.Close(); } catch { }
        try { _listener?.Dispose(); } catch { }

        if (_acceptTask != null)
        {
            try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        _acceptCts?.Dispose();

        // Clean up the socket (both modes now bind a Unix domain socket); pid + auth key files
        // exist only in the primary (remote) mode.
        try { if (!string.IsNullOrEmpty(_socketPath) && File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
        if (!_localMode)
        {
            try { if (File.Exists(_pidPath)) File.Delete(_pidPath); } catch { }
            try { if (File.Exists(_authKeyPath)) File.Delete(_authKeyPath); } catch { }
        }
    }
}

/// <summary>
/// A PTY session managed by the server, holding the Porta.Pty connection
/// and forwarding output to an attached client.
/// </summary>
internal sealed class ManagedSession : IDisposable
{
    private readonly IPtyConnection _connection;
    // Guards _outputBuffer AND _attachedClient publication, so attach/replay/append are serialized:
    // the read loop appends and drains under this lock's protection, and a client is only published
    // (Attach) / cleared (Detach) under it. All sections are short and synchronous — no await is
    // ever held across _bufferLock.
    private readonly object _bufferLock = new();
    private readonly DetachOutputRing _outputBuffer =
        new(DetachBufferLimits.ProcessMaxBytes, DetachBufferLimits.ProcessMaxChunks);

    /// <summary>
    /// The screen as it stands right now, kept current whether or not a client is attached.
    ///
    /// <para>
    /// Reattach paints this instead of replaying the ring. The <c>session.*</c> id-space used to
    /// be the odd one out — <c>process.*</c> painted while this replayed — so one tmux contract
    /// had two mechanisms and only one of them showed a full-screen program correctly. Guarded by
    /// <see cref="_bufferLock"/>, the same lock the ring uses.
    /// </para>
    /// </summary>
    private readonly PtyScreen _screen;
    // Serializes the two drainers (attach-time replay and post-append live delivery) so buffered
    // output always precedes live output and no chunk is sent twice or stranded.
    private readonly SemaphoreSlim _deliverGate = new(1, 1);
    // Set by Attach(expectPaint: true), cleared once the paint has been attempted. While set, the
    // live drain holds everything in the ring: a screen paint is only correct if the client has
    // seen nothing yet, and Attach and the paint are separated by an await. See Attach.
    private bool _paintPending;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private volatile ServerClient? _attachedClient;
    private int _disposed;
    private int _isRunning = 1;
    private int? _pendingExitCode;

    public string Id { get; }
    public string Name { get; set; }
    public string Command { get; }
    public string Cwd { get; }
    public int Pid => _connection.Pid;
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    public int? ExitCode { get; private set; }
    public DateTime Created { get; } = DateTime.UtcNow;
    public DateTime LastAttached { get; private set; } = DateTime.UtcNow;
    public string? AttachedClientId => _attachedClient?.Id;

    /// <summary>Decoded bytes currently held in the detach buffer (diagnostics/tests).</summary>
    internal long BufferedBytes { get { lock (_bufferLock) return _outputBuffer.BufferedBytes; } }

    /// <summary>Chunks currently held in the detach buffer (diagnostics/tests).</summary>
    internal int BufferedChunkCount { get { lock (_bufferLock) return _outputBuffer.Count; } }

    /// <summary>
    /// The connection that owns this session (last attached). Unlike <see cref="AttachedClientId"/>
    /// this is NOT cleared on <see cref="Detach"/>, so a process exit can still be pushed to the
    /// owning connection while the session is detached but the connection is still alive — the VPN
    /// reliability contract. Cross-connection isolation still holds: only the owner is notified,
    /// never every client. When the owning connection has dropped, delivery is a no-op and the exit
    /// is reconciled on reattach via session.list.
    /// </summary>
    public string? OwnerClientId { get; private set; }

    /// <summary>
    /// Fired when the PTY process exits.
    /// </summary>
    public event Action<string, int>? Exited;

    /// <param name="cols">
    /// PTY width. Passed in rather than defaulted because the screen is laid out at this width:
    /// a session created at 200 columns whose screen assumed 80 paints its first snapshot with
    /// the wrong wrapping, and nothing corrects it until the client happens to resize.
    /// </param>
    /// <param name="rows">PTY height, for the same reason.</param>
    public ManagedSession(string id, string name, string command, string cwd,
        IPtyConnection connection, int cols = 80, int rows = 24)
    {
        Id = id;
        Name = name;
        Command = command;
        Cwd = cwd;
        _connection = connection;
        _screen = new PtyScreen($"Session {Id}", cols, rows);
        _connection.ProcessExited += OnProcessExited;
    }

    public void StartReading()
    {
        _readCts = new CancellationTokenSource();
        _readTask = ReadOutputAsync(_readCts.Token);

        // If process already exited before reading started, OnProcessExited
        // called _readCts?.CancelAfter() which was a no-op (CTS didn't exist yet).
        // Apply the drain timeout now.
        if (_pendingExitCode is not null)
            _readCts.CancelAfter(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Publishes <paramref name="client"/> as the attached client.
    /// </summary>
    /// <param name="expectPaint">
    /// Whether a <see cref="ReplayBufferedOutputAsync"/> paint follows. When true, live delivery
    /// is held back until that paint has been sent.
    /// <para>
    /// This is not an optimisation, it is a correctness requirement. Attaching and painting are
    /// two calls with an <c>await</c> between them (the attach RESPONSE is written in the gap), so
    /// live chunks could reach the client first — and then the paint, which reflects the same
    /// screen, delivered them a second time. The observable symptom was a duplicated chunk spliced
    /// into an otherwise contiguous stream. A screen paint is only correct if the client has seen
    /// nothing yet, so nothing may be sent until it lands.
    /// </para>
    /// <para>
    /// Pass false only when there is nothing to paint (a brand-new session). A caller that passes
    /// true and never calls <see cref="ReplayBufferedOutputAsync"/> stalls this session's output.
    /// </para>
    /// </param>
    public void Attach(ServerClient client, bool expectPaint = true)
    {
        // Publish the client under the same lock that guards the buffer, so a live append racing
        // the attach cannot observe a half-published state (fixes the out-of-order / stranded-chunk
        // races). Actual delivery of buffered output happens in ReplayBufferedOutputAsync below.
        lock (_bufferLock)
        {
            _attachedClient = client;
            OwnerClientId = client.Id;
            LastAttached = DateTime.UtcNow;
            _paintPending = expectPaint;
        }
    }

    /// <summary>
    /// Brings the attached client up to date after it stopped receiving output.
    ///
    /// <para>
    /// Paints the current screen, exactly as the <c>process.*</c> id-space does. The ring is the
    /// fallback, not the mechanism: if a snapshot cannot be produced or delivered, the buffered
    /// output is drained instead, so a serializer fault degrades to the pre-emulator behaviour
    /// rather than to an empty terminal.
    /// </para>
    /// <para>
    /// Name kept for its callers; it no longer replays in the normal path.
    /// </para>
    /// </summary>
    public async Task ReplayBufferedOutputAsync()
    {
        // Hold the SAME gate the live drain uses. The snapshot is a delivery, and a delivery that
        // is not ordered against the drain can land after live output it was meant to precede:
        // the paint was previously sent outside the gate, so on a busy session the client could
        // receive live chunks first and then the catch-up screen spliced in behind them. That is
        // both a duplicate and a reordering, and it is what the gate's own comment already
        // promised would not happen.
        await _deliverGate.WaitAsync();
        try
        {
            ServerClient? client;
            string? snapshot;
            long watermark;
            lock (_bufferLock)
            {
                client = _attachedClient;
                snapshot = client is null ? null : _screen.TrySerialize();
                // Captured with the snapshot, under the lock that also guards Append and
                // _screen.Feed: it names exactly the chunks this snapshot reflects.
                watermark = _outputBuffer.NewestSeq;
            }

            if (client is not null && snapshot is not null && await TrySendOutputAsync(client, snapshot))
            {
                // Drop only what the snapshot actually covers. Clearing the whole ring here used
                // to discard chunks appended DURING the send — the screen never showed them and
                // the transcript no longer held them, so they were simply lost.
                lock (_bufferLock)
                    _outputBuffer.DropThrough(watermark);
            }

            // Send failed: nothing is discarded, so the next attempt can still deliver the ring.
        }
        finally
        {
            // Cleared whether or not the paint landed. On failure the ring still holds everything
            // and the drain below is the fallback delivery — leaving the flag set would stall the
            // session's output permanently rather than degrading to a replay.
            lock (_bufferLock)
                _paintPending = false;
            _deliverGate.Release();
        }

        // Outside the gate, because DeliverBufferedOutputAsync takes it itself. Unconditional:
        // after a successful paint the ring holds whatever arrived DURING it, and after a failed
        // one it still holds everything — either way the remainder has to go out, and either way
        // it goes out after the paint rather than racing it.
        await DeliverBufferedOutputAsync();
    }

    private async Task DeliverBufferedOutputAsync()
    {
        await _deliverGate.WaitAsync();
        try
        {
            while (true)
            {
                ServerClient client;
                long droppedBytes;
                bool hasChunk;
                string data = "";
                long seq = -1;
                lock (_bufferLock)
                {
                    if (_attachedClient is not { } attached)
                        return; // detached (or never attached): leave the buffer intact for next attach
                    if (_paintPending)
                        return; // attached but not yet painted: the paint must land first
                    client = attached;

                    // Emit a truncation marker first if output was dropped since the last one, so it
                    // lands in the stream where the gap occurred (ahead of the surviving chunks).
                    // Only PEEK the pending count here — it is committed after a confirmed send so a
                    // failed send doesn't silently swallow the marker.
                    droppedBytes = _outputBuffer.PendingDropBytes;
                    hasChunk = droppedBytes == 0 && _outputBuffer.TryPeek(out data, out seq);
                    if (droppedBytes == 0 && !hasChunk)
                        return; // fully drained
                }

                if (droppedBytes > 0)
                {
                    var markerData = DetachOutputRing.BuildDropMarkerData(droppedBytes);
                    if (!await TrySendOutputAsync(client, markerData))
                        return; // marker not committed — retried on the next attach
                    lock (_bufferLock)
                        _outputBuffer.CommitDropMarker(droppedBytes);
                    continue; // the marker does not consume a buffered chunk
                }

                if (!await TrySendOutputAsync(client, data))
                    return; // write failed: chunk stays buffered, client detached — replays next attach
                lock (_bufferLock)
                    _outputBuffer.RemoveOldest(seq);
            }
        }
        finally
        {
            _deliverGate.Release();
        }
    }

    /// <summary>
    /// Sends one output notification. On transport failure (VPN blip — the exact case this buffer
    /// exists for) detaches the client so the unsent tail is retained and replayed on reattach,
    /// rather than being consumed and lost. Returns false when the send failed.
    /// </summary>
    private async Task<bool> TrySendOutputAsync(ServerClient client, string data)
    {
        var notification = JsonRpcProtocol.SerializeNotification("output", new
        {
            sessionId = Id,
            data
        });
        try
        {
            await client.WriteLineAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Defensive: WriteLineAsync currently swallows transport errors, but don't rely on it.
            ServerLog.Log($"Session {Id} output delivery threw: {ex.Message}");
        }

        // WriteLineAsync marks the client faulted (and returns) on a dead transport instead of
        // throwing. If the write didn't land, detach so the unsent chunk is retained and replayed
        // on the next attach rather than being consumed and lost (the VPN-blip contract).
        if (client.IsFaulted)
        {
            lock (_bufferLock)
                if (ReferenceEquals(_attachedClient, client))
                    _attachedClient = null;
            ServerLog.Log($"Session {Id} output delivery failed (client faulted), retained for replay on reattach");
            return false;
        }

        return true;
    }

    public void Detach()
    {
        lock (_bufferLock)
        {
            _attachedClient = null;
            // "Waiting for a paint" is meaningless with nobody attached, and the next Attach sets
            // it afresh. Harmless to leave set (the drain also requires a client) but it would be
            // a live hold with no owner, which is exactly the shape of state that later confuses
            // someone reading the drain.
            _paintPending = false;
        }
    }

    /// <summary>
    /// Detaches only if the currently attached client is <paramref name="clientId"/>, atomically
    /// under <c>_bufferLock</c>. Disconnect cleanup must use this rather than a check-then-act on
    /// <see cref="AttachedClientId"/>: a concurrent <see cref="Attach"/> can publish a NEW client
    /// between the check and the detach, and an unguarded <see cref="Detach"/> would then clear the
    /// freshly-attached client — stranding an idle session's buffered prompt (the "reattached but
    /// no prompt" symptom). Returns true if this call performed the detach.
    /// </summary>
    public bool DetachIf(string clientId)
    {
        lock (_bufferLock)
        {
            if (_attachedClient?.Id == clientId)
            {
                _attachedClient = null;
                _paintPending = false;
                return true;
            }
            return false;
        }
    }

    public void WriteInput(string data)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Session process has exited");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(data); }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid base64 input: {ex.Message}", nameof(data));
        }
        _connection.WriterStream.Write(bytes);
        _connection.WriterStream.Flush();
    }

    public void Resize(int cols, int rows)
    {
        if (!IsRunning)
            throw new InvalidOperationException("Session process has exited");

        _connection.Resize(cols, rows);

        // Keep the screen at the PTY's geometry, or the snapshot an attach produces is laid out
        // for the wrong width. Wrapped lines reflow rather than clip, so this preserves text.
        lock (_bufferLock)
            _screen.Resize(cols, rows);
    }

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        long totalBytes = 0;

        ServerLog.Log($"ReadOutputAsync started for session {Id}, hasClient={_attachedClient is not null}");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead;
                try
                {
                    // Bare ReadAsync ignores ct on Porta.Pty's blocking FileStream
                    // (dotnet/runtime#85560); CancellablePtyRead bounds the await.
                    // Dispose() Kills+disposes _connection, closing the master fd so
                    // the orphaned read unblocks.
                    bytesRead = await BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(
                        _connection.ReaderStream, buffer, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException ex)
                {
                    ServerLog.Log($"Session {Id} IOException during read: {ex.Message}");
                    break;
                }

                if (bytesRead == 0)
                {
                    ServerLog.Log($"Session {Id} EOF on reader (0 bytes)");
                    break;
                }

                totalBytes += bytesRead;
                var data = Convert.ToBase64String(buffer, 0, bytesRead);

                // Route EVERY chunk through the buffer, then drain to the attached client (if any).
                // Buffering first — rather than writing live output directly when a client happens
                // to be attached — is what makes attach/replay/append atomic: buffered chunks always
                // precede live ones, and a chunk appended during an in-flight attach is picked up by
                // this same drain instead of being stranded. When detached, the drain is a no-op and
                // the chunk waits in the (byte-capped) ring for the next attach.
                lock (_bufferLock)
                {
                    _outputBuffer.Append(data, bytesRead);

                    // Feed the screen from the same lock and the same chunk, so it and the ring
                    // can never disagree about what has been seen.
                    _screen.Feed(buffer.AsSpan(0, bytesRead));
                }
                await DeliverBufferedOutputAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: process exit drain timeout or server shutdown
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Session {Id} read error: {ex}");
        }

        long bufferedB, droppedB;
        lock (_bufferLock) { bufferedB = _outputBuffer.BufferedBytes; droppedB = _outputBuffer.DroppedBytes; }
        ServerLog.Log($"ReadOutputAsync ended for session {Id}: totalBytes={totalBytes} " +
            $"buffered={bufferedB}B droppedOverflow={droppedB}B");

        // The read loop may exit (via EIO/EOF) before OnProcessExited fires —
        // the PTY slave closes before Porta.Pty delivers the exit event.
        // Wait briefly for the exit event to arrive (skip if we're being disposed).
        if (_pendingExitCode is null && !cancellationToken.IsCancellationRequested)
        {
            for (int i = 0; i < 50 && _pendingExitCode is null; i++)
                await Task.Delay(100);
        }

        // Fire exit AFTER all output has been drained — this guarantees
        // clients receive all output notifications before session.exited.
        if (_pendingExitCode is null)
        {
            // ProcessExited event never fired (common on Windows ConPTY for
            // short-lived processes). Check if the process actually exited
            // and synthesize the exit notification so clients aren't left waiting.
            try
            {
                if (_connection.WaitForExit(0))
                {
                    ServerLog.Log($"Session {Id} process exited but ProcessExited event never fired — synthesizing exit code 0");
                    _pendingExitCode = 0;
                    Volatile.Write(ref _isRunning, 0);
                }
            }
            catch { /* WaitForExit may throw if already disposed */ }
        }

        if (_pendingExitCode is { } exitCode)
        {
            ExitCode = exitCode;
            ServerLog.Log($"Session {Id} firing Exited (deferred) with code {exitCode}");
            Exited?.Invoke(Id, exitCode);
        }
        else if (!IsRunning)
        {
            ServerLog.Log($"Session {Id} WARNING: read loop ended, IsRunning=false but no pending exit code");
        }
    }

    private void OnProcessExited(object? sender, PtyExitedEventArgs e)
    {
        ServerLog.Log($"Session {Id} process exited with code {e.ExitCode}");
        _pendingExitCode = e.ExitCode;
        Volatile.Write(ref _isRunning, 0);
        // Don't fire Exited here — ReadOutputAsync will fire it after
        // draining all remaining output from the PTY stream.
        // Cancel the read CTS after a drain period — the PTY master FD
        // may not EOF until Dispose(), so we can't rely on EOF alone.
        // CancelAfter on the MAIN CTS ensures the currently-blocking
        // ReadAsync gets interrupted (unlike a separate drain CTS which
        // only takes effect on the next iteration).
        _readCts?.CancelAfter(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _readCts?.Cancel();
        _connection.ProcessExited -= OnProcessExited;

        if (IsRunning)
        {
            try
            {
                _connection.Kill();
                _connection.WaitForExit(1000);
            }
            catch { }
        }

        try { _readTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch { }

        _readCts?.Dispose();
        _connection.Dispose();
        try { _deliverGate.Dispose(); } catch { }

        Volatile.Write(ref _isRunning, 0);
    }
}

/// <summary>
/// Wraps a client connection to the session server socket.
/// Requires authentication before accepting commands (matching TerminalSocketClient pattern).
/// </summary>
/// <summary>
/// Central scrub boundary for RPC faults. Raw exception detail — absolute paths, IO internals,
/// stack text — is written to <see cref="ServerLog"/> only; the caller receives a stable, opaque
/// public message. Mirrors the allowlisted-error pattern in <c>GitRpcHandler</c> / <c>DbRpcHandler</c>
/// so no handler (or the top-level dispatcher catch) forwards host-derived diagnostics over the wire.
/// See docs/solutions/beagle-term/allowlist-rpc-error-disclosure-2026-07-20.md.
/// </summary>
internal static class RpcErrorScrub
{
    /// <summary>Opaque public message for any unhandled internal handler/dispatch fault.</summary>
    public const string PublicInternalError = "Internal error";

    /// <summary>Records the raw fault server-side, keyed by <paramref name="context"/>.</summary>
    public static void LogFault(string context, Exception ex) =>
        ServerLog.Log($"{context}: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Logs the raw fault server-side and writes an opaque InternalError to the client. The
    /// exception message is never serialized into the response.
    /// </summary>
    public static Task WriteInternalErrorAsync(ServerClient client, object? id,
        string context, Exception ex, CancellationToken cancellationToken)
    {
        LogFault(context, ex);
        return client.WriteErrorAsync(id, JsonRpcProtocol.InternalError,
            PublicInternalError, cancellationToken);
    }
}

internal sealed class ServerClient : IAsyncDisposable
{
    private readonly Socket? _socket;
    private readonly NetworkStream? _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Ceiling on a single newline-delimited frame. Sized to clear the largest legitimate inbound
    /// request — a <c>file.write</c> at <c>FileRpcHandler.MaxFileBytes</c> (50 MB of UTF-8), whose
    /// JSON-escaped form is a little larger for ordinary text — while still bounding what an
    /// authenticated client can make the daemon accumulate. Content that escapes pathologically
    /// (a max-size file of control characters) is refused at this layer; that is the trade.
    /// </summary>
    internal const int MaxFrameChars = 128 * 1024 * 1024;

    // Manual line framing state for ReadLineAsync. Single-consumer: the per-client read loop is
    // the only caller, so no synchronization is needed.
    private readonly Memory<char> _readBuffer = new char[8192];
    private int _readPos;
    private int _readLen;

    private int _authenticated; // 0 = no, 1 = yes (lock-free via Volatile)
    private int _disposed;
    private int _faulted; // 1 = transport is dead; stop writing and let the read loop unwind

    public string Id { get; }

    /// <summary>
    /// Whether the client has successfully authenticated.
    /// </summary>
    public bool IsAuthenticated => Volatile.Read(ref _authenticated) == 1;

    /// <summary>
    /// Whether the transport is dead (faulted or disposed). <see cref="WriteLineAsync"/> swallows
    /// send failures (it marks the client faulted and returns without throwing), so callers that
    /// need to know whether a write actually landed — e.g. detached-output replay, which must not
    /// consume a buffered chunk it failed to deliver — check this after the write.
    /// </summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) == 1 || Volatile.Read(ref _disposed) == 1;

    /// <summary>
    /// Marks the client as authenticated.
    /// </summary>
    public void SetAuthenticated()
    {
        Volatile.Write(ref _authenticated, 1);
    }

    public ServerClient(Socket socket)
    {
        _socket = socket;
        Id = Guid.NewGuid().ToString("N");
        _stream = new NetworkStream(socket, ownsSocket: false);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
    }

    /// <summary>
    /// Creates a stream-backed client for in-process testing (no socket needed).
    /// </summary>
    internal ServerClient(StreamReader reader, StreamWriter writer)
    {
        Id = Guid.NewGuid().ToString("N");
        _reader = reader;
        _writer = writer;
    }

    /// <summary>
    /// Reads a single raw JSON-RPC line. Returns null on EOF, cancellation, or transport error
    /// (including a fault-aborted socket) — all of which mean "stop serving this client". Parsing
    /// is done by the caller so a malformed line can be answered with a parse error rather than
    /// being mistaken for EOF and tearing down the connection.
    ///
    /// The accumulated frame is bounded by <see cref="MaxFrameChars"/>. <c>StreamReader.ReadLineAsync</c>
    /// is not: a client that writes bytes and never a newline grows its buffer until the daemon
    /// OOMs, taking every live PTY session with it. Overrunning the bound faults the client rather
    /// than truncating, because a frame that long is not a request this server can answer.
    ///
    /// Only '\n' terminates, with a trailing '\r' stripped — exactly the framing
    /// <see cref="WriteLineAsync"/> emits on both platforms. A lone CR is not a terminator here.
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            StringBuilder? pending = null;

            while (true)
            {
                if (_readPos >= _readLen)
                {
                    _readLen = await _reader.ReadAsync(_readBuffer, cancellationToken);
                    _readPos = 0;
                    if (_readLen == 0)
                    {
                        // EOF. A trailing unterminated fragment is still a frame worth parsing,
                        // matching StreamReader.ReadLine's behavior at end of stream.
                        return pending is { Length: > 0 } ? TrimCr(pending.ToString()) : null;
                    }
                }

                var available = _readBuffer.Span[_readPos.._readLen];
                var newline = available.IndexOf('\n');

                if (newline >= 0)
                {
                    var line = available[..newline];
                    _readPos += newline + 1;
                    if (pending is null) return TrimCr(new string(line));
                    pending.Append(line);
                    return TrimCr(pending.ToString());
                }

                pending ??= new StringBuilder();
                if (pending.Length + available.Length > MaxFrameChars)
                {
                    Console.Error.WriteLine(
                        $"Client {Id}: frame exceeded {MaxFrameChars} chars without a newline; dropping connection");
                    MarkFaulted();
                    return null;
                }

                pending.Append(available);
                _readPos = _readLen;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }
        catch (ObjectDisposedException) { return null; } // socket aborted by MarkFaulted()
    }

    private static string TrimCr(string line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    public async Task WriteResponseAsync(object? id, object? result,
        CancellationToken cancellationToken = default)
    {
        var json = JsonRpcProtocol.SerializeResponse(id, result);
        await WriteLineAsync(json, cancellationToken);
    }

    public async Task WriteErrorAsync(object? id, int code, string message,
        CancellationToken cancellationToken = default)
    {
        var json = JsonRpcProtocol.SerializeErrorResponse(id, code, message);
        await WriteLineAsync(json, cancellationToken);
    }

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _faulted) == 1) return;

        var lockTaken = false;
        try
        {
            await _writeLock.WaitAsync(cancellationToken);
            lockTaken = true;

            // Bound the send: a half-open client (GUI died / VPN dropped without a FIN) leaves
            // the socket write blocked once its buffer fills. Without a timeout that write — and
            // thus _writeLock — never returns, freezing the PTY output pump forever even after
            // the GUI reattaches. On timeout, treat the client as dead so it gets reaped.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(SendTimeout);
            await _writer.WriteLineAsync(line.AsMemory(), timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            MarkFaulted();
        }
        catch (IOException)
        {
            MarkFaulted();
        }
        catch (ObjectDisposedException)
        {
            MarkFaulted();
        }
        finally
        {
            // Semaphore may already be disposed if DisposeAsync raced us; swallow that.
            if (lockTaken)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Marks the client's transport as dead and forcibly aborts the socket so the parked
    /// <see cref="ReadLineAsync"/> in HandleClientAsync unblocks. That lets the read loop's
    /// finally-block run full cleanup and remove the client from the server's client set — which
    /// re-enables idle self-shutdown. Previously a wedged send set <c>_disposed=1</c> directly,
    /// which made <see cref="DisposeAsync"/> early-return without ever closing the socket, so the
    /// reader stayed parked forever and the client never left the set — defeating the exact
    /// hard-crash guard the send timeout exists for.
    /// </summary>
    private void MarkFaulted()
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 1) return;

        if (_socket is not null)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Dispose(); } catch { }
        }
        else
        {
            // Stream-backed (in-process test) client with no socket: dispose the reader to unblock
            // the pending ReadLineAsync so the read loop can unwind the same way.
            try { _reader.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        try { _reader.Dispose(); } catch { }
        try { _writer.Dispose(); } catch { }
        if (_stream is not null)
        {
            try { await _stream.DisposeAsync(); } catch { }
        }
        if (_socket is not null)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Dispose(); } catch { }
        }
        _writeLock.Dispose();
    }
}
