using System.Collections.Concurrent;
using BeagleTerm.PtyHost;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;
using BeagleTerm.SessionServer.WindowsShells;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Lifetimes;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Sessions;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Owns a PowerShell runspace, the authoritative CWD, and environment variables
/// for a single session manager connection. All ps.* RPC methods delegate here.
/// CWD is tracked after every command and returned in every ps.complete.
///
/// Environment variables are the session's own (<see cref="Env"/>, a
/// <see cref="SessionEnvironment"/>): PowerShell runspaces share the process environment, so the
/// runspace's Env: drive, the environment panel, native commands run in the runspace and the
/// processes spawned for this session all read and write that one per-session store instead.
/// </summary>
internal sealed partial class SessionManagerInstance : IDisposable
{
    // Not readonly for one reason: a psremote session whose link broke past reconnecting gets a
    // NEW remote runspace (PsRemoteChannel.RecoverAsync), swapped in under the exec gate.
    private PowerShellHost _host;

    /// <summary>The remote runspace's channel when this is a <c>psremote://</c> session; null otherwise.</summary>
    private readonly PsRemote.PsRemoteChannel? _remote;

    /// <summary>The remote channel of a <c>psremote://</c> session, else null.</summary>
    internal PsRemote.PsRemoteChannel? Remote => _remote;

    /// <summary>
    /// The runspace host this session's runspace lives in (docs/design/live-upgrade.md §11), else null.
    /// When set, <see cref="_host"/>, <see cref="_jobManager"/> and <see cref="_env"/> are null: every
    /// runspace method below answers through it instead, with the same results and the same exceptions.
    /// </summary>
    private readonly RunspaceHost.HostedRunspace? _hosted;

    /// <summary>The runspace host of a hosted session, else null.</summary>
    internal RunspaceHost.HostedRunspace? Hosted => _hosted;

    /// <summary>Whether this session's runspace lives in a runspace host process.</summary>
    public bool IsHosted => _hosted is not null;

    /// <summary>
    /// Whether <see cref="ExecuteAsync"/> appends the command to the PSReadLine history file. A runspace
    /// host's own manager does not: its daemon decides, because only the daemon holds the secrets a line
    /// must not be written with (SPEC §7.2).
    /// </summary>
    internal bool RecordsHistory { get; init; } = true;

    /// <summary>
    /// This session's command history: the history file read once, then every line it runs (<see cref="SessionCommandHistory"/>).
    /// What <c>!!</c>, Up-with-text, Ctrl+R and the <c>history</c> builtin all read.
    /// </summary>
    internal SessionCommandHistory CommandHistory { get; } = new();

    /// <summary>Whether the runspace's <c>history</c> builtin has been given <see cref="CommandHistory"/>'s list.</summary>
    private bool _historyListBound;
    private readonly BeagleJobManager _jobManager;
    private readonly object _cwdLock = new();
    private readonly SessionEnvironment _env;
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
        = PortaPtySpawn.SpawnAsync;
    /// <summary>The spawn of a pipes process (<c>usePty: false</c>, a <c>/claude</c> chat). Test seam, as <see cref="SpawnPtyAsync"/>.</summary>
    internal Func<string, string[]?, string?, IDictionary<string, string>?, CancellationToken, Task<IPtyConnection>> SpawnPipesAsync { get; set; }
        = PipeProcessConnection.SpawnAsync;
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

    /// <summary>
    /// Whether the next program started from this session's bar is asked about first: its latest command was a folder
    /// change that left the shell where it was (<see cref="LaunchAfterFailedCd"/>, the one rule).
    /// </summary>
    internal LaunchAfterFailedCd LaunchGuard { get; } = new();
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

    internal Task SendNotificationAsync(string notification) => TrySendNotificationAsync(notification);

    /// <summary>As <see cref="SendNotificationAsync"/>; false when no client is attached or it went before the line was written.</summary>
    private async Task<bool> TrySendNotificationAsync(string notification)
    {
        ServerClient? client;
        Task write;
        lock (_ownerLock)
        {
            client = _notificationClient;
            if (Volatile.Read(ref _disposed) != 0 || client is null || client.IsFaulted || ClientId != client.Id
                || State != SessionManagerState.Connected)
                return false;
            write = client.WriteLineAsync(notification, CancellationToken.None);
        }
        await write;
        return !client.IsFaulted;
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
    /// Whether this manager is a user's shell — connected with a <c>sessionKey</c>, which the GUI
    /// sets to the persisted id of the desktop pane it belongs to. Such a manager is kept while
    /// detached until it is explicitly shut down (see <see cref="DetachedShellRetention"/>); a
    /// keyless one is swept once it has been detached and idle for the abandonment TTL.
    /// <para>
    /// Derived from <see cref="IndexKey"/>, never set on its own: being published under a client
    /// session key is the one fact that makes a shell a user's. It is also exactly what
    /// <c>sm.attach</c> requires of a manager it lets another window adopt (and what the adopting
    /// tab reconnects under), so an adopted shell is always a user-owned one: no adoption path can
    /// leave the flag behind.
    /// </para>
    /// </summary>
    public bool UserOwned => SessionManagerRegistry.SessionKeyOf(IndexKey) is not null;

    /// <summary>
    /// Set when a stop named this manager's shell while it still ran processes the caller did not
    /// name (<see cref="SessionManagerStopRule"/>): the caller's work was ended, the rest was kept,
    /// and the manager goes as soon as nothing live is left in it. The abandonment sweep honours
    /// it without waiting out a detach TTL, and for a keyed shell too — the user already asked.
    /// Never set when the shell itself was kept (a live tab is not awaiting its end), and cleared
    /// by <see cref="Reattach"/> and <see cref="RenewUnheld"/>: a caller that claims the manager since (a reconnect, an
    /// adoption, a takeover) has made it somebody's again, and the release must not dispose it.
    /// </summary>
    public bool ReleaseWhenIdle { get => Volatile.Read(ref _releaseWhenIdle); set => Volatile.Write(ref _releaseWhenIdle, value); }
    private bool _releaseWhenIdle;

    /// <summary>
    /// Where this manager's pipes processes persist their protocol stream, when the daemon has a
    /// store. Set by <c>sm.connect</c> alongside <see cref="IndexKey"/>; null keeps them memory-only.
    /// </summary>
    public TranscriptStore? Transcripts { get; set; }

    /// <summary>Where it is put down whose each terminal is, before it starts. Set where a manager is registered; null: nowhere.</summary>
    internal LifetimeStore? Lifetimes { get; set; }

    /// <summary>A terminal needs the worktree it starts in, when that is one BeagleTerm knows.</summary>
    /// <param name="folder">Null for one on another computer.</param>
    /// <param name="until">The time it is meant to go on to, when whoever started it named one.</param>
    private void RecordTerminal(string processId, LifetimeOwner? owner, string? folder, DateTimeOffset? until = null)
    {
        if (Lifetimes is not { } records) return;
        var tree = folder is null ? null : records.WorktreeHolding(folder);
        records.Write(Thing.Terminal(processId), owner ?? LifetimeOwner.Session(Id), until is { } at ? LifetimeEnd.AtTime(at) : LifetimeEnd.WithOwner, needs: tree is null ? [] : [tree]);
    }

    /// <summary>How OSC 7577 owners are verified (<see cref="ProgramResumeTracker"/>). A test seam.</summary>
    internal IResumeProcessInspector ResumeInspector { get; set; } = ProcResumeInspector.Instance;
    public SessionManagerState State { get; private set; } = SessionManagerState.Connected;
    public DateTime Created { get; }
    public PowerShellHost Host => _host;
    public BeagleJobManager JobManager => _jobManager;
    public ConsoleProcess Console => _console;
    public ShellConfig ShellConfig { get; private set; } = null!;

    /// <summary>Which .psbashrc this session's host sourced (<see cref="PowerShellHost.PsBashRcSource"/>).</summary>
    public string PsBashRcSource => _hosted?.Info.PsBashRcSource ?? _host.PsBashRcSource;

    /// <summary>The PowerShell host's name (<see cref="PowerShellHost.Name"/>).</summary>
    public string HostName => _hosted?.Info.HostName ?? _host.Name;

    /// <summary>Whether ps-bash loaded into this session's runspace.</summary>
    public bool PsBashModuleLoaded => _hosted?.Info.PsBashLoaded ?? _host.PsBashModuleLoaded;

    /// <summary>Why ps-bash did not load, when it did not.</summary>
    public string? PsBashLoadError => _hosted is { } h ? h.Info.PsBashError : _host.PsBashLoadError;

    /// <summary>
    /// The authoritative current working directory. Updated after every successful
    /// Set-Location; unchanged when Set-Location fails (US-15.1a safety).
    /// </summary>
    public string Cwd
    {
        get
        {
            if (_cwdUnread) RereadCwdIfIdle();
            lock (_cwdLock) return _cwd;
        }
    }

    /// <summary>
    /// Exit code of the most recently completed <see cref="ExecuteAsync"/> command,
    /// derived from the runspace's $? / $LASTEXITCODE at completion and captured under
    /// the exec gate so it reflects exactly the command that just ran. A failed native
    /// command (e.g. <c>git push</c> returning nonzero with no .NET exception) reports
    /// its real code here instead of a hardcoded 0.
    /// </summary>
    public int LastExitCode { get; private set; }

    private long _repoSeq;

    /// <summary>
    /// The session's command sequence as the repository identity (B1) is delivered under it: one
    /// more for every completion reported, read as-is by a connect reply. A client keeps the
    /// identity with the highest number it has seen, so a late delivery cannot overwrite a newer one.
    /// </summary>
    public long RepoSeq => Interlocked.Read(ref _repoSeq);

    /// <summary>Takes the next <see cref="RepoSeq"/> for a completion report.</summary>
    public long NextRepoSeq() => Interlocked.Increment(ref _repoSeq);

    public SessionManagerInstance(string sessionId, string clientId,
        ConnectionKind connectionKind = ConnectionKind.Local, string? connectionUri = null,
        string? defaultPsBashRc = null, SpareHost? spare = null)
    {
        // A spare was built for an id it minted itself (its host is named after it); a manager
        // under a different id would report one name in session.list and log another.
        if (spare is not null && spare.SessionId != sessionId)
            throw new ArgumentException("A spare host must be adopted under the id it was built for", nameof(spare));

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

        if (spare is not null)
        {
            // Built ahead of time by SpareHostPool with exactly the arguments the branch below
            // would pass (SpareHostSpec); the caller checked the match. Its job manager reported
            // no working directory until now — the same as this manager's own does while it is
            // being constructed, when Cwd is still null. Its session environment is the one its
            // Env: drive and native-command binder were wired to, so the manager adopts it too:
            // a fresh one here would be a store nothing in the runspace reads.
            _jobManager = spare.JobManager;
            spare.BindWorkingDirectory(() => Cwd);
            _host = spare.Host;
            _env = spare.Environment;
        }
        else
        {
            // The env first: the job manager forks it for every job it starts.
            _env = NewSessionEnvironment();
            _jobManager = new BeagleJobManager(() => Cwd, _env);
            try
            {
                // Serialized against the daemon's background prewarm: see PowerShellWarmup.
                // Building concurrently with another host costs ~4.8s where building after one
                // costs ~1.7s.
                _host = PowerShellWarmup.Serialize("session", () =>
                    CreateHost(sessionId, _jobManager, environment: null, defaultPsBashRc, _env));
            }
            catch
            {
                // Its poll loop runs until disposed, and no caller holds this instance.
                try { _jobManager.Dispose(); } catch { }
                throw;
            }
        }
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

        // Programs that need a terminal run on one this session opens per command (SessionHostTerminal).
        PsBash.Core.HostTerminal.Register(_host.GetRunspace(), HostTerminal);

        ServerLog.Log(
            $"session-manager {sessionId[..Math.Min(8, sessionId.Length)]} constructed in " +
            $"{sw.ElapsedMilliseconds}ms " +
            $"(shell={shellMs} pshost={hostMs}{(spare is not null ? " spare" : "")} " +
            $"cwd={cwdMs} console={consoleMs})");
        }
        catch
        {
            try { _host.Dispose(); } catch { }
            try { _jobManager.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// A session whose runspace runs in a runspace host (docs/design/live-upgrade.md §11), already
    /// connected and built (<see cref="RunspaceHost.RunspaceHostLauncher.LaunchAsync"/>). Owned from here
    /// on: stopping or disposing the manager ends the host, unless a live upgrade let it go first.
    /// </summary>
    internal SessionManagerInstance(string sessionId, string clientId, RunspaceHost.HostedRunspace hosted,
        ConnectionKind connectionKind = ConnectionKind.Local, string? connectionUri = null)
    {
        Id = sessionId;
        ClientId = clientId;
        ConnectionKind = connectionKind;
        ConnectionUri = connectionUri;
        Created = DateTime.UtcNow;
        _hosted = hosted;
        _host = null!;
        _jobManager = null!;
        _env = null!;
        // The daemon's own answer, which the launcher waited for and handed the host: one shell
        // config, whichever side of the pipe the runspace is on.
        InitializeShellConfig();
        var info = hosted.Info;
        _cwd = info.Cwd;
        _psVersion = info.PsVersion;
        _console = new ConsoleProcess(sessionId);
        JobNotificationWiring.WireHosted(this, hosted, _jobEventSubscriptions);
        Action<RunspaceHost.HostedRunspace, string> lost = (_, reason) => OnRunspaceLost(reason);
        _jobEventSubscriptions.Track(() => hosted.Lost += lost, () => hosted.Lost -= lost);
        ServerLog.Log($"session-manager {sessionId[..Math.Min(8, sessionId.Length)]} hosted in pid {hosted.HostPid}");
    }

    /// <summary>
    /// The host went away under this session (§11.7): its executions have already failed (never a
    /// hang); the timeline says why, and every attached window is told so it can offer a restart.
    /// </summary>
    private void OnRunspaceLost(string reason)
    {
        if (IsStopping) return;
        try { _console.AppendSystem(new { kind = "runspace-lost", message = reason }); } catch { }
        _ = SendNotificationAsync(BeagleTerm.Terminal.JsonRpcProtocol.SerializeNotification("sm.runspaceLost", new { sessionId = Id, reason }));
    }

    /// <summary>
    /// Whether this hosted session's host is gone (<see cref="OnRunspaceLost"/>). Its commands fail with
    /// the reason until the session is restarted.
    /// </summary>
    public bool RunspaceLost => _hosted?.IsLost == true;

    /// <summary>
    /// A <c>psremote://</c> session: its console runs in <paramref name="remote"/>'s runspace on
    /// another host, opened by the caller (<see cref="PsRemote.PsRemoteChannel.OpenAsync"/>). Owned
    /// from here on: disposing the manager closes the remote session. There is no local shell
    /// config, no spare host, and no host terminal: PSRP has no terminal to offer one.
    /// </summary>
    internal SessionManagerInstance(string sessionId, string clientId, PsRemote.PsRemoteChannel remote, string connectionUri)
    {
        Id = sessionId;
        ClientId = clientId;
        ConnectionKind = ConnectionKind.PsRemote;
        ConnectionUri = connectionUri;
        Created = DateTime.UtcNow;
        _remote = remote;

        // ShellConfig describes what a terminal here would start; a remote session has none.
        ShellConfig = new ShellConfig { LoginShell = "pwsh", ShellVersion = remote.Endpoint.PsVersion };
        _env = NewSessionEnvironment();
        _jobManager = new BeagleJobManager(() => Cwd, _env);
        _host = remote.Host;
        try
        {
            _cwd = _host.GetCurrentDirectory();
            _psVersion = remote.Endpoint.PsVersion;
            _console = new ConsoleProcess(sessionId);
            var recovery = _recovery = new PsRemote.RemoteLinkRecovery(remote.Config.HostLabel, ct => RecoverRemoteAsync(remote, ct),
                () => remote.LinkDown, link => ReportRemoteLink(remote, link));
            _remoteEvents.Track(
                () => remote.Dropped += OnRemoteDropped,
                () => remote.Dropped -= OnRemoteDropped);
            _remoteEvents.Track(
                () => remote.CameUp += recovery.CameUp,
                () => remote.CameUp -= recovery.CameUp);
            ServerLog.Log($"session-manager {sessionId[..Math.Min(8, sessionId.Length)]} opened " +
                $"psremote {remote.Config.ConnectionKey}{(remote.Reattached ? " (reattached)" : "")}");
        }
        catch
        {
            try { _jobManager.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>Called with the id of the session that took a lost one's place, so a restarted server picks up that one.</summary>
    internal Action<Guid>? RemoteSessionReplaced { get; set; }

    // Subscriptions this manager made on the remote channel it owns.
    private readonly BeagleTerm.Utilities.EventSubscriptionTracker _remoteEvents = new(m => ServerLog.Log(m, "psremote"));
    private readonly PsRemote.RemoteLinkRecovery? _recovery;

    /// <summary>Where bringing the remote link back stands; null for a session on this computer.</summary>
    internal PsRemote.RemoteLinkPhase? RemoteRecoveryPhase => _recovery?.Phase;

    /// <summary>
    /// The remote link dropped. It is brought back in the background (<see cref="PsRemote.RemoteLinkRecovery"/>); each step
    /// reaches the window as <c>sm.connectionState</c>, the vocabulary every other transport uses, and how it ended the
    /// console timeline too.
    /// </summary>
    private void OnRemoteDropped(PsRemote.PsRemoteChannel channel, System.Management.Automation.Runspaces.RunspaceState state)
    {
        if (IsStopping) return;
        _recovery!.Dropped(TimeSpan.FromSeconds(channel.IdleLimit?.GrantedSeconds ?? 0));
    }

    /// <summary>The user, or a window that connects, wants the remote link: a try at once if it is down.</summary>
    internal PsRemote.RemoteLinkReport RetryRemoteNow() =>
        _recovery is null ? new("connected") : IsStopping ? new("failed", StoppingMessage)
            : WaitingFor is { } host ? new("failed", WaitingMessage(host)) : _recovery.TryNow();

    /// <summary>The user no longer wants the remote link tried. <see cref="RetryRemoteNow"/>, or a window that connects, tries again.</summary>
    internal PsRemote.RemoteLinkReport StopRetryingRemote() =>
        _recovery is null ? new("connected") : IsStopping ? new("failed", StoppingMessage)
            : WaitingFor is { } host ? new("failed", WaitingMessage(host)) : _recovery.Stop();

    /// <summary>
    /// The host of a remote session that an earlier server had open and nobody has signed in to since
    /// (<see cref="PsRemote.PsRemoteChannel.IsWaiting"/>), else null. Its terminals are used and closed as before; a command
    /// is refused. Only <c>sm.connect</c> connects it, because only that carries the sign-in.
    /// </summary>
    internal string? WaitingFor => _remote is { IsWaiting: true } ? _remote.Config.HostLabel : null;

    internal static string WaitingMessage(string host) =>
        $"BeagleTerm was updated or restarted and has not signed in to {host} again. Nothing was run. Connect the session again to run commands there.";

    /// <summary>
    /// Connects a session that waits (<see cref="WaitingFor"/>), under the exec gate. The caller holds the session key's lock.
    /// Throws <see cref="BeagleTerm.PowerShell.Remoting.PsRemoteException"/> when the host is not reached or refuses; the session then waits on.
    /// </summary>
    internal async Task ConnectWaitingAsync(System.Management.Automation.PSCredential? credential, Guid? reattachTo, CancellationToken ct)
    {
        var channel = _remote ?? throw new InvalidOperationException("Not a remote session");
        using var givenUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_connectingLock)
        {
            if (_stopsWaiting > 0) throw new InvalidOperationException(StoppingMessage);
            _connecting = givenUp;
        }
        try { await ConnectWaitingAsync(channel, credential, reattachTo, givenUp.Token); }
        catch (Exception) when (givenUp.IsCancellationRequested && !ct.IsCancellationRequested) { throw new InvalidOperationException(StoppingMessage); }
        finally { lock (_connectingLock) _connecting = null; }
    }

    private readonly object _connectingLock = new();
    private CancellationTokenSource? _connecting;
    private int _stopsWaiting;

    /// <summary>
    /// For a stop that is about to wait for the session key's lock, which <see cref="ConnectWaitingAsync(System.Management.Automation.PSCredential?, Guid?, CancellationToken)"/>
    /// holds for as long as the host takes to answer: the connect is given up, and none begins until this is disposed.
    /// The session then waits on, whatever comes of the stop.
    /// </summary>
    internal IDisposable GiveUpConnecting()
    {
        CancellationTokenSource? connecting;
        lock (_connectingLock) (_stopsWaiting, connecting) = (_stopsWaiting + 1, _connecting);
        try { connecting?.Cancel(); }
        catch (ObjectDisposedException) { } // it has just ended
        return new StopWaits(this);
    }

    private sealed class StopWaits(SessionManagerInstance sm) : IDisposable
    {
        private int _over;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) == 0) lock (sm._connectingLock) sm._stopsWaiting--;
        }
    }

    private async Task ConnectWaitingAsync(PsRemote.PsRemoteChannel channel, System.Management.Automation.PSCredential? credential,
        Guid? reattachTo, CancellationToken ct)
    {
        await _execGate.WaitAsync(ct);
        var gateHandedOn = false;
        try
        {
            if (IsStopping) throw new InvalidOperationException(StoppingMessage);
            var outcome = await channel.ConnectAsync(credential, reattachTo, ct);
            _host = channel.Host;
            _helpReader = null;
            TakeShellVersion(channel);
            // Under the gate, which a stop takes too: nothing is recorded after a stop forgot it.
            if (channel.CanReattach && !IsStopping) RemoteSessionReplaced?.Invoke(channel.InstanceId);
            RefreshCwd();
            SayRecovered(outcome, channel);
            gateHandedOn = ReadOnUnderTheGate(channel);
        }
        finally { if (!gateHandedOn) _execGate.Release(); }
    }

    private void TakeShellVersion(PsRemote.PsRemoteChannel channel)
    {
        _psVersion = channel.Endpoint.PsVersion;
        ShellConfig = new ShellConfig { LoginShell = "pwsh", ShellVersion = _psVersion };
    }

    /// <summary>
    /// Asks a session that was found with a command running in it what it is. The caller holds the exec gate, and that
    /// command has ended: nothing typed may run before, because what the endpoint allows decides how it is sent.
    /// </summary>
    private void AskWhatWasPutOff()
    {
        if (_remote is { } channel && channel.AskWhatWasPutOff()) TakeShellVersion(channel);
    }

    private void SayRecovered(PsRemote.PsRemoteRecovery outcome, PsRemote.PsRemoteChannel channel)
    {
        _console.AppendSystem(new
        {
            @event = "psremote-" + outcome.ToString().ToLowerInvariant(),
            host = channel.Config.HostLabel,
            reason = DescribeRecovery(outcome, channel),
        });
        // "Connected" alone would hide that the user's variables and running command are gone.
        if (outcome == PsRemote.PsRemoteRecovery.Reopened) KeepRemoteLoss(DescribeRecovery(outcome, channel));
    }

    /// <summary>
    /// A session found again by its id may still run the command the drop cut off, and nobody else reads its output. The
    /// caller holds the exec gate. True: the reading has it now, and gives it back. Given back in between, it went to a
    /// command typed during the drop, which then met a busy session.
    /// </summary>
    private bool ReadOnUnderTheGate(PsRemote.PsRemoteChannel channel)
    {
        if (channel.TakeResumedCommand() is not { } running) return false;
        _ = DrainResumedCommandAsync(running, gateHeld: true);
        // A stop that came before the reading had begun found nothing to cancel, and now waits for the gate.
        // Nothing may be thrown from here: the gate is the reading's, and the caller would give it back too.
        try { if (IsStopping) Cancel(); }
        catch (ObjectDisposedException) { } // the session is gone, and the reading with it
        return true;
    }

    /// <summary>Throws while the session waits: its commands belong to the other computer, and must run nowhere else.</summary>
    private void RefuseWhileWaiting()
    {
        if (WaitingFor is { } host)
            throw new BeagleTerm.PowerShell.Remoting.PsRemoteException(
                BeagleTerm.PowerShell.Remoting.PsRemoteFailure.CredentialRequired, WaitingMessage(host));
    }

    /// <summary><see cref="RetryRemoteNow"/>, for a window that only took the session over: nothing is said of a link that is up.</summary>
    internal void RetryRemoteIfDown()
    {
        if (_remote is { LinkDown: true, IsWaiting: false }) RetryRemoteNow();
    }

    /// <summary>
    /// One try. The host is replaced under the exec gate, so no command starts on a runspace being swapped.
    /// </summary>
    private async Task<PsRemote.RemoteLinkAnswer> RecoverRemoteAsync(PsRemote.PsRemoteChannel channel, CancellationToken ct)
    {
        try
        {
            // The cheap path first, without the gate: a WSMan reconnect of the same runspace
            // resumes the running command, which is what holds the gate.
            var outcome = await channel.RecoverAsync(mayReplaceHost: false, ct);
            if (outcome == PsRemote.PsRemoteRecovery.NeedsReplacement)
            {
                // A new runspace: nothing may be on the old one. A command running there has
                // already failed with the link, so the gate frees promptly.
                await _execGate.WaitAsync(ct);
                var gateHandedOn = false;
                try
                {
                    outcome = await channel.RecoverAsync(mayReplaceHost: true, ct);
                    _host = channel.Host;
                    _helpReader = null;
                    // Under the gate, which a stop takes too: nothing is recorded after a stop forgot it.
                    if (channel.CanReattach && !IsStopping) RemoteSessionReplaced?.Invoke(channel.InstanceId);
                    RefreshCwd();
                    SayRecovered(outcome, channel);
                    gateHandedOn = ReadOnUnderTheGate(channel);
                }
                finally { if (!gateHandedOn) _execGate.Release(); }
            }
            else SayRecovered(outcome, channel);
            return new(PsRemote.RemoteLinkResult.Up);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var safe = ex as BeagleTerm.PowerShell.Remoting.PsRemoteException;
            ServerLog.Log($"psremote: recovery attempt for {channel.Config.ConnectionKey} failed: " +
                (safe is not null ? $"{safe.Reason} {safe.Detail}" : ex.GetType().Name), "psremote");
            var error = safe?.Message ?? $"Lost the PowerShell remoting session to {channel.Config.HostLabel}";
            return safe?.Reason switch
            {
                BeagleTerm.PowerShell.Remoting.PsRemoteFailure.AuthFailed => new(PsRemote.RemoteLinkResult.Refused,
                    error + " BeagleTerm does not send them again from this tab, so that the account is not locked out. " +
                    "To sign in again, open the connection in a new tab."),
                // Retrying by itself cannot change these answers.
                BeagleTerm.PowerShell.Remoting.PsRemoteFailure.EndpointUnavailable
                    or BeagleTerm.PowerShell.Remoting.PsRemoteFailure.CertificateRejected
                    or BeagleTerm.PowerShell.Remoting.PsRemoteFailure.Unsupported => new(PsRemote.RemoteLinkResult.Hopeless, error),
                _ => new(PsRemote.RemoteLinkResult.Retry, error),
            };
        }
    }

    private void ReportRemoteLink(PsRemote.PsRemoteChannel channel, PsRemote.RemoteLinkReport link)
    {
        var key = channel.Config.ConnectionKey;
        if (link.State == "connected")
        {
            _ = PublishRemoteConnectedAsync(key);
            return;
        }
        if (link is { State: "failed", Again: false })
            _console.AppendSystem(new { @event = "psremote-lost", host = channel.Config.HostLabel, reason = link.Error });
        _ = PublishConnectionStateAsync(key, link.State, link.Error);
    }

    // What the user has not been told yet: that a new session took a lost one's place.
    private string? _remoteLoss;

    /// <summary>The replaced session no window has been told of; null once one has.</summary>
    internal string? RemoteLoss => Volatile.Read(ref _remoteLoss);

    /// <summary>Takes <see cref="RemoteLoss"/> to tell a window. <see cref="KeepRemoteLoss"/> puts it back when that failed.</summary>
    internal string? TakeRemoteLoss() => Interlocked.Exchange(ref _remoteLoss, null);

    internal void KeepRemoteLoss(string? loss)
    {
        if (loss is not null) Interlocked.CompareExchange(ref _remoteLoss, loss, null);
    }

    private async Task PublishRemoteConnectedAsync(string? key)
    {
        var loss = TakeRemoteLoss();
        if (!await PublishConnectionStateAsync(key, "connected", null, loss)) KeepRemoteLoss(loss);
    }

    /// <summary>
    /// Collects the output of the command that was still running in a disconnected session this
    /// manager reattached to (a daemon restart, or a session started outside BeagleTerm), under
    /// the exec gate, into the console timeline as an execution of its own, until it ends. The
    /// timeline is what a client's history read rebuilds the panel from.
    /// </summary>
    /// <param name="gateHeld">The caller holds the gate and hands it on: it is released here, when the command has ended.</param>
    internal async Task DrainResumedCommandAsync(System.Management.Automation.PowerShell running, bool gateHeld = false)
    {
        var executionId = Guid.NewGuid().ToString("N");
        if (!gateHeld) await _execGate.WaitAsync();
        try
        {
            _console.AppendCommand("# (resumed) the command that was running when this session was disconnected", executionId);
            var code = 0;
            try
            {
                await _host.ResumeAdoptedAsync(running,
                    output => _console.AppendOutput(Secrets.SecretText.Redact(output), executionId),
                    obj => _console.AppendObject(Secrets.SecretText.Redact(obj), executionId),
                    error => { code = 1; _console.AppendError(Secrets.SecretText.Redact(error), executionId); });
            }
            catch (Exception ex)
            {
                code = 1;
                _console.AppendError(ex is System.Management.Automation.RuntimeException ? Secrets.SecretText.Redact(ex.Message)
                    : "The resumed command ended with an error", executionId);
            }
            _console.AppendComplete(code, executionId);
            RefreshCwd();
            if (!IsStopping) AskWhatWasPutOff();
        }
        finally
        {
            _execGate.Release();
        }
    }

    internal static string DescribeRecovery(PsRemote.PsRemoteRecovery outcome, PsRemote.PsRemoteChannel channel) =>
        DescribeRecovery(outcome, channel.Config.HostLabel);

    internal static string DescribeRecovery(PsRemote.PsRemoteRecovery outcome, string host) => outcome switch
    {
        PsRemote.PsRemoteRecovery.Reconnected =>
            $"reconnected to the same PowerShell session on {host}; nothing was lost",
        PsRemote.PsRemoteRecovery.ReconnectedResumed =>
            $"reconnected to the same PowerShell session on {host}; the running command's output continues",
        PsRemote.PsRemoteRecovery.Reattached =>
            $"picked the disconnected PowerShell session on {host} back up; its state is intact",
        _ =>
            $"the PowerShell session on {host} was lost and a NEW one was opened: variables, " +
            "imported modules and any running command from before are gone",
    };

    /// <summary>
    /// Tells the attached client the remote link's state, in the <c>connection:stateChanged</c>
    /// vocabulary (connected / reconnecting / failed) under the channel's own connection key. <paramref name="loss"/>
    /// says what a connection that came back did not bring with it; the window shows it. False when nobody was told.
    /// </summary>
    private async Task<bool> PublishConnectionStateAsync(string? connectionKey, string state, string? error, string? loss = null)
    {
        try
        {
            return await TrySendNotificationAsync(BeagleTerm.Terminal.JsonRpcProtocol.SerializeNotification("sm.connectionState", new
            {
                sessionId = Id,
                connectionKey,
                state,
                error,
                loss,
            }));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"psremote: state notification failed: {ex.GetType().Name}", "psremote");
            return false;
        }
    }

    /// <summary>
    /// Builds a session's PowerShell host. The one set of constructor arguments, shared by a
    /// manager building its own and by <see cref="SpareHostPool{TSpare}"/> building one ahead of time —
    /// a spare is only ever adoptable because both go through here. Not serialized: callers wrap
    /// it in <see cref="PowerShellWarmup.Serialize{T}"/>.
    /// </summary>
    internal static PowerShellHost CreateHost(string sessionId, BeagleJobManager jobManager,
        IReadOnlyDictionary<string, string>? environment, string? defaultPsBashRc,
        SessionEnvironment sessionEnvironment) =>
        new($"remote-{sessionId[..Math.Min(8, sessionId.Length)]}",
            jobManager,
            converters: BeagleServices.Converters,
            // The daemon's own code-intelligence functions ride beside the shared services: their
            // provider layer lives in this assembly (CodeIntelPowerShellService).
            services: [.. BeagleServices.Registrations,
                BeagleTerm.SessionServer.Capabilities.CodeIntel.CodeIntelPowerShellService.Registration,
                // The smart cd's functions (cd / z / zi); the decisions are the daemon's SmartCdEngine.
                SmartCd.SmartCdPowerShellService.Registration],
            environmentVariables: environment,
            defaultPsBashRcContent: defaultPsBashRc,
            sessionEnvironment: sessionEnvironment,
            // What ~/.bashrc defines, as bash itself read it: InitializeShellConfig waited for the
            // probe, and a spare is built after a connect did.
            shellAliases: UserShellEnvironment.Current?.ShellAliases);

    /// <summary>
    /// A session's own environment store (see the class remarks). Per host, never shared: a spare
    /// gets one when it is built and hands it to the manager that adopts it.
    /// </summary>
    internal static SessionEnvironment NewSessionEnvironment() => new(NativeLauncherPath());

    /// <summary>
    /// The parts of the daemon's shell configuration that never change: the login shell, its
    /// version, the locale. Resolved ONCE per process — <c>GetShellVersion</c> spawns the shell,
    /// and resolving it per session made every new desktop on a warm daemon pay for it again.
    /// Lazy so a daemon that never serves a session never pays it, and
    /// <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/> so two simultaneous first sessions
    /// resolve it once between them.
    /// </summary>
    private static readonly Lazy<(string LoginShell, string? Locale, string? ShellVersion)> StaticShellConfig = new(() =>
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var loginShell = ShellResolver.GetDefaultShell();
        var shellVersion = ShellResolver.GetShellVersion(loginShell);
        ServerLog.Log($"shell config resolved in {sw.ElapsedMilliseconds}ms (once per daemon)");
        return (loginShell, Environment.GetEnvironmentVariable("LANG"), shellVersion);
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// How long a session waits for the user's shell to report its environment before starting
    /// without it. The probe began at daemon start (<c>Program</c>), so this is normally already
    /// settled; when it is not, the probe keeps running and its answer reaches this session's
    /// children anyway — it is applied to the process environment, which they are built from.
    /// </summary>
    internal static readonly TimeSpan ShellEnvironmentWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// This session's view of the shell configuration. The PATH is NOT injected into the host: the
    /// daemon applies the user's shell environment to its own process environment
    /// (<see cref="UserShellEnvironment.ApplyToProcessWhenReady"/>), which the runspace's
    /// <c>Env:</c> and every child read live. Injecting a copy per host pinned whatever the probe
    /// had said by then — and when it had said nothing (a 5s timeout during the cold prewarm),
    /// pinned nothing for the daemon's lifetime.
    /// </summary>
    private void InitializeShellConfig()
    {
        var (loginShell, locale, shellVersion) = StaticShellConfig.Value;
        var environment = UserShellEnvironment.WaitFor(ShellEnvironmentWait, m => ServerLog.Log(m, "shell-env"));
        ShellConfig = new ShellConfig
        {
            LoginShell = loginShell,
            ExtractedPath = environment?.Path,
            ProfileSourced = environment is not null,
            ShellEnvironmentStatus = UserShellEnvironment.CurrentStatus,
            ShellEnvironmentFailure = environment is null ? UserShellEnvironment.LastFailure : null,
            Locale = locale,
            ShellVersion = shellVersion
        };
    }

    /// <summary>
    /// Execute a command. However it ends, CWD is refreshed from the runspace before this returns,
    /// so every completion report carries where the session is: a command that threw or was cancelled
    /// may have moved first (<c>cd x; throw</c>). If the command was a cd to a nonexistent path,
    /// Set-Location will have failed inside PowerShell, so the unchanged directory is read.
    /// </summary>
    /// <param name="syncCwd">
    /// A directory the client believes the session is in, applied INSIDE this command's turn on
    /// the runspace. It used to be applied by the caller before queueing, which put a
    /// <c>Set-Location</c> on a runspace that was still running the previous command — the
    /// "Pipelines cannot be executed concurrently" a user sees when typing a second command
    /// while the first runs.
    /// </param>
    /// <param name="listingRows">File rows come without the members no listing shows (<see cref="ListingRows"/>).</param>
    public async Task ExecuteAsync(
        string command,
        Action<OutputBlock> onOutput,
        Action<ObjectData> onObject,
        Action<string> onError,
        CancellationToken cancellationToken = default,
        string? syncCwd = null,
        Action<BeagleTerm.PowerShell.Xray.XrayReport>? onXray = null,
        string? executionId = null,
        BeagleTerm.PowerShell.Prompts.IConsolePromptHandler? prompts = null,
        bool bashMode = false,
        string? historyLine = null,
        bool listingRows = false)
    {
        RefuseWithoutShell();
        if (ConnectionKind is not (ConnectionKind.Local or ConnectionKind.PsRemote))
        {
            throw new InvalidOperationException(
                $"Cannot execute PowerShell commands on a {ConnectionKind} session. " +
                "Execution must be routed through the remote session bridge.");
        }
        RefuseWhileWaiting();
        if (_remote is not null
            && BeagleTerm.PowerShell.Remoting.PsRemoteTerminalPolicy.RefusalFor(command, _remote.Config.HostLabel,
                block: _remote.TerminalBlock) is { } refusal)
        {
            throw new BeagleTerm.PowerShell.Remoting.PsRemoteException(
                BeagleTerm.PowerShell.Remoting.PsRemoteFailure.Unsupported, refusal);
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
            if (_hosted is { } hosted)
            {
                // The host runs the same body (its own manager's ExecuteAsync: syncCwd, $sel, the exit
                // capture) under its own gate; this gate keeps the daemon's view (IsExecuting, stop).
                try
                {
                    var result = await hosted.ExecuteAsync(executionId ?? Guid.NewGuid().ToString("N"), command, syncCwd,
                        onXray is not null, onOutput, onObject, onError, onXray, cancellationToken, bashMode, listingRows).ConfigureAwait(false);
                    LastExitCode = result.ExitCode;
                }
                finally
                {
                    if (hosted.LastReportedCwd is { Length: > 0 } cwd) SetCwd(cwd);
                }
                return;
            }
            AskWhatWasPutOff();
            if (_cwdUnread) RereadCwd();
            if (!string.IsNullOrEmpty(syncCwd) && syncCwd != Cwd)
            {
                // A command that is about to write relative paths must not run somewhere the
                // client did not mean: refuse it, loudly, instead of running in the old directory.
                var failure = _host.SetCurrentDirectory(syncCwd);
                RefreshCwd();
                if (failure != null) throw new CwdSyncException(syncCwd, failure);
            }
            // A grid selection made while the runspace was busy becomes $sel now, inside this command's turn.
            ApplyPendingSelection();
            BindHistoryList();
            _host.SayLimitOnce(onOutput);
            // Cleared before every run, or a command that ends before the suffix (exit, return,
            // break at the top level) reports the PREVIOUS command's code. See ReadCapturedExitCode.
            if (CapturesExitCode)
            {
                _host.SetVariable(ExitCaptureVar, null);
                // Bash status is read from $LASTEXITCODE, which ps-bash sets and PowerShell's $? does not
                // see (BashExitStatus). Only a local runspace: a remote one has no ps-bash and no transpile.
                var bashMark = bashMode && _remote is null ? BashExitStatus.Mark(_host) : null;
                if (await _host.RunInOwnFolderAsync(command, bashMode, () => _host.ExecuteAsync(command + ExitCaptureSuffix,
                        onOutput, onObject, onError, cancellationToken, onXray, prompts, listingRows)) is { } why)
                    throw new CwdSyncException(Cwd, why);
                var snapshot = Unwrapped(_host.GetVariable(ExitCaptureVar)) as System.Collections.IDictionary;
                LastExitCode = bashMark is not null
                    ? BashExitStatus.Settle(_host, bashMark, CapturedSucceeded(snapshot))
                    : ReadCapturedExitCode(snapshot);
            }
            else
            {
                // A constrained endpoint (JEA: NoLanguage) refuses the capture suffix's script, and
                // would refuse the user's command along with it. Success is "it did not throw".
                await _host.ExecuteAsync(command, onOutput, onObject, onError, cancellationToken, onXray, prompts, listingRows);
                LastExitCode = 0;
            }
        }
        finally
        {
            // In the finally, under the gate: recorded before the completion is announced, whatever the ending.
            try { if (_hosted is null) RefreshCwd(); }
            catch (Exception ex) { ServerLog.Log($"working directory not recorded for {Id}: {ex.GetType().Name}: {ex.Message}"); }

            // Persist for ArrowUp recall (ps.getHistory reads this file). Only the legacy GUI-side
            // SessionManager did this; once execution moved to the daemon nothing recorded the
            // command, so history recall silently returned nothing for anything typed in the app.
            // Recording server-side is also correct under the tmux model: a remote session's
            // history belongs to the REMOTE host, not the GUI machine.
            //
            // In the finally so a failed or cancelled command is still recalled — shells record
            // what you typed, not only what succeeded. Never let a history-file problem surface
            // as a command failure.
            // A line carrying a held secret's value is never written (SPEC §7.2).
            // The line the user ran (`historyLine`: typed, or history-expanded), never what bash mode transpiled it to:
            // ↑ after a reload read `Invoke-BashLs …` back from the file.
            var recorded = historyLine ?? command;
            try { if (RecordsHistory && !Secrets.SecretText.ContainsHeldValue(recorded)) PowerShellHost.AppendToHistoryFile(recorded); }
            catch (Exception ex) { ServerLog.Log($"History append failed for {Id}: {ex.Message}"); }

            _execGate.Release();
        }
    }

    /// <summary>
    /// Gives the runspace's ps-bash <c>history</c> builtin this session's list (<see cref="BashHistoryList.VariableName"/>),
    /// so <c>history</c>, <c>history 5</c>, <c>history | grep x</c> list what <c>!!</c> and ↑ recall. Once, on the
    /// command's own turn (the exec gate is held). Only a runspace in this process can share the list object: a remote
    /// runspace would get a serialized copy, and a hosted one lives in another process; theirs keep ps-bash's own list.
    /// </summary>
    private void BindHistoryList()
    {
        if (_historyListBound || IsElsewhere) return;
        _historyListBound = true;
        try { _host.SetVariable(PsBash.Core.BashHistoryList.VariableName, CommandHistory.List); }
        catch (Exception ex) { ServerLog.Log($"history list bind failed for {Id}: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Sync CWD from client when it may have drifted (e.g., after a PTY session).
    /// Returns null when the session is in <paramref name="path"/> afterwards, else why it is not.
    /// </summary>
    public string? SyncCwdFromClient(string path)
    {
        if (string.IsNullOrEmpty(path) || path == Cwd)
            return null;
        if (WaitingFor is { } waitingFor) return WaitingMessage(waitingFor);

        if (_hosted is { } hosted)
        {
            var (failure, cwd) = hosted.SyncCwd(path);
            if (cwd.Length > 0) SetCwd(cwd);
            return failure;
        }

        return WithRunspace(() =>
        {
            var failure = _host.SetCurrentDirectory(path);
            RefreshCwd();
            return failure;
        }, ReadWait);
    }

    public void Cancel()
    {
        if (_hosted is { } hosted)
        {
            // A host that is gone has nothing left to cancel; its executions already failed.
            try { hosted.Cancel(); }
            catch (Exception ex) when (ex is RunspaceHost.RunspaceHostLostException or InvalidOperationException) { }
            return;
        }
        _host.Cancel();
    }

    // ---- grids: selection ($sel) and cell edits -------------------------------------------------

    /// <summary>The session variable a grid selection becomes.</summary>
    public const string SelectionVariable = PowerShellValue.Selection;

    private readonly object _selectionLock = new();
    // A selection waiting for the runspace (null: none waiting).
    private System.Management.Automation.PSObject[]? _pendingSelection;

    /// <summary>
    /// Makes the live objects behind <paramref name="rowIds"/> this session's <c>$sel</c>, in the order given —
    /// now when the runspace is free, else at the start of the next command's turn (never by waiting on a running
    /// command, and never on a runspace another pipeline holds). Answers how many were found and which ids are no
    /// longer retained (<see cref="ResultObjectIndex"/>), so the caller can say so instead of selecting less.
    /// </summary>
    public (int Count, IReadOnlyList<string> Missing) SetSelection(IReadOnlyList<string> rowIds)
    {
        if (_hosted is { } hosted) return hosted.SetSelection(rowIds);
        var (found, missing) = _host.ResultObjects.Resolve(rowIds);
        var value = found.ToArray();
        lock (_selectionLock) _pendingSelection = value;
        if (!_runspaceAbandoned && !IsStopping && _execGate.Wait(0))
        {
            try { ApplyPendingSelection(); }
            finally { _execGate.Release(); }
        }
        return (value.Length, missing);
    }

    /// <summary>Sets a waiting selection as <c>$sel</c>. The caller holds the exec gate.</summary>
    private void ApplyPendingSelection()
    {
        System.Management.Automation.PSObject[]? value;
        lock (_selectionLock)
        {
            value = _pendingSelection;
            _pendingSelection = null;
        }
        if (value is null) return;
        try { _host.SetVariable(SelectionVariable, value); }
        catch (Exception ex) { ServerLog.Log($"$sel not set for {Id}: {ex.GetType().Name}"); }
    }

    /// <summary>The editable cells of each retained row in <paramref name="rowIds"/> (rows not retained are left out).</summary>
    public Dictionary<string, IReadOnlyList<EditableProperty>> GetEditableCells(IReadOnlyList<string> rowIds)
    {
        if (_hosted is { } hosted) return hosted.GetEditableCells(rowIds);
        var result = new Dictionary<string, IReadOnlyList<EditableProperty>>(StringComparer.Ordinal);
        foreach (var id in rowIds)
        {
            if (!_host.ResultObjects.TryGet(id, out var obj)) continue;
            try { result[id] = ObjectEditMap.EditableFor(obj); }
            catch (Exception ex) { ServerLog.Log($"editable cells of a row failed: {ex.GetType().Name}"); }
        }
        return result;
    }

    /// <summary>
    /// Renders retained rows through a Strata stylesheet to HTML (<see cref="BeagleTerm.PowerShell.Styling.StrataHtmlRenderer"/>).
    /// A read like any other: selectors and cell text read the live objects' members, and a script property is a
    /// pipeline on this runspace, so it runs under the gate (busy after <see cref="ReadWait"/>) with the runspace as
    /// the thread's default. Rows no longer retained are left out and named in <c>Missing</c>.
    /// </summary>
    public (BeagleTerm.PowerShell.Styling.StyledRender Render, IReadOnlyList<string> Missing) RenderStyled(
        IReadOnlyList<string> rowIds, IReadOnlyList<string> columns, string? css,
        BeagleTerm.PowerShell.Styling.ObjectStylesheet sheet, Func<string, string> redactHtml, Func<string, string> redact)
    {
        if (_hosted is { } hosted)
        {
            // Rendered in the host, which holds the objects; redacted here, which holds the secrets.
            var (render, missing) = hosted.RenderStyled(rowIds, columns, css);
            return (render with { Html = redactHtml(render.Html) }, missing);
        }
        return RenderStyled(rowIds, columns, sheet, redact);
    }

    /// <summary>The in-process render: <paramref name="redact"/> is applied to each text before it is encoded.</summary>
    public (BeagleTerm.PowerShell.Styling.StyledRender Render, IReadOnlyList<string> Missing) RenderStyled(
        IReadOnlyList<string> rowIds, IReadOnlyList<string> columns, BeagleTerm.PowerShell.Styling.ObjectStylesheet sheet,
        Func<string, string> redact)
    {
        var (found, missing) = _host.ResultObjects.Resolve(rowIds);
        var render = WithRunspace(() =>
        {
            using var _ = new BeagleTerm.PowerShell.DefaultRunspaceScope(_host.GetRunspace());
            return BeagleTerm.PowerShell.Styling.StrataHtmlRenderer.Render(found, columns, sheet, redact);
        }, ReadWait);
        return (render, missing);
    }

    /// <summary>
    /// Every member of one row's object, for its info panel (<see cref="PowerShellExecutionEngine.GetRowDetails"/>). A read
    /// like any other: under the gate, busy after <see cref="ReadWait"/>. Null when the item is no longer there.
    /// </summary>
    public ObjectData? GetRowDetails(string rowId, string? path) =>
        _hosted is { } hosted ? hosted.GetRowDetails(rowId, path) : WithRunspace(() => _host.GetRowDetails(rowId, path), ReadWait);

    /// <summary>The command that would set one cell of a retained row (<see cref="ObjectEditMap"/>).</summary>
    public EditPlan PlanCellEdit(string rowId, string property, string? value)
    {
        if (_hosted is { } hosted) return hosted.PlanCellEdit(rowId, property, value);
        if (!_host.ResultObjects.TryGet(rowId, out var obj))
            return EditPlan.No("That row is no longer retained; run the command again to edit it");
        try { return ObjectEditMap.Plan(obj, property, value); }
        catch (Exception ex)
        {
            ServerLog.Log($"edit plan failed: {ex.GetType().Name}");
            return EditPlan.No("The object could not be read");
        }
    }

    /// <summary>
    /// Whether a command's exit code is captured with the suffix script: always locally, and on a
    /// remote endpoint only where the language allows a script.
    /// </summary>
    private bool CapturesExitCode => _remote is null || !_remote.Endpoint.IsRestricted;

    public string? TranspileBash(string command)
    {
        if (ConnectionKind != ConnectionKind.Local)
            return null;

        return _hosted is { } hosted ? hosted.TranspileBash(command) : _host.TryTranspileBash(command);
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
        // Every reader handles a busy runspace, and one that waits to be connected has as little to say.
        if (WaitingFor is not null) throw new RunspaceBusyException();
        if (!_execGate.Wait(wait, ct))
            throw new RunspaceBusyException();
        try { return op(); }
        finally { _execGate.Release(); }
    }

    /// <summary>
    /// Warms the completion engine on this session's own runspace (a runspace host's, which has no
    /// throwaway host to warm on): only when nothing holds the runspace right now, and under its gate.
    /// Null when it was busy; else what <see cref="PowerShellHost.WarmCompletions"/> reported.
    /// </summary>
    internal object? WarmCompletionsIfIdle(TimeSpan budget)
    {
        if (_hosted is not null || IsElsewhere || _runspaceAbandoned || IsStopping || !_execGate.Wait(0)) return null;
        try { return _host.WarmCompletions(budget); }
        finally { _execGate.Release(); }
    }

    public object? GetCompletions(string input, int cursorPosition, CancellationToken cancellationToken)
        => _hosted is { } hosted ? hosted.GetCompletions(input, cursorPosition, cancellationToken) : WithRunspace(() => _host.GetCompletions(input, cursorPosition, cancellationToken), ReadWait, cancellationToken);

    /// <summary>
    /// A directory's entries as rows; <paramref name="rows"/> <see cref="ListingRows.Listing"/> leaves out of a
    /// file-system row what no listing shows (<see cref="ListingRows"/>). Trimmed here too, so a host older than
    /// <c>rows</c> is answered the same.
    /// </summary>
    public object GetChildren(string path, string? rows = null)
    {
        var children = _hosted is { } hosted ? hosted.GetChildren(path, rows) : WithRunspace(() => _host.GetChildren(path, rows == ListingRows.Listing), ReadWait);
        return rows == ListingRows.Listing ? ListingRows.Trim(children) : children;
    }

    // Created on first use and kept: it caches help per command definition, and every call runs
    // under the exec gate, so it is never used by two threads at once.
    private CommandHelpReader? _helpReader;

    /// <summary>
    /// The schema and help of the command under the caret, for the command bar's popup. A read like
    /// completions: under the gate, busy after <see cref="ReadWait"/>, each pipeline bounded.
    /// </summary>
    public CommandHelpAtCursor GetCommandHelp(string input, int cursorPosition, CancellationToken cancellationToken)
        => _hosted is { } hosted ? hosted.GetCommandHelp(input, cursorPosition, cancellationToken) : WithRunspace(() => (_helpReader ??= new CommandHelpReader(_host.GetRunspace()))
            .Read(input, cursorPosition, cancellationToken), ReadWait, cancellationToken);

    /// <summary>
    /// What a command line does, stage by stage (<see cref="BeagleTerm.PowerShell.Assist.CommandExplainer"/>): parsed
    /// and bound, never run. A read like help: under the gate with the runspace as the thread's default.
    /// </summary>
    public BeagleTerm.PowerShell.Assist.CommandExplanation ExplainLine(string line, CancellationToken cancellationToken)
        => _hosted is { } hosted ? hosted.ExplainLine(line, cancellationToken) : WithRunspace(() =>
        {
            using var _ = new BeagleTerm.PowerShell.DefaultRunspaceScope(_host.GetRunspace());
            return BeagleTerm.PowerShell.Assist.CommandExplainer.Explain(line,
                _helpReader ??= new CommandHelpReader(_host.GetRunspace()), cancellationToken);
        }, ReadWait, cancellationToken);

    // ---- parameter forms ------------------------------------------------------------------------

    private BeagleTerm.PowerShell.Forms.CommandFormReader? _formReader;
    private readonly object _formsLock = new();
    // The last forms read, by command name: building a line is answered from the schema the form shows.
    private readonly Dictionary<string, BeagleTerm.PowerShell.Forms.CommandFormSchema> _forms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _formOrder = new();
    private const int MaxForms = 32;

    /// <summary>
    /// The form of a command (<see cref="BeagleTerm.PowerShell.Forms.CommandFormReader"/>): a read like help, under
    /// the gate, busy after <see cref="ReadWait"/>. Kept for <see cref="BuildCommandLine"/>.
    /// </summary>
    public BeagleTerm.PowerShell.Forms.CommandFormSchema? ReadCommandForm(string name, IReadOnlyList<string>? positional,
        CancellationToken cancellationToken)
    {
        // A hosted session's forms are read and kept in the host, which also builds their lines.
        if (_hosted is { } hosted) return hosted.ReadCommandForm(name, positional, cancellationToken);
        var schema = WithRunspace(() => (_formReader ??= new BeagleTerm.PowerShell.Forms.CommandFormReader(_host.GetRunspace()))
            .Read(name, positional, cancellationToken), ReadWait, cancellationToken);
        if (schema is null) return null;
        lock (_formsLock)
        {
            if (!_forms.ContainsKey(name)) _formOrder.Enqueue(name);
            _forms[name] = schema;
            while (_formOrder.Count > MaxForms) _forms.Remove(_formOrder.Dequeue());
        }
        return schema;
    }

    /// <summary>
    /// The form of the first command in a typed <paramref name="line"/>, with the values that line gives its
    /// parameters (<see cref="BeagleTerm.PowerShell.Forms.CommandLineValues"/>): "Form" on a line opens prefilled.
    /// </summary>
    public (BeagleTerm.PowerShell.Forms.CommandFormSchema? Form, Dictionary<string, object?> Values, bool FromSelection) ReadCommandFormForLine(
        string line, CancellationToken cancellationToken)
    {
        if (_hosted is { } hosted) return hosted.ReadCommandFormForLine(line, cancellationToken);
        var parsed = WithRunspace(() =>
        {
            using var _ = new BeagleTerm.PowerShell.DefaultRunspaceScope(_host.GetRunspace());
            return BeagleTerm.PowerShell.Forms.CommandLineValues.Parse(line);
        }, ReadWait, cancellationToken);
        if (parsed is null) return (null, new(), false);
        var form = ReadCommandForm(parsed.Command, null, cancellationToken);
        return (form, BeagleTerm.PowerShell.Forms.CommandLineValues.ValuesFor(form, parsed), parsed.FromSelection);
    }

    /// <summary>The command line a form's values mean, from the form last read for <paramref name="name"/>; null when none was.</summary>
    public BeagleTerm.PowerShell.Forms.FormBuild? BuildCommandLine(string name, string? setName,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement> values)
    {
        if (_hosted is { } hosted) return hosted.BuildCommandLine(name, setName, values);
        BeagleTerm.PowerShell.Forms.CommandFormSchema? schema;
        lock (_formsLock) _forms.TryGetValue(name, out schema);
        return schema is null ? null : BeagleTerm.PowerShell.Forms.CommandLineBuilder.Build(schema, setName, values);
    }

    /// <summary>
    /// A variable of THIS session's runspace, read under the gate so it is never read mid-pipeline.
    /// The CLI's <c>bt var</c> used to read the GUI's own companion runspace, which never saw what
    /// <c>bt exec</c> had just set here.
    /// </summary>
    public object? GetVariableValue(string name) =>
        _hosted is { } hosted ? hosted.GetVariableValue(name) : WithRunspace(() => _host.GetVariable(name), ReadWait);

    /// <summary>The widget/object registry of this session (a snapshot; needs no gate).</summary>
    public IReadOnlyDictionary<string, ObjectData> GetScreenObjects() =>
        _hosted is { } hosted ? hosted.GetScreenObjects() : _host.GetScreenObjects();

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
        RefuseWithoutShell();
        if (ConnectionKind is not (ConnectionKind.Local or ConnectionKind.PsRemote))
        {
            throw new InvalidOperationException(
                $"Cannot execute PowerShell commands on a {ConnectionKind} session.");
        }
        RefuseWhileWaiting();

        if (_runspaceAbandoned) throw new InvalidOperationException(RunspaceAbandonedMessage);
        if (!await _execGate.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
            throw new RunspaceBusyException();
        try
        {
            if (IsStopping) throw new InvalidOperationException(StoppingMessage);
            if (_hosted is { } hosted)
                // The daemon's gate is held, so the host's is free: its own wait never says busy.
                await hosted.RunInternalAsync(script, onOutput, onError, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            else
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
        => _remote is { } remote ? RouteThere(remote, command)
            : _mosh is not null ? RouteOverMosh(command)
            : _hosted is { } hosted ? hosted.ResolveCommandForPty(command, ct)
            : WithRunspace(() => CommandAliasResolver.ResolveForPty(command, _host.GetRunspace(), LaunchContextFor(null)),
            TimeSpan.FromSeconds(30), ct);

    private volatile SessionCommandAliases _commandAliases = SessionCommandAliases.None;

    /// <summary>
    /// This session's aliases, for matching a typed line against the enhanced-command rules. Never waits: while a
    /// command holds the runspace the answer is the table last read, because a hint or a line queued behind a build
    /// must not wait for the build.
    /// </summary>
    internal SessionCommandAliases CommandAliases(CancellationToken ct = default)
    {
        if (ConnectionKind != ConnectionKind.Local) return SessionCommandAliases.None;
        try
        {
            _commandAliases = _hosted is { } hosted
                ? hosted.CommandAliases(ct)
                : WithRunspace(() => SessionCommandAliases.Read(_host.GetRunspace()), TimeSpan.Zero, ct);
        }
        catch (RunspaceBusyException) { /* the table last read stands */ }
        return _commandAliases;
    }

    /// <summary>
    /// The argv a terminal starts for <paramref name="command"/> in this session (aliases, wrapper
    /// functions, then bash word expansion against <paramref name="cwdOverride"/> or the session's
    /// directory). A command holding the runspace past a short wait leaves only the word expansion:
    /// <c>/x</c> typed beside a running build must not wait for it.
    /// </summary>
    public IReadOnlyList<string>? ResolveLaunch(string command, string? cwdOverride, CancellationToken ct = default)
    {
        // This computer's variables, home and folders say nothing about a line for another one: the words stand as typed.
        if (IsElsewhere) return null;
        if (_hosted is { } hosted)
        {
            // The host falls back to word expansion alone when its runspace is busy, as below.
            try { return hosted.ResolveLaunch(command, cwdOverride, ct); }
            catch (RunspaceBusyException) { return CommandAliasResolver.ResolveLaunch(command, null, LaunchContextFor(cwdOverride)); }
        }
        var ctx = LaunchContextFor(cwdOverride);
        try
        {
            return WithRunspace(() => CommandAliasResolver.ResolveLaunch(command, _host.GetRunspace(), ctx), ReadWait, ct);
        }
        catch (RunspaceBusyException)
        {
            return CommandAliasResolver.ResolveLaunch(command, null, ctx);
        }
    }

    /// <summary>What a command line's words expand against: this session's variables, home and directory.</summary>
    internal LaunchContext LaunchContextFor(string? cwdOverride)
    {
        Func<string, string?> get = _env is not null ? _env.Get : GetEnvironmentVariables().GetValueOrDefault;
        var home = get("HOME")
            ?? (OperatingSystem.IsWindows() ? get("USERPROFILE") : null)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new LaunchContext(get, cwdOverride ?? Cwd, string.IsNullOrEmpty(home) ? null : home);
    }

    /// <summary>
    /// The raw runspace. Callers must hold no expectation that it is idle; prefer a method on
    /// this class that takes the gate.
    /// </summary>
    public System.Management.Automation.Runspaces.Runspace GetRunspace() =>
        _hosted is null ? _host.GetRunspace() : throw new InvalidOperationException("This session's runspace runs in a runspace host");

    /// <summary>
    /// This session's environment: the one store its Env: drive, the environment panel, the
    /// native commands its runspace starts and the processes spawned for it all share.
    /// </summary>
    internal SessionEnvironment Env => _env;

    /// <summary>
    /// The session server's own executable, which a native command run in the runspace is routed
    /// through on Windows so it starts with this session's environment
    /// (<see cref="SessionEnvironmentCommandBinder"/>). The daemon may be running as
    /// <c>dotnet BeagleTerm.SessionServer.dll</c>, so this is the apphost beside the assembly, not
    /// necessarily the current process. Null when there is none: such commands then inherit the
    /// daemon's environment.
    /// </summary>
    private static string? NativeLauncherPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var path = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.exe");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Every environment variable this session sees. Read from the session's store, never from the
    /// runspace — so the panel answers while a command is running, and answers what that command's
    /// <c>$env:</c> sees.
    /// </summary>
    public Dictionary<string, string> GetEnvironmentVariables() => _hosted is { } hosted ? hosted.GetEnvironmentVariables() : _env.Snapshot();

    /// <summary>One variable as this session sees it (its store over the process environment), or null.</summary>
    public string? GetEnvironmentValue(string name) => _hosted is { } hosted ? hosted.GetEnvironmentValue(name) : _env.Get(name);

    /// <summary>
    /// The session's own variables (its values over the process environment, without removals).
    /// For callers that already hold the process environment and only need what this session set
    /// on top of it.
    /// </summary>
    public Dictionary<string, string> GetEnvironmentOverlay() => _hosted is { } hosted ? hosted.GetEnvironmentOverlay() : _env.GetOverrides();

    /// <summary>
    /// Sets an environment variable in this session — the same store <c>$env:</c> writes, so the
    /// next command sees it — and never in the process environment, which every other session in
    /// this daemon shares. An empty value removes the variable, as <c>$env:X = ''</c> does.
    /// False for a name that cannot be a variable name.
    /// </summary>
    public bool SetEnvironmentVariable(string name, string value)
    {
        if (!SessionEnvironment.IsValidName(name))
            return false;

        if (_hosted is { } hosted) return hosted.SetEnvironmentVariable(name, value);
        _env.Set(name, value);
        return true;
    }

    /// <summary>
    /// Removes an environment variable from this session (a tombstone over the process value, which
    /// is left alone for every other session). False for a name that cannot be a variable name.
    /// </summary>
    public bool DeleteEnvironmentVariable(string name)
    {
        if (!SessionEnvironment.IsValidName(name))
            return false;

        if (_hosted is { } hosted) return hosted.DeleteEnvironmentVariable(name);
        _env.Remove(name);
        return true;
    }

    /// <summary>
    /// Returns environment info for the session: user, hostname, cwd, home, platform, etc.
    /// </summary>
    public SessionEnvironmentInfo GetEnvironmentInfo()
    {
        if (_remote is { } remote)
        {
            // The far side's identity, read once at open: the prompt and status bar show where the
            // commands actually run, not the machine that relays them.
            var e = remote.Endpoint;
            return new SessionEnvironmentInfo
            {
                User = e.User,
                Hostname = e.Computer,
                Cwd = Cwd,
                Home = e.Home,
                Platform = e.Platform,
                PsVersion = e.PsVersion ?? PsVersionFallback,
                LoginShell = ShellConfig.LoginShell,
                ShellVersion = ShellConfig.ShellVersion
            };
        }
        if (_mosh is { } there) return EnvironmentOverMosh(there);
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
        if (_hosted is { } hosted) return hosted.Info.PsVersion;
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

    /// <summary>Test seam: runs before every read of the runspace's location (in-process runspace only).</summary>
    internal Action? BeforeLocationReadForTest { set => _host.BeforeLocationReadForTest = value; }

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

    private long? _keptForWindowSince;

    /// <summary>The clock <see cref="PtyOutputPump.WindowReturnLimit"/> is measured on here. Settable for tests.</summary>
    internal TimeProvider ReturnClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// The user's window held this session in the daemon it came from (a live upgrade): until a client attaches, for
    /// <see cref="PtyOutputPump.WindowReturnLimit"/> at most, it is guarded as that window's, as its terminals are.
    /// </summary>
    internal void KeepForWindow()
    {
        lock (_ownerLock) if (DisconnectedAt is not null) _keptForWindowSince = ReturnClock.GetTimestamp();
    }

    /// <summary>
    /// Whom <see cref="OwnershipGuard"/> asks about: the attached client, <see cref="OwnershipGuard.ReturningWindow"/> while it is
    /// kept for the window (<see cref="KeepForWindow"/>), else null.
    /// </summary>
    internal string? GuardedBy
    {
        get
        {
            lock (_ownerLock)
                return DisconnectedAt is null ? ClientId
                    : _keptForWindowSince is { } since && ReturnClock.GetElapsedTime(since) < PtyOutputPump.WindowReturnLimit
                        ? OwnershipGuard.ReturningWindow : null;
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
            _keptForWindowSince = null;
            KeptAbandonedLoggedAt = null; // a future "kept abandoned" is news again
            ReleaseWhenIdle = false; // claimed again: no longer awaiting its end (stop rule)
            return true;
        }
    }

    /// <summary>
    /// A client is about to use this session manager and does not become its holder (the session every CLI start shares):
    /// claimed as <see cref="Reattach"/> claims it, with nobody attached, and detached since now.
    /// </summary>
    public void RenewUnheld()
    {
        lock (_processAdmission)
        lock (_ownerLock)
        {
            if (_stopping) throw new InvalidOperationException(StoppingMessage);
            MarkDisconnected();
            KeptAbandonedLoggedAt = null;
            ReleaseWhenIdle = false;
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
            try
            {
                if (_hosted is { } hosted)
                    return !hosted.IsLost && hosted.ListJobs().Any(j => j.State == nameof(BeagleJobState.Running));
                return _jobManager.GetJobs(BeagleJobState.Running).Count > 0;
            }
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
        || HasRunningJobs || SpawnsInFlight > 0 || !_restingChats.IsEmpty;

    /// <summary>
    /// Chats of this manager the daemon stopped and starts again on their next message
    /// (docs/design/chat-threads.md §4.3). Nothing of them runs, but only this manager can start them.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _restingChats = new();

    internal void SetResting(string processId, bool resting)
    {
        if (resting) _restingChats[processId] = 0;
        else _restingChats.TryRemove(processId, out _);
    }

    /// <summary>
    /// Whether the manager's own shell has work in it: a command executing or queued on the
    /// runspace, or a running job. The stop rule keeps such a shell unless the caller names it.
    /// </summary>
    public bool HasLiveShellWork => IsExecuting || !ExecQueue.IsIdle || HasRunningJobs;

    /// <summary>
    /// Process spawns admitted and not yet finished (published or failed). A split racing a stop
    /// is live work the stop's caller could not have named (it has no id yet).
    /// </summary>
    public int SpawnsInFlight => Volatile.Read(ref _spawnsInFlight);
    private int _spawnsInFlight;

    /// <summary>
    /// Closes admission (as <see cref="StopAsync"/> does first) unless a spawn is in flight, in
    /// one step under the admission lock, so the stop rule's "nothing unnamed is live" verdict
    /// cannot be overtaken by a spawn admitted between the verdict and the stop.
    /// </summary>
    /// <param name="keeps">
    /// A live process this one answers true for keeps the session too. Asked in the same step: a process the caller
    /// looked for before can have finished starting since, and is in flight no longer.
    /// </param>
    internal bool TryCloseAdmissionUnlessSpawning(Func<ManagedProcess, bool> keeps)
    {
        lock (_processAdmission)
        {
            if (_spawnsInFlight > 0) return false;
            if (_processes.Values.Any(p => p.Model.State != ProcessModelState.Exited && keeps(p))) return false;
            _stopping = true;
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
                ExitCode = managed.ExitCodeKnown || managed.NeverRan ? managed.Model.ExitCode : null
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
    /// <summary>The environment variable a spawned process finds its own daemon process id in.</summary>
    internal const string ProcessIdEnvVar = "BEAGLE_PROCESS_ID";

    /// <summary>
    /// The bash a PTY program is parented by, or null for a direct launch. A seam: tests that
    /// fake the PTY provider must not have their command lines rewritten by the host they run on.
    /// </summary>
    internal Func<string?> JobControlBash { get; set; } = () => JobControlParent.FindBash();

    /// <summary>This host's Windows side (a seam for tests, like <see cref="JobControlBash"/>).</summary>
    internal WindowsShellHost WindowsHost { get; set; } = WindowsShellHost.Current;

    /// <summary>An id for a process that is about to be started, for a caller that records it first (<see cref="TileStarts"/>).</summary>
    internal static string NewProcessId() => Guid.NewGuid().ToString("N");

    public async Task<ManagedProcess> SpawnProcessAsync(
        string command, string[]? args, int cols, int rows,
        Action<string, string, int>? onExited,
        CancellationToken cancellationToken = default,
        bool usePty = true,
        string? cwdOverride = null,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        string? tmuxPane = null,
        bool jobControl = true,
        string? processId = null,
        bool continueChat = false,
        CellPixelSize? cell = null,
        LifetimeOwner? owner = null)
    {
        // A terminal for a remote session would start on THIS computer: refuse, naming the way to
        // run it on the host (PsRemoteTerminalPolicy). One on the host is StartRemoteTerminalAsync's, for a caller that asks for that.
        if (_remote is not null)
            throw new BeagleTerm.PowerShell.Remoting.PsRemoteException(
                BeagleTerm.PowerShell.Remoting.PsRemoteFailure.Unsupported,
                BeagleTerm.PowerShell.Remoting.PsRemoteTerminalPolicy.RefusalFor(
                    string.Join(' ', [command, .. args ?? []]), _remote.Config.HostLabel, explicitTerminal: true,
                    _remote.TerminalBlock)!);

        if (_mosh is { } mosh) throw new RemoteTerminals.RemoteTerminalRefusedException("OnlyHere", mosh.HostWorkRefusal!);

        // Counted from admission to the end, under the admission lock, so the stop rule sees it
        // (TryCloseAdmissionUnlessSpawning) for the whole time the child may come to exist.
        lock (_processAdmission)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0)
                throw new InvalidOperationException(StoppingMessage);
            _spawnsInFlight++;
        }
        try
        {
            return await SpawnProcessAdmittedAsync(command, args, cols, rows, onExited, cancellationToken,
                usePty, cwdOverride, extraEnv, tmuxPane, jobControl, processId ?? NewProcessId(), continueChat, cell, owner);
        }
        finally { lock (_processAdmission) _spawnsInFlight--; }
    }

    private async Task<ManagedProcess> SpawnProcessAdmittedAsync(
        string command, string[]? args, int cols, int rows,
        Action<string, string, int>? onExited,
        CancellationToken cancellationToken,
        bool usePty,
        string? cwdOverride,
        IReadOnlyDictionary<string, string>? extraEnv,
        string? tmuxPane,
        bool jobControl,
        string processId,
        bool continueChat,
        CellPixelSize? cell,
        LifetimeOwner? owner)
    {
        await _processGate.WaitAsync(cancellationToken);
        ManagedProcess? managed = null;
        IPtyConnection? ptyConnection = null;
        string? startingId = null;
        var recorded = false;
        try
        {
            lock (_processAdmission)
            {
                if (_stopping || Volatile.Read(ref _disposed) != 0)
                    throw new InvalidOperationException(StoppingMessage);
            }
            await RetryOrphanCleanupAsync();
            // The session's cwd unless the spawner named one (a task in its own worktree). Validated by
            // the caller; this is a location, not a containment boundary, like every file.* path.
            var cwd = cwdOverride ?? Cwd;
            var agentName = Secrets.AgentStart.Agent(command, args);
            var agent = agentName is not null;
            var env = BuildProcessEnvironment(cols, rows, autoSecrets: usePty, agent: agent, terminal: usePty);
            // Lets an agent's own hook say "I am waiting for you" without guessing which process it is
            // (bctl activity report). Set after the session's overlay so a user variable cannot shadow it.
            if (extraEnv is not null)
                foreach (var (k, v) in extraEnv) env[k] = v;
            var account = extraEnv?.GetValueOrDefault(ClaudeConversationAccount.Variable)
                ?? (Transcripts is { } kept ? await ClaudeConversationAccount.OfAsync(kept, [command, .. args ?? []], cancellationToken) : null);
            if (account is not null) ClaudeConversationAccount.Apply(env, account);
            // A tmux pane to any program that asks (FakeTmuxEnvironment): after the spawner's
            // variables, before the command's own `env` prefix, which may still opt out.
            if (tmuxPane is not null)
                FakeTmuxEnvironment.Apply(env, SnapshotEnvironmentOverlay(), tmuxPane);
            // `env NAME=value prog` becomes prog with those variables, on every host (Windows has
            // no env executable). Before the process id, which a user assignment must not shadow.
            var (program, programArgs) = SpawnCommandResolver.ApplyEnvPrefix(command, args, env);
            if (agentName == "claude") ClaudeAccountMount.ThrowIfMissing(command, env, cwd);
            env[ProcessIdEnvVar] = processId;
            // Where anything started from this terminal came from: BEAGLE_ORIGIN, and the same as a tman label
            // (docs/features/provenance.md). Replaces an inherited TMAN_LABELS, which describes someone else.
            Provenance.OriginStamp.Apply((k, v) => env[k] = v, processId);
            // The secret that proves it (CallerIdentity): the id alone is public.
            env[ProcessTokens.EnvVar] = ProcessTokens.IssueForStart(processId);
            startingId = processId;
            // The open Program Question / Edit protocol: endpoint, this terminal's own token, the helper.
            PtyEnvironment.ApplyProgramQuestion(env, processId);
            // OSC 7577 (program resume): a fresh per-terminal token, only where owners can be verified
            // and the record can be kept. Never one inherited or named by anyone else.
            env.Remove(Osc7577.TokenEnvVar);
            ProgramResumeTracker? resume = null;
            ProgramResumeTracker? claudeResume = null;
            string[] spawnArgv = [program, .. (programArgs ?? Array.Empty<string>())];
            if (Transcripts is { } resumeStore && ResumePolicy.Allowed)
            {
                void Save(ResumeCommand? c)
                {
                    ProgramResumeStore.Save(resumeStore, processId, c);
                    ClaudeConversationAccount.Keep(resumeStore, c, account);
                }
                Func<bool> stopping = () => resumeStore.DaemonStopping;
                if (usePty && ResumeInspector.Supported)
                {
                    resume = new ProgramResumeTracker(Osc7577.NewToken(), ResumeInspector, Save, daemonStopping: stopping);
                    env[Osc7577.TokenEnvVar] = resume.Token;
                }
                if (usePty)
                {
                    // A terminal whose argv already names its conversation (`claude --resume <id>`):
                    // BeagleTerm can say how it resumes before claude says anything. A report from
                    // the program (the SessionStart hook) replaces it.
                    if (ClaudeResumeArgv.ForNamedSession(spawnArgv, cwd) is { } named)
                    {
                        resume ??= ProgramResumeTracker.SynthesisOnly(Save, stopping);
                        resume.Synthesize(named);
                    }
                }
                else if (ClaudeResumeArgv.IsClaude(program))
                {
                    // A /claude chat: its record is built from the CLI's init line (BindClaudeResume).
                    claudeResume = ProgramResumeTracker.SynthesisOnly(Save, stopping);
                }
            }
            // A Windows shell on a WSL host (docs/features/windows-shells.md): found, checked and given its
            // folder now, on every start, a restart's included. Nothing of this terminal's crosses into Windows.
            WindowsShellLaunch? windows = null;
            if (WindowsShellCommand.Is(program))
            {
                windows = await WindowsHost.ResolveAsync(program, programArgs, cwd, cancellationToken);
                WindowsShellHost.ApplyEnvironment(env, windows.InteropSocket);
                (program, programArgs, cwd) = (windows.Executable, windows.Args, windows.Cwd);
            }
            SpawnCommandResolver.ThrowIfFolderIsGone(command, cwd);
            (var resolvedCommand, var resolvedArgs) = AiCliOverride.Resolve(program, programArgs);
            // A bare name is found the way the user's shell would find it (~/.bashrc PATH
            // entries the non-interactive daemon never inherited) — see SpawnCommandResolver.
            // `env` carries this session's own PATH (SessionEnvironment overlay), which is
            // searched first, so a directory the user added with $env:PATH is honoured.
            var executable = SpawnCommandResolver.Resolve(resolvedCommand, env, Log, cwd);
            // The person's own PowerShell prompt gets the tbl command (PromptTable); an operation and a Windows shell started
            // from WSL do not. The recorded command and args stay as asked, so a restart decides again.
            if (usePty && jobControl && windows is null) resolvedArgs = PromptTable.Apply(executable, resolvedArgs);
            // E2E only: a shell starts without the box's profile or rc files (MinimalShells). After
            // resolution, so a full path is recognised; the recorded command and args stay as asked.
            (executable, resolvedArgs) = MinimalShellPolicy.Apply(executable, resolvedArgs);

            // A terminal program gets a job-control parent where the host has one, so Ctrl+Z
            // suspends it instead of being discarded (JobControlParent). Decided after resolution,
            // so a missing program is still refused by name before anything starts.
            // Not for a headless operation (jobControl: false, `bctl op start`). Under the parent a
            // stop of the job is honoured and the parent then stops ITSELF until process.resume — which
            // nobody sends to an operation, so the whole tree sits in state T (a fleet build did, for
            // fifty minutes). Launched directly, the program's group is orphaned and the stop is discarded.
            // Nor for a Windows shell: Ctrl+Z is that shell's own key, and nothing on this side can be suspended.
            var jobParent = usePty && jobControl && windows is null ? JobControlBash() : null;

            RecordTerminal(processId, owner, cwd, Leftovers.LeftoverRules.UntilOf(env.GetValueOrDefault(Leftovers.LeftoverRules.UntilVar)));
            recorded = true;
            try
            {
                if (usePty)
                {
                    SpawnCommandResolver.ThrowIfUnresolvedForPty(executable);
                    var (app, commandLine) = jobParent is null
                        ? (executable, resolvedArgs)
                        : JobControlParent.Wrap(jobParent, executable, resolvedArgs, env);
                    var (xPixels, yPixels) = cell?.PixelsFor(cols, rows) ?? default;
                    ptyConnection = await SpawnPtyAsync(new SizedPtyOptions
                    {
                        XPixels = xPixels,
                        YPixels = yPixels,
                        App = app,
                        CommandLine = commandLine,
                        Cols = cols,
                        Rows = rows,
                        Cwd = cwd,
                        Name = $"beagle-process-{processId[..Math.Min(8, processId.Length)]}",
                        Environment = env,
                        InheritEnvironment = false, // env is all of it: what PtyEnvironment left out must not come back
                    }, cancellationToken);
                }
                else
                {
                    ptyConnection = await SpawnPipesAsync(executable, resolvedArgs, cwd, env, cancellationToken);
                }
            }
            catch (Exception ex) when (SpawnCommandResolver.TranslateStartFailure(ex, executable) is
                ExecutableNotFoundException notFound)
            {
                throw notFound;
            }
            _unpublishedConnections.Add(ptyConnection);
            // Track the connection before even constructing its wrapper: a property/constructor
            // failure must not lose the child that the provider already started.

            var model = new ProcessModel
            {
                Id = processId,
                SessionManagerId = Id,
                Pid = ptyConnection.Pid,
                Kind = ProcessKind.Pty,
                Command = command,
                Args = args?.ToArray() ?? [],
                Name = Path.GetFileName(program),
                Cols = cols,
                Rows = rows,
                StartedAt = DateTime.UtcNow
            };
            managed = new ManagedProcess(model, ptyConnection, onExited, hasScreen: usePty)
            {
                UnderJobParent = jobParent is not null,
                AgentShims = usePty ? AgentPluginEnvironment.ShimmedIn(env) : [],
                ShellTitle = windows?.Title,
                OpeningQuery = windows is not null && usePty ? new OpeningCursorQuery() : null,
                SecretsWithheld = usePty && agent ? Secrets.SecretUsage.WithheldNamesNow(environment: env) : [],
            };
            if (resume is not null) managed.BindResume(resume);
            if (claudeResume is not null) managed.BindClaudeResume(claudeResume, spawnArgv, cwd);
            // The screen's image measure, and the PTY's pixel size where it could not be set before the program ran.
            if (usePty && cell is { } size) managed.ApplyCellSize(size);
            managed.KeepsResumeOnExit = continueChat;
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
                    }, continueChat);
                if (!_processes.TryAdd(processId, managed))
                    throw new InvalidOperationException("Failed to register process");
                _unpublishedProcesses.Remove(managed);
            }
            return managed;
        }
        catch (Exception spawnError)
        {
            // Never listed, so never retired: its token ends here.
            if (startingId is not null) ProcessTokens.Revoke(startingId);
            // One that did start, or may have, keeps its record.
            if (spawnError is PtyHost.PtyHostSpawnUnsureException) Lifetimes?.NoteUnsure(Thing.Terminal(processId));
            else if (recorded && ptyConnection is null) Lifetimes?.Forget(Thing.Terminal(processId));
            if (ptyConnection is not null)
            {
                try
                {
                    if (managed is not null)
                    {
                        await managed.StopAsync(CancellationToken.None);
                        // A chat started again already has a conversation on disk, which a failed start must not take.
                        if (!continueChat) managed.DeleteTranscript();
                        managed.Dispose();
                        _unpublishedProcesses.Remove(managed);
                    }
                    else
                    {
                        await ManagedProcess.StopConnectionAsync(ptyConnection, CancellationToken.None);
                        ptyConnection.Dispose();
                        _unpublishedConnections.Remove(ptyConnection);
                    }
                    Lifetimes?.Forget(Thing.Terminal(processId));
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
    /// A read-only terminal (docs/features/readonly-terminals.md): a process entry with a screen and no
    /// child, fed by the client that asked for it (<see cref="FeedConnection"/>). Published in this
    /// manager's process map like any terminal, so it is listed, attached, reaped and disposed by the same
    /// paths; nothing is started, so it takes neither the spawn gate nor an environment.
    /// </summary>
    /// <param name="command">What it reads as in a listing (its program name); never run.</param>
    public ManagedProcess CreateFeedProcess(string command, int cols, int rows, Action<string, string, int>? onExited)
    {
        var processId = Guid.NewGuid().ToString("N");
        var model = new ProcessModel
        {
            Id = processId,
            SessionManagerId = Id,
            Pid = null,
            Kind = ProcessKind.Pty,
            Command = command,
            Args = [],
            Name = command,
            Cols = cols,
            Rows = rows,
            StartedAt = DateTime.UtcNow
        };
        var managed = new ManagedProcess(model, new FeedConnection(), onExited, hasScreen: true);
        lock (_processAdmission)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0 || !_processes.TryAdd(processId, managed))
            {
                managed.Dispose();
                throw new InvalidOperationException(StoppingMessage);
            }
        }
        return managed;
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
        // A try in progress holds the exec gate this stop needs.
        _recovery?.Cancel();
        try
        {
            await _processGate.WaitAsync(ct);
            try
            {
                if (_workStopped) return;
                if (!_runspaceAbandoned)
                {
                    Cancel();
                    if (await _execGate.WaitAsync(StopExecGateTimeout, ct))
                    {
                        try
                        {
                            foreach (var child in _processes.Values.Concat(_unpublishedProcesses))
                                await child.StopAsync(ct);
                            foreach (var connection in _unpublishedConnections)
                                await ManagedProcess.StopConnectionAsync(connection, ct);
                            // The user's own stop ends a remote session on the server too.
                            if (_hosted is { } hosted) await hosted.StopAsync().ConfigureAwait(false);
                            else
                            {
                                DropFirstTerminal();
                                if (_remote is not null) _remote.Dispose();
                                else _host.Dispose();
                                _jobManager.Dispose();
                            }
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
            // The recovery this stop cancelled; one that the user had stopped stays so.
            if (RemoteRecoveryPhase != PsRemote.RemoteLinkPhase.Stopped) RetryRemoteIfDown();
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
        if (_hosted is { } hosted)
        {
            // A host is a process: ending it takes the stuck pipeline with it, and leaks nothing.
            DisposeStep("abandoned runspace host", hosted.Kill);
            return;
        }
        _ = Task.Factory.StartNew(() =>
        {
            DisposeStep("abandoned host", _host.Dispose);
            DisposeStep("abandoned jobs", _jobManager.Dispose);
            Log("the abandoned runspace has finally been disposed");
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Deletes the transcripts of the processes <paramref name="named"/> selects — only what the
    /// stop's caller named (or all, for <c>allProcesses</c>): an exited <c>/claude</c> chat's
    /// transcript is core data another surface may still reopen.
    /// </summary>
    internal async Task DeleteProcessTranscriptsAsync(Func<string, bool> named, CancellationToken ct)
    {
        foreach (var child in _processes.Values.Concat(_unpublishedProcesses).ToList())
            if (named(child.Model.Id)) await child.DeleteTranscriptAsync(ct);
    }

    /// <summary>
    /// Lets go of an exited chat whose id is about to run again: its transcript and resume record stay. False when
    /// the process has not ended.
    /// </summary>
    internal bool ReleaseExited(ManagedProcess managed)
    {
        if (!managed.ExitSettled.IsCompleted) return false;
        _processes.TryRemove(new KeyValuePair<string, ManagedProcess>(managed.Id, managed));
        managed.Dispose();
        return true;
    }

    /// <summary>A live upgrade moved this process to another daemon: drop it without stopping it.</summary>
    internal void ForgetHandedOver(string processId) => _processes.TryRemove(processId, out _);

    /// <summary>
    /// A live upgrade handed this rebuilt manager a process its predecessor owned
    /// (docs/design/live-upgrade.md): from here it is stopped, listed and disposed like one it spawned.
    /// False when the manager is stopping — the caller leaves it in the daemon's index, still served.
    /// </summary>
    internal bool AdoptHandedOver(ManagedProcess managed)
    {
        lock (_processAdmission)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0) return false;
            return _processes.TryAdd(managed.Id, managed);
        }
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
    /// The reaping policy over the process map directly, so it is unit-testable without a
    /// PowerShell runspace: the shared <see cref="ExitedPtyRetention.Reap{T}"/>, with "exited" as
    /// <c>ManagedProcess</c> spells it (see its <c>ExitFinalisedAt</c>). What stays here is this
    /// id-space's own guard — a stopping manager is not reaped (see the instance overload).
    /// </summary>
    internal static int ReapExitedProcesses(
        ConcurrentDictionary<string, ManagedProcess> processes, DateTime cutoff)
        => ExitedPtyRetention.Reap(processes, cutoff);

    /// <summary>
    /// Builds the environment for a spawned process. Inherits the server's
    /// process env, overlays the session manager's env variables, and sets
    /// terminal-specific vars.
    /// </summary>
    private Dictionary<string, string> BuildProcessEnvironment(int cols, int rows, bool autoSecrets = true, bool agent = false, bool terminal = true) =>
        // From the session's store, never the runspace: a spawn must not fail because a command
        // is running, and the store is exactly what that command's $env: sees. A pipes process (an
        // agent) gets no `auto` secrets; one named in process.spawn {secrets} still reaches it.
        PtyEnvironment.Build(cols, rows, SnapshotEnvironmentOverlay(), autoSecrets: autoSecrets, agent: agent,
            claudeTui: ClaudeTuiSetting, terminal: terminal);

    /// <summary>Whether a Claude started in a terminal of this session now would report its hooks (<see cref="AgentPluginEnvironment"/>).</summary>
    internal bool GivesAgentPlugin => AgentPluginEnvironment.IsIn(BuildProcessEnvironment(80, 24, autoSecrets: false), ServerImage.ToolDirectory);

    /// <summary>
    /// The window's choice of Claude Code renderer for this session's terminals (Settings &gt; Shell,
    /// <c>sm.connect {claudeTui}</c>): <c>fullscreen</c>, <c>classic</c> or <c>off</c>, or null when
    /// the connecting client sent none. Updated on every connect that sends it, so a reload carries a
    /// changed setting to the terminals opened after it (ClaudeRendererEnvironment).
    /// </summary>
    internal string? ClaudeTuiSetting
    {
        get => Volatile.Read(ref _claudeTuiSetting);
        set => Volatile.Write(ref _claudeTuiSetting, value);
    }
    private string? _claudeTuiSetting;

    /// <summary>The window's default for messages that look like separate work (<c>sm.connect {claudeThreads}</c>): <see cref="ThreadJudgeModes"/>, or null when it sent none.</summary>
    internal string? ClaudeThreadsSetting
    {
        get => Volatile.Read(ref _claudeThreadsSetting);
        set => Volatile.Write(ref _claudeThreadsSetting, value);
    }
    private string? _claudeThreadsSetting;

    /// <summary>
    /// A copy of this session's own variables, deletion tombstones (null) included — what
    /// <see cref="PtyEnvironment.Build"/> layers over the inherited environment for every PTY this
    /// session owns, in either id-space (<c>process.spawn</c> and <c>session.create</c>).
    /// </summary>
    internal IReadOnlyDictionary<string, string?> SnapshotEnvironmentOverlay() =>
        _hosted is { } hosted ? hosted.SnapshotEnvironmentOverlay() : _env.SnapshotOverlay();

    /// <summary>The terminal this session's programs run on while a command needs one (ps-bash's host terminal).</summary>
    internal SessionHostTerminal HostTerminal { get; } = new();

    /// <summary>
    /// Publishes <paramref name="terminal"/> - a command's terminal (<see cref="SessionHostTerminal"/>) - as a PTY process
    /// of this session, already reading: its programs must never block on a full terminal because no client has attached
    /// yet, and a client that attaches is painted the current screen. Null when the session is stopping.
    /// </summary>
    internal ManagedProcess? AdoptCommandTerminal(CommandTerminal terminal, string command,
        Action<string, string, int>? onExited)
    {
        var processId = Guid.NewGuid().ToString("N");
        var (cols, rows) = HostTerminal.InitialSize;
        var model = new ProcessModel
        {
            Id = processId,
            SessionManagerId = Id,
            Pid = terminal.Pid,
            Kind = ProcessKind.Pty,
            Command = command,
            Name = command.Split(' ', 2)[0],
            Cols = cols,
            Rows = rows,
            StartedAt = DateTime.UtcNow
        };
        var managed = new ManagedProcess(model, terminal, onExited, hasScreen: true);
        lock (_processAdmission)
        {
            if (_stopping || Volatile.Read(ref _disposed) != 0 || !_processes.TryAdd(processId, managed))
            {
                managed.Dispose();
                return null;
            }
        }
        managed.AttachAndStartReading(null);
        return managed;
    }

    // Appended to every executed command so $? and $LASTEXITCODE are snapshotted in the SAME
    // pipeline, right after the user command, into a global that survives the execution engine's
    // post-command Get-Location (which resets $? to true). The assignment emits no pipeline output.
    // A plain hashtable: PowerShell's limited mode refuses [pscustomobject].
    private const string ExitCaptureVar = "__BeagleLastExit";
    private const string ExitCaptureSuffix =
        "\n$global:" + ExitCaptureVar + " = @{ Ok = [bool]$?; Code = $LASTEXITCODE }";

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
    private static int ReadCapturedExitCode(System.Collections.IDictionary? snapshot)
    {
        if (snapshot is null)
            return 1;

        if (CapturedSucceeded(snapshot) == true)
            return 0;
        return Unwrapped(snapshot["Code"]) is int code && code != 0 ? code : 1;
    }

    /// <summary>The snapshot's <c>$?</c>, or null when there is none (the command ended before the suffix ran).</summary>
    private static bool? CapturedSucceeded(System.Collections.IDictionary? snapshot) =>
        snapshot is null ? null : Unwrapped(snapshot["Ok"]) is true;

    private static object? Unwrapped(object? value) => value is System.Management.Automation.PSObject wrapped ? wrapped.BaseObject : value;

    private void SetCwd(string cwd)
    {
        string? old;
        lock (_cwdLock) { old = _cwd; _cwd = cwd; }
        NoteVisit(old, cwd);
    }

    // The runspace's location could not be read when it last mattered: _cwd is where the session WAS.
    private volatile bool _cwdUnread;

    /// <summary>Reads the location again after a failed read. The caller holds the exec gate.</summary>
    private void RereadCwd()
    {
        _host.RereadLocation();
        RefreshCwd();
    }

    /// <summary>
    /// Before an answer that names the directory, after a read of it failed. Never waits: a busy runspace is read at
    /// the end of its command anyway. A remote runspace is left for its next command, because reading it is a
    /// round trip to a host that may not answer, and this is a property.
    /// </summary>
    private void RereadCwdIfIdle()
    {
        if (_hosted is not null || IsElsewhere || _runspaceAbandoned || IsStopping || !_execGate.Wait(0)) return;
        try { RereadCwd(); }
        finally { _execGate.Release(); }
    }

    private void RefreshCwd()
    {
        var failure = _host.LocationReadFailure;
        if (failure is not null && !_cwdUnread)
            ServerLog.Log($"session-manager {Id}: the working directory could not be read ({failure}); it is read again before the next answer");
        _cwdUnread = failure is not null;

        var newCwd = _host.GetCurrentDirectory();
        string? old;
        lock (_cwdLock)
        {
            old = _cwd;
            _cwd = newCwd;
        }
        NoteVisit(old, newCwd);
    }

    /// <summary>
    /// A move of this session's directory is a visit for the smart cd (SmartCdEngine), recorded behind the command.
    /// A manager of another host's runspace (PowerShell remoting) moves on THAT host, which this daemon's record is not.
    /// </summary>
    private void NoteVisit(string? old, string? now)
    {
        if (IsElsewhere || string.IsNullOrEmpty(now) || string.Equals(old, now, StringComparison.Ordinal)) return;
        SmartCd.SmartCdEngine.Current?.NoteVisit(now);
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
            DisposeStep("remote events", _remoteEvents.Dispose);
            if (_recovery is not null) DisposeStep("remote recovery", _recovery.Cancel);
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
                    // A remote channel owns its host (and the runspace on the other machine).
                    if (_hosted is { } hosted)
                        DisposeStep("runspace host", () => hosted.StopAsync().GetAwaiter().GetResult());
                    else
                    {
                        DisposeStep("first terminal", DropFirstTerminal);
                        if (_remote is not null) DisposeStep("remote", _remote.Dispose);
                        else DisposeStep("host", _host.Dispose);
                        DisposeStep("jobs", _jobManager.Dispose);
                    }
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
    internal const int MaxHistoryEntries = 10000;

    private readonly object _lock = new();
    // Each entry with the estimated size it is charged against the byte budget
    // (ConsoleHistoryBudget): a count cap alone let one huge payload sit in a never-swept
    // manager until ten thousand later entries evicted it.
    private readonly Queue<(HistoryEntryModel Entry, long Bytes)> _history = new();
    private readonly long _maxBytes;
    private long _bytes;
    // The highest seq evicted by either cap (0 = none). Seqs never go backwards, so a client
    // holding entries at or below it knows the daemon no longer has what lay before them.
    private long _evictedThroughSeq;
    // A transcript under this key could not be read or continued, so there may be history on disk this timeline does not have.
    private bool _historyUnavailable;
    private long _nextSeq = 1;

    /// <summary>
    /// Per running execution: the output/object rows it has kept, and how many it was refused past
    /// <see cref="_maxRowsPerExecution"/>. Dropped at its Complete. Guarded by <see cref="_lock"/>.
    /// </summary>
    private readonly Dictionary<string, (int Kept, long Dropped)> _rows = new(StringComparer.Ordinal);
    private readonly int _maxRowsPerExecution;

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
        string Id, long Seq, DateTime Timestamp, string Kind, JsonElement? Data, string? ExecutionId,
        long? ConsoleSeq = null, string? AcceptId = null, string? Enhanced = null);

    /// <summary>What a Command entry carries beside its line.</summary>
    private sealed record CommandMark(long? ConsoleSeq, string? AcceptId, string? Enhanced);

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
                _historyUnavailable = true;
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
            IReadOnlyList<string> notSeeded = [];
            if (recovered is not null && _history.Count == 0)
                notSeeded = Seed(recovered);

            // Publish persistence only after its reset is accepted, before any live append.
            // What the seed could not hold in memory goes to the archive ahead of the snapshot:
            // the reset used to write the snapshot alone, so every recovered entry older than the
            // newest ~10k (or past the memory budget) was deleted from disk on the first connect
            // after a restart — a transcript removed by size, which nothing may do.
            var snapshot = new List<string>(notSeeded.Count + _history.Count);
            snapshot.AddRange(notSeeded);
            snapshot.AddRange(_history.Select(s => Serialize(s.Entry)));
            try
            {
                store.Reset(TranscriptKind, key, header, snapshot, archiveHead: notSeeded.Count);
            }
            catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
            {
                // The writer queue is full, and Reset fails explicitly rather than queue behind
                // it (TranscriptStore's contract). Binding anyway would mirror live appends over
                // a file that still holds the old transcript, so connect WITHOUT persistence;
                // the file is retried by the next connect under this key.
                ServerLog.Log($"!! console transcript reset rejected for key {key}; connecting unpersisted: {ex.GetType().Name}");
                _historyUnavailable = true;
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
            _historyUnavailable = false;
        }
    }

    /// <returns>
    /// The recovered lines NOT seeded — older than the window that fit, or unreadable — in the
    /// order they are kept, for the caller to archive rather than lose.
    /// </returns>
    private IReadOnlyList<string> Seed(RecoveredTranscript recovered)
    {
        var entries = new List<(HistoryEntryModel Entry, long Bytes, string Line)>(recovered.Lines.Count);
        var unreadable = new List<string>();
        foreach (var line in recovered.Lines)
        {
            try
            {
                var p = JsonSerializer.Deserialize<PersistedEntry>(line, PersistJson);
                if (p is null || !Enum.TryParse<HistoryEntryKind>(p.Kind, ignoreCase: true, out var kind))
                {
                    unreadable.Add(line);
                    continue;
                }
                entries.Add((new HistoryEntryModel
                {
                    Id = p.Id,
                    Seq = p.Seq,
                    Timestamp = p.Timestamp,
                    Kind = kind,
                    Data = p.Data,
                    ExecutionId = p.ExecutionId,
                    ConsoleSeq = p.ConsoleSeq,
                    AcceptId = p.AcceptId,
                    Enhanced = p.Enhanced,
                }, ConsoleHistoryBudget.SeededEntryBytes(line.Length, p.ExecutionId), line));
            }
            catch (JsonException) { unreadable.Add(line); /* one bad line does not cost the transcript */ }
        }
        if (entries.Count == 0) return unreadable;
        // An entry taken over twice, because the first time was not confirmed (Absorb), counts once.
        entries = entries.DistinctBy(e => e.Entry.Id).ToList();

        // In the order the previous daemon numbered them, not the order their lines landed: a
        // file written before appends were enqueued atomically with their seq can hold N+1 ahead
        // of N, and re-sequencing in file order would make that swap permanent. Stable, so a
        // file that is already in order (every one written since) is left exactly as it is.
        entries = entries.OrderBy(e => e.Entry.Seq).ToList();

        // The newest entries that fit BOTH caps, re-sequenced from 1: the recovered seqs are only
        // meaningful relative to one another, and a fresh monotonic run is what GetHistory
        // promises. The byte budget is the line's own length — it is already serialized.
        var start = entries.Count;
        long seeded = 0;
        while (start > 0 && entries.Count - start < MaxHistoryEntries
               && (start == entries.Count || seeded + entries[start - 1].Bytes <= _maxBytes))
        {
            start--;
            seeded += entries[start].Bytes;
        }
        var open = new HashSet<string>(StringComparer.Ordinal);
        var openOrder = new List<(string ExecutionId, string Command)>();
        for (var i = start; i < entries.Count; i++)
        {
            var (e, bytes, _) = entries[i];
            if (e.ExecutionId is { } xid)
            {
                if (e.Kind == HistoryEntryKind.Command && open.Add(xid))
                    openOrder.Add((xid, e.Data is JsonElement { ValueKind: JsonValueKind.String } j ? j.GetString() ?? "" : e.Data as string ?? ""));
                else if (e.Kind == HistoryEntryKind.Complete) open.Remove(xid);
            }
            _history.Enqueue((new HistoryEntryModel
            {
                Id = e.Id, Seq = _nextSeq++, Timestamp = e.Timestamp, Kind = e.Kind,
                Data = e.Data, ExecutionId = e.ExecutionId, ConsoleSeq = e.ConsoleSeq, AcceptId = e.AcceptId,
                Enhanced = e.Enhanced
            }, bytes));
            _bytes += bytes;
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
        Recovery = new ConsoleRecovery(previous, recovered.LastWriteUtc, at, throughSeq, _history.Count)
        {
            Interrupted = openOrder.Where(o => open.Contains(o.ExecutionId)).ToList(),
        };
        ServerLog.Log($"Console transcript recovered for {Model.SessionManagerId[..Math.Min(8, Model.SessionManagerId.Length)]}: " +
                      $"{_history.Count} entries, {open.Count} interrupted, previous daemon {previous ?? "unknown"}");

        var notSeeded = new List<string>(unreadable.Count + start);
        notSeeded.AddRange(unreadable);
        for (var i = 0; i < start; i++) notSeeded.Add(entries[i].Line);
        return notSeeded;
    }

    private static string Serialize(HistoryEntryModel e) => Serialize(e, SerializePayload(e.Data));

    /// <summary>The persisted line for <paramref name="e"/>, its payload already serialized.</summary>
    private static string Serialize(HistoryEntryModel e, JsonElement? payload) => JsonSerializer.Serialize(new
    {
        id = e.Id, seq = e.Seq, timestamp = e.Timestamp,
        kind = e.Kind.ToString().ToLowerInvariant(),
        data = payload, executionId = e.ExecutionId, consoleSeq = e.ConsoleSeq, acceptId = e.AcceptId,
        enhanced = e.Enhanced
    }, PersistJson);

    /// <param name="maxHistoryBytes">The timeline's byte budget; null takes <see cref="ConsoleHistoryBudget.MaxBytes"/>.</param>
    /// <param name="maxRowsPerExecution">Rows one execution keeps; null takes <see cref="ConsoleHistoryBudget.MaxRowsPerExecution"/>.</param>
    public ConsoleProcess(string sessionManagerId, long? maxHistoryBytes = null, int? maxRowsPerExecution = null)
    {
        _maxBytes = maxHistoryBytes is > 0 ? maxHistoryBytes.Value : ConsoleHistoryBudget.MaxBytes;
        _maxRowsPerExecution = maxRowsPerExecution is > 0 ? maxRowsPerExecution.Value : ConsoleHistoryBudget.MaxRowsPerExecution;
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

    /// <returns>The entry, or null when the execution has kept all the rows it may (see <see cref="AdmitRow"/>).</returns>
    public HistoryEntryModel? AppendOutput(object? data, string? executionId = null)
    {
        return AdmitRow(executionId) ? Append(HistoryEntryKind.Output, data, executionId) : null;
    }

    /// <returns>The entry, or null when the execution has kept all the rows it may (see <see cref="AdmitRow"/>).</returns>
    public HistoryEntryModel? AppendObject(object? data, string? executionId = null)
    {
        return AdmitRow(executionId) ? Append(HistoryEntryKind.Object, data, executionId) : null;
    }

    /// <summary>
    /// Whether one more output/object row of <paramref name="executionId"/> is kept. The first
    /// <see cref="_maxRowsPerExecution"/> are; the rest are counted, and the first refusal writes a
    /// <see cref="HistoryEntryKind.Truncated"/> entry so a reload mid-command already says the block is
    /// incomplete (<see cref="AppendComplete"/> writes the final count). Decided before the payload is
    /// capped or serialized, so a refused row costs a dictionary lookup — a big listing's rows past the
    /// cap are most of its rows. Output outside any execution (job output) is not a command's and is
    /// not counted.
    /// </summary>
    private bool AdmitRow(string? executionId)
    {
        if (executionId is null) return true;
        int kept;
        lock (_lock)
        {
            if (!_rows.TryGetValue(executionId, out var r) && _rows.Count >= 256)
            {
                // Bounded: an execution that never completes here (a daemon shut down under it) leaves
                // its counter. Forgetting them costs at most a second allowance for one still running.
                _rows.Clear();
            }
            if (r.Kept < _maxRowsPerExecution)
            {
                _rows[executionId] = (r.Kept + 1, r.Dropped);
                return true;
            }
            _rows[executionId] = (r.Kept, r.Dropped + 1);
            if (r.Dropped > 0) return false;
            kept = r.Kept;
        }
        Append(HistoryEntryKind.Truncated, new Dictionary<string, object?> { ["kept"] = kept }, executionId);
        return false;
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
    /// <param name="consoleSeq">The CLI order it was accepted under (<see cref="HistoryEntryModel.ConsoleSeq"/>), if any.</param>
    /// <param name="acceptId">The CLI accept id, if any.</param>
    /// <param name="enhanced">The view or command that ran instead of the typed line, if a rule took it (Enhanced/EnhancedCommands).</param>
    public HistoryEntryModel AppendCommand(string command, string executionId, long? consoleSeq = null, string? acceptId = null,
        string? enhanced = null)
    {
        return Append(HistoryEntryKind.Command, command, executionId,
            consoleSeq is > 0 || enhanced is not null ? new CommandMark(consoleSeq is > 0 ? consoleSeq : null, consoleSeq is > 0 ? acceptId : null, enhanced) : null);
    }

    /// <summary>Marks the end of an execution with its exit code.</summary>
    public HistoryEntryModel AppendComplete(int exitCode, string executionId)
    {
        (int Kept, long Dropped) rows;
        lock (_lock)
        {
            _rows.Remove(executionId, out rows);
        }
        if (rows.Dropped > 0)
            Append(HistoryEntryKind.Truncated,
                new Dictionary<string, object?> { ["kept"] = rows.Kept, ["dropped"] = rows.Dropped }, executionId);
        return Append(HistoryEntryKind.Complete, exitCode, executionId);
    }

    /// <summary>Marks that <paramref name="executionId"/>'s programs run on the terminal process <paramref name="processId"/>.</summary>
    public HistoryEntryModel AppendTerminal(string processId, string executionId)
    {
        return Append(HistoryEntryKind.Terminal, new Dictionary<string, object?> { ["processId"] = processId }, executionId);
    }

    /// <summary>
    /// The exit code this timeline recorded for <paramref name="executionId"/>'s completion, or null
    /// if it holds none (never ran here, still running, or cleared). Lets <c>sm.cancel</c> answer a
    /// client that missed an <c>sm.complete</c> with the outcome instead of "unknown".
    /// </summary>
    public int? CompletionOf(string executionId)
    {
        (HistoryEntryModel Entry, long Bytes)[] entries;
        lock (_lock) entries = _history.ToArray();
        for (var i = entries.Length - 1; i >= 0; i--)
        {
            var e = entries[i].Entry;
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

    /// <summary>Whether everything this timeline ever held is in memory now: nothing evicted, nothing archived, nothing unread on disk.</summary>
    public bool HoldsAll
    {
        get
        {
            lock (_lock)
                return !_historyUnavailable && _evictedThroughSeq == 0 && !(_store is { } store && _storeKey is { } key && store.HasArchive(TranscriptKind, key));
        }
    }

    /// <summary>
    /// Takes over the timeline of another shell on this machine, whose session ends next (<c>sm.mergeShell</c>): its
    /// executions are appended here with their own ids and times, in memory and in the transcript. What is here already is
    /// skipped, so asking again after a failure adds the rest. When both do not fit, the newest of the two stay in memory.
    /// The other shell's place in a console's order means nothing here and is left out, as are its own markers; the
    /// commands and executions it had cleared stay cleared.
    /// </summary>
    /// <returns>Completes when every line is in the transcript. Faults if one is not: nothing was taken over then.</returns>
    /// <exception cref="InvalidOperationException">
    /// This timeline is not persisted and the other one is, or the other one's saved history could not be read: it is not
    /// known to be empty, so it is not taken over as if it were.
    /// </exception>
    public async Task AbsorbAsync(ConsoleProcess other)
    {
        List<HistoryEntryModel> theirs;
        bool persisted;
        lock (other._lock)
        {
            theirs = other._history.Select(h => h.Entry).ToList();
            persisted = other._store is not null;
            if (other._historyUnavailable) throw new InvalidOperationException("The history to take over could not be read");
        }
        var hidden = ViewClearedThroughSeq(theirs);
        var cleared = theirs.Where(e => e.Seq < hidden && e.ExecutionId is not null).Select(e => e.ExecutionId!)
            .Concat(ClearedExecutionIds(theirs)).ToHashSet(StringComparer.Ordinal);
        var typed = ClearedCommands(theirs);

        var written = new List<Task>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        lock (_lock)
        {
            if (persisted && _store is null) throw new InvalidOperationException("The history to merge into is not saved");
            var here = _history.Select(h => h.Entry.Id).ToHashSet(StringComparer.Ordinal);
            var open = new HashSet<string>(StringComparer.Ordinal);
            var taken = new List<(HistoryEntryModel Entry, long Bytes)>();
            void Take(HistoryEntryKind kind, object? data, string? executionId, string? id = null, DateTime? at = null, string? enhanced = null) =>
                taken.Add((new HistoryEntryModel
                {
                    Id = id ?? Guid.NewGuid().ToString("N"), Seq = 0, Timestamp = at ?? DateTime.UtcNow, Kind = kind, Data = data,
                    ExecutionId = executionId, Enhanced = enhanced,
                }, ConsoleHistoryBudget.EntryBytes(data)));
            foreach (var e in theirs)
            {
                if (e.Kind == HistoryEntryKind.System || here.Contains(e.Id)) continue;
                if (e.ExecutionId is { } xid)
                {
                    if (e.Kind == HistoryEntryKind.Command) open.Add(xid);
                    else if (e.Kind == HistoryEntryKind.Complete) open.Remove(xid);
                }
                Take(e.Kind, e.Data, e.ExecutionId, e.Id, e.Timestamp, e.Enhanced);
            }
            // Nothing runs there now: a command with no end was cut off by a restart, and this timeline has no other word of it.
            foreach (var xid in open) Take(HistoryEntryKind.Complete, -1, xid);
            if (cleared.Count > 0 && taken.Count > 0)
                Take(HistoryEntryKind.System, new Dictionary<string, object?> { ["event"] = ExecutionsClearedEvent, ["executionIds"] = cleared.ToList(), ["at"] = DateTime.UtcNow }, null);
            var mine = ClearedCommands(_history.Select(h => h.Entry));
            var recall = typed.Except(mine, StringComparer.Ordinal).Concat(mine).ToList();
            if (recall.Count > mine.Count)
                Take(HistoryEntryKind.System, new Dictionary<string, object?> { ["event"] = CommandsClearedEvent, ["commands"] = recall.TakeLast(MaxClearedCommands).ToList() }, null);
            if (taken.Count == 0) return;

            // Oldest first out of either, until both caps hold.
            var bytes = _bytes + taken.Sum(t => t.Bytes);
            var count = _history.Count + taken.Count;
            var from = 0;
            while (count > MaxHistoryEntries || (bytes > _maxBytes && count > 1))
            {
                long gone;
                if (from < taken.Count && (_history.Count == 0 || taken[from].Entry.Timestamp <= _history.Peek().Entry.Timestamp))
                    gone = taken[from++].Bytes;
                else
                {
                    var (evicted, evictedBytes) = _history.Dequeue();
                    gone = evictedBytes;
                    _bytes -= gone;
                    _evictedThroughSeq = evicted.Seq;
                }
                bytes -= gone;
                count--;
            }
            for (var i = 0; i < taken.Count; i++)
            {
                var e = taken[i].Entry;
                var entry = new HistoryEntryModel
                {
                    Id = e.Id, Seq = _nextSeq++, Timestamp = e.Timestamp, Kind = e.Kind, Data = e.Data, ExecutionId = e.ExecutionId, Enhanced = e.Enhanced,
                };
                if (i >= from)
                {
                    _history.Enqueue((entry, taken[i].Bytes));
                    _bytes += taken[i].Bytes;
                    added.Add(entry.Id);
                }
                if (_store is { } store && _storeKey is { } key) written.Add(store.AppendAsync(TranscriptKind, key, Serialize(entry)));
            }
        }
        try { await Task.WhenAll(written).ConfigureAwait(false); }
        catch
        {
            lock (_lock)
            {
                var kept = _history.Where(h => !added.Contains(h.Entry.Id)).ToList();
                _history.Clear();
                foreach (var item in kept) _history.Enqueue(item);
                _bytes = kept.Sum(h => h.Bytes);
            }
            throw;
        }
    }

    /// <summary>
    /// Returns a snapshot copy of the history entries.
    /// </summary>
    public List<HistoryEntryModel> GetHistory()
    {
        lock (_lock)
        {
            var copy = new List<HistoryEntryModel>(_history.Count);
            foreach (var (entry, _) in _history) copy.Add(entry);
            return copy;
        }
    }

    /// <summary>Estimated bytes the timeline holds (see <see cref="ConsoleHistoryBudget"/>).</summary>
    public long HistoryBytes { get { lock (_lock) return _bytes; } }

    /// <summary>Entries the timeline holds.</summary>
    public int HistoryCount { get { lock (_lock) return _history.Count; } }

    /// <summary>
    /// The highest seq either cap has evicted (0 = nothing evicted). Seqs stay monotonic across
    /// eviction: what is missing below this is gone from the daemon, not renumbered.
    /// </summary>
    public long EvictedThroughSeq { get { lock (_lock) return _evictedThroughSeq; } }

    /// <summary>The <c>event</c> of the System entry that keeps the commands whose output was cleared (<see cref="ClearOutput"/>).</summary>
    internal const string CommandsClearedEvent = "commands-cleared";

    /// <summary>The cleared commands kept for recall, and the longest one: the shell's own history file has them all.</summary>
    internal const int MaxClearedCommands = 500, MaxClearedCommandChars = 2000;

    /// <summary>Running executions whose output is cleared as it comes: the <c>clear</c> that asked. Guarded by <see cref="_lock"/>.</summary>
    private readonly HashSet<string> _discard = new(StringComparer.Ordinal);

    /// <param name="ExecutionIds">What was removed.</param>
    /// <param name="Running">What was kept because it still runs.</param>
    /// <param name="Persisted">Completes once the transcript on disk no longer holds it; faults if that failed.</param>
    internal sealed record ClearedOutput(IReadOnlyList<string> ExecutionIds, IReadOnlyList<string> Running, Task Persisted);

    /// <summary>
    /// The user's clear: finished output is deleted, here and in the transcript (live file and archive), so nothing — a
    /// reload, a reattach, a daemon restart, another window — brings it back. It is the user's own act, which is the one
    /// thing that deletes transcript entries. What still runs is never touched, whatever is named. The commands are kept
    /// (<see cref="ClearedCommands"/>): recall is about what was typed, not what it printed.
    /// </summary>
    /// <param name="only">The executions to clear; null for all finished output.</param>
    /// <param name="clearing">The <c>clear</c> command asking, while it runs: it goes too, and so does what it still writes.</param>
    /// <param name="isRunning">Whether the daemon runs an execution now; the timeline's own open commands count as running as well.</param>
    /// <exception cref="InvalidOperationException">The transcript writer cannot take the delete: nothing was removed.</exception>
    public ClearedOutput ClearOutput(IReadOnlyCollection<string>? only, string? clearing, Func<string, bool> isRunning)
    {
        lock (_lock)
        {
            var open = new HashSet<string>(StringComparer.Ordinal);
            var seen = new List<string>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (e, _) in _history)
            {
                if (e.ExecutionId is not { } id) continue;
                if (known.Add(id)) seen.Add(id);
                if (e.Kind == HistoryEntryKind.Command) open.Add(id);
                else if (e.Kind == HistoryEntryKind.Complete) open.Remove(id);
            }
            // Cut off by a restart: its Command has no Complete and never will.
            foreach (var (id, _) in Recovery?.Interrupted ?? []) open.Remove(id);
            bool Runs(string id) => id != clearing && (open.Contains(id) || isRunning(id));

            var running = seen.Where(Runs).ToHashSet(StringComparer.Ordinal);
            var named = only?.ToHashSet(StringComparer.Ordinal);
            // Decided per id, not from the ids seen here: the file also holds what the memory caps evicted.
            bool Goes(string? id) => id is null ? named is null
                : !running.Contains(id) && !(id != clearing && isRunning(id)) && (named is null || named.Contains(id) || id == clearing);

            var removed = seen.Where(id => Goes(id)).ToList();
            var commands = ClearedCommands(_history.Select(h => h.Entry)).ToList();
            var kept = new List<(HistoryEntryModel Entry, long Bytes)>(_history.Count);
            foreach (var item in _history)
            {
                var e = item.Entry;
                var isList = e.Kind == HistoryEntryKind.System && IsMarker(e.Data, CommandsClearedEvent);
                if (!isList && !Goes(e.ExecutionId)) { kept.Add(item); continue; }
                if (e.Kind == HistoryEntryKind.Command && TextOf(e.Data) is { Length: > 0 and <= MaxClearedCommandChars } typed && commands.LastOrDefault() != typed)
                    commands.Add(typed);
            }
            if (commands.Count > MaxClearedCommands) commands.RemoveRange(0, commands.Count - MaxClearedCommands);

            // The delete takes its place in the writer's queue before memory changes: refused, nothing is cleared at all,
            // and everything appended after this line is after it in the file too.
            var persisted = _store is { } store && _storeKey is { } key
                ? store.RemoveLinesAsync(TranscriptKind, key, line => KeepsLine(line, named is null, Goes))
                : Task.CompletedTask;

            _history.Clear();
            _bytes = 0;
            foreach (var item in kept) { _history.Enqueue(item); _bytes += item.Bytes; }
            if (clearing is not null && isRunning(clearing)) _discard.Add(clearing);
            if (commands.Count > 0)
            {
                var data = new Dictionary<string, object?> { ["event"] = CommandsClearedEvent, ["commands"] = commands };
                var entry = AppendLocked(HistoryEntryKind.System, data);
                if (_store is { } s && _storeKey is { } k)
                {
                    try { s.Append(TranscriptKind, k, Serialize(entry)); }
                    catch (Exception ex) { ServerLog.Log($"Console transcript append failed: {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            return new ClearedOutput(removed, running.ToList(), persisted);
        }
    }

    /// <summary>Whether a persisted line survives a clear. One that cannot be read is no running command's: it goes with a whole clear only.</summary>
    private static bool KeepsLine(string line, bool all, Func<string?, bool> goes)
    {
        try
        {
            var p = JsonSerializer.Deserialize<PersistedEntry>(line, PersistJson);
            if (p is null) return !all;
            if (p.ExecutionId is null && p.Data is { } data && IsMarker(data, CommandsClearedEvent)) return false; // rewritten after
            return !goes(p.ExecutionId);
        }
        catch (JsonException) { return !all; }
    }

    private static string? TextOf(object? data) => data as string
        ?? (data is JsonElement { ValueKind: JsonValueKind.String } j ? j.GetString() : null);

    /// <summary>The commands whose output the user cleared, oldest first (see <see cref="ClearOutput"/>), live or seeded from a file.</summary>
    public static IReadOnlyList<string> ClearedCommands(IEnumerable<HistoryEntryModel> entries)
    {
        IReadOnlyList<string> commands = [];
        foreach (var e in entries)
        {
            if (e.Kind != HistoryEntryKind.System || !IsMarker(e.Data, CommandsClearedEvent)) continue;
            if (e.Data is IReadOnlyDictionary<string, object?> d && d.TryGetValue("commands", out var live) && live is IEnumerable<string> list)
                commands = list.ToList();
            else if (e.Data is JsonElement j && j.TryGetProperty("commands", out var seeded) && seeded.ValueKind == JsonValueKind.Array)
                commands = seeded.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!).ToList();
        }
        return commands;
    }

    /// <summary>The <c>event</c> of the System entry that records an older window's "clear" (<see cref="MarkViewCleared"/>).</summary>
    internal const string ViewClearedEvent = "view-cleared";

    /// <summary>
    /// An older window's "clear", which promised its user a fold and deletes nothing; a current one deletes
    /// (<see cref="ClearOutput"/>) and shows nothing from before this line. Appends a System entry
    /// (<c>{ event: "view-cleared" }</c>) through the normal path, so it is persisted with the rest of
    /// the timeline and survives a restart in its place. Every entry before it is still here and
    /// still in the transcript; <c>sm.getHistory</c> names the line (<see cref="ViewClearedThroughSeq"/>)
    /// and the window leaves out what lies above it.
    /// </summary>
    /// <returns>The marker entry; its seq is the line.</returns>
    public HistoryEntryModel MarkViewCleared()
        => Append(HistoryEntryKind.System, new Dictionary<string, object?>
        {
            ["event"] = ViewClearedEvent,
            ["at"] = DateTime.UtcNow,
        });

    /// <summary>
    /// The seq of the newest "clear" marker in <paramref name="entries"/>, or 0 when there is none.
    /// A marker evicted by the caps takes everything older with it, so a missing marker never hides
    /// what came after it. Reads the marker both as written live and as seeded from a file.
    /// </summary>
    public static long ViewClearedThroughSeq(IEnumerable<HistoryEntryModel> entries)
    {
        long through = 0;
        foreach (var e in entries)
            if (e.Kind == HistoryEntryKind.System && IsViewClearedMarker(e.Data) && e.Seq > through)
                through = e.Seq;
        return through;
    }

    private static bool IsViewClearedMarker(object? data) => IsMarker(data, ViewClearedEvent);

    private static bool IsMarker(object? data, string markerEvent) => data switch
    {
        IReadOnlyDictionary<string, object?> d => d.TryGetValue("event", out var v) && v as string == markerEvent,
        JsonElement { ValueKind: JsonValueKind.Object } j => j.TryGetProperty("event", out var ev)
            && ev.ValueKind == JsonValueKind.String && ev.GetString() == markerEvent,
        _ => false,
    };

    /// <summary>The <c>event</c> of the System entry that records outputs cleared one by one (<see cref="MarkExecutionsCleared"/>).</summary>
    internal const string ExecutionsClearedEvent = "executions-cleared";

    /// <summary>
    /// Single outputs the user cleared from the view. Like <see cref="MarkViewCleared"/> it deletes nothing, but a
    /// console mixes finished output with running work, so one block among others cannot be a line across the timeline:
    /// the entry names the executions, and <c>sm.getHistory</c> reports them (<see cref="ClearedExecutionIds"/>).
    /// </summary>
    public HistoryEntryModel MarkExecutionsCleared(IReadOnlyList<string> executionIds)
        => Append(HistoryEntryKind.System, new Dictionary<string, object?>
        {
            ["event"] = ExecutionsClearedEvent,
            ["executionIds"] = executionIds,
            ["at"] = DateTime.UtcNow,
        });

    /// <summary>Every execution a <see cref="MarkExecutionsCleared"/> entry in <paramref name="entries"/> names, live or seeded from a file.</summary>
    public static IReadOnlyCollection<string> ClearedExecutionIds(IEnumerable<HistoryEntryModel> entries)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e.Kind != HistoryEntryKind.System || !IsMarker(e.Data, ExecutionsClearedEvent)) continue;
            if (e.Data is IReadOnlyDictionary<string, object?> d
                && d.TryGetValue("executionIds", out var live) && live is IEnumerable<string> named)
                ids.UnionWith(named);
            else if (e.Data is JsonElement j
                && j.TryGetProperty("executionIds", out var seeded) && seeded.ValueKind == JsonValueKind.Array)
                foreach (var id in seeded.EnumerateArray())
                    if (id.ValueKind == JsonValueKind.String) ids.Add(id.GetString()!);
        }
        return ids;
    }

    private HistoryEntryModel Append(HistoryEntryKind kind, object? data, string? executionId = null,
        CommandMark? mark = null)
    {
        // The payload — the only part that can be expensive — is serialized BEFORE a seq is
        // taken, outside the lock. The seq, the envelope and the enqueue then happen in ONE
        // critical section. They used to be split (seq under the lock, serialize outside it,
        // enqueue under it again), so two concurrent appenders could persist N+1 before N, and
        // Seed re-sequences in file order: a restart made that swap permanent.
        //
        // Capped and weighed first, also outside the lock: an over-size payload is kept (and
        // persisted) truncated, so the huge original is neither retained nor serialized here.
        data = ConsoleHistoryBudget.Cap(data, out var bytes);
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
            // The clear that asked is still ending: what it writes was cleared with it.
            if (executionId is not null && _discard.Contains(executionId))
            {
                if (kind == HistoryEntryKind.Complete) _discard.Remove(executionId);
                return new HistoryEntryModel { Id = Guid.NewGuid().ToString("N"), Seq = _nextSeq - 1, Timestamp = DateTime.UtcNow, Kind = kind, Data = data, ExecutionId = executionId };
            }
            var entry = AppendLocked(kind, data, executionId, bytes, mark);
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

    /// <param name="bytes">
    /// The entry's estimated retained bytes, when the caller has already capped and weighed it
    /// (<see cref="Append"/>); null weighs it here, for the daemon's own small system entries.
    /// </param>
    private HistoryEntryModel AppendLocked(HistoryEntryKind kind, object? data, string? executionId = null,
        long? bytes = null, CommandMark? mark = null)
    {
        var entry = new HistoryEntryModel
        {
            Id = Guid.NewGuid().ToString("N"),
            Seq = _nextSeq++,
            Timestamp = DateTime.UtcNow,
            Kind = kind,
            Data = data,
            ExecutionId = executionId,
            ConsoleSeq = mark?.ConsoleSeq,
            AcceptId = mark?.AcceptId,
            Enhanced = mark?.Enhanced,
        };
        var size = bytes ?? ConsoleHistoryBudget.EntryBytes(data);
        _history.Enqueue((entry, size));
        _bytes += size;
        // Oldest first, until both caps hold. The newest entry always stays: it is under the
        // per-entry cap, which is far below any sane budget, and dropping what was just appended
        // would make the append a silent no-op.
        while (_history.Count > MaxHistoryEntries || (_bytes > _maxBytes && _history.Count > 1))
        {
            var (evicted, evictedBytes) = _history.Dequeue();
            _bytes -= evictedBytes;
            _evictedThroughSeq = evicted.Seq;
        }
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
/// The directory a command was to run in could not be entered, so the command was NOT run. The
/// message is safe to show a client: it names the path that client sent and PowerShell's reason.
/// </summary>
internal sealed class CwdSyncException : InvalidOperationException
{
    public CwdSyncException(string path, string reason)
        : base($"Could not change to directory '{path}': {reason}. The command was not run.")
    {
        Path = path;
        Reason = reason;
    }

    public string Path { get; }
    public string Reason { get; }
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
    string? PreviousDaemonInstanceId, DateTime LastActivity, DateTime RecoveredAt, long ThroughSeq, int Entries)
{
    /// <summary>The commands still open when the previous daemon went (executionId, the command as typed), in order.</summary>
    public IReadOnlyList<(string ExecutionId, string Command)> Interrupted { get; init; } = [];
}
