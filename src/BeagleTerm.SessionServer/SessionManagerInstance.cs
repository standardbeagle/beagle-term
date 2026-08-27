using System.Collections.Concurrent;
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
    private readonly ConsoleProcess _console;
    // Serializes command execution per session. The PowerShell runspace is non-reentrant:
    // two concurrent ExecuteAsync calls would issue overlapping BeginInvoke on one runspace,
    // throwing PSInvalidOperationException or interleaving output. The GUI has this queue
    // (TerminalExecutionHandler); the daemon previously fired Task.Run with no gate.
    private readonly SemaphoreSlim _execGate = new(1, 1);
    private string _cwd;
    // 0 = live, 1 = disposed. Interlocked so the abandoned-session sweep timer and the shutdown
    // path (SessionServer.DisposeAsync) can't both pass the guard and double-dispose the runspace/
    // job manager/exec gate — the sweep and shutdown run on different threads with no lock between.
    private int _disposed;

    public string Id { get; }
    public string ClientId { get; private set; }
    public ConnectionKind ConnectionKind { get; }
    public string? ConnectionUri { get; }

    /// <summary>
    /// The key under which this session is registered in the reattach index
    /// (sessionKey when the client supplied one — e.g. a per-desktop local
    /// session — otherwise the connectionUri). Used so disconnect removes the
    /// correct index entry.
    /// </summary>
    public string? IndexKey { get; set; }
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

        _cwd = _host.GetCurrentDirectory();
        var cwdMs = Split();

        _console = new ConsoleProcess(sessionId);
        var consoleMs = Split();

        ServerLog.Log(
            $"session-manager {sessionId[..Math.Min(8, sessionId.Length)]} constructed in " +
            $"{sw.ElapsedMilliseconds}ms " +
            $"(shell={shellMs} job={jobMs} pshost={hostMs} cwd={cwdMs} console={consoleMs})");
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
    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default)
    {
        if (ConnectionKind != ConnectionKind.Local)
        {
            throw new InvalidOperationException(
                $"Cannot execute PowerShell commands on a {ConnectionKind} session. " +
                "Execution must be routed through the remote session bridge.");
        }

        // Serialize: only one command runs on the runspace at a time. Queued callers wait
        // here (FIFO is not guaranteed by SemaphoreSlim, but mutual exclusion is).
        await _execGate.WaitAsync(cancellationToken);
        try
        {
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

        _host.SetCurrentDirectory(path);
        RefreshCwd();
    }

    public void Cancel() => _host.Cancel();

    public string? TranspileBash(string command)
    {
        if (ConnectionKind != ConnectionKind.Local)
            return null;

        return _host.TryTranspileBash(command);
    }

    public object? GetCompletions(string input, int cursorPosition, CancellationToken cancellationToken)
        => _host.GetCompletions(input, cursorPosition, cancellationToken);

    public object GetChildren(string path) => _host.GetChildren(path);

    public System.Management.Automation.Runspaces.Runspace GetRunspace() => _host.GetRunspace();

    /// <summary>
    /// Returns environment variables with per-session overlay applied.
    /// Base vars come from the PowerShell runspace; overlay adds/replaces/removes per-session.
    /// </summary>
    public Dictionary<string, string> GetEnvironmentVariables()
    {
        var result = _host.GetEnvironmentVariables();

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

        string psVersion = "7.4";
        try
        {
            var runspace = _host.GetRunspace();
            var versionObj = runspace.SessionStateProxy.GetVariable("PSVersionTable");
            if (versionObj is System.Collections.Hashtable ht && ht["PSVersion"] is { } ver)
            {
                psVersion = ver.ToString() ?? "7.4";
            }
        }
        catch { /* fall back to hardcoded */ }

        return new SessionEnvironmentInfo
        {
            User = user,
            Hostname = hostname,
            Cwd = cwd,
            Home = home,
            Platform = platform,
            PsVersion = psVersion,
            LoginShell = ShellConfig.LoginShell,
            ShellVersion = ShellConfig.ShellVersion
        };
    }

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
        DisconnectedAt = DateTime.UtcNow;
        State = SessionManagerState.Disconnected;
    }

    /// <summary>
    /// Reattaches a client to this session manager after reconnect.
    /// Transitions state back to Connected and updates the client binding.
    /// </summary>
    public bool Reattach(string clientId)
    {
        ClientId = clientId;
        State = SessionManagerState.Connected;
        DisconnectedAt = null;
        return true;
    }

    /// <summary>
    /// Transitions this session manager to a new state.
    /// Returns false if the transition is not valid.
    /// </summary>
    public bool TryTransitionState(SessionManagerState newState)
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
        var cwd = Cwd;
        var env = BuildProcessEnvironment(cols, rows);

        // Test-only substitution of a known AI CLI (BEAGLE_CLAUDE_PATH). No-op in production.
        (var resolvedCommand, var resolvedArgs) = AiCliOverride.Resolve(command, args);

        var processId = Guid.NewGuid().ToString("N");

        IPtyConnection ptyConnection;
        if (usePty)
        {
            ptyConnection = await PtyProvider.SpawnAsync(new PtyOptions
            {
                App = resolvedCommand,
                CommandLine = resolvedArgs,
                Cols = cols,
                Rows = rows,
                Cwd = cwd,
                Name = $"beagle-process-{processId[..Math.Min(8, processId.Length)]}",
                Environment = env
            }, cancellationToken);
            // Mark the PTY master fd CLOEXEC so it is not inherited by shells forked
            // for other sessions (Porta.Pty omits this — see PtyCloexec).
            BeagleTerm.Utilities.PtyCloexec.TryMarkCloexec(ptyConnection.ReaderStream);
        }
        else
        {
            ptyConnection = PipeProcessConnection.Spawn(resolvedCommand, resolvedArgs, cwd, env);
        }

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

        var managed = new ManagedProcess(model, ptyConnection, onExited, hasScreen: usePty);
        if (!_processes.TryAdd(processId, managed))
        {
            ptyConnection.Kill();
            ptyConnection.Dispose();
            throw new InvalidOperationException("Failed to register process");
        }

        return managed;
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
    public int ReapExitedProcesses(DateTime cutoff) => ReapExitedProcesses(_processes, cutoff);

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
    private Dictionary<string, string> BuildProcessEnvironment(int cols, int rows)
    {
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                env[key] = value;
        }

        // Overlay session manager's env vars
        var sessionEnv = GetEnvironmentVariables();
        foreach (var (key, value) in sessionEnv)
            env[key] = value;

        // PTY-specific vars
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["COLUMNS"] = cols.ToString();
        env["LINES"] = rows.ToString();

        // ...and do not contradict them. The whole parent environment is copied in above, so a
        // NO_COLOR exported globally (a common developer setting, and present on CI boxes)
        // travelled into the PTY and overrode the colour support just advertised — every
        // colour-aware CLI (anything using chalk/supports-color, e.g. claude) rendered
        // monochrome inside a terminal claiming truecolor.
        //
        // Only an INHERITED suppression is overridden. A colour preference set explicitly for
        // THIS session (via ps.setEnvVar → _envOverlay) is a deliberate choice and wins.
        //
        // Checked against the overlay, not GetEnvironmentVariables(): the latter is the host's
        // full environment, which already contains whatever NO_COLOR the daemon inherited — so
        // testing it treats the inherited value as a user preference and this never fires.
        //
        // FORCE_COLOR rather than unsetting NO_COLOR, because unsetting is not possible here:
        // the PTY layer merges this dictionary OVER the parent environment rather than
        // replacing it, so Remove() leaves the parent's NO_COLOR=1 intact, and assigning ""
        // does not help either — an empty value is dropped when the Windows environment block
        // is built, so the parent's value survives again. (TERM proves the dictionary IS
        // applied: it is unset in the parent and does arrive.) FORCE_COLOR is ranked above
        // NO_COLOR by chalk/supports-color, which is what the affected CLIs use, and setting
        // it to 3 is a true statement — this PTY is the truecolor terminal it advertises.
        // A user who wants monochrome here can set FORCE_COLOR=0 on the session.
        bool colourPinnedForSession;
        lock (_envLock)
        {
            colourPinnedForSession = _envOverlay.ContainsKey("NO_COLOR")
                || _envOverlay.ContainsKey("FORCE_COLOR");
        }
        if (!colourPinnedForSession)
            env["FORCE_COLOR"] = "3";

        if (!env.ContainsKey("HOME"))
            env["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!env.ContainsKey("LANG"))
            env["LANG"] = "en_US.UTF-8";

        return env;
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
    /// </summary>
    private int ReadCapturedExitCode()
    {
        if (_host.GetVariable(ExitCaptureVar) is not System.Management.Automation.PSObject snapshot)
            return 0;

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Dispose all owned processes
        foreach (var (_, process) in _processes)
        {
            process.Dispose();
        }
        _processes.Clear();

        _host.Dispose();
        _jobManager.Dispose();
        _execGate.Dispose();
    }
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

    public ProcessModel Model { get; }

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
    /// Returns a snapshot copy of the history entries.
    /// </summary>
    public List<HistoryEntryModel> GetHistory()
    {
        lock (_lock)
        {
            return new List<HistoryEntryModel>(_history);
        }
    }

    private HistoryEntryModel Append(HistoryEntryKind kind, object? data, string? executionId = null)
    {
        lock (_lock)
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
}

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
    // Serializes the two drainers (the fallback drain on attach/foreground, and post-append live
    // delivery) so buffered output always precedes live output and no chunk is sent twice or
    // stranded. The normal attach/foreground path paints a screen instead and does not drain.
    private readonly SemaphoreSlim _deliverGate = new(1, 1);
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private volatile ServerClient? _attachedClient;
    private volatile bool _forwarding = true;
    private int _disposed;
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
        _outputBuffer = new DetachOutputRing(detachBufferMaxBytes, detachBufferMaxChunks);

        _screen = new PtyScreen($"Process {model.Id}", model.Cols, model.Rows);

        _connection.ProcessExited += OnProcessExited;
    }

    /// <summary>
    /// Attaches a client and starts reading PTY output. Call once after creation.
    /// </summary>
    public void AttachAndStartReading(ServerClient client)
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

        _connection.Resize(cols, rows);
        Model.Cols = cols;
        Model.Rows = rows;

        // Keep the screen at the same geometry as the PTY, or the snapshot an attach produces is
        // laid out for the wrong width.
        lock (_bufferLock)
            _screen.Resize(cols, rows);
    }

    public void Kill()
    {
        if (Model.State == ProcessModelState.Exited)
            return;

        try
        {
            _connection.Kill();
        }
        catch
        {
            // Process may have already exited
        }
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
            _forwarding = false;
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
    /// A live, healthy client is never displaced: that would let one GUI silently steal another's
    /// terminal. Only a null or faulted one is taken over.
    /// </para>
    /// </summary>
    public async Task<bool> AttachAsync(ServerClient client, int? cols, int? rows)
    {
        if (Model.State == ProcessModelState.Exited)
            return false;

        lock (_bufferLock)
        {
            var stale = _attachedClient is null
                || _attachedClient.IsFaulted
                || ReferenceEquals(_attachedClient, client);

            if (Model.State == ProcessModelState.Running)
            {
                if (!stale) return false; // someone live already holds it
            }
            else if (!ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Running))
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
                _deliveredThroughSeq = -1;

            _attachedClient = client;
            _forwarding = true;
        }

        if (cols is > 0 && rows is > 0)
        {
            try
            {
                Resize(cols.Value, rows.Value);
            }
            catch { /* Process may have exited between state check and resize */ }
        }

        await ResumeDeliveryAsync(client);
        return true;
    }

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
        if (client is not null && TrySnapshotScreen() is { } snapshot)
        {
            if (await TrySendOutputAsync(client, snapshot))
            {
                // The screen already reflects everything buffered, so drop it — otherwise the
                // client is shown the same output twice, once painted and once as the transcript
                // behind it.
                lock (_bufferLock)
                    _outputBuffer.Clear();
                return;
            }

            // Send failed: leave the ring intact so the next attempt can still deliver it.
        }

        await DeliverBufferedOutputAsync();
    }

    /// <summary>
    /// Serializes the emulator's current screen as a base64 <c>process.output</c> payload, or
    /// null when it cannot be produced.
    /// </summary>
    /// <remarks>
    /// Returns null rather than throwing: a snapshot is the fast path, and a fault in it must
    /// degrade to draining the ring rather than leave the client with nothing. Scrollback is
    /// included so the restored terminal has history to scroll through, not just the visible
    /// screen.
    /// </remarks>
    private string? TrySnapshotScreen()
    {
        // A pipe has no screen — see _hasScreen. Null routes ResumeDeliveryAsync to the ring,
        // which for a pipe holds the protocol stream itself.
        if (!_hasScreen) return null;

        lock (_bufferLock)
            return _screen.TrySerialize();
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
                bool hasChunk;
                string data = "";
                long seq = -1;
                lock (_bufferLock)
                {
                    // Detached, backgrounded, or never attached: leave the buffer intact.
                    if (!_forwarding || _attachedClient is not { } attached)
                        return;
                    client = attached;

                    // Emit a truncation marker first if output was dropped since the last one, so
                    // it lands in the stream where the gap occurred (ahead of the surviving
                    // chunks). Only PEEK the pending count — it is committed after a confirmed
                    // send so a failed send doesn't silently swallow the marker.
                    droppedBytes = _outputBuffer.PendingDropBytes;
                    // Screen mode consumes the ring (delivered chunks are removed below);
                    // transcript mode reads past a watermark and never removes — the ring's bytes
                    // are the protocol stream a future attach replays.
                    hasChunk = droppedBytes == 0 && (_hasScreen
                        ? _outputBuffer.TryPeek(out data, out seq)
                        : _outputBuffer.TryPeekAfter(_deliveredThroughSeq, out data, out seq));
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
                    return; // write failed: chunk stays buffered, replays on next attach
                lock (_bufferLock)
                {
                    if (_hasScreen)
                        _outputBuffer.RemoveOldest(seq);
                    else if (seq > _deliveredThroughSeq)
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
                    // the wrapped, unusable "screen" that TrySnapshotScreen refuses to serve.
                    if (_hasScreen)
                        _screen.Feed(buffer.AsSpan(0, bytesRead));
                }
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

        ProcessModelStateTransitions.TryTransition(Model, ProcessModelState.Exited);
    }
}
