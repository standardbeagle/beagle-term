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
    /// <summary>
    /// Live clients, counted against <see cref="MaxClients"/> in <see cref="AcceptLoopAsync"/>.
    /// A client is removed only when its read loop exits (<see cref="HandleClientAsync"/>'s
    /// finally, via <c>ReadLineAsync</c> returning null) — clean EOF, cancellation, or an I/O
    /// fault. No TCP keepalive is configured on the socket, so a genuinely half-open peer (network
    /// dropped without a FIN — cable pulled, VPN killed, laptop slept) leaves its entry here
    /// indefinitely: the blocking read has nothing to time out against. On a Unix domain socket
    /// (the normal local transport) a dead peer process is usually reported by the OS promptly;
    /// the exposure is real only for the SSH-forwarded-socket case this daemon also serves.
    /// </summary>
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
    // the tmux contract; this sweep disposes KEYLESS ones never reattached so runspaces don't
    // leak. A user's shell (sessionKey) is not on this clock — see DetachedShellRetention.
    private static readonly TimeSpan AbandonedSessionTtl = TimeSpan.FromMinutes(10);

    // Exited PTY processes are retained this long so a GUI that was disconnected when the process
    // exited still sees the exit code on reattach; after that they are disposed so the PTY master
    // fd is released rather than held for the daemon's lifetime.
    private static readonly TimeSpan ExitedProcessTtl = TimeSpan.FromMinutes(10);
    private Timer? _abandonedSweepTimer;

    /// <summary>
    /// Whether the "kept abandoned" line has been logged for <paramref name="id"/> since it was
    /// last attached. Test seam. The state is <see cref="SessionManagerInstance.KeptAbandonedLoggedAt"/>
    /// on the manager itself, so a swept or closed manager takes it along and nothing here has
    /// to be reconciled against <c>_sessionManagers</c>.
    /// </summary>
    internal bool WasKeptAbandonedLogged(string id)
        => _sessionManagers.TryGetValue(id, out var sm) && sm.KeptAbandonedLoggedAt is not null;

    /// <summary>How many "kept abandoned" lines the sweep has emitted in total. Test seam.</summary>
    internal int KeptAbandonedLogEmissions { get; private set; }

    // Idle self-shutdown: when the client count has been 0 continuously for _idleShutdown, the
    // server invokes _onIdleShutdown (cancels the run loop) and exits. Guards a persistent local
    // daemon against being orphaned by a hard GUI crash, and keeps tests from leaving daemons.
    private Timer? _idleTimer;
    private TimeSpan _idleShutdown = TimeSpan.Zero;
    private Action? _onIdleShutdown;
    private long _idleSinceTicks; // UTC ticks when the server last became client-less; 0 = has clients

    // Graceful stop requested over the wire (server.shutdown). Set by the host process, because
    // the host — not this object — owns the run loop that has to end.
    private Action<string>? _onShutdownRequested;
    private readonly AiSessionManager _aiManager = new();
    private readonly SessionRpcHandler _sessionHandler;
    private readonly PsRpcHandler _psHandler;
    private readonly FileRpcHandler _fileHandler;
    private readonly AiRpcHandler _aiHandler;
    private readonly CopilotRpcHandler _copilotHandler;
    private readonly AcpRpcHandler _acpHandler;
    private readonly ProcessRpcHandler _processHandler;
    private readonly SmRpcHandler _smHandler;
    private readonly SmRuntimeRpcHandler _smRuntimeHandler;
    private readonly NetRpcHandler _netHandler;
    private readonly Capabilities.CapabilityComposition _capabilities;
#pragma warning disable CS0618 // SessionServer runs on remote hosts where KDL is still the persistence layer
    private readonly SessionRegistry _registry;
#pragma warning restore CS0618
    /// <summary>
    /// Durable transcripts — console timelines, agent chats, pipes streams — so a daemon restart
    /// loses the processes but not the record of what they did. Null when switched off. An
    /// in-process test daemon (nonzero port) keeps these AND its session registry in a private
    /// temp directory (<see cref="_isolatedStateRoot"/>) that is removed on dispose, so a test
    /// never reads, or leaves, or races on a developer's real state — the same trap
    /// <c>SessionStore()</c> fell into with the live database.
    /// </summary>
    private readonly TranscriptStore? _transcripts;
    private readonly string? _isolatedStateRoot;
    private readonly string _socketPath;
    /// <summary>
    /// Whether this instance actually bound <see cref="_socketPath"/>. False when startup refused
    /// the path because a live daemon held it — see the dispose path, which must not unlink a
    /// socket it never owned.
    /// </summary>
    private bool _boundSocket;
    private readonly string _pidPath;
    private readonly string _authKeyPath;

    private Socket? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;
    private int _disposed;
    private readonly bool _localMode;
    private readonly int _requestedPort;

    public string SocketPath => _socketPath;

    /// <summary>Test seam: where <see cref="SaveState"/> writes the session registry.</summary>
#pragma warning disable CS0618
    internal string RegistryPathForTest => _registry.FilePath;
#pragma warning restore CS0618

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
        _transcripts = OpenTranscripts();
        _psHandler = new PsRpcHandler(_sessionManagers, _clientPsSessions);
        _fileHandler = new FileRpcHandler();
        _aiHandler = new AiRpcHandler(_aiManager, _clients);
        _copilotHandler = new CopilotRpcHandler(_clients, _transcripts);
        _acpHandler = new AcpRpcHandler(_clients, _transcripts);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients, _transcripts);
        _smHandler = new SmRpcHandler(_sessionManagers, _clientPsSessions, _reattachIndex, _transcripts);
        _smRuntimeHandler = new SmRuntimeRpcHandler(_sessionManagers);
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
    /// the discovery handshake reconnects to, the user's registry and transcript store. Nonzero →
    /// an isolated in-process (test) daemon: a <c>local-server-{port}-{pid}</c> socket, so parallel
    /// test daemons — in this process or in another checkout's test run, which shares the per-user
    /// socket directory — don't collide (the OS-assigned-port isolation the prior TCP mode provided
    /// for free); and a private temp directory for everything it persists, removed on dispose.
    /// Nothing in production passes a nonzero seed (<c>LocalSessionBridge</c> spawns a bare
    /// <c>--local</c>), and discovery records whatever path was bound, so the pid costs it nothing.
    /// </param>
    public SessionServer(int port)
    {
        _localMode = true;
        _requestedPort = port;
        _socketPath = BeagleTerm.Utilities.SocketPathBuilder.Build(
            port == 0 ? "local-server" : $"local-server-{port}-{Environment.ProcessId}");
        _pidPath = string.Empty;
        _authKeyPath = string.Empty;
        AuthKey = string.Empty;
        if (port == 0)
        {
#pragma warning disable CS0618
            _registry = new SessionRegistry();
#pragma warning restore CS0618
            _transcripts = OpenTranscripts();
        }
        else
        {
            // Unique per INSTANCE, not per seed: two daemons seeded alike in one process (the
            // live-socket refusal tests do exactly this) must not share a directory that the
            // first one to dispose deletes.
            _isolatedStateRoot = Path.Combine(Path.GetTempPath(), "beagleterm-test-daemon",
                $"local-{port}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}");
#pragma warning disable CS0618
            _registry = new SessionRegistry(Path.Combine(_isolatedStateRoot, "sessions.kdl"));
#pragma warning restore CS0618
            _transcripts = new TranscriptStore(Path.Combine(_isolatedStateRoot, "transcripts"));
        }
        _psHandler = new PsRpcHandler(_sessionManagers, _clientPsSessions);
        _fileHandler = new FileRpcHandler();
        _aiHandler = new AiRpcHandler(_aiManager, _clients);
        _copilotHandler = new CopilotRpcHandler(_clients, _transcripts);
        _acpHandler = new AcpRpcHandler(_clients, _transcripts);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients, _transcripts);
        _smHandler = new SmRpcHandler(_sessionManagers, _clientPsSessions, _reattachIndex, _transcripts);
        _smRuntimeHandler = new SmRuntimeRpcHandler(_sessionManagers);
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

            await LocalSocketGuard.ClearStaleOrThrowAsync(_socketPath, m => ServerLog.Log(m), cancellationToken);

            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            _listener.Listen(10);
            _boundSocket = true;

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
            // No runspace prewarm here. The daemon's Program warms a COMPLETE PowerShellHost in
            // the background (WarmPowerShellInBackground, gated by PowerShellWarmup); a bare
            // runspace open warmed 32ms of a ~6.5s cold session and measured as no improvement.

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

        await LocalSocketGuard.ClearStaleOrThrowAsync(_socketPath, m => ServerLog.Log(m), cancellationToken);

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(10);
        _boundSocket = true;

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
    ///
    /// <para>
    /// A manager that still owns live work is never swept, however long it has been detached.
    /// <see cref="SessionManagerInstance.Dispose"/> kills every process under it and tears down
    /// its runspace, and a detached-but-running process (a <c>/claude</c> pipe, an htop left in
    /// a closed tab) or a <c>ps.exec</c> / job still running there is the thing detach exists to
    /// keep alive — "ownership is not lifetime". <see cref="SessionManagerInstance.HasLiveWork"/>
    /// is the judge; such a manager is reconsidered on every sweep and reaped once its last
    /// process has exited and its runspace is idle.
    /// </para>
    ///
    /// <para>
    /// Nor is a user's shell (<see cref="SessionManagerInstance.UserOwned"/>, connected with a
    /// <c>sessionKey</c>), idle or not: its runspace state is the work. It is disposed only by an
    /// explicit shutdown, or by an explicitly configured <see cref="DetachedShellRetention"/>
    /// limit, whose loss is reported to the next connect under its key. The TTL here is for
    /// keyless managers, which no pane will ever come back for by name.
    /// </para>
    /// </summary>
    internal void SweepAbandonedSessionManagers()
    {
        var now = DateTime.UtcNow;
        var cutoff = now - AbandonedSessionTtl;
        var retention = _smHandler.ShellRetention;
        foreach (var (id, sm) in _sessionManagers)
        {
            if (sm.DisconnectedAt is not { } at || at >= cutoff)
                continue; // Reattach clears KeptAbandonedLoggedAt itself

            // A user's shell (a desktop pane's runspace) is kept until it is shut down: its
            // variables, functions, environment and directory are state nothing can rebuild.
            // Only an explicitly configured retention limit ends one, and that loss is recorded
            // for the next connect under its key — see DetachedShellRetention.
            var expiring = sm.UserOwned && retention.HasExpired(at, now);
            if (sm.UserOwned && !expiring)
                continue;

            if (sm.HasLiveWork)
            {
                if (sm.KeptAbandonedLoggedAt is null)
                {
                    sm.KeptAbandonedLoggedAt = DateTime.UtcNow;
                    KeptAbandonedLogEmissions++;
                    ServerLog.Log($"Kept abandoned session manager {id}: detached > " +
                        $"{AbandonedSessionTtl.TotalMinutes:F0}min but it still owns running work " +
                        "(a process, an executing command or a job; logged once, reconsidered on every sweep)");
                }
                continue;
            }

            // Everything above was read without a lock, and sm.connect reattaches a detached
            // manager at any moment: a reconnect landing between those reads and the removal got
            // back the id of a manager this sweep then disposed under it. The reattach runs under
            // its index key's connect gate, so the verdict is re-read and acted on under that same
            // gate. A gate that is busy means a connect (or a stop) for this key is in flight
            // right now — the manager is left for the next sweep rather than waited for.
            var reaped = false;
            _smHandler.TryUnderConnectGate(sm.IndexKey, () =>
            {
                if (sm.DisconnectedAt is not { } stillAt || stillAt >= cutoff || sm.HasLiveWork)
                    return;
                if (sm.UserOwned && !retention.HasExpired(stillAt, now))
                    return;
                // By value: only the manager that was judged, never a replacement under its id.
                if (!_sessionManagers.TryRemove(new KeyValuePair<string, SessionManagerInstance>(id, sm)))
                    return;

                // Remove by the namespaced IndexKey the session was registered under (set at
                // connect). The old raw-ConnectionUri removal missed sessionKey-keyed sessions
                // entirely, and would never match the now-namespaced keys.
                //
                // Value-conditional remove: only drop the index entry if it STILL points at this
                // swept SM. An unconditional remove of an entry rebound to a fresh live SM (SM-B)
                // would orphan SM-B from the reattach index — the next reconnect would then lose
                // cwd/env/history and spawn a third runspace. Mirrors the close path in
                // SmRpcHandler (T-…:567).
                if (sm.IndexKey is { } reattachKey)
                {
                    _reattachIndex.TryRemove(new KeyValuePair<string, string>(reattachKey, id));
                    // Recorded under the gate, so the connect waiting behind it reports the loss.
                    if (sm.UserOwned) retention.RecordExpired(reattachKey, stillAt, now);
                }
                try { sm.Dispose(); } catch { /* best effort */ }
                reaped = true;
            });
            if (!reaped) continue;

            // SmRpcHandler keeps per-session-manager state (exec gate, failed-stop mark, and
            // the connect gate of the swept manager's index key) that only its own close path
            // used to drop; a sweep left it behind for the daemon's lifetime. After the gate is
            // released: forgetting retires that gate, which needs it free.
            RunCleanupStep("sm.forget", () => _smHandler.ForgetSessionState(id));
            ServerLog.Log(expiring
                ? $"Expired detached user shell {id} (detached > {retention.Limit?.TotalHours:F1}h, " +
                  $"{DetachedShellRetention.EnvVar}); its next connect is told the shell state was lost"
                : $"Swept abandoned session manager {id} (detached > {AbandonedSessionTtl.TotalMinutes:F0}min)");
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

        // The session.* id-space holds its PTYs in the same way and leaked them the same way:
        // an exited ManagedSession had no removal path but session.close, so a shell that exited
        // on its own stayed resident — fd open, screen and ring retained — for the daemon's life.
        // Same TTL, same reason for it: a reattaching GUI still learns the exit code.
        try
        {
            var reapedSessions = _sessionHandler.ReapExitedSessions(cutoff);
            if (reapedSessions > 0)
                ServerLog.Log($"Reaped {reapedSessions} exited PTY session(s)");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Exited-session sweep failed: {ex.GetType().Name}: {ex.Message}");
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
    ///
    /// <para>
    /// Never throws: every caller is on its way OUT — dispose, <c>server.shutdown</c>, a signal
    /// handler — and each used to let a failed save skip what came next: the listener's close (the
    /// next daemon on that path failed with <c>SocketInUseException</c>), the acknowledged stop's
    /// hook, the signal handler's cancel. Windows reports a racing replace of the registry file as
    /// <c>UnauthorizedAccessException</c>. A save is best effort; the teardown is not. The two
    /// halves are isolated so a registry failure does not also skip the transcript flush.
    /// </para>
    /// </summary>
    public void SaveState()
    {
        try { _registry.Save(_sessionHandler.GetSessionInfos()); }
        catch (Exception ex) { ServerLog.Log($"SaveState: registry save failed: {ex.GetType().Name}: {ex.Message}"); }
        // The transcripts are written continuously; this only drains what is still queued, so a
        // signal-driven exit does not lose the last few seconds of every session.
        try { _transcripts?.FlushBlocking(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { ServerLog.Log($"SaveState: transcript flush failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// Opens the production transcript store and sweeps what nobody came back for. Failure to
    /// open is logged and leaves the daemon memory-only: persistence is never a reason not to
    /// serve sessions.
    /// </summary>
    private static TranscriptStore? OpenTranscripts()
    {
        var store = TranscriptStore.OpenDefault();
        if (store is null) return null;
        try
        {
            var swept = store.SweepStale();
            ServerLog.Log($"Transcript store at {store.Root}" + (swept > 0 ? $" (swept {swept} stale)" : ""));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript sweep failed: {ex.GetType().Name}: {ex.Message}");
        }
        return store;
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

    private void NoteClientConnected()
    {
        Volatile.Write(ref _idleSinceTicks, 0);
        _idleKeptLogged = false;
    }

    private bool _idleKeptLogged;

    /// <summary>
    /// Whether anything a GUI could come back for is still running with nobody attached: a live
    /// PTY session (<c>session.*</c>), a session manager with live work — a PTY or pipes process
    /// (<c>/claude</c>), an executing command, a job — or a running agent on any of the three
    /// agent surfaces. Idle self-shutdown must never take any of these; it used to consult only
    /// ACP and Copilot, so a detached htop or <c>/claude</c> died with the daemon after the window.
    /// </summary>
    internal bool HasLiveDetachedWork(out string what)
    {
        if (_acpHandler.HasRunningAgents) { what = "an ACP agent"; return true; }
        if (_copilotHandler.HasRunningAgents) { what = "a Copilot agent"; return true; }
        if (_aiManager.Count > 0) { what = "an ai.* agent"; return true; }
        foreach (var (_, session) in _sessions)
        {
            if (session.IsRunning) { what = "a PTY session"; return true; }
        }
        foreach (var (_, sm) in _sessionManagers)
        {
            bool live;
            try { live = sm.HasLiveWork; }
            catch (ObjectDisposedException) { continue; }
            if (live) { what = "a process or command in a session manager"; return true; }
        }
        what = "";
        return false;
    }

    /// <summary>Runs one idle check now. Test seam.</summary>
    internal void CheckIdleForTest() => CheckIdle();

    /// <summary>Registers a <c>session.*</c> PTY session directly. Test seam.</summary>
    internal void AddSessionForTest(ManagedSession session) => _sessions[session.Id] = session;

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

        // "No clients" is not "no work". A detached agent chat is exactly what the journal keeps
        // alive across a GUI that is gone, and shutting down here would kill it — the one loss
        // the detach contract exists to prevent. The clock restarts so a chat that exits later
        // still lets the daemon reap itself after the window.
        if (HasLiveDetachedWork(out var what))
        {
            if (!_idleKeptLogged)
            {
                _idleKeptLogged = true;
                ServerLog.Log($"Idle self-shutdown deferred: no clients, but {what} still running " +
                    "(logged once per idle period)");
            }
            Volatile.Write(ref _idleSinceTicks, DateTime.UtcNow.Ticks);
            return;
        }

        ServerLog.Log("Idle self-shutdown: no clients for the configured window — exiting.");
        try { _idleTimer?.Dispose(); } catch { /* best effort */ }
        _idleTimer = null;
        _onIdleShutdown?.Invoke();
    }

    /// <summary>
    /// Registers the host's graceful-stop hook, which ends the run loop so the normal shutdown
    /// path (SaveState, DisposeAsync, socket + discovery cleanup) runs.
    ///
    /// <para>
    /// This exists because a daemon can only be stopped from outside by killing it, and a kill
    /// runs none of that. On Unix a SIGTERM at least reaches the signal handler; on WINDOWS there
    /// is no SIGTERM at all, so <c>Process.Kill</c> was the only stop and every session's state
    /// died unsaved with it, with no word to the GUI still attached. An RPC is the only graceful
    /// path that works on both.
    /// </para>
    /// </summary>
    public void EnableRemoteShutdown(Action<string> onShutdown) => _onShutdownRequested = onShutdown;

    /// <summary>
    /// Ends this daemon on request: saves state, tells every attached client (in parallel, each
    /// bounded), then hands the run loop to the host's stop hook.
    ///
    /// <para>
    /// The notification carries the daemon's <see cref="InstanceId"/> because a client cannot
    /// otherwise tell a stop it was told about from a crash it inferred: a reconnect landing on a
    /// different instance id means "the daemon restarted, its sessions are gone" (see
    /// <see cref="InstanceId"/>), and knowing which instance went away is what lets the GUI report
    /// an interruption instead of silently erasing a desktop.
    /// </para>
    /// <para>
    /// Reply BEFORE the teardown: the caller waits on it to decide whether the graceful path
    /// worked or it has to fall back to a kill, and a reply written after the socket is being
    /// torn down never arrives. <c>stopping:false</c> is an honest answer, not an error — an
    /// in-process host (the tests) has no run loop to end, and the caller then knows to kill.
    /// </para>
    /// </summary>
    private async Task HandleServerShutdown(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        var reason = request.GetStringParam("reason") ?? "shutdown requested";
        var handler = _onShutdownRequested;

        ServerLog.Log($"server.shutdown requested by client={client.Id[..8]}: {reason} " +
            $"(stopping={handler is not null})");

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id,
                new { stopping = handler is not null, instanceId = InstanceId, pid = Environment.ProcessId },
                cancellationToken);
        }

        if (handler is null) return;

        // Save FIRST. The stopper gives this daemon a fixed grace (LocalServerDiscovery.GracePeriod)
        // before it kills, and the notification below used to go out first, awaited client by
        // client: one wedged GUI held its write for the full send timeout, the grace ran out, and
        // the daemon was killed before SaveState ever ran — the one thing a graceful stop is for.
        SaveState();

        var notification = JsonRpcProtocol.SerializeNotification("server.shuttingDown", new
        {
            reason,
            instanceId = InstanceId,
            pid = Environment.ProcessId,
        });

        // Best effort, in parallel, each bounded: one wedged client must neither keep the others
        // uninformed nor hold up a stop the user asked for.
        await NotifyAllBoundedAsync(_clients.Values.ToArray(), notification, ShutdownNotifyBound);
        handler(reason);
    }

    /// <summary>How long <c>server.shutdown</c> waits for any one client to take its notice.</summary>
    internal static readonly TimeSpan ShutdownNotifyBound = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Writes <paramref name="line"/> to every client at once and returns when each has taken it or
    /// <paramref name="perClient"/> has passed, whichever is first. Never throws.
    /// </summary>
    internal static async Task NotifyAllBoundedAsync(IReadOnlyCollection<ServerClient> clients,
        string line, TimeSpan perClient)
    {
        using var cts = new CancellationTokenSource(perClient);
        var writes = clients.Select(async c =>
        {
            // WaitAsync as well as the token: the token covers the write lock, the bound covers
            // anything below it that does not honour one.
            try { await c.WriteLineAsync(line, cts.Token).WaitAsync(perClient); }
            catch { /* this client is not told; the others still are */ }
        });
        await Task.WhenAll(writes);
    }

    /// <summary>
    /// Ceiling on simultaneously connected clients (GUI + any E2E/test harness sockets sharing
    /// this daemon). Read fresh on every accept (cheap; accepts are not a hot path) rather than
    /// cached at startup, so a test can flip <c>BEAGLE_MAX_CLIENTS</c> per case without a process
    /// restart. Past this ceiling, a new socket used to be closed with no word to anyone and no
    /// trace in the log — the connecting side saw a bare disconnect indistinguishable from a
    /// crashed daemon.
    /// </summary>
    internal static int MaxClients
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("BEAGLE_MAX_CLIENTS");
            return int.TryParse(raw, out var configured) && configured > 0 ? configured : 16;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var clientSocket = await _listener!.AcceptAsync(cancellationToken);
                var currentCount = _clients.Count;
                if (currentCount >= MaxClients)
                {
                    ServerLog.Log($"Rejecting new client: at capacity ({currentCount}/{MaxClients}, " +
                        "set BEAGLE_MAX_CLIENTS to raise it).");
                    await RejectOverCapacityAsync(clientSocket, cancellationToken);
                    continue;
                }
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
    /// Tells a client refused for capacity why, before closing it. Best-effort: the socket is
    /// brand new and has sent nothing, so there is no request id to answer — this is a
    /// notification, not a reply, and a client that cannot even read one line is no worse off
    /// than under the old silent close.
    /// </summary>
    private static async Task RejectOverCapacityAsync(Socket clientSocket, CancellationToken cancellationToken)
    {
        var rejected = new ServerClient(clientSocket);
        try
        {
            var notification = JsonRpcProtocol.SerializeNotification("server.clientLimitReached", new
            {
                message = "session server client limit reached",
                maxClients = MaxClients,
            });
            await rejected.WriteLineAsync(notification, cancellationToken);
        }
        catch { /* best effort: the point is to close it either way */ }
        finally
        {
            await rejected.DisposeAsync();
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
        var scheduler = new ClientDispatchScheduler(msg => ServerLog.Log(msg), _dispatchCapacity);
        // A local client is trusted from its first byte (see the auto-auth in DispatchAsync for
        // why that is safe), so say so BEFORE the first read. The ordering key is computed at read
        // time, and an unauthenticated client's requests all go on the shared "auth" chain: with
        // the flag set only inside DispatchAsync, a connection's first request was never on its
        // own stream's chain, and the next request for the same session could overtake it.
        if (_localMode) client.SetAuthenticated();
        // Two tokens, two meanings, and the split is the tmux contract:
        //  * cancellationToken is the SERVER lifetime. Handlers receive it, so a client
        //    disconnect never cancels work a session already owns — an acp.create released from a
        //    mid-handshake, a file.write in File.WriteAllBytesAsync, an sm.stop halfway through.
        //    Cancelling a handler here is how a chat the user launched got rolled back instead of
        //    detached (73e2476).
        //  * disconnect is the CONNECTION gate. The scheduler uses it, so a request that was
        //    admitted but never STARTED (still queued behind another on its chain, or waiting for
        //    a slot) is dropped when the client goes away.
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
                var orderingKey = DispatchOrdering.KeyFor(request, client.IsAuthenticated,
                    key => _reattachIndex.TryGetValue("key:" + key, out var liveId) ? liveId : null);
                // The heartbeat starts HERE, at enqueue, not inside DispatchAsync. A request that
                // is queued behind another on the same ordering key has not started running, and
                // it is exactly as slow from the client's side as one that has — but a heartbeat
                // begun at dispatch time is silent for the whole wait, so the client's silence
                // deadline fails a request on a perfectly healthy daemon. That is the very bug
                // RequestProgress exists to prevent, relocated from per-client to per-chain when
                // ClientDispatchScheduler landed. "Deadlines are on silence, not duration" only
                // holds if the daemon is never silent while it owes an answer. The heartbeat dies
                // with the connection (disconnect token): nobody is listening after a disconnect.
                var progress = RequestProgress.Begin(client, request, disconnect.Token);
                var handlerToken = cancellationToken;
                try
                {
                    // A request the scheduler has no room for is ANSWERED (a scrubbed busy error
                    // echoing its id) and the loop goes on reading. It used to surface as an
                    // exception that ended this loop, which disconnected the client — and with it
                    // released every session it held — because one stream was backed up.
                    await scheduler.RunAsync(orderingKey,
                        () => DispatchAsync(client, request, handlerToken, progress), disconnect.Token,
                        progress is null ? null : () => progress.DisposeAsync(), line.Length,
                        onBusy: () => ReplyBusyAsync(client, request, disconnect.Token),
                        bypassExecutionSlot: DispatchOrdering.IsByteStreamInput(request.Method));
                }
                catch
                {
                    if (progress is not null) await progress.DisposeAsync();
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Server teardown; the finally does the rest.
        }
        finally
        {
            // Release, do not cancel. Cancelling the disconnect token drops queued-not-started
            // requests; the handlers already running hold the server token and finish here. The
            // drain is how cleanup waits for them before it tears their sessions down — bounded,
            // so one wedged handler delays the cleanup rather than preventing it.
            await disconnect.CancelAsync();
            ClientDisconnectObservedForTest?.Invoke();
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
        // Said BEFORE any step runs. A handler can outlive the bounded drain that precedes this
        // (an sm.connect building a cold runspace takes longer than the drain waits), and what it
        // registers after the steps below have walked this client's holdings is seen by none of
        // them. Such a handler reads this and releases what it just took — see
        // SmRpcHandler.ReleaseIfClientIsGone.
        client.MarkDisconnectCleanupStarted();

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

    private static void RunDisposeStep(string step, Action action)
    {
        try { action(); }
        catch (Exception ex) { LogDisposeFault(step, ex); }
    }

    private static async Task RunDisposeStepAsync(string step, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { LogDisposeFault(step, ex); }
    }

    private static void LogDisposeFault(string step, Exception ex) =>
        ServerLog.Log($"Server dispose step '{step}' threw: {ex.GetType().Name}: {ex.Message}");

    /// <summary>
    /// Test seam: when set, invoked at the top of the dispatch try-block so a test can force a
    /// handler-style fault and verify the top-level safety-net catch scrubs it. Production leaves
    /// this null (a single null-check on the dispatch path).
    /// </summary>
    internal Func<JsonRpcRequest, Task>? DispatchFaultHookForTest { get; set; }

    /// <summary>
    /// Test seam: invoked in the client teardown <c>finally</c> just before the disconnect token
    /// is cancelled. A test uses it to know the daemon has observed EOF — and therefore that any
    /// in-flight handler is about to have its connection-scoped cancellation raised — without
    /// racing the read loop. Production leaves this null.
    /// </summary>
    internal Action? ClientDisconnectObservedForTest { get; set; }

    /// <summary>
    /// Server-wide dispatch capacity (execution slots + retained request text), shared by this
    /// daemon's clients only. An instance member on purpose: it was static, so every in-process
    /// test daemon drew from one pool.
    /// </summary>
    private readonly DispatchCapacity _dispatchCapacity = new();

    private static Task ReplyBusyAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        ServerLog.Log($"!! busy: {request.Method} id={request.Id} client={client.Id[..8]} not admitted");
        // A notification carries no id, so an error REPLY would name nothing — but sending
        // nothing is how a refused keystroke or permission answer died silently. Answer with a
        // notification of its own so the GUI can say what was dropped and why.
        return request.IsNotification
            ? client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("server.busy",
                new { method = request.Method }), cancellationToken)
            : client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                ClientDispatchScheduler.BusyMessage, cancellationToken);
    }

    /// <param name="progress">
    /// The heartbeat for this request, already ticking since it was ENQUEUED (see
    /// <see cref="HandleClientAsync"/>). Passed in rather than started here so a request waiting
    /// behind a chain is not silent. Null means "nobody started one" — the direct-call test seam
    /// and any future in-process caller — in which case one is started here so the behaviour
    /// degrades to the old dispatch-time heartbeat rather than to no heartbeat at all.
    /// </param>
    internal async Task DispatchAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken, RequestProgress? progress = null)
    {
        // Don't log high-frequency input. The line carries method and id only, never params, so
        // this is about noise: process.input is the production keystroke path (inline PTYs,
        // /claude) and was writing one line per keystroke.
        if (request.Method is not "session.input" and not "process.input" and not "ai.input")
            ServerLog.Log($"<< {request.Method} id={request.Id} client={client.Id[..8]}");

        // Take ownership of the enqueue-time heartbeat (or start one if this is a direct call),
        // and dispose it on EVERY exit from dispatch — the auth rejection below included, which a
        // heartbeat declared further down would have leaked a ticker for.
        await using var heartbeat = progress ?? RequestProgress.Begin(client, request, cancellationToken);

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
                case "server.shutdown":
                    await HandleServerShutdown(client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("session."):
                    await _sessionHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when m.StartsWith("ps."):
                    await _psHandler.HandleAsync(m, client, request, cancellationToken);
                    break;
                case var m when SmRuntimeRpcHandler.Handles(m):
                    await _smRuntimeHandler.HandleAsync(m, client, request, cancellationToken);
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
                case var m when m.StartsWith("procinfo."):
                    await _capabilities.ProcessInfo.HandleAsync(m, client, request, cancellationToken);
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

        // Capacity, not just liveness: the probe proves a NEW runspace can open, but the
        // degradation mode that motivated these counts is _sessionManagers growing without
        // bound while status stays "ok" — invisible until sm.connect starts failing. The two
        // counts are how a future runaway is read off a number instead of inferred from
        // failing tests.
        var sessionManagers = _sessionManagers.Count;
        var detachedSessionManagers = _sessionManagers.Values.Count(sm => sm.DisconnectedAt is not null);

        if (reason is not null)
        {
            await client.WriteResponseAsync(request.Id,
                new { status, reason, pid = Environment.ProcessId, instanceId = InstanceId, clientId = client.Id,
                    sessionManagers, detachedSessionManagers },
                cancellationToken);
        }
        else
        {
            await client.WriteResponseAsync(request.Id,
                new { status, pid = Environment.ProcessId, instanceId = InstanceId, clientId = client.Id,
                    sessionManagers, detachedSessionManagers },
                cancellationToken);
        }
    }

    private static readonly object _probeLock = new();
    private static (string Status, string? Reason)? _lastProbeResult;
    private static DateTime _lastProbeTime = DateTime.MinValue;
    private static Task<(string Status, string? Reason)>? _probeInFlight;
    private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Probes whether the server can actually create new sessions by opening and immediately
    /// closing a PowerShell runspace. Returns ("ok", null) when healthy, or ("degraded", reason)
    /// when the process is alive but unable to serve new sessions (e.g., runspace pool exhausted).
    /// Results are cached for 5 seconds so the open/close is not paid on every health call.
    ///
    /// <para>
    /// The open runs through <see cref="PowerShellWarmup.Serialize"/>, because opening a runspace
    /// alongside a host under construction (the daemon's prewarm, or an early <c>sm.connect</c>)
    /// contends with it. That gate can be held for seconds, and a health answer must not be: while
    /// a probe is in flight, the call answers immediately from the last completed probe — or,
    /// before any has completed, "ok" — since a host being BUILT in this process is liveness,
    /// not degradation. The probe keeps running and caches its result for the next call. Only
    /// one probe is ever in flight, and no caller ever waits on it.
    /// </para>
    /// </summary>
    internal static (string Status, string? Reason) ProbeReadiness()
    {
        Task<(string Status, string? Reason)> probe;
        (string Status, string? Reason)? lastKnown;
        bool started;
        lock (_probeLock)
        {
            if (_lastProbeResult.HasValue && DateTime.UtcNow - _lastProbeTime < ProbeCacheTtl)
            {
                return _lastProbeResult.Value;
            }

            lastKnown = _lastProbeResult;
            started = _probeInFlight is null || _probeInFlight.IsCompleted;
            if (started)
            {
                _probeInFlight = Task.Run(RunReadinessProbe);
                _probeWaitLogged = false;
            }
            probe = _probeInFlight!;
        }

        // A completed probe answers directly. RunReadinessProbe never throws (it maps faults to
        // "degraded"), so Result is safe here. An in-flight one is NOT waited for: health is on
        // the null ordering key precisely so it never parks a dispatch thread, and a watchdog
        // polling it through a 6.5s cold prewarm used to pin one thread-pool thread per caller
        // for ProbeWaitBudget each and log the same "still waiting" line every time.
        if (probe.IsCompleted)
            return probe.Result;

        (string Status, string? Reason) answer = lastKnown ?? ("ok", (string?)null);
        bool log;
        lock (_probeLock)
        {
            log = !_probeWaitLogged;
            _probeWaitLogged = true;
        }
        if (log)
        {
            ServerLog.Log("health probe still waiting on host construction; answering " +
                $"'{answer.Status}' from {(lastKnown is null ? "liveness" : "the last completed probe")} " +
                "until it completes (logged once per probe)");
        }
        return answer;
    }

    // Whether the "still waiting" line has been logged for the current in-flight probe.
    private static bool _probeWaitLogged;

    private static (string Status, string? Reason) RunReadinessProbe()
    {
        try
        {
            PowerShellWarmup.Serialize("probe", () =>
            {
                using var runspace = RunspaceFactory.CreateRunspace();
                runspace.Open();
                try { runspace.Close(); } catch { }
                return true;
            });
            var result = ("ok", (string?)null);
            CacheProbeResult(result);
            return result;
        }
        catch (Exception ex)
        {
            // Opaque reason on the wire; the exception text (paths, loader internals) stays in
            // the server log — health is answered to any authenticated client.
            RpcErrorScrub.LogFault("health probe", ex);
            var result = ("degraded", (string?)"Runspace creation failed");
            CacheProbeResult(result);
            return result;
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

        // Every step below is fault-isolated, the same shape as the per-client cleanup: one
        // throwing step used to skip the rest — including closing and unlinking the listener, so
        // the socket stayed bound and the next daemon on that path failed with
        // SocketInUseException. A teardown that stops halfway is worse than one that logs.

        // Save state for crash recovery before tearing down
        RunDisposeStep("save-state", SaveState);

        // Dispose all sessions (kills PTY processes)
        RunDisposeStep("sessions", _sessionHandler.DisposeAll);

        // Dispose all session managers
        foreach (var (id, sm) in _sessionManagers)
        {
            RunDisposeStep($"session-manager {id[..Math.Min(8, id.Length)]}", sm.Dispose);
        }
        _sessionManagers.Clear();

        // Dispose all AI sessions
        RunDisposeStep("ai", _aiManager.Dispose);

        // Dispose Copilot handler
        await RunDisposeStepAsync("copilot", () => _copilotHandler.DisposeAsync().AsTask());
        await RunDisposeStepAsync("acp", () => _acpHandler.DisposeAsync().AsTask());

        // Dispose all filetree watches (server shutdown)
        RunDisposeStep("capabilities", _capabilities.Dispose);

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
        //
        // Only if WE bound it. A server that refused to start because a live daemon already owned
        // the path (SocketInUseException) must not delete that daemon's socket on the way out —
        // that would turn a clean refusal into the very state-split the refusal prevents, one
        // dispose later.
        if (_boundSocket)
        {
            try { if (!string.IsNullOrEmpty(_socketPath) && File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
        }
        if (!_localMode && _boundSocket)
        {
            try { if (File.Exists(_pidPath)) File.Delete(_pidPath); } catch { }
            try { if (File.Exists(_authKeyPath)) File.Delete(_authKeyPath); } catch { }
        }

        // Last: every handler above may still have enqueued a final line while disposing.
        if (_transcripts is not null)
        {
            try { await _transcripts.DisposeAsync(); } catch { }
        }
        if (_isolatedStateRoot is not null)
        {
            try { if (Directory.Exists(_isolatedStateRoot)) Directory.Delete(_isolatedStateRoot, recursive: true); }
            catch { /* a test's temp dir; the OS reclaims it */ }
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
    private readonly object _exitLock = new();
    private int? _pendingExitCode;

    /// <summary>
    /// The PTY exit code once known. Written by <see cref="OnProcessExited"/> on the event thread
    /// and read by <see cref="ReadOutputAsync"/> on the read-loop thread. A bare non-volatile
    /// <c>int?</c> gave no memory barrier, so the poll could miss the write and synthesize
    /// exitCode=0 over a real one. Every access goes through <see cref="_exitLock"/>, exactly as
    /// <c>ManagedProcess.PendingExitCode</c> does.
    /// </summary>
    private int? PendingExitCode
    {
        get { lock (_exitLock) return _pendingExitCode; }
        set { lock (_exitLock) _pendingExitCode = value; }
    }

    public string Id { get; }
    public string Name { get; set; }
    public string Command { get; }
    public string Cwd { get; }
    public int Pid => _connection.Pid;
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    public int? ExitCode { get; private set; }

    /// <summary>
    /// UTC time the exit was finalised (exit code known, <see cref="Exited"/> about to fire).
    /// Null while running. The exited-session sweep keys its TTL on this, so a session is
    /// retained long enough for a reattaching GUI to learn the exit code before it is disposed.
    /// </summary>
    public DateTime? ExitedAt { get; private set; }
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
        if (PendingExitCode is not null)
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
    /// <param name="takeover">
    /// The id of the live holder the caller expects to displace, or null to refuse when one
    /// exists. The refusal exists to stop a SECOND GUI from silently stealing a terminal, so a
    /// takeover has to be INFORMED: the caller names the holder (the daemon-side client id of
    /// its own lost bridge, learned from <c>health</c>), and only that holder is displaced. A
    /// name that does not match the current holder is refused exactly like no name at all — a
    /// bare "yes, take it" flag was honoured unconditionally, and on the shared default instance
    /// two windows restoring the same desktop stole every PTY from each other on every reload.
    /// The case this exists for: after an SSH VPN drop the sshd on the host keeps the forwarded
    /// socket open, so the daemon-side client of the lost bridge is never faulted and a plain
    /// re-attach from the replacement bridge is refused. The displaced holder is detached (it
    /// stops receiving output) and is told so with a <c>session.displaced</c> notification, so it
    /// does not sit there looking stalled; the session is not closed.
    /// </param>
    /// <returns>
    /// False when a live, healthy client other than <paramref name="client"/> already holds the
    /// session and <paramref name="takeover"/> does not name it; nothing is changed in that case,
    /// and <see cref="AttachedClientId"/> tells the caller who does hold it. Same rule as
    /// <c>ManagedProcess.AttachAsync</c>: one GUI must not be able to silently steal another's
    /// terminal. A null or faulted holder (a GUI that died without its disconnect cleanup having
    /// run yet) is taken over, and re-attaching the client that already holds the session is
    /// always allowed.
    /// </returns>
    public bool Attach(ServerClient client, bool expectPaint = true, string? takeover = null)
    {
        // Publish the client under the same lock that guards the buffer, so a live append racing
        // the attach cannot observe a half-published state (fixes the out-of-order / stranded-chunk
        // races). Actual delivery of buffered output happens in ReplayBufferedOutputAsync below.
        ServerClient? displaced = null;
        lock (_bufferLock)
        {
            var holder = _attachedClient;
            if (holder is not null && !holder.IsFaulted && !ReferenceEquals(holder, client))
            {
                if (takeover is null || !string.Equals(takeover, holder.Id, StringComparison.Ordinal))
                    return false; // someone live already holds it, and the caller did not name them
                displaced = holder;
            }

            _attachedClient = client;
            OwnerClientId = client.Id;
            LastAttached = DateTime.UtcNow;
            _paintPending = expectPaint;
        }

        // Outside the lock: ServerLog does file IO under its own lock, and the notification is
        // a socket write.
        if (displaced is not null)
        {
            ServerLog.Log($"Session {Id}: client {client.Id} took over from live holder {displaced.Id}");
            NotifyDisplaced(displaced, client.Id);
        }
        return true;
    }

    /// <summary>
    /// Tells a holder that another client took its session. Without this the displaced side just
    /// stopped receiving output, which is indistinguishable from a stalled shell. Fire-and-forget:
    /// a dead holder swallows it (WriteLineAsync faults the client rather than throwing).
    /// </summary>
    private void NotifyDisplaced(ServerClient displaced, string byClientId)
    {
        var notification = JsonRpcProtocol.SerializeNotification("session.displaced", new
        {
            sessionId = Id,
            reason = "takeover",
            byClientId
        });
        _ = displaced.WriteLineAsync(notification, CancellationToken.None);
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
        if (!TerminalGeometry.IsValid(cols, rows))
            throw new ArgumentOutOfRangeException(nameof(cols), TerminalGeometry.InvalidMessage);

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
        if (PendingExitCode is null && !cancellationToken.IsCancellationRequested)
        {
            for (int i = 0; i < 50 && PendingExitCode is null; i++)
                await Task.Delay(100);
        }

        // Fire exit AFTER all output has been drained — this guarantees
        // clients receive all output notifications before session.exited.
        if (PendingExitCode is null)
        {
            // ProcessExited event never fired (common on Windows ConPTY for
            // short-lived processes). Check if the process actually exited
            // and synthesize the exit notification so clients aren't left waiting.
            // ??= under the lock: a real exit code arriving concurrently must never be
            // clobbered by the synthesized 0.
            try
            {
                if (_connection.WaitForExit(0))
                {
                    ServerLog.Log($"Session {Id} process exited but ProcessExited event never fired — synthesizing exit code 0");
                    lock (_exitLock) _pendingExitCode ??= 0;
                    Volatile.Write(ref _isRunning, 0);
                }
            }
            catch { /* WaitForExit may throw if already disposed */ }
        }

        if (PendingExitCode is { } exitCode)
        {
            ExitCode = exitCode;
            ExitedAt = DateTime.UtcNow;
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
        PendingExitCode = e.ExitCode;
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
            // session.close: escalates past an ignored SIGHUP (PtyTermination), so a closed
            // terminal's program cannot outlive the close with nothing left to reach it.
            try { PtyTermination.Terminate(_connection, TimeSpan.FromSeconds(1), TimeSpan.Zero); }
            catch { }
        }

        try { _readTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch { }

        _readCts?.Dispose();
        _connection.Dispose();
        // _deliverGate is dropped, not disposed: a disposed SemaphoreSlim abandons its async
        // waiters (a session.attach replay parked behind the live drain) and they never return.
        // See ManagedProcess.Dispose.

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
    /// <summary>
    /// Safety cap on writes queued behind the one in progress. NOT the dead-peer detector — that
    /// is <see cref="SendTimeout"/> on the write itself, plus the char budget below. Notifications
    /// are fire-and-forget single writes (one <c>sm.output</c> per line, a filetree flush of up to
    /// 256 events, a burst of agent deltas), so a legitimate burst behind one slow write runs to
    /// hundreds or thousands; at 64 this cap dropped healthy clients mid-burst. It exists only to
    /// bound the queued closures of responses, whose text is not counted until serialized.
    /// </summary>
    internal const int MaxPendingWrites = 32_768;
    internal const long MaxPendingWriteChars = 128L * 1024 * 1024;

    /// <summary>Per-instance char budget; <see cref="MaxPendingWriteChars"/> unless a test narrows it.</summary>
    internal long PendingWriteCharBudget { get; init; } = MaxPendingWriteChars;
    private int _pendingWrites;
    private long _pendingWriteChars;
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

    private int _disconnectCleanupStarted; // 1 = the server has begun releasing what this client held

    /// <summary>
    /// Whether the server has begun its disconnect cleanup for this client. Distinct from
    /// <see cref="IsFaulted"/>: a client whose socket simply reached EOF is not faulted until it
    /// is disposed at the END of cleanup, and a faulted client whose cleanup has not started will
    /// still have everything it holds released by it. This answers the one question a handler
    /// that outlived its connection has — "will cleanup still see what I register now?" — and
    /// the answer is no from the moment it is set.
    /// </summary>
    public bool DisconnectCleanupStarted => Volatile.Read(ref _disconnectCleanupStarted) == 1;

    // Interlocked, not Volatile.Write: the handler side writes its registration and then reads
    // this, cleanup writes this and then reads the registrations. That only excludes "each missed
    // the other" if the write is visible before the read that follows it — a full fence.
    internal void MarkDisconnectCleanupStarted() => Interlocked.Exchange(ref _disconnectCleanupStarted, 1);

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
        await WriteSerializedAsync(() => JsonRpcProtocol.SerializeResponse(id, result), 0, cancellationToken);
    }

    public async Task WriteErrorAsync(object? id, int code, string message,
        CancellationToken cancellationToken = default)
    {
        await WriteSerializedAsync(() => JsonRpcProtocol.SerializeErrorResponse(id, code, message), 0, cancellationToken);
    }

    /// <summary>
    /// Error with a structured <c>data</c> member. <paramref name="data"/> is for facts the caller
    /// can act on (an id, a state), never for exception text — the message stays allowlisted.
    /// </summary>
    public async Task WriteErrorAsync(object? id, int code, string message, object? data,
        CancellationToken cancellationToken)
    {
        await WriteSerializedAsync(() => JsonRpcProtocol.SerializeErrorResponse(id, code, message, data), 0, cancellationToken);
    }

    public Task WriteLineAsync(string line, CancellationToken cancellationToken)
        => WriteSerializedAsync(() => line, line.Length, cancellationToken);

    private async Task WriteSerializedAsync(Func<string> serialize, int retainedChars,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _faulted) == 1) return;

        var count = Interlocked.Increment(ref _pendingWrites);
        var chars = Interlocked.Add(ref _pendingWriteChars, retainedChars);
        var lockTaken = false;
        try
        {
            if (count > MaxPendingWrites || chars > PendingWriteCharBudget)
            {
                Console.Error.WriteLine($"Client {Id}: outbound backlog exceeded " +
                    $"({count} writes, {chars} chars); dropping connection");
                MarkFaulted();
                return;
            }

            // The wait for the lock is NOT on the send timeout. A queued write that has waited
            // 10s is behind a backlog, not behind a dead peer: the write in progress carries its
            // own timeout, and if the peer really is dead that write faults the client and every
            // waiter below returns on IsFaulted. Timing the wait too dropped healthy clients whose
            // burst merely took longer than 10s to drain.
            await _writeLock.WaitAsync(cancellationToken);
            lockTaken = true;
            if (IsFaulted) return;
            var line = serialize();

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
            Interlocked.Decrement(ref _pendingWrites);
            Interlocked.Add(ref _pendingWriteChars, -retainedChars);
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
        // _writeLock is dropped, NOT disposed. Disposing a SemaphoreSlim discards its queued
        // async waiters without completing them, so every write parked behind the one that was
        // in flight never returned: a PTY output pump stuck there kept its deliver gate forever,
        // and that terminal's output stayed frozen across every later reattach. Left alone, the
        // waiters drain in turn — each takes the lock, fails on the disposed writer, faults the
        // client and releases. A semaphore whose wait handle was never touched owns nothing
        // unmanaged (same reasoning as SmRpcHandler's gates).
    }
}
