using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Owns a PowerShell runspace, the authoritative CWD, and environment variables
/// for a single session manager connection. All ps.* RPC methods delegate here.
/// CWD is tracked after every command and returned in every ps.complete.
///
/// Environment variables are tracked per-session via an overlay dictionary because
/// PowerShell runspaces share process-level environment. The overlay ensures two
/// SessionManagerInstances in the same process have independent env state.
/// </summary>
internal sealed class SessionManagerInstance : IDisposable
{
    private readonly PowerShellHost _host;
    private readonly BeagleJobManager _jobManager;
    private readonly object _cwdLock = new();
    private readonly Dictionary<string, string?> _envOverlay = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _envLock = new();
    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new();
    // The gate covers provider awaits; the short lock pairs stop admission with publication.
    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly object _processAdmission = new();
    // Failed spawn cleanup remains owned and retryable, but never appears in process lookups.
    private readonly List<ManagedProcess> _unpublishedProcesses = new();
    private readonly List<IPtyConnection> _unpublishedConnections = new();
    /// <summary>Fixed, allowlisted text for work refused by a stopping manager (see PsRpcHandler.DescribeExecFault).</summary>
    internal const string StoppingMessage = "The session manager is stopping";
    /// <summary>
    /// Fixed, allowlisted text for a command that was still queued when its manager's runspace was
    /// given up (see <see cref="StopAsync"/>): it never ran.
    /// </summary>
    internal const string RunspaceAbandonedMessage =
        "The session was stopped while a command that would not stop held it; this command never ran";
    private bool _stopping;
    private bool _workStopped;
    // Set once, when a stop could not take the runspace back from a pipeline that ignores
    // cancellation and gave the runspace up instead. Volatile: ExecuteAsync reads it unlocked.
    private volatile bool _runspaceAbandoned;
    /// <summary>
    /// Upper bound on waiting for the runspace exec gate during stop. A command that ignores
    /// <see cref="PowerShellHost.Cancel"/> must not hold <c>sm.stop</c> — and, through it, the
    /// key's connect gate — forever; past it the stop gives the runspace up (see
    /// <see cref="StopAsync"/>). Matches the child-stop budget in
    /// <see cref="ManagedProcess.StopConnectionAsync"/>. Settable so a test need not wait 10s.
    /// </summary>
    internal TimeSpan StopExecGateTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True once a stop gave this manager's runspace up because a pipeline would not release it.
    /// The manager is then finished: its children are stopped, its queued commands failed, and the
    /// caller forgets it so the next connect under its key builds a fresh runspace.
    /// </summary>
    public bool RunspaceAbandoned => _runspaceAbandoned;
    public bool IsStopping { get { lock (_processAdmission) return _stopping; } }
    internal Func<PtyOptions, CancellationToken, Task<IPtyConnection>> SpawnPtyAsync { get; set; }
        = async (options, ct) => await PtyProvider.SpawnAsync(options, ct);
    private readonly ConsoleProcess _console;
    // Serializes command execution per session. The PowerShell runspace is non-reentrant:
    // two concurrent ExecuteAsync calls would issue overlapping BeginInvoke on one runspace,
    // throwing PSInvalidOperationException or interleaving output. The GUI has this queue
    // (TerminalExecutionHandler); the daemon previously fired Task.Run with no gate.
    private readonly SemaphoreSlim _execGate = new(1, 1);
    // Job lifecycle forwarding (JobNotificationWiring), subscribed once in the constructor and
    // removed in Dispose. Owned here rather than by a per-handler "wired" set: ps.execute and
    // sm.exec each kept one, so a manager both had touched reported every job event twice.
    private readonly EventSubscriptionTracker _jobEventSubscriptions =
        new(message => ServerLog.Log(message));

    /// <summary>
    /// This manager's command queue: bounded, FIFO, one command on the runspace at a time. On the
    /// manager so <c>sm.exec</c> and <c>ps.execute</c> — two names for one runspace — share ONE
    /// queue; a queue per handler would let one family's command run between another's
    /// <see cref="ExecuteAsync"/> and its read of <see cref="LastExitCode"/> / <see cref="Cwd"/>.
    /// </summary>
    internal ExecQueue ExecQueue { get; } = new();
    private string _cwd;
    // 0 = live, 1 = disposed. Interlocked so the abandoned-session sweep timer and the shutdown
    // path (SessionServer.DisposeAsync) can't both pass the guard and double-dispose the runspace/
    // job manager/exec gate — the sweep and shutdown run on different threads with no lock between.
    private int _disposed;

    public string Id { get; }
    public string ClientId { get; private set; }
    private readonly object _ownerLock = new();
    private ServerClient? _notificationClient;

    internal void BindNotificationClient(ServerClient client)
    {
        lock (_ownerLock)
            if (ClientId == client.Id && State == SessionManagerState.Connected)
                _notificationClient = client;
    }

    internal Task SendNotificationAsync(string notification)
    {
        lock (_ownerLock)
        {
            var client = _notificationClient;
            return Volatile.Read(ref _disposed) == 0 && client is not null && !client.IsFaulted && ClientId == client.Id
                && State == SessionManagerState.Connected
                ? client.WriteLineAsync(notification, CancellationToken.None)
                : Task.CompletedTask;
        }
    }
    public ConnectionKind ConnectionKind { get; }
    public string? ConnectionUri { get; }

    /// <summary>
    /// The key under which this session is registered in the reattach index
    /// (sessionKey when the client supplied one — e.g. a per-desktop local
    /// session — otherwise the connectionUri). Used so disconnect removes the
    /// correct index entry.
    /// </summary>
    public string? IndexKey { get; set; }

    /// <summary>
    /// Where this manager's pipes processes persist their protocol stream, when the daemon has a
    /// store. Set by <c>sm.connect</c> alongside <see cref="IndexKey"/>; null keeps them memory-only.
    /// </summary>
    public TranscriptStore? Transcripts { get; set; }
    public SessionManagerState State { get; private set; } = SessionManagerState.Connected;
    public DateTime Created { get; }
    public PowerShellHost Host => _host;
    public BeagleJobManager JobManager => _jobManager;
    public ConsoleProcess Console => _console;
    public ShellConfig ShellConfig { get; private set; } = null!;

    /// <summary>
    /// The authoritative current working directory. Updated after every successful
    /// Set-Location; unchanged when Set-Location fails (US-15.1a safety).
    /// </summary>
    public string Cwd
    {
        get { lock (_cwdLock) return _cwd; }
    }

    /// <summary>
    /// Exit code of the most recently completed <see cref="ExecuteAsync"/> command,
    /// derived from the runspace's $? / $LASTEXITCODE at completion and captured under
    /// the exec gate so it reflects exactly the command that just ran. A failed native
    /// command (e.g. <c>git push</c> returning nonzero with no .NET exception) reports
    /// its real code here instead of a hardcoded 0.
    /// </summary>
    public int LastExitCode { get; private set; }

    public SessionManagerInstance(string sessionId, string clientId,
        ConnectionKind connectionKind = ConnectionKind.Local, string? connectionUri = null,
        string? defaultPsBashRc = null)
    {
        Id = sessionId;
        ClientId = clientId;
        ConnectionKind = connectionKind;
        ConnectionUri = connectionUri;
        Created = DateTime.UtcNow;

        // Stage timings are logged unconditionally and cheaply (one Stopwatch, four log lines per
        // session). Constructing a session is the slowest thing this daemon does — measured at
        // ~11s cold, which is longer than the client's own resolveCommand timeout — and until
        // these existed the only way to find out WHERE it went was to guess, because an in-test
        // measurement of the same code reports a fraction of the daemon's real cost.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long mark = 0;
        long Split()
        {
            var now = sw.ElapsedMilliseconds;
            var delta = now - mark;
            mark = now;
            return delta;
        }

        InitializeShellConfig();
        var shellMs = Split();

        var env = new Dictionary<string, string>();
        if (ShellConfig.ExtractedPath != null) env["PATH"] = ShellConfig.ExtractedPath;

        _jobManager = new BeagleJobManager(() => Cwd);
        var jobMs = Split();

        // Serialized against the daemon's background prewarm: see PowerShellWarmup. Building
        // concurrently with another host costs ~4.8s where building after one costs ~1.7s.
        _host = PowerShellWarmup.Serialize("session", () =>
            new PowerShellHost($"remote-{sessionId[..Math.Min(8, sessionId.Length)]}",
                _jobManager,
                converters: BeagleServices.Converters,
                services: BeagleServices.Registrations,
                environmentVariables: env.Count > 0 ? env : null,
                defaultPsBashRcContent: defaultPsBashRc));
        var hostMs = Split();

        // A failure past this point (cwd read, console construction) must not strand the
        // runspace _host just opened: the constructor threw, so no caller holds this instance
        // and nothing else would ever dispose it.
        try
        {
        _cwd = _host.GetCurrentDirectory();
        var cwdMs = Split();
        // The runspace is idle here and never will be more reliably: read the version now so
        // GetEnvironmentInfo never has to touch the runspace later.
        _psVersion = TryReadPsVersion();

        _console = new ConsoleProcess(sessionId);
        var consoleMs = Split();

        JobNotificationWiring.Wire(this, _jobEventSubscriptions);

        ServerLog.Log(
            $"session-manager {sessionId[..Math.Min(8, sessionId.Length)]} constructed in " +
            $"{sw.ElapsedMilliseconds}ms " +
            $"(shell={shellMs} job={jobMs} pshost={hostMs} cwd={cwdMs} console={consoleMs})");
        }
        catch
        {
            try { _host.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Detects the login shell, extracts PATH from it, and stores the result as ShellConfig.
    /// Called once during construction. Shell version is detected by running --version.
    /// </summary>
    /// <summary>
    /// The daemon's shell configuration, resolved ONCE per process.
    ///
    /// <para>
    /// Every input here is a property of the daemon's own environment — the user's login shell,
    /// the PATH that shell exports, the locale — and not of any particular session. Resolving it
    /// per session meant every new desktop on an already-running daemon paid for it again, and it
    /// is not cheap: <c>GetLoginShellPath</c> spawns the login shell with <c>-lic</c>, so both
    /// .profile AND .bashrc are sourced, and <c>GetShellVersion</c> spawns it a second time.
    /// Measured on a live WSL daemon at <b>5756ms of a 8960ms session construction</b> — the
    /// reason a second WSL desktop timed out while the server was already up and warm.
    /// </para>
    /// <para>
    /// Lazy rather than eager so a daemon that never serves a session never pays it, and
    /// <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/> so two simultaneous first
    /// sessions resolve it once between them rather than racing two pairs of shell spawns.
    /// </para>
    /// </summary>
    private static readonly Lazy<ShellConfig> SharedShellConfig = new(() =>
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var loginShell = ShellResolver.GetDefaultShell();
        var extractedPath = ShellResolver.GetLoginShellPath();
        var locale = Environment.GetEnvironmentVariable("LANG");
        var shellVersion = ShellResolver.GetShellVersion(loginShell);

        ServerLog.Log($"shell config resolved in {sw.ElapsedMilliseconds}ms (once per daemon)");

        return new ShellConfig
        {
            LoginShell = loginShell,
            ExtractedPath = extractedPath,
            ProfileSourced = extractedPath != null,
            Locale = locale,
            ShellVersion = shellVersion
        };
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private void InitializeShellConfig() => ShellConfig = SharedShellConfig.Value;

    /// <summary>
    /// Execute a command. After completion, CWD is refreshed from the runspace.
    /// If the command was a cd to a nonexistent path, Set-Location will have failed
    /// inside PowerShell, so GetCurrentDirectory() returns the unchanged value.
    /// </summary>
    /// <param name="syncCwd">
    /// A directory the client believes the session is in, applied INSIDE this command's turn on
    /// the runspace. It used to be applied by the caller before queueing, which put a
    /// <c>Set-Location</c> on a runspace that was still running the previous command — the
    /// "Pipelines cannot be executed concurrently" a user sees when typing a second command
    /// while the first runs.
    /// </param>
    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default,
        string? syncCwd = null)
    {
        if (ConnectionKind != ConnectionKind.Local)
        {
            throw new InvalidOperationException(
                $"Cannot execute PowerShell commands on a {ConnectionKind} session. " +
                "Execution must be routed through the remote session bridge.");
        }

        // A given-up runspace is still held by the pipeline that would not stop; waiting for the
        // gate would wait for that pipeline, possibly forever. Fail at once instead.
        if (_runspaceAbandoned) throw new InvalidOperationException(RunspaceAbandonedMessage);
        // A stopping manager refuses before the gate too: a stop holding the gate is tearing the
        // runspace down, and a command queued behind it should be refused at once, not after.
        if (IsStopping) throw new InvalidOperationException(StoppingMessage);

        // Serialize: only one command runs on the runspace at a time. Queued callers wait
        // here (FIFO is not guaranteed by SemaphoreSlim, but mutual exclusion is).
        await _execGate.WaitAsync(cancellationToken);
        try
        {
            if (IsStopping) throw new InvalidOperationException(StoppingMessage);
            if (!string.IsNullOrEmpty(syncCwd) && syncCwd != Cwd)
            {
                _host.SetCurrentDirectory(syncCwd);
                RefreshCwd();
            }
            // Cleared before every run, or a command that ends before the suffix (exit, return,
            // break at the top level) reports the PREVIOUS command's code. See ReadCapturedExitCode.
            _host.SetVariable(ExitCaptureVar, null);
            await _host.ExecuteAsync(command + ExitCaptureSuffix, onOutput, onObject, onError, cancellationToken);
            LastExitCode = ReadCapturedExitCode();
            RefreshCwd();
        }
        finally
        {
            // Persist for ArrowUp recall (ps.getHistory reads this file). Only the legacy GUI-side
            // SessionManager did this; once execution moved to the daemon nothing recorded the
            // command, so history recall silently returned nothing for anything typed in the app.
            // Recording server-side is also correct under the tmux model: a remote session's
            // history belongs to the REMOTE host, not the GUI machine.
            //
            // In the finally so a failed or cancelled command is still recalled — shells record
            // what you typed, not only what succeeded. Never let a history-file problem surface
            // as a command failure.
            try { PowerShellHost.AppendToHistoryFile(command); }
            catch (Exception ex) { ServerLog.Log($"History append failed for {Id}: {ex.Message}"); }

            _execGate.Release();
        }
    }

    /// <summary>
    /// Sync CWD from client when it may have drifted (e.g., after a PTY session).
    /// Only applies if the path is valid.
    /// </summary>
    public void SyncCwdFromClient(string path)
    {
        if (string.IsNullOrEmpty(path) || path == Cwd)
            return;

        WithRunspace(() =>
        {
            _host.SetCurrentDirectory(path);
            RefreshCwd();
            return true;
        }, ReadWait);
    }

    public void Cancel() => _host.Cancel();

    public string? TranspileBash(string command)
    {
        if (ConnectionKind != ConnectionKind.Local)
            return null;

        return _host.TryTranspileBash(command);
    }

    /// <summary>
    /// How long a read (completions, children, env, cwd sync) waits for the runspace when a
    /// command holds it. Short: a completion request that blocks for the length of a running
    /// command is worse than one that says "busy", and the caller can ask again.
    /// </summary>
    private static readonly TimeSpan ReadWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="op"/> with the runspace held. A PowerShell runspace runs ONE pipeline
    /// at a time, and every read here — completions, Get-ChildItem, Env:, Set-Location, a
    /// Get-Command for PTY routing — is itself a pipeline. Only <see cref="ExecuteAsync"/> took
    /// the gate; the reads went straight to the runspace, which was fine until a command was
    /// running, and then each of them threw "Pipelines cannot be executed concurrently on the
    /// same runspace" — sometimes into the running command, sometimes into the file tree, and
    /// at startup into whatever restore asked for first while a restored command was running.
    /// The daemon's dispatcher orders requests per session, but an exec is answered before its
    /// pipeline finishes, so ordering alone never covered this.
    /// </summary>
    /// <exception cref="RunspaceBusyException">
    /// A command held the runspace for longer than <paramref name="wait"/>.
    /// </exception>
    private T WithRunspace<T>(Func<T> op, TimeSpan wait, CancellationToken ct = default)
    {
        if (!_execGate.Wait(wait, ct))
            throw new RunspaceBusyException();
        try { return op(); }
        finally { _execGate.Release(); }
    }

    public object? GetCompletions(string input, int cursorPosition, CancellationToken cancellationToken)
        => WithRunspace(() => _host.GetCompletions(input, cursorPosition, cancellationToken), ReadWait, cancellationToken);

    public object GetChildren(string path) => WithRunspace(() => _host.GetChildren(path), ReadWait);

    /// <summary>
    /// A variable of THIS session's runspace, read under the gate so it is never read mid-pipeline.
    /// The CLI's <c>bt var</c> used to read the GUI's own companion runspace, which never saw what
    /// <c>bt exec</c> had just set here.
    /// </summary>
    public object? GetVariableValue(string name) => WithRunspace(() => _host.GetVariable(name), ReadWait);

    /// <summary>The widget/object registry of this session (a snapshot; needs no gate).</summary>
    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects() => _host.GetScreenObjects();

    /// <summary>
    /// Runs an internal management script (module list/import/remove) on this session's runspace.
    /// Takes the exec gate like <see cref="ExecuteAsync"/> — one pipeline at a time — but waits only
    /// <paramref name="wait"/> and then says "busy" (<see cref="RunspaceBusyException"/>) rather than
    /// queueing behind a long-running command. It is deliberately NOT recorded in the command
    /// history and does not touch the exit-code capture or cwd: the user did not type it.
    /// </summary>
    public async Task RunInternalAsync(
        string script,
        Action<OutputBlock> onOutput,
        Action<string> onError,
        TimeSpan wait,
        CancellationToken cancellationToken = default)
    {
        if (ConnectionKind != ConnectionKind.Local)
        {
            throw new InvalidOperationException(
                $"Cannot execute PowerShell commands on a {ConnectionKind} session.");
        }

        if (_runspaceAbandoned) throw new InvalidOperationException(RunspaceAbandonedMessage);
        if (!await _execGate.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
            throw new RunspaceBusyException();
        try
        {
            if (IsStopping) throw new InvalidOperationException(StoppingMessage);
            await _host.ExecuteAsync(script, onOutput, _ => { }, onError, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _execGate.Release();
        }
    }

    /// <summary>
    /// Whether a command should run under a PTY, and what it expands to. Waits for a running
    /// command rather than reporting busy: the caller is about to queue the next command anyway,
    /// and answering "busy" would leave it unroutable.
    /// </summary>
    public CommandAliasResolver.PtyRoutingDecision ResolveCommandForPty(string command, CancellationToken ct = default)
        => WithRunspace(() => CommandAliasResolver.ResolveForPty(command, _host.GetRunspace()),
            TimeSpan.FromSeconds(30), ct);

    /// <summary>
    /// The raw runspace. Callers must hold no expectation that it is idle; prefer a method on
    /// this class that takes the gate.
    /// </summary>
    public System.Management.Automation.Runspaces.Runspace GetRunspace() => _host.GetRunspace();

    /// <summary>
    /// Returns environment variables with per-session overlay applied.
    /// Base vars come from the PowerShell runspace; overlay adds/replaces/removes per-session.
    /// </summary>
    public Dictionary<string, string> GetEnvironmentVariables()
    {
        var result = WithRunspace(() => _host.GetEnvironmentVariables(), ReadWait);

        lock (_envLock)
        {
            foreach (var (name, value) in _envOverlay)
            {
                if (value == null)
                    result.Remove(name);
                else
                    result[name] = value;
            }
        }

        return result;
    }

    /// <summary>
    /// The session's own variables (the overlay's non-deleted entries), without touching the
    /// runspace. For callers that already hold the process environment and only need what this
    /// session set on top of it — a spawn must not fail because a command is running.
    /// </summary>
    public Dictionary<string, string> GetEnvironmentOverlay()
    {
        var result = new Dictionary<string, string>();
        lock (_envLock)
        {
            foreach (var (name, value) in _envOverlay)
            {
                if (value != null)
                    result[name] = value;
            }
        }
        return result;
    }

    /// <summary>
    /// Sets an environment variable in this session. The value is stored ONLY in the
    /// per-session overlay; the process-global environment is deliberately left untouched.
    /// PowerShell runspaces share one process-level env block, so a global write here
    /// (Set-Item Env: / Environment.SetEnvironmentVariable) would leak into every other
    /// SessionManagerInstance in the same daemon and into every subsequently spawned PTY.
    /// Reads (<see cref="GetEnvironmentVariables"/>) and spawned-process env
    /// (<see cref="BuildProcessEnvironment"/>) layer this overlay over the base, so the
    /// value stays visible to this session and its children without polluting the block.
    /// </summary>
    public bool SetEnvironmentVariable(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        lock (_envLock)
        {
            _envOverlay[name] = value;
        }
        return true;
    }

    /// <summary>
    /// Deletes an environment variable from this session. Records a null tombstone in the
    /// per-session overlay so GetEnvironmentVariables excludes it even if the process env
    /// still has it from the base. Like the write path, this never mutates the shared
    /// process-global block (see <see cref="SetEnvironmentVariable"/>).
    /// </summary>
    public bool DeleteEnvironmentVariable(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        lock (_envLock)
        {
            _envOverlay[name] = null;
        }
        return true;
    }

    /// <summary>
    /// Returns environment info for the session: user, hostname, cwd, home, platform, etc.
    /// </summary>
    public SessionEnvironmentInfo GetEnvironmentInfo()
    {
        var cwd = Cwd;
        var user = Environment.UserName;
        var hostname = Environment.MachineName;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var platform = Environment.OSVersion.Platform.ToString();

        // Read once, under the gate, and kept: the version does not change for the runspace's
        // life, and reading SessionStateProxy while a command runs is itself a concurrent
        // pipeline. sm.connect's reattach reply asked for this against a busy runspace on every
        // reload that landed mid-command.
        // Only a real answer is cached: the fallback is returned but not stored, so a read that
        // lost to a busy runspace is retried next time instead of reporting "7.4" forever.
        var psVersion = _psVersion ??= TryReadPsVersion();

        return new SessionEnvironmentInfo
        {
            User = user,
            Hostname = hostname,
            Cwd = cwd,
            Home = home,
            Platform = platform,
            PsVersion = psVersion ?? PsVersionFallback,
            LoginShell = ShellConfig.LoginShell,
            ShellVersion = ShellConfig.ShellVersion
        };
    }

    private string? _psVersion;

    /// <summary>What <see cref="GetEnvironmentInfo"/> reports while the real version is unknown.</summary>
    internal const string PsVersionFallback = "7.4";

    /// <summary>
    /// The runspace's PowerShell version, or null when it could not be read (busy, unreadable, or
    /// no version in the table). Null rather than the fallback so the caller does not cache a
    /// guess as if it were an answer.
    /// </summary>
    private string? TryReadPsVersion()
    {
        try
        {
            return WithRunspace(() =>
            {
                var versionObj = _host.GetRunspace().SessionStateProxy.GetVariable("PSVersionTable");
                return versionObj is System.Collections.Hashtable ht && ht["PSVersion"] is { } ver
                    ? ver.ToString()
                    : null;
            }, ReadWait);
        }
        catch
        {
            // Busy or unreadable: the caller answers the fallback now, and reads for real next time.
            return null;
        }
    }

    /// <summary>Test seam: whether a real version has been cached.</summary>
    internal string? CachedPsVersionForTest => _psVersion;

    /// <summary>Test seam: forgets the cached version, as if the constructor's read had failed.</summary>
    internal void ClearCachedPsVersionForTest() => _psVersion = null;

    // --- Connection Lifecycle ---

    /// <summary>
    /// UTC time this session manager was detached by a client disconnect, or null while
    /// attached. Used by the abandonment sweep to dispose detached SMs that are never
    /// reattached (so keeping sm.* alive for reattach doesn't leak runspaces forever).
    /// </summary>
    public DateTime? DisconnectedAt { get; private set; }

    /// <summary>
    /// Marks this session manager detached (client dropped) but keeps it alive so the same
    /// connection can reattach later — the tmux contract. Stamps <see cref="DisconnectedAt"/>.
    /// </summary>
    public void MarkDisconnected()
    {
        lock (_ownerLock)
        {
            _notificationClient = null;
            DisconnectedAt = DateTime.UtcNow;
            State = SessionManagerState.Disconnected;
        }
    }

    /// <summary>
    /// Marks this manager detached iff <paramref name="clientId"/> is still the attached client.
    ///
    /// <para>
    /// Id-checked for exactly the reason <c>ManagedSession.DetachIf</c>,
    /// <c>ManagedProcess.DetachIf</c> and <c>AgentSessionEntry.DetachIf</c> are: disconnect
    /// cleanup runs asynchronously after the socket dies, and a reconnecting GUI can
    /// <c>sm.connect</c>/<c>Reattach</c> in between. Unconditional, the late cleanup of the OLD
    /// client stamped <c>DisconnectedAt</c> on a manager the NEW client is actively using — and
    /// <see cref="SessionServer.SweepAbandonedSessionManagers"/> then disposed a live runspace out
    /// from under a connected GUI ~10 minutes later. This was the one cleanup step in the whole
    /// disconnect sequence that was not id-checked.
    /// </para>
    /// </summary>
    /// <returns>true if this call detached the manager; false if a newer client owns it.</returns>
    public bool MarkDisconnectedIf(string clientId)
    {
        lock (_ownerLock)
        {
            if (!string.Equals(ClientId, clientId, StringComparison.Ordinal)) return false;
            MarkDisconnected();
            return true;
        }
    }

    /// <summary>
    /// Whether <paramref name="clientId"/> is still the attached client. The dispose branch of
    /// disconnect cleanup consults this for the same reason <see cref="MarkDisconnectedIf"/>
    /// exists: disposing a non-reattachable manager that a newer client has already claimed
    /// destroys its runspace immediately, not merely ten minutes later.
    /// </summary>
    public bool IsOwnedBy(string clientId)
    {
        lock (_ownerLock) return string.Equals(ClientId, clientId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reattaches a client to this session manager after reconnect.
    /// Transitions state back to Connected and updates the client binding.
    /// </summary>
    public bool Reattach(string clientId)
    {
        lock (_processAdmission)
        lock (_ownerLock)
        {
            if (_stopping) throw new InvalidOperationException(StoppingMessage);
            if (ClientId != clientId) _notificationClient = null;
            ClientId = clientId;
            State = SessionManagerState.Connected;
            DisconnectedAt = null;
            KeptAbandonedLoggedAt = null; // a future "kept abandoned" is news again
            return true;
        }
    }

    /// <summary>
    /// When the abandonment sweep last logged that this detached manager was kept because it
    /// still owns live work, or null if that has not been logged since it was last attached.
    /// The sweep runs every two minutes and a detached manager with a live <c>/claude</c> pipe
    /// can stay in that state for days; without this the same line was written hundreds of
    /// times per manager. Lives here rather than in a parallel map on the server because it is
    /// per-manager state with the manager's lifetime: it goes when the manager goes, and
    /// <see cref="Reattach"/> clears it.
    /// </summary>
    public DateTime? KeptAbandonedLoggedAt { get; set; }

    /// <summary>
    /// Whether a command is currently executing on this manager's runspace. The exec gate is
    /// held for exactly the duration of <see cref="ExecuteAsync"/>.
    /// </summary>
    public bool IsExecuting => _execGate.CurrentCount == 0;

    /// <summary>Whether any background job started on this manager is still running.</summary>
    public bool HasRunningJobs
    {
        get
        {
            try { return _jobManager.GetJobs(BeagleJobState.Running).Count > 0; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Whether disposing this manager would end work someone may still want: a live PTY process
    /// (<see cref="HasLiveProcesses"/>), a command still executing on the runspace, or a running
    /// job. The sweep and the disconnect path consult THIS, not <see cref="HasLiveProcesses"/>
    /// alone: guarding only <c>process.*</c> children let a <c>ps.exec</c> or job that was still
    /// running in a closed tab's manager be disposed with the host — the same
    /// ownership-is-not-lifetime violation, in the runspace instead of the PTY.
    /// A pending explicit stop also retains the manager: sweeping its id would lose the retry
    /// path for transcript deletion even when its processes have already stopped.
    /// Commands still QUEUED count too: <see cref="IsExecuting"/> reads the exec gate, which is
    /// free for the instant between one queued command finishing and the next starting, and a
    /// sweep or disconnect cleanup landing there disposed the manager with work accepted and
    /// acknowledged but never run — the client then waited for an sm.complete that could not come.
    /// </summary>
    public bool HasLiveWork => IsStopping || HasLiveProcesses || IsExecuting || !ExecQueue.IsIdle
        || HasRunningJobs;

    /// <summary>
    /// Transitions this session manager to a new state.
    /// Returns false if the transition is not valid.
    /// </summary>
    public bool TryTransitionState(SessionManagerState newState)
    {
        lock (_ownerLock)
        {
            var valid = (State, newState) switch
            {
                (SessionManagerState.Connected, SessionManagerState.Disconnected) => true,
                (SessionManagerState.Disconnected, SessionManagerState.Reconnecting) => true,
                (SessionManagerState.Reconnecting, SessionManagerState.Connected) => true,
                (SessionManagerState.Reconnecting, SessionManagerState.Failed) => true,
                (SessionManagerState.Disconnected, SessionManagerState.Failed) => true,
                _ => false
            };

            if (!valid) return false;
            State = newState;
            return true;
        }
    }

    /// <summary>
    /// Returns reconciliation info: processes categorized as alive, exited, or lost.
    /// Alive = Running or Backgrounded; Exited = Exited with known exit code.
    /// Lost processes have no representation here (they would be missing entirely after a server restart).
    /// </summary>
    public (List<ProcessReconcileInfo> Alive, List<ProcessReconcileInfo> Exited) Reconcile()
    {
        var alive = new List<ProcessReconcileInfo>();
        var exited = new List<ProcessReconcileInfo>();

        // Console process is always alive
        alive.Add(new ProcessReconcileInfo
        {
            Id = _console.Model.Id,
            Kind = _console.Model.Kind,
            Name = _console.Model.Name,
            State = _console.Model.State
        });

        foreach (var managed in _processes.Values)
        {
            var info = new ProcessReconcileInfo
            {
                Id = managed.Model.Id,
                Kind = managed.Model.Kind,
                Name = managed.Model.Name,
                State = managed.Model.State,
                ExitCode = managed.Model.ExitCode
            };

            if (managed.Model.State == ProcessModelState.Exited)
                exited.Add(info);
            else
                alive.Add(info);
        }

        return (alive, exited);
    }

    // --- Process Management ---

    /// <summary>
    /// Spawns a PTY process owned by this session manager.
    /// The process inherits the session manager's CWD and environment snapshot.
    /// </summary>
    /// <param name="usePty">
    /// Whether the child gets a terminal. True for anything that DRAWS — <c>/x</c>, a shell, htop
    /// — which needs a window size, a line discipline and an alternate screen. False for anything
    /// that speaks a line PROTOCOL over stdio, where a terminal is not merely unnecessary but
    /// corrupting: it echoes input back, translates line endings, and wraps to a width. The Claude
    /// CLI in stream-json mode also refuses to start under one, because a tty stdin is how it
    /// decides nothing is being piped to it.
    /// </param>
    public async Task<ManagedProcess> SpawnProcessAsync(
        string command, string[]? args, int cols, int rows,
        Action<string, string, int>? onExited,
        CancellationToken cancellationToken = default,
        bool usePty = true)
    {
        await _processGate.WaitAsync(cancellationToken);
        ManagedProcess? managed = null;
        IPtyConnection? ptyConnection = null;
        try
        {
            lock (_processAdmission)
            {
                if (_stopping || Volatile.Read(ref _disposed) != 0)
                    throw new InvalidOperationException(StoppingMessage);
            }
            await RetryOrphanCleanupAsync();
            var cwd = Cwd;
            var env = BuildProcessEnvironment(cols, rows);
            (var resolvedCommand, var resolvedArgs) = AiCliOverride.Resolve(command, args);
            var processId = Guid.NewGuid().ToString("N");

            if (usePty)
            {
                ptyConnection = await SpawnPtyAsync(new PtyOptions
                {
                    App = resolvedCommand,
                    CommandLine = resolvedArgs,
                    Cols = cols,
                    Rows = rows,
                    Cwd = cwd,
                    Name = $"beagle-process-{processId[..Math.Min(8, processId.Length)]}",
                    Environment = env
                }, cancellationToken);
            }
            else
            {
                ptyConnection = PipeProcessConnection.Spawn(resolvedCommand, resolvedArgs, cwd, env);
            }
            _unpublishedConnections.Add(ptyConnection);
            // Track the connection before even constructing its wrapper: a property/constructor
            // failure must not lose the child that the provider already started.
            if (usePty) BeagleTerm.Utilities.PtyCloexec.TryMarkCloexec(ptyConnection.ReaderStream);

            var model = new ProcessModel
            {
                Id = processId,
                SessionManagerId = Id,
                Pid = ptyConnection.Pid,
                Kind = ProcessKind.Pty,
                Command = command,
                Name = Path.GetFileName(command),
                Cols = cols,
                Rows = rows,
                StartedAt = DateTime.UtcNow
            };
            managed = new ManagedProcess(model, ptyConnection, onExited, hasScreen: usePty);
            _unpublishedProcesses.Add(managed);
            _unpublishedConnections.Remove(ptyConnection);

            lock (_processAdmission)
            {
                // A late provider result is retained for strict cleanup, never published.
                if (_stopping || Volatile.Read(ref _disposed) != 0)
                    throw new InvalidOperationException(StoppingMessage);
                if (!usePty && Transcripts is { } store)
                    managed.BindTranscriptPersistence(store, new TranscriptHeader
                    {
                        Command = command,
                        Cwd = cwd,
                        DaemonInstanceId = SessionServer.InstanceId,
                    });
                if (!_processes.TryAdd(processId, managed))
                    throw new InvalidOperationException("Failed to register process");
                _unpublishedProcesses.Remove(managed);
            }
            return managed;
        }
        catch (Exception spawnError)
        {
            if (ptyConnection is not null)
            {
                try
                {
                    if (managed is not null)
                    {
                        await managed.StopAsync(CancellationToken.None);
                        managed.DeleteTranscript();
                        managed.Dispose();
                        _unpublishedProcesses.Remove(managed);
                    }
                    else
                    {
                        await ManagedProcess.StopConnectionAsync(ptyConnection, CancellationToken.None);
                        ptyConnection.Dispose();
                        _unpublishedConnections.Remove(ptyConnection);
                    }
                }
                catch (Exception cleanupError)
                {
                    // The child stays in _unpublishedProcesses / _unpublishedConnections — owned,
                    // never published — so the next spawn, StopAsync or Dispose kills it. This
                    // used to set _stopping instead, which poisoned the manager for its whole
                    // life over ONE failed child: every later connect/exec/spawn was refused
                    // and HasLiveWork stayed true, so the sweep could never reap it either.
                    ServerLog.Log($"session-manager {Id[..Math.Min(8, Id.Length)]}: spawn cleanup failed; " +
                        $"orphan retained for a later kill: {cleanupError.GetType().Name}: {cleanupError.Message}");
                    throw new AggregateException(spawnError, cleanupError);
                }
            }
            throw;
        }
        finally { _processGate.Release(); }
    }

    /// <summary>
    /// Another attempt at children a failed spawn could not clean up. Called under
    /// <see cref="_processGate"/>, where the unpublished lists hold only such orphans (a spawn in
    /// flight holds the gate). Failures are logged and the orphan kept for the next attempt —
    /// or for <see cref="StopAsync"/> / <see cref="Dispose"/>, which kill whatever remains.
    /// </summary>
    private async Task RetryOrphanCleanupAsync()
    {
        foreach (var orphan in _unpublishedProcesses.ToArray())
        {
            try
            {
                await orphan.StopAsync(CancellationToken.None);
                orphan.DeleteTranscript();
                orphan.Dispose();
                _unpublishedProcesses.Remove(orphan);
            }
            catch (Exception ex)
            {
                ServerLog.Log($"session-manager {Id[..Math.Min(8, Id.Length)]}: orphan cleanup retry failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
        foreach (var connection in _unpublishedConnections.ToArray())
        {
            try
            {
                await ManagedProcess.StopConnectionAsync(connection, CancellationToken.None);
                connection.Dispose();
                _unpublishedConnections.Remove(connection);
            }
            catch (Exception ex)
            {
                ServerLog.Log($"session-manager {Id[..Math.Min(8, Id.Length)]}: orphan cleanup retry failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Test seam: children a failed spawn left behind, awaiting a later kill.</summary>
    internal int OrphanCountForTest => _unpublishedProcesses.Count + _unpublishedConnections.Count;

    /// <summary>
    /// Closes admission and stops work, retaining all lookup state until deletion is accepted.
    ///
    /// <para>
    /// A pipeline blocked where PowerShell's Stop cannot reach (<c>[Threading.Thread]::Sleep(-1)</c>,
    /// a native read that ignores the signal) never releases the exec gate. This used to throw a
    /// <see cref="TimeoutException"/> after <see cref="StopExecGateTimeout"/> and never
    /// escalate, so <c>sm.stop</c> failed forever, <c>desktop:shutdown</c> kept the desktop, and
    /// the commands queued behind the stuck one waited forever. Past the bound the stop now GIVES
    /// THE RUNSPACE UP (<see cref="AbandonStuckRunspaceAsync"/>): children are stopped, queued
    /// commands fail with <see cref="RunspaceAbandonedMessage"/>, the host is disposed on a thread
    /// nobody waits for, and the stop completes so the caller forgets the manager — the next
    /// connect under its key builds a fresh runspace. The stuck call keeps its thread until it
    /// returns; there is no safe way to take it back.
    /// </para>
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        lock (_processAdmission) _stopping = true;
        try
        {
            await _processGate.WaitAsync(ct);
            try
            {
                if (_workStopped) return;
                if (!_runspaceAbandoned)
                {
                    _host.Cancel();
                    if (await _execGate.WaitAsync(StopExecGateTimeout, ct))
                    {
                        try
                        {
                            foreach (var child in _processes.Values.Concat(_unpublishedProcesses))
                                await child.StopAsync(ct);
                            foreach (var connection in _unpublishedConnections)
                                await ManagedProcess.StopConnectionAsync(connection, ct);
                            _host.Dispose();
                            _jobManager.Dispose();
                            _workStopped = true;
                        }
                        finally { _execGate.Release(); }
                        // After the release: the commands that report here need the gate's
                        // owner gone (they fail on IsStopping, before or at the gate).
                        await ReportQueuedWorkBeforeDisposeAsync();
                        return;
                    }
                    // Set before anything that can fail, so a retry (a child kill that threw)
                    // goes straight to teardown instead of waiting out the bound again.
                    _runspaceAbandoned = true;
                    Log($"stop: the running command did not release the runspace within " +
                        $"{StopExecGateTimeout.TotalSeconds:0.#}s of a cancel; giving the runspace up. " +
                        "The thread running that command stays blocked until it returns (leaked)");
                }
                await AbandonStuckRunspaceAsync(ct);
            }
            finally { _processGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            // The caller abandoned the stop (request cancelled, client gone); that is not a
            // failed stop. Reopen admission so the manager is usable and retryable instead of
            // refusing work as "stopping" for the rest of its life. A genuine failure keeps
            // _stopping set — admission stays closed across a half-torn-down manager — but has
            // no stored failure to block a retry, which re-runs the whole teardown.
            lock (_processAdmission)
            {
                // A given-up runspace is not reopened: nothing can run on it again.
                if (!_workStopped && !_runspaceAbandoned) _stopping = false;
            }
            throw;
        }
    }

    /// <summary>
    /// The ordinary stop's counterpart of the abandoned path's queue failure: every command still
    /// queued is failed NOW, and the one in flight (the cancelled command, settling) is given until
    /// <see cref="StopExecGateTimeout"/> to finish reporting — while the caller still holds this
    /// manager, because its notifications stop once it is disposed
    /// (<see cref="SendNotificationAsync"/>). Without this, the queued commands ran into the
    /// stopping manager after <c>sm.stop</c> had disposed it and their <c>sm.complete</c> went
    /// nowhere, leaving their panes at "Running..." with no session behind them.
    /// </summary>
    private async Task ReportQueuedWorkBeforeDisposeAsync()
    {
        var failed = await ExecQueue.AbandonWaitingAsync(StopExecGateTimeout);
        if (failed > 0) Log($"stop: failed {failed} queued command(s)");
        try { await ExecQueue.WhenIdleAsync().WaitAsync(StopExecGateTimeout); }
        catch (TimeoutException)
        {
            Log($"stop: the command queue did not settle within {StopExecGateTimeout.TotalSeconds:0.#}s");
        }
    }

    /// <summary>
    /// The escalation of a stop that could not take the exec gate (see <see cref="StopAsync"/>).
    /// Called under <see cref="_processGate"/> with <see cref="_runspaceAbandoned"/> set. Waits on
    /// nothing the stuck pipeline holds: children are PTYs/pipes and stop on their own, queued
    /// commands fail before the gate (ExecuteAsync checks the flag first), and disposing the host
    /// — whose <c>Runspace.Close</c> stops pipelines synchronously, i.e. waits for the stuck one —
    /// runs on a dedicated thread nobody joins.
    /// </summary>
    private async Task AbandonStuckRunspaceAsync(CancellationToken ct)
    {
        foreach (var child in _processes.Values.Concat(_unpublishedProcesses))
            await child.StopAsync(ct);
        foreach (var connection in _unpublishedConnections)
            await ManagedProcess.StopConnectionAsync(connection, ct);

        // Fail what is still queued behind the stuck command NOW, while the caller still holds
        // the manager (its notifications stop once it is disposed). Each item reports itself: it
        // reaches ExecuteAsync, which refuses with RunspaceAbandonedMessage.
        var failed = await ExecQueue.AbandonWaitingAsync(StopExecGateTimeout);
        if (failed > 0) Log($"stop: failed {failed} command(s) queued behind the stuck one");

        if (!_workStopped)
        {
            DisposeAbandonedHostInBackground();
            _workStopped = true;
        }
    }

    /// <summary>
    /// Disposes a given-up runspace's host and job manager on a dedicated thread nobody joins:
    /// <c>Runspace.Close</c> waits for the stuck pipeline, which may never return.
    /// </summary>
    private void DisposeAbandonedHostInBackground()
    {
        _ = Task.Factory.StartNew(() =>
        {
            DisposeStep("abandoned host", _host.Dispose);
            DisposeStep("abandoned jobs", _jobManager.Dispose);
            Log("the abandoned runspace has finally been disposed");
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal async Task DeleteProcessTranscriptsAsync(CancellationToken ct)
    {
        foreach (var child in _processes.Values.Concat(_unpublishedProcesses).ToList())
            await child.DeleteTranscriptAsync(ct);
    }

    /// <summary>
    /// Gets a managed process by ID, or null if not found.
    /// </summary>
    public ManagedProcess? GetProcess(string processId)
    {
        return _processes.TryGetValue(processId, out var process) ? process : null;
    }

    /// <summary>
    /// Returns all managed processes for this session manager.
    /// </summary>
    public IEnumerable<ManagedProcess> GetAllProcesses() => _processes.Values;

    /// <summary>
    /// Whether any process spawned under this session manager is still running (or detached /
    /// backgrounded — anything but exited). The abandonment sweep consults this before disposing
    /// a detached manager: <see cref="Dispose"/> kills every owned process, and a detached-but-
    /// running one (a <c>/claude</c> pipe, an htop) is precisely what detach exists to keep alive.
    /// </summary>
    public bool HasLiveProcesses
    {
        get
        {
            foreach (var process in _processes.Values)
            {
                if (process.Model.State != ProcessModelState.Exited)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Disposes and removes processes that exited before <paramref name="cutoff"/>.
    ///
    /// Without this the dictionary had no removal path except the session manager's own
    /// <see cref="Dispose"/>, so under the tmux model (a session manager lives as long as the
    /// daemon) every PTY process ever spawned stayed resident after exiting with its
    /// <see cref="IPtyConnection"/> undisposed — leaking the PTY master fd until the daemon died.
    ///
    /// Exited processes are kept for a TTL rather than reaped on exit so a GUI that was
    /// disconnected at exit time still learns the exit code via <see cref="Reconcile"/> when it
    /// reattaches. Running/backgrounded/detached processes are never touched.
    /// </summary>
    public int ReapExitedProcesses(DateTime cutoff) => IsStopping ? 0 : ReapExitedProcesses(_processes, cutoff);

    /// <summary>
    /// The reaping policy, over the process map directly so it is unit-testable without a
    /// PowerShell runspace.
    /// </summary>
    internal static int ReapExitedProcesses(
        ConcurrentDictionary<string, ManagedProcess> processes, DateTime cutoff)
    {
        var reaped = 0;
        foreach (var (id, process) in processes)
        {
            if (process.Model.State != ProcessModelState.Exited) continue;
            if (process.Model.ExitedAt is not { } exitedAt || exitedAt >= cutoff) continue;

            // Remove first: only the winner of the race disposes, so a concurrent sweep or
            // shutdown can't double-dispose the PTY connection.
            if (!processes.TryRemove(id, out var dead)) continue;

            try { dead.Dispose(); } catch { /* best effort — the fd is going away regardless */ }
            reaped++;
        }
        return reaped;
    }

    /// <summary>
    /// Builds the environment for a spawned process. Inherits the server's
    /// process env, overlays the session manager's env variables, and sets
    /// terminal-specific vars.
    /// </summary>
    private Dictionary<string, string> BuildProcessEnvironment(int cols, int rows) =>
        // The overlay is read from memory, never the runspace: this used to call
        // GetEnvironmentVariables(), which runs `Get-ChildItem Env:` under the exec gate and so
        // threw RunspaceBusyException out of every spawn made while a command had been running for
        // more than the read wait. PowerShell's Env: drive is the process environment (there is
        // no per-runspace block), so the only session-specific part is the overlay.
        PtyEnvironment.Build(cols, rows, SnapshotEnvironmentOverlay());

    /// <summary>
    /// A copy of this session's own variables, deletion tombstones (null) included — what
    /// <see cref="PtyEnvironment.Build"/> layers over the inherited environment for every PTY this
    /// session owns, in either id-space (<c>process.spawn</c> and <c>session.create</c>).
    /// </summary>
    internal IReadOnlyDictionary<string, string?> SnapshotEnvironmentOverlay()
    {
        lock (_envLock)
            return new Dictionary<string, string?>(_envOverlay, StringComparer.OrdinalIgnoreCase);
    }

    // Appended to every executed command so $? and $LASTEXITCODE are snapshotted in the SAME
    // pipeline, right after the user command, into a global that survives the execution engine's
    // post-command Get-Location (which resets $? to true). The assignment emits no pipeline output.
    private const string ExitCaptureVar = "__BeagleLastExit";
    private const string ExitCaptureSuffix =
        "\n$global:" + ExitCaptureVar + " = [pscustomobject]@{ Ok = [bool]$?; Code = $LASTEXITCODE }";

    /// <summary>
    /// Reads the exit-state snapshot captured by <see cref="ExitCaptureSuffix"/>. $? is the
    /// authoritative success flag: a successful cmdlet reports 0 even when a prior native command
    /// left a stale nonzero $LASTEXITCODE. Only when $? is false do we surface a native failure's
    /// $LASTEXITCODE (when nonzero); otherwise a generic 1.
    /// <para>
    /// No snapshot (the variable is cleared before every run) means the command ended before its
    /// own last statement completed — a top-level <c>exit N</c>, <c>return</c>, <c>break</c> or
    /// <c>continue</c> — and the suffix never ran. That is reported as a generic 1, never as 0:
    /// <c>exit N</c>'s code cannot be recovered here (a hosted runspace has no host to receive
    /// SetShouldExit, and <c>exit</c> outside a script file does not set $LASTEXITCODE), and
    /// reporting success for an <c>exit 3</c> is the worse error. It used to report whatever the
    /// PREVIOUS command had left in the variable.
    /// </para>
    /// </summary>
    private int ReadCapturedExitCode()
    {
        if (_host.GetVariable(ExitCaptureVar) is not System.Management.Automation.PSObject snapshot)
            return 1;

        var succeeded = snapshot.Properties["Ok"]?.Value is bool ok && ok;
        if (succeeded)
            return 0;
        return snapshot.Properties["Code"]?.Value is int code && code != 0 ? code : 1;
    }

    private void RefreshCwd()
    {
        var newCwd = _host.GetCurrentDirectory();
        lock (_cwdLock)
        {
            _cwd = newCwd;
        }
    }

    /// <summary>
    /// How long <see cref="Dispose"/> waits for <see cref="_processGate"/>. A spawn holds the gate
    /// across its await on the PTY provider, so an unbounded wait let one provider that never
    /// answered hang this Dispose — and <c>SessionServer.DisposeAsync</c>, which disposes every
    /// manager before it closes the listener.
    /// </summary>
    private static readonly TimeSpan DisposeProcessGateTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Last-resort teardown. Never hangs and never stops halfway: the gate wait is bounded, and each
    /// child's teardown is isolated so one that throws (a kill that is refused, an exit that is never
    /// confirmed) does not leave the runspace and the rest of the children behind.
    /// </summary>
    public void Dispose()
    {
        lock (_processAdmission) _stopping = true;
        var gated = _processGate.Wait(DisposeProcessGateTimeout);
        if (!gated)
        {
            // Proceed without it. The spawn still holding the gate re-checks _disposed under
            // _processAdmission once its provider answers, refuses to publish, and kills the child
            // it was handed — so nothing it creates is leaked by going on without it.
            Log($"dispose: process gate still held after {DisposeProcessGateTimeout.TotalSeconds:0}s " +
                "(a spawn is awaiting its provider); disposing without it");
        }
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            foreach (var process in _processes.Values) DisposeStep("process", process.Dispose);
            _processes.Clear();
            // Snapshots: without the gate, an in-flight spawn may still touch these lists.
            foreach (var process in Snapshot(_unpublishedProcesses)) DisposeStep("orphan process", process.Dispose);
            foreach (var connection in Snapshot(_unpublishedConnections))
            {
                DisposeStep("orphan kill", () => ManagedProcess.StopConnection(connection));
                DisposeStep("orphan connection", connection.Dispose);
            }
            if (gated)
            {
                _unpublishedProcesses.Clear();
                _unpublishedConnections.Clear();
            }
            DisposeStep("job events", _jobEventSubscriptions.Dispose);
            if (!_workStopped)
            {
                if (_runspaceAbandoned)
                {
                    // A stop gave it up but did not finish (a child kill threw): disposing it here
                    // would wait for the stuck pipeline.
                    DisposeAbandonedHostInBackground();
                }
                else
                {
                    DisposeStep("host", _host.Dispose);
                    DisposeStep("jobs", _jobManager.Dispose);
                }
            }
            // _execGate is NOT disposed. A command still on the runspace holds it and releases it
            // when the disposed host ends its pipeline; on a disposed semaphore that Release threw,
            // and the execution queued behind it — parked in ExecuteAsync's WaitAsync — was
            // abandoned without ever completing, so its sm.complete never went out. Left alone, it
            // takes the gate, sees IsStopping and fails as a stopped manager's command should.
        }
        finally
        {
            if (gated) _processGate.Release();
        }
    }

    private static T[] Snapshot<T>(List<T> list)
    {
        try { return list.ToArray(); }
        catch (Exception) { return []; } // a concurrent spawn is mutating it; that spawn cleans up its own
    }

    private void DisposeStep(string step, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log($"dispose: {step} threw: {ex.GetType().Name}: {ex.Message}"); }
    }

    private void Log(string message) =>
        ServerLog.Log($"session-manager {Id[..Math.Min(8, Id.Length)]}: {message}");
}

/// <summary>
/// Info about a process for reconciliation after reconnect.
/// </summary>
internal sealed class ProcessReconcileInfo
{
    public required string Id { get; init; }
    public required ProcessKind Kind { get; init; }
    public required string Name { get; init; }
    public required ProcessModelState State { get; init; }
    public int? ExitCode { get; init; }
}

/// <summary>
/// Environment info returned by SessionManagerInstance.GetEnvironmentInfo().
/// </summary>
internal sealed class SessionEnvironmentInfo
{
    public required string User { get; init; }
    public required string Hostname { get; init; }
    public required string Cwd { get; init; }
    public required string Home { get; init; }
    public required string Platform { get; init; }
    public required string PsVersion { get; init; }
    public required string LoginShell { get; init; }
    public string? ShellVersion { get; init; }
}

/// <summary>
/// The implicit console process for a session manager. Not an OS process --
/// it is the append-only history timeline that captures job output and system
/// messages. Always present, always running, never exits.
/// </summary>
internal sealed class ConsoleProcess
{
    // Bound the retained console history so long-lived sessions don't grow without limit
    // (and GetHistory's per-call snapshot copy stays bounded). Matches the frontend
    // MAX_OUTPUTS=10000 cap. A Queue gives O(1) oldest-entry eviction.
    private const int MaxHistoryEntries = 10000;

    private readonly object _lock = new();
    private readonly Queue<HistoryEntryModel> _history = new();
    private long _nextSeq = 1;

    /// <summary>The store this timeline is mirrored into, once bound; null keeps it memory-only.</summary>
    private TranscriptStore? _store;
    private string? _storeKey;
    private TranscriptHeader? _storeHeader;

    /// <summary>
    /// Entries at or below this seq are already accounted for by the last whole-file rewrite —
    /// present in it, or deliberately absent from it. A live append serializes outside the lock,
    /// so without this an entry appended just before a clear could be enqueued just after the
    /// clear's rewrite and come back in the file. Guarded by <see cref="_lock"/>.
    /// </summary>
    private long _persistedThroughSeq;

    private static readonly JsonSerializerOptions PersistJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The on-disk shape of one entry. <c>Data</c> stays a JsonElement on the way back.</summary>
    private sealed record PersistedEntry(
        string Id, long Seq, DateTime Timestamp, string Kind, JsonElement? Data, string? ExecutionId);

    internal const string TranscriptKind = "console";

    public ProcessModel Model { get; }

    /// <summary>
    /// Set when this timeline was seeded from a transcript a PREVIOUS daemon wrote. The
    /// <c>ThroughSeq</c> is the last recovered entry's seq, so a client can draw the line
    /// between what happened before the restart and what happened after.
    /// </summary>
    public ConsoleRecovery? Recovery { get; private set; }

    /// <summary>
    /// Mirrors this timeline into <paramref name="store"/> under <paramref name="key"/>, first
    /// seeding it with whatever an earlier daemon left there.
    ///
    /// <para>
    /// The key is the session manager's reattach index key, not its id: the id is minted per
    /// connect and means nothing after a restart, while the index key (a desktop's sessionKey,
    /// or a remote host's URI) is exactly what the GUI reconnects with. A transcript keyed on it
    /// is therefore found by the very <c>sm.connect</c> that would otherwise start the session
    /// from a blank timeline.
    /// </para>
    /// <para>
    /// Recovered executions that never completed get an explicit Error entry: the previous
    /// daemon died under them, and a Command with no Complete otherwise reads as "still running
    /// somewhere". Then a System entry records the restart itself, outside any execution, so
    /// the timeline says when the cut was.
    /// </para>
    /// </summary>
    public async Task BindPersistenceAsync(TranscriptStore store, string key, TranscriptHeader header,
        CancellationToken ct = default)
    {
        RecoveredTranscript? recovered;
        try
        {
            recovered = await store.LoadAsync(TranscriptKind, key, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidOperationException and not ObjectDisposedException)
        {
            // "Cannot verify", not "cannot connect": one unreadable transcript file (permissions,
            // an AV lock) used to fail the whole sm.connect, making that session key
            // unconnectable for as long as the file stayed unreadable. Connect without seeding,
            // say so on the timeline, and leave the file untouched for a later connect to retry.
            ServerLog.Log($"!! console transcript load failed for key {key}; connecting without history: {ex.GetType().Name}");
            lock (_lock)
            {
                AppendLocked(HistoryEntryKind.System, new
                {
                    @event = "history-unavailable",
                    reason = "the saved console history could not be read",
                    at = DateTime.UtcNow,
                });
            }
            return;
        }

        // Only a transcript a DIFFERENT daemon wrote is recovered. One this daemon wrote belongs
        // to a manager that was closed or swept while this daemon ran — the user ended it, or
        // abandoned it for long enough that the sweep did — and a fresh connect under the same
        // key must start clean, exactly as it always did. Remote managers key by host URI, so
        // without this every new session to a host inherited the previous session's history,
        // error blocks included. Unknown provenance is treated as this daemon's: not seeding is
        // the old behaviour, and resurrecting a transcript needs proof of a restart.
        if (recovered is not null
            && (recovered.Header.DaemonInstanceId is null
                || recovered.Header.DaemonInstanceId == SessionServer.InstanceId))
        {
            recovered = null;
        }

        lock (_lock)
        {
            if (recovered is not null && _history.Count == 0)
                Seed(recovered);

            // Publish persistence only after its reset is accepted, before any live append.
            var snapshot = _history.Select(Serialize).ToList();
            try
            {
                store.Reset(TranscriptKind, key, header, snapshot);
            }
            catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
            {
                // The writer queue is full, and Reset fails explicitly rather than queue behind
                // it (TranscriptStore's contract). Binding anyway would mirror live appends over
                // a file that still holds the old transcript, so connect WITHOUT persistence;
                // the file is retried by the next connect under this key.
                ServerLog.Log($"!! console transcript reset rejected for key {key}; connecting unpersisted: {ex.GetType().Name}");
                AppendLocked(HistoryEntryKind.System, new
                {
                    @event = "history-unavailable",
                    reason = "the transcript store could not accept the reset",
                    at = DateTime.UtcNow,
                });
                return;
            }
            _store = store;
            _storeKey = key;
            _storeHeader = header;
            _persistedThroughSeq = _nextSeq - 1;
        }
    }

    private void Seed(RecoveredTranscript recovered)
    {
        var entries = new List<HistoryEntryModel>(recovered.Lines.Count);
        foreach (var line in recovered.Lines)
        {
            try
            {
                var p = JsonSerializer.Deserialize<PersistedEntry>(line, PersistJson);
                if (p is null || !Enum.TryParse<HistoryEntryKind>(p.Kind, ignoreCase: true, out var kind)) continue;
                entries.Add(new HistoryEntryModel
                {
                    Id = p.Id,
                    Seq = p.Seq,
                    Timestamp = p.Timestamp,
                    Kind = kind,
                    Data = p.Data,
                    ExecutionId = p.ExecutionId
                });
            }
            catch (JsonException) { /* one bad line does not cost the transcript */ }
        }
        if (entries.Count == 0) return;

        // In the order the previous daemon numbered them, not the order their lines landed: a
        // file written before appends were enqueued atomically with their seq can hold N+1 ahead
        // of N, and re-sequencing in file order would make that swap permanent. Stable, so a
        // file that is already in order (every one written since) is left exactly as it is.
        entries = entries.OrderBy(e => e.Seq).ToList();

        // Newest MaxHistoryEntries only, re-sequenced from 1: the recovered seqs are only
        // meaningful relative to one another, and a fresh monotonic run is what GetHistory promises.
        var start = Math.Max(0, entries.Count - MaxHistoryEntries);
        var open = new HashSet<string>(StringComparer.Ordinal);
        for (var i = start; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.ExecutionId is { } xid)
            {
                if (e.Kind == HistoryEntryKind.Command) open.Add(xid);
                else if (e.Kind == HistoryEntryKind.Complete) open.Remove(xid);
            }
            _history.Enqueue(new HistoryEntryModel
            {
                Id = e.Id, Seq = _nextSeq++, Timestamp = e.Timestamp, Kind = e.Kind,
                Data = e.Data, ExecutionId = e.ExecutionId
            });
        }

        foreach (var xid in open)
            AppendLocked(HistoryEntryKind.Error,
                "Interrupted: the session server restarted before this command finished.", xid);

        var throughSeq = _nextSeq - 1;
        var previous = recovered.Header.DaemonInstanceId;
        var at = DateTime.UtcNow;
        AppendLocked(HistoryEntryKind.System, new
        {
            @event = "daemon-restarted",
            previousDaemonInstanceId = previous,
            lastActivity = recovered.LastWriteUtc,
            at,
        });
        Recovery = new ConsoleRecovery(previous, recovered.LastWriteUtc, at, throughSeq, _history.Count);
        ServerLog.Log($"Console transcript recovered for {Model.SessionManagerId[..Math.Min(8, Model.SessionManagerId.Length)]}: " +
                      $"{_history.Count} entries, {open.Count} interrupted, previous daemon {previous ?? "unknown"}");
    }

    private static string Serialize(HistoryEntryModel e) => Serialize(e, SerializePayload(e.Data));

    /// <summary>The persisted line for <paramref name="e"/>, its payload already serialized.</summary>
    private static string Serialize(HistoryEntryModel e, JsonElement? payload) => JsonSerializer.Serialize(new
    {
        id = e.Id, seq = e.Seq, timestamp = e.Timestamp,
        kind = e.Kind.ToString().ToLowerInvariant(),
        data = payload, executionId = e.ExecutionId
    }, PersistJson);

    public ConsoleProcess(string sessionManagerId)
    {
        Model = new ProcessModel
        {
            Id = $"console-{sessionManagerId}",
            SessionManagerId = sessionManagerId,
            Kind = ProcessKind.Console,
            Command = "console",
            Name = "console",
            StartedAt = DateTime.UtcNow
        };
    }

    public HistoryEntryModel AppendOutput(object? data, string? executionId = null)
    {
        return Append(HistoryEntryKind.Output, data, executionId);
    }

    public HistoryEntryModel AppendObject(object? data, string? executionId = null)
    {
        return Append(HistoryEntryKind.Object, data, executionId);
    }

    public HistoryEntryModel AppendError(object? data, string? executionId = null)
    {
        return Append(HistoryEntryKind.Error, data, executionId);
    }

    public HistoryEntryModel AppendSystem(object? data)
    {
        return Append(HistoryEntryKind.System, data);
    }

    /// <summary>Marks the start of an execution: the command line as the user typed it.</summary>
    public HistoryEntryModel AppendCommand(string command, string executionId)
    {
        return Append(HistoryEntryKind.Command, command, executionId);
    }

    /// <summary>Marks the end of an execution with its exit code.</summary>
    public HistoryEntryModel AppendComplete(int exitCode, string executionId)
    {
        return Append(HistoryEntryKind.Complete, exitCode, executionId);
    }

    /// <summary>
    /// The exit code this timeline recorded for <paramref name="executionId"/>'s completion, or null
    /// if it holds none (never ran here, still running, or cleared). Lets <c>sm.cancel</c> answer a
    /// client that missed an <c>sm.complete</c> with the outcome instead of "unknown".
    /// </summary>
    public int? CompletionOf(string executionId)
    {
        HistoryEntryModel[] entries;
        lock (_lock) entries = _history.ToArray();
        for (var i = entries.Length - 1; i >= 0; i--)
        {
            var e = entries[i];
            if (e.Kind != HistoryEntryKind.Complete
                || !string.Equals(e.ExecutionId, executionId, StringComparison.Ordinal)) continue;
            return e.Data switch
            {
                int code => code,
                long code => (int)code,
                JsonElement { ValueKind: JsonValueKind.Number } el when el.TryGetInt32(out var code) => code,
                _ => -1,
            };
        }
        return null;
    }

    /// <summary>
    /// Returns a snapshot copy of the history entries.
    /// </summary>
    public List<HistoryEntryModel> GetHistory()
    {
        lock (_lock)
        {
            return new List<HistoryEntryModel>(_history);
        }
    }

    /// <summary>
    /// The user's "clear": forgets every entry up to now EXCEPT those of an execution that is
    /// still running, which must still restore as running with the output it has produced.
    /// Everything else goes — completed executions, and entries that belong to none.
    ///
    /// <para>
    /// The cut is persisted, or it is not made. The transcript file is rewritten to exactly what
    /// is kept (a control: it throws when the store cannot accept it, and nothing is cleared), so
    /// a daemon restart cannot seed the next timeline with what the user cleared. The returned
    /// task faults if the rewrite then fails on disk — the timeline is already cut by then, and
    /// the caller reports the failure so the clear can be retried rather than believed durable.
    /// </para>
    /// </summary>
    /// <param name="isRunning">
    /// Whether an execution id is still in flight. Asked under the timeline lock: an execution
    /// is registered before its Command entry is appended and released after its Complete, so an
    /// id that has entries here and answers false has finished.
    /// </param>
    /// <returns>The seq of the last entry the clear considered, and how many it removed.</returns>
    public async Task<(long ThroughSeq, int Cleared)> ClearHistoryAsync(Func<string, bool> isRunning,
        CancellationToken ct = default)
    {
        long throughSeq;
        int cleared;
        Task persisted = Task.CompletedTask;
        lock (_lock)
        {
            throughSeq = _nextSeq - 1;
            // A Complete entry settles it whatever the caller's bookkeeping says: the entry is
            // written before the execution is released, and a clear landing in between must not
            // keep a finished command.
            var running = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var e in _history)
                if (e.Kind == HistoryEntryKind.Complete && e.ExecutionId is { } done)
                    running[done] = false;

            var kept = new List<HistoryEntryModel>();
            foreach (var e in _history)
            {
                if (e.ExecutionId is not { } xid) continue;
                if (!running.TryGetValue(xid, out var live))
                    running[xid] = live = isRunning(xid);
                if (live) kept.Add(e);
            }
            cleared = _history.Count - kept.Count;

            // Before the timeline is touched: a refused reset throws and leaves everything as it was.
            if (_store is { } store && _storeKey is { } key && _storeHeader is { } header)
            {
                persisted = store.ResetAsync(TranscriptKind, key, header, kept.Select(Serialize).ToList(), ct);
                _persistedThroughSeq = throughSeq;
            }

            _history.Clear();
            foreach (var e in kept) _history.Enqueue(e);

            // Nothing recovered is left to draw a line under.
            if (Recovery is { } recovery && !kept.Any(e => e.Seq <= recovery.ThroughSeq))
                Recovery = null;
        }

        await persisted.ConfigureAwait(false);
        return (throughSeq, cleared);
    }

    private HistoryEntryModel Append(HistoryEntryKind kind, object? data, string? executionId = null)
    {
        // The payload — the only part that can be expensive — is serialized BEFORE a seq is
        // taken, outside the lock. The seq, the envelope and the enqueue then happen in ONE
        // critical section. They used to be split (seq under the lock, serialize outside it,
        // enqueue under it again), so two concurrent appenders could persist N+1 before N, and
        // Seed re-sequences in file order: a restart made that swap permanent.
        JsonElement? payload = null;
        var serialized = false;
        var persist = true;
        if (Volatile.Read(ref _store) is not null)
        {
            try
            {
                payload = SerializePayload(data);
                serialized = true;
            }
            catch (Exception ex)
            {
                // Kept in memory, not persisted — as before, a payload that cannot be written is
                // logged rather than failing the append.
                ServerLog.Log($"Console transcript append failed: {ex.GetType().Name}: {ex.Message}");
                persist = false;
            }
        }

        lock (_lock)
        {
            var entry = AppendLocked(kind, data, executionId);
            // Ordered against a whole-file rewrite too: an entry the rewrite already covers — or
            // dropped — must not be appended after it. See _persistedThroughSeq. The enqueue never
            // blocks (the store's writer does the I/O).
            if (persist && _store is { } store && _storeKey is { } key && entry.Seq > _persistedThroughSeq)
            {
                try
                {
                    // Bound between the read above and here: rare, and serialized here instead.
                    if (!serialized) payload = SerializePayload(data);
                    store.Append(TranscriptKind, key, Serialize(entry, payload));
                }
                catch (Exception ex) { ServerLog.Log($"Console transcript append failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            return entry;
        }
    }

    private static JsonElement? SerializePayload(object? data) =>
        data is null ? null : JsonSerializer.SerializeToElement(data, PersistJson);

    private HistoryEntryModel AppendLocked(HistoryEntryKind kind, object? data, string? executionId = null)
    {
        var entry = new HistoryEntryModel
        {
            Id = Guid.NewGuid().ToString("N"),
            Seq = _nextSeq++,
            Timestamp = DateTime.UtcNow,
            Kind = kind,
            Data = data,
            ExecutionId = executionId
        };
        _history.Enqueue(entry);
        if (_history.Count > MaxHistoryEntries)
            _history.Dequeue();
        return entry;
    }
}

/// <summary>
/// A runspace read could not get the runspace: a command has held it for longer than the read
/// was willing to wait. Callers answer "busy" — never the runspace's own concurrency error,
/// which reads as a broken session rather than a busy one.
/// </summary>
internal sealed class RunspaceBusyException : InvalidOperationException
{
    public const string UserMessage = "The session is busy running a command; try again when it finishes";
    public RunspaceBusyException() : base(UserMessage) { }
}

/// <summary>
/// What a console timeline knows about having been seeded from a previous daemon's transcript.
/// </summary>
/// <param name="PreviousDaemonInstanceId">The daemon that wrote the recovered entries, if it said.</param>
/// <param name="LastActivity">When that transcript last grew — the best estimate of when the cut was.</param>
/// <param name="RecoveredAt">When this daemon seeded from it.</param>
/// <param name="ThroughSeq">Seq of the last recovered entry; later seqs happened on this daemon.</param>
/// <param name="Entries">How many entries came back.</param>
internal sealed record ConsoleRecovery(
    string? PreviousDaemonInstanceId, DateTime LastActivity, DateTime RecoveredAt, long ThroughSeq, int Entries);

/// <summary>
/// A PTY process owned by a SessionManagerInstance. Wraps an IPtyConnection
/// and a ProcessModel, forwarding output to an attached client and firing
/// exit notifications via a callback.
/// </summary>
internal sealed class ManagedProcess : IDisposable
{
    private readonly IPtyConnection _connection;
    private readonly Action<string, string, int>? _onExited;
    // Guards _outputBuffer, the emulator, AND the _attachedClient/_forwarding publication, so
    // append and attach/paint are serialized: every chunk reaches both the buffer and the screen
    // under this lock, and delivery decisions are made under it too. That pairing is what stops a
    // snapshot taken during an attach from observing a half-applied chunk. All sections are short
    // and synchronous — no await is ever held across _bufferLock.
    /// <summary>Id of the client currently holding this process, or null when detached.</summary>
    public string? AttachedClientId { get { lock (_bufferLock) return _attachedClient?.Id; } }

    private readonly object _bufferLock = new();
    private readonly DetachOutputRing _outputBuffer;

    /// <summary>
    /// The screen as it stands right now, kept current whether or not anyone is attached. This is
    /// what makes reattach show the right thing rather than a replay of history — see
    /// <see cref="PtyScreen"/>.
    ///
    /// <para>
    /// Guarded by <see cref="_bufferLock"/>, the same lock the ring uses, so a serialize during an
    /// attach cannot observe a half-applied chunk from the read loop.
    /// </para>
    /// </summary>
    private readonly PtyScreen _screen;

    /// <summary>
    /// Whether the child has a terminal, and therefore whether the emulator's screen is a
    /// meaningful answer to "what does this look like now". A PIPES process (usePty: false)
    /// speaks a line protocol — feeding its JSONL into a terminal emulator and reattaching by
    /// painting that "screen" would hand the client hard-wrapped, ANSI-framed fragments of what
    /// used to be parseable lines. For a pipe the ring is not the fallback, it is the mechanism:
    /// its bytes are the protocol stream itself, replayed verbatim on attach.
    /// </summary>
    private readonly bool _hasScreen;

    /// <summary>
    /// Transcript-mode delivery watermark (pipes processes only): the highest ring sequence
    /// confirmed sent to the CURRENT client. Delivery advances this instead of removing chunks,
    /// so the ring keeps the protocol stream for the next attach; a new client resets it to -1
    /// and receives the transcript from the top. Guarded by <see cref="_bufferLock"/>.
    /// </summary>
    private long _deliveredThroughSeq = -1;

    /// <summary>
    /// Bumped by every pipes claim. A drain captures it with the chunk it peeks and advances
    /// <see cref="_deliveredThroughSeq"/> only if it is unchanged after the send: a chunk sent
    /// under the PREVIOUS claim says nothing about what the new claim's reader has seen, and
    /// letting it move the watermark undid the reset — the replay then began mid-transcript.
    /// Guarded by <see cref="_bufferLock"/>.
    /// </summary>
    private long _claimEpoch;
    // Serializes the two drainers (the fallback drain on attach/foreground, and post-append live
    // delivery) so buffered output always precedes live output and no chunk is sent twice or
    // stranded. The normal attach/foreground path paints a screen instead and does not drain.
    private readonly SemaphoreSlim _deliverGate = new(1, 1);
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private volatile ServerClient? _attachedClient;
    private volatile bool _forwarding = true;
    // Set when an attach/foreground has bound a client and a screen paint is about to follow;
    // cleared once that paint has been attempted. While set, the live drain holds everything in
    // the ring: a screen paint is only correct if the client has seen nothing yet, and the bind
    // and the paint are separated by an await (a resize, and the attach RESPONSE). Same flag,
    // same reason as ManagedSession._paintPending. Guarded by _bufferLock.
    private bool _paintPending;
    private int _disposed;
    private int _exitConfirmed;
    private readonly object _exitLock = new();
    private int? _pendingExitCode;

    /// <summary>
    /// The PTY exit code once known. Written by <see cref="OnProcessExited"/> on the event
    /// thread and read by <see cref="ReadOutputAsync"/> on the read-loop thread. A plain
    /// non-volatile <c>int?</c> gave no memory barrier, so the poll could miss the write and
    /// synthesize exitCode=0. Every access goes through <see cref="_exitLock"/> so the read
    /// loop always observes the real code.
    /// </summary>
    private int? PendingExitCode
    {
        get { lock (_exitLock) return _pendingExitCode; }
        set { lock (_exitLock) _pendingExitCode = value; }
    }

    public ProcessModel Model { get; }
    public string Id => Model.Id;
    public bool IsRunning => Model.State == ProcessModelState.Running;

    /// <summary>Decoded bytes currently held in the detach buffer (diagnostics/tests).</summary>
    internal long BufferedBytes { get { lock (_bufferLock) return _outputBuffer.BufferedBytes; } }

    /// <summary>Chunks currently held in the detach buffer (diagnostics/tests).</summary>
    internal int BufferedChunkCount { get { lock (_bufferLock) return _outputBuffer.Count; } }

    public ManagedProcess(ProcessModel model, IPtyConnection connection,
        Action<string, string, int>? onExited, bool hasScreen = true)
        : this(model, connection, onExited,
            // With a screen, the ring is a hand-off buffer and a fallback — attach paints the
            // emulator instead, so ProcessMaxBytes suffices. WITHOUT one (a pipes process
            // speaking a line protocol) the ring IS the reattach mechanism and its bytes ARE the
            // transcript, so it gets the same replay budget a ManagedSession ring has.
            hasScreen ? DetachBufferLimits.ProcessMaxBytes : DetachBufferLimits.MaxBytes,
            hasScreen ? DetachBufferLimits.ProcessMaxChunks : DetachBufferLimits.MaxChunks,
            hasScreen)
    {
    }

    /// <summary>Test seam: lets a test drive overflow without an MB-scale fixture.</summary>
    internal ManagedProcess(ProcessModel model, IPtyConnection connection,
        Action<string, string, int>? onExited, long detachBufferMaxBytes, int detachBufferMaxChunks,
        bool hasScreen = true)
    {
        Model = model;
        _connection = connection;
        _onExited = onExited;
        _hasScreen = hasScreen;
        // A pipe's ring is a line protocol replayed from its head, so the head is kept on a line
        // boundary; a terminal's ring is untouched (see DetachOutputRing).
        _outputBuffer = new DetachOutputRing(detachBufferMaxBytes, detachBufferMaxChunks,
            lineProtocol: !hasScreen);

        _screen = new PtyScreen($"Process {model.Id}", model.Cols, model.Rows);

        _connection.ProcessExited += OnProcessExited;
    }

    internal const string TranscriptKind = "pipes";

    /// <summary>The store the ring is mirrored into, keyed by process id. Pipes processes only.</summary>
    private TranscriptStore? _transcripts;

    /// <summary>
    /// Mirrors every chunk this process emits into <paramref name="store"/> under its own id, as
    /// the same base64 lines the ring holds. A restarted daemon cannot reattach the process, but
    /// it can hand the stream back through <c>process.transcript</c>, which is what lets a
    /// /claude conversation be read after the CLI that produced it is gone.
    /// </summary>
    internal void BindTranscriptPersistence(TranscriptStore store, TranscriptHeader header)
    {
        if (_hasScreen) throw new InvalidOperationException("Only a pipes process persists its ring");
        store.Begin(TranscriptKind, Model.Id, header);
        _transcripts = store;
    }

    /// <summary>Drops the persisted stream — the user closed the chat, so there is nothing to come back to.</summary>
    internal void DeleteTranscript()
    {
        _transcripts?.Delete(TranscriptKind, Model.Id);
        _transcripts = null;
    }

    /// <summary>
    /// <see cref="DeleteTranscript"/> that completes when the file is gone and throws if it could
    /// not be removed. The store is kept on failure, so a retry can still delete it.
    /// </summary>
    internal async Task DeleteTranscriptAsync(CancellationToken ct)
    {
        if (_transcripts is not { } store) return;
        await store.DeleteAsync(TranscriptKind, Model.Id, ct);
        _transcripts = null;
    }

    /// <summary>
    /// Attaches a client and starts reading PTY output. Call once after creation.
    /// </summary>
    /// <param name="client">
    /// The initial holder, or null to start reading with nobody attached — used when the spawn
    /// reply could not be delivered, so the process must not be bound to a client that never
    /// learned its id. Output then buffers into the ring until someone attaches.
    /// </param>
    public void AttachAndStartReading(ServerClient? client)
    {
        _attachedClient = client;
        _readCts = new CancellationTokenSource();
        _readTask = ReadOutputAsync(_readCts.Token);

        if (PendingExitCode is not null)
            _readCts.CancelAfter(TimeSpan.FromSeconds(2));
    }

    public void WriteInput(string base64Data)
    {
        if (Model.State == ProcessModelState.Exited)
            throw new InvalidOperationException("Process has exited");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64Data); }
        catch (FormatException ex)
        {
            throw new ArgumentException($"Invalid base64 input: {ex.Message}", nameof(base64Data));
        }
        _connection.WriterStream.Write(bytes);
        _connection.WriterStream.Flush();
    }

    public void Resize(int cols, int rows)
    {
        if (Model.State == ProcessModelState.Exited)
            throw new InvalidOperationException("Process has exited");
        if (!TerminalGeometry.IsValid(cols, rows))
            throw new ArgumentOutOfRangeException(nameof(cols), TerminalGeometry.InvalidMessage);

        _connection.Resize(cols, rows);
        Model.Cols = cols;
        Model.Rows = rows;

        // Keep the screen at the same geometry as the PTY, or the snapshot an attach produces is
        // laid out for the wrong width.
        lock (_bufferLock)
            _screen.Resize(cols, rows);
    }

    /// <summary>
    /// <c>process.kill</c>: ends the child for certain — the polite kill, then a hard one if it is
    /// ignored (<see cref="PtyTermination"/>) — off the caller's thread.
    /// </summary>
    public Task<PtyTermination.Outcome> TerminateAsync()
    {
        if (Model.State == ProcessModelState.Exited)
            return Task.FromResult(PtyTermination.Outcome.Exited);
        return Task.Run(() => PtyTermination.Terminate(_connection, KillGrace, KillHardWait));
    }

    internal static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan KillHardWait = TimeSpan.FromSeconds(5);

    /// <summary>Explicit shutdown requires a transport-confirmed exit, not best-effort disposal.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _exitConfirmed) != 0) return;
        await StopConnectionAsync(_connection, cancellationToken);
        Volatile.Write(ref _exitConfirmed, 1);
    }

    internal static Task StopConnectionAsync(IPtyConnection connection, CancellationToken cancellationToken) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopConnection(connection);
    }, cancellationToken);

    /// <summary>
    /// The synchronous kill-and-confirm behind <see cref="StopConnectionAsync"/>, for a caller that
    /// is already synchronous (<c>SessionManagerInstance.Dispose</c>) — it used to block on
    /// <c>StopConnectionAsync(...).GetAwaiter().GetResult()</c>, which also needed a free thread-pool
    /// thread to make progress. Bounded: 10s in all — a polite kill, and after 3s of being ignored a
    /// hard one (<see cref="PtyTermination"/>). A refused polite kill is still reported, not pressed
    /// past: a strict stop says what failed.
    /// </summary>
    internal static void StopConnection(IPtyConnection connection)
    {
        if (PtyTermination.Terminate(connection, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7),
                rethrowRefusedKill: true) == PtyTermination.Outcome.Unconfirmed)
            throw new TimeoutException("The process did not confirm its exit");
    }

    /// <summary>
    /// Transitions to Backgrounded state. Output is buffered on the server
    /// instead of forwarded to the attached client.
    /// </summary>
    public bool Background()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Backgrounded))
            return false;

        lock (_bufferLock)
        {
            _forwarding = false;
            _paintPending = false;
        }
        return true;
    }

    /// <summary>
    /// Transitions from Backgrounded back to Running, repaints the screen for the attached
    /// client, and resumes live forwarding.
    /// </summary>
    public async Task<bool> ForegroundAsync()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Running))
            return false;

        ServerClient? client;

        // Resume forwarding BEFORE delivering: the delivery is the serialization point, so a
        // chunk appended while it runs is picked up by that same pass instead of being stranded.
        lock (_bufferLock)
        {
            _forwarding = true;
            client = _attachedClient;
            _paintPending = _hasScreen && client is not null;
        }

        await ResumeDeliveryAsync(client);
        return true;
    }

    /// <summary>
    /// Releases <paramref name="client"/>'s hold on this process, iff it is the one attached.
    ///
    /// <para>
    /// Id-checked for the same reason <c>ManagedSession.DetachIf</c> is: disconnect cleanup runs
    /// asynchronously after the socket dies, and a reconnecting GUI can attach in between. An
    /// unconditional detach here would then tear down the FRESH client's attachment moments after
    /// it was established — the terminal would connect and immediately go dead again.
    /// </para>
    /// <para>
    /// Without this being called on disconnect at all, the state stayed <c>Running</c> with a
    /// dead client: the model claimed someone was attached and receiving output when nobody was.
    /// </para>
    /// </summary>
    public bool DetachIf(ServerClient client)
    {
        lock (_bufferLock)
        {
            if (!ReferenceEquals(_attachedClient, client)) return false;
            _attachedClient = null;
            _forwarding = false;
            _paintPending = false;
        }

        // Best effort: a process mid-exit cannot go to Detached, and does not need to.
        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Detached);
        return true;
    }

    /// <summary>
    /// Transitions to Detached state. Clears the attached client and buffers
    /// output on the server. The process stays alive for later reattach.
    /// </summary>
    public bool Detach()
    {
        if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Detached))
            return false;

        lock (_bufferLock)
        {
            _forwarding = false;
            _attachedClient = null;
            _paintPending = false;
        }
        return true;
    }

    /// <summary>
    /// Reattaches a client to a process, brings it up to date, and optionally resizes the PTY.
    ///
    /// <para>
    /// Accepts two cases. The clean one is a state transition into Running (from Detached or
    /// Backgrounded). The other is a process ALREADY marked Running whose attached client is gone
    /// or dead — a takeover. That case is not an edge: <c>Running -> Running</c> is not a legal
    /// transition, so without it every reattach after an app restart or a hard GUI kill failed
    /// with "Cannot attach process in state 'Running'". The client is nulled when a send faults
    /// (see TrySendOutputAsync) but the state is not always corrected first, and a reconnecting
    /// GUI can beat the old connection's disconnect cleanup to the punch.
    /// </para>
    /// <para>
    /// A live, healthy client is never displaced unless <paramref name="takeover"/> NAMES it: the
    /// refusal stops a SECOND GUI from silently stealing a terminal, and a takeover has to be
    /// informed — the caller passes the daemon-side client id of the holder it expects to displace
    /// (its own lost bridge's id, learned from <c>health</c>), and a name that does not match the
    /// current holder is refused like no name at all. A bare flag was honoured unconditionally,
    /// and on the shared default instance two windows restoring the same desktop stole every PTY
    /// from each other on every reload. The case this exists for: after an SSH VPN drop the
    /// host's sshd keeps the forwarded socket open, so the lost bridge's daemon-side client stays
    /// un-faulted and a plain re-attach from the replacement bridge would be refused. The
    /// displaced holder is detached (it stops receiving output) and told so with a
    /// <c>process.displaced</c> notification; the process is not touched. On refusal,
    /// <see cref="AttachedClientId"/> tells the caller who does hold it.
    /// </para>
    /// </summary>
    public async Task<bool> AttachAsync(ServerClient client, int? cols, int? rows, string? takeover = null)
    {
        if (!TryClaim(client, cols, rows, takeover)) return false;
        await ResumeAfterAttachAsync(client);
        return true;
    }

    /// <summary>
    /// The claim half of <see cref="AttachAsync"/>: everything except bringing the client up to
    /// date. Paired with <see cref="ResumeAfterAttachAsync"/>, which must be called after it
    /// succeeds.
    ///
    /// <para>
    /// Split because the caller has to write its attach RESPONSE between the two.
    /// <see cref="ResumeAfterAttachAsync"/> replays a pipes process's whole retained transcript
    /// (a <c>/claude</c> chat), and the GUI binds its processId on the reply and drops
    /// notifications for processes it has not heard of — so a replay that overtook the reply was
    /// discarded silently and a restored panel came back empty. Both siblings already do it this
    /// way and say why: <c>session.attach</c> writes the response then calls
    /// <c>ReplayBufferedOutputAsync</c>, and <c>acp.attach</c> documents the same ordering.
    /// </para>
    /// </summary>
    public bool TryClaim(ServerClient client, int? cols, int? rows, string? takeover = null)
    {
        if (Model.State == ProcessModelState.Exited)
            return false;

        ServerClient? displaced = null;
        lock (_bufferLock)
        {
            var stale = _attachedClient is null
                || _attachedClient.IsFaulted
                || ReferenceEquals(_attachedClient, client);
            if (!stale && takeover is not null
                && string.Equals(takeover, _attachedClient!.Id, StringComparison.Ordinal))
            {
                displaced = _attachedClient;
                stale = true;
            }

            // Ownership is checked independently of state: Background() keeps the holder, so a
            // Backgrounded process is still held, and gating this on Running let a second client
            // claim it without naming the holder.
            if (!stale) return false; // someone live already holds it

            if (Model.State != ProcessModelState.Running
                && !ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Running))
            {
                return false;
            }

            // Attaching to a pipes process replays the transcript from the top — for EVERY
            // client, including one this process believes is already attached. The ServerClient
            // here is the GUI backend's bridge connection, and that is a MULTIPLEXER: a page
            // reload restarts the frontend while the bridge (and so this identity) survives, so
            // "same client" cannot mean "same reader". Keying the replay on it made a reload
            // reattach to a silent chat. Duplication is prevented by who calls attach, not by
            // identity: process.attach for a pipes chat is sent only by a fresh, empty panel
            // (the restore path); resumes within a live page rebind their stream without it.
            if (!_hasScreen)
            {
                _deliveredThroughSeq = -1;
                _claimEpoch++; // a send already in flight belongs to the previous claim
            }

            _attachedClient = client;
            _forwarding = true;
            // Hold live delivery until ResumeDeliveryAsync runs — in BOTH modes. A screen must be
            // painted before anything live follows it; a pipe has nothing to paint, but its replay
            // from the top must not overtake the attach reply. Without the hold, a chunk arriving
            // while process.attach wrote its reply woke the read loop's drain, which replayed the
            // transcript from seq 0 to a client that had not bound the processId yet: the GUI
            // dropped it, the watermark advanced anyway, and the head of a /claude conversation
            // (its init line, with the session_id Resume needs) was gone.
            _paintPending = true;
        }

        if (displaced is not null)
        {
            ServerLog.Log($"Process {Model.Id}: client {client.Id} took over from live holder {displaced.Id}");
            // Tell the displaced side, or it just stops receiving output and reads as stalled.
            // Fire-and-forget: a dead holder faults on the write rather than throwing here.
            _ = displaced.WriteLineAsync(JsonRpcProtocol.SerializeNotification("process.displaced", new
            {
                processId = Model.Id,
                sessionManagerId = Model.SessionManagerId,
                reason = "takeover",
                byClientId = client.Id
            }), CancellationToken.None);
        }

        if (TerminalGeometry.IsValid(cols, rows))
        {
            try
            {
                Resize(cols.Value, rows.Value);
            }
            catch { /* Process may have exited between state check and resize */ }
        }

        return true;
    }

    /// <summary>
    /// The catch-up half of <see cref="AttachAsync"/>. Call after <see cref="TryClaim"/> returned
    /// true and — for a request/response attach — after the response has been written.
    /// </summary>
    public Task ResumeAfterAttachAsync(ServerClient client) => ResumeDeliveryAsync(client);

    /// <summary>
    /// Brings <paramref name="client"/> up to date after it stopped receiving output — a
    /// reattach, or a backgrounded process returning to the foreground.
    ///
    /// <para>
    /// Both cases ask the same question ("what does this look like now") and so get the same
    /// answer: paint the emulator's current screen. They used to differ — attach painted while
    /// foreground replayed the ring — which is the kind of split that quietly grows two
    /// behaviours for one concept.
    /// </para>
    /// <para>
    /// The ring is the fallback, not the mechanism. If a snapshot cannot be produced or cannot be
    /// delivered, the buffered output is drained instead, so a serializer fault degrades to the
    /// pre-emulator behaviour rather than to an empty terminal.
    /// </para>
    /// </summary>
    private async Task ResumeDeliveryAsync(ServerClient? client)
    {
        // Hold the SAME gate the live drain uses. The snapshot is a delivery, and a delivery that
        // is not ordered against the drain can land after live output it was meant to precede:
        // the paint used to be sent outside the gate, so on a busy process the client could
        // receive live chunks first and then the catch-up screen spliced in behind them — a
        // duplicate and a reordering at once. Mirrors ManagedSession.ReplayBufferedOutputAsync.
        await _deliverGate.WaitAsync();
        try
        {
            string? snapshot = null;
            long watermark = -1;
            // A pipe has no screen — see _hasScreen. No snapshot routes to the ring, which for a
            // pipe holds the protocol stream itself. TrySerialize returns null rather than
            // throwing, so a serializer fault degrades to draining the ring as well.
            if (client is not null && _hasScreen)
            {
                lock (_bufferLock)
                {
                    snapshot = _screen.TrySerialize();
                    // Captured with the snapshot, under the lock that also guards Append and
                    // _screen.Feed: it names exactly the chunks this snapshot reflects.
                    watermark = _outputBuffer.NewestSeq;
                }
            }

            if (client is not null && snapshot is not null && await TrySendOutputAsync(client, snapshot))
            {
                // Drop only what the snapshot actually covers. Clearing the whole ring here used
                // to discard chunks appended DURING the send — the screen never showed them and
                // the ring no longer held them, so they were simply lost.
                lock (_bufferLock)
                    _outputBuffer.DropThrough(watermark);
            }

            // Send failed: nothing is discarded, so the next attempt can still deliver the ring.
        }
        finally
        {
            // Cleared whether or not the paint landed. On failure the ring still holds everything
            // and the drain below is the fallback delivery — leaving the flag set would stall the
            // process's output permanently rather than degrading to a replay.
            lock (_bufferLock)
                _paintPending = false;
            _deliverGate.Release();
        }

        // Outside the gate, because DeliverBufferedOutputAsync takes it itself. Unconditional:
        // after a successful paint the ring holds whatever arrived DURING it, and after a failed
        // one it still holds everything — either way the remainder goes out after the paint
        // rather than racing it.
        await DeliverBufferedOutputAsync();
    }

    /// <summary>
    /// Drains buffered output to the attached client. Invoked as the FALLBACK from
    /// <see cref="ResumeDeliveryAsync"/> when a screen snapshot could not be produced or sent, and,
    /// via the read loop, after every live append. Both callers serialize on
    /// <see cref="_deliverGate"/> so buffered chunks always precede live ones with no gaps or
    /// duplicates. A chunk is only removed from the ring after its delivery is confirmed, so a
    /// send into a dead transport retains the tail for the next attach instead of losing it.
    /// </summary>
    private async Task DeliverBufferedOutputAsync()
    {
        await _deliverGate.WaitAsync();
        try
        {
            while (true)
            {
                ServerClient client;
                long droppedBytes;
                long unannouncedPipeBytes = 0;
                long claimEpoch;
                bool hasChunk;
                string data = "";
                long seq = -1;
                lock (_bufferLock)
                {
                    // Detached, backgrounded, or never attached: leave the buffer intact.
                    if (!_forwarding || _attachedClient is not { } attached)
                        return;
                    if (_paintPending)
                        return; // attached but not yet painted: the paint must land first
                    client = attached;
                    claimEpoch = _claimEpoch;

                    // Emit a truncation marker first if output was dropped since the last one, so
                    // it lands in the stream where the gap occurred (ahead of the surviving
                    // chunks). Only PEEK the pending count — it is committed after a confirmed
                    // send so a failed send doesn't silently swallow the marker.
                    droppedBytes = _outputBuffer.PendingDropBytes;
                    // Screen mode only. A pipe's bytes ARE its line protocol: a human-readable
                    // "[beagleterm: N bytes dropped]" spliced into the stream is not a notice,
                    // it is a corrupt line in the middle of someone's JSONL. Settle the counter
                    // here so it does not accumulate, and say so in the daemon log instead.
                    if (!_hasScreen && droppedBytes > 0)
                    {
                        _outputBuffer.CommitDropMarker(droppedBytes);
                        unannouncedPipeBytes = droppedBytes;
                        droppedBytes = 0;
                    }
                    // Screen mode consumes the ring (delivered chunks are removed below);
                    // transcript mode reads past a watermark and never removes — the ring's bytes
                    // are the protocol stream a future attach replays.
                    hasChunk = droppedBytes == 0 && (_hasScreen
                        ? _outputBuffer.TryPeek(out data, out seq)
                        : _outputBuffer.TryPeekAfter(_deliveredThroughSeq, out data, out seq));
                    if (droppedBytes == 0 && !hasChunk && unannouncedPipeBytes == 0)
                        return; // fully drained
                }

                if (unannouncedPipeBytes > 0)
                {
                    ServerLog.Log($"Process {Id}: pipes ring evicted {unannouncedPipeBytes} bytes; " +
                        "no marker is written into a protocol stream");
                    if (!hasChunk) return; // fully drained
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
                    return; // write failed: chunk stays buffered, replays on next attach
                lock (_bufferLock)
                {
                    if (_hasScreen)
                        _outputBuffer.RemoveOldest(seq);
                    else if (claimEpoch == _claimEpoch && seq > _deliveredThroughSeq)
                        _deliveredThroughSeq = seq;
                }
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
        var notification = JsonRpcProtocol.SerializeNotification("process.output", new
        {
            processId = Id,
            data
        });
        try
        {
            await client.WriteLineAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Defensive: WriteLineAsync currently swallows transport errors, but don't rely on it.
            ServerLog.Log($"Process {Id} output delivery threw: {ex.Message}");
        }

        // WriteLineAsync marks the client faulted (and returns) on a dead transport instead of
        // throwing. If the write didn't land, stop forwarding so the unsent chunk is retained and
        // replayed on the next attach rather than being consumed and lost.
        if (client.IsFaulted)
        {
            lock (_bufferLock)
            {
                if (ReferenceEquals(_attachedClient, client))
                {
                    _attachedClient = null;
                    _forwarding = false;
                }
            }
            ServerLog.Log($"Process {Id} output delivery failed (client faulted), retained for replay on reattach");
            return false;
        }

        return true;
    }

    private async Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];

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
                catch (IOException) { break; }

                if (bytesRead == 0) break;

                var data = Convert.ToBase64String(buffer, 0, bytesRead);

                // Route EVERY chunk through the buffer, then drain to the attached client (if any).
                // Buffering first — rather than writing live output directly when a client happens
                // to be attached — is what makes attach/replay/append atomic: buffered chunks
                // always precede live ones, and a chunk appended during an in-flight attach is
                // picked up by that same drain instead of being stranded. When detached or
                // backgrounded the drain is a no-op and the chunk waits in the (byte-capped) ring.
                lock (_bufferLock)
                {
                    _outputBuffer.Append(data, bytesRead);

                    // Feed the screen from the same lock and the same chunk, so it and the ring
                    // can never disagree about what has been seen. A pipes process has no screen
                    // to keep — running its JSONL through a terminal emulator would only build
                    // the wrapped, unusable "screen" that ResumeDeliveryAsync refuses to serve.
                    if (_hasScreen)
                        _screen.Feed(buffer.AsSpan(0, bytesRead));
                }
                // Enqueue only; the store's writer does the I/O. Outside the ring lock so a
                // slow disk can never stall delivery.
                _transcripts?.Append(TranscriptKind, Model.Id, data);
                await DeliverBufferedOutputAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ServerLog.Log($"Process {Id} read error: {ex.Message}");
        }

        // Wait for exit event if it hasn't arrived yet
        if (PendingExitCode is null && !cancellationToken.IsCancellationRequested)
        {
            for (int i = 0; i < 50 && PendingExitCode is null; i++)
                await Task.Delay(100);
        }

        // Synthesize exit if ProcessExited never fired. Use ??= under the lock so a real
        // exit code arriving concurrently is never clobbered by the synthesized 0.
        if (PendingExitCode is null)
        {
            try
            {
                if (_connection.WaitForExit(0))
                {
                    lock (_exitLock) _pendingExitCode ??= 0;
                    ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
                    Model.ExitCode = PendingExitCode ?? 0;
                }
            }
            catch { }
        }

        if (PendingExitCode is { } exitCode)
        {
            if (Model.State != ProcessModelState.Exited)
            {
                ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
                Model.ExitCode = exitCode;
            }
            _onExited?.Invoke(Model.SessionManagerId, Id, exitCode);
        }
    }

    private void OnProcessExited(object? sender, PtyExitedEventArgs e)
    {
        PendingExitCode = e.ExitCode;
        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
        Model.ExitCode = e.ExitCode;
        _readCts?.CancelAfter(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _readCts?.Cancel();
        _connection.ProcessExited -= OnProcessExited;

        if (Model.State != ProcessModelState.Exited)
        {
            // Escalates past an ignored SIGHUP (PtyTermination); no wait after the hard kill —
            // SIGKILL is not refusable, and the connection is closed next regardless.
            try { PtyTermination.Terminate(_connection, TimeSpan.FromSeconds(1), TimeSpan.Zero); }
            catch { }
        }

        try { _readTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch { }

        _readCts?.Dispose();
        _connection.Dispose();
        // _deliverGate is dropped, NOT disposed — ServerClient's write lock, for the same reason.
        // Disposing a SemaphoreSlim abandons its queued async waiters without completing them, and
        // the holder's Release then throws on the disposed instance: a process.attach parked behind
        // a drain that was in flight never returned, and its request heartbeated $/progress
        // forever. Left alone, the waiter takes the gate, finds no client or a dead process, and
        // returns. A semaphore whose wait handle was never touched owns nothing unmanaged.

        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
    }
}
