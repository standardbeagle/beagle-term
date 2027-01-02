using System.Collections.Concurrent;
using System.Net.Sockets;
using BeagleTerm.Layout;
using BeagleTerm.PowerShell;
using BeagleTerm.Sessions;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Lightweight daemon that holds PTY master fds so sessions survive GUI restarts.
/// Exposes JSON-RPC 2.0 over a Unix domain socket for GUI communication.
/// </summary>
public sealed partial class SessionServer : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ManagedSession> _sessions = new();
    /// <summary>
    /// Live clients. How many there may be, by what each is: <see cref="ClientPlaces"/>.
    /// A client is removed only when its read loop exits (<see cref="HandleClientAsync"/>'s
    /// finally, via <c>ReadLineAsync</c> returning null) — clean EOF, cancellation, or an I/O
    /// fault. No TCP keepalive is configured on the socket, so a genuinely half-open peer (network
    /// dropped without a FIN — cable pulled, VPN killed, laptop slept) leaves its entry here
    /// indefinitely: the blocking read has nothing to time out against. On a Unix domain socket
    /// (the normal local transport) a dead peer process is usually reported by the OS promptly;
    /// the exposure is real only for the SSH-forwarded-socket case this daemon also serves.
    /// </summary>
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    // What a handler may learn about other clients (is it a window?) and how to ask the user. CallerIdentity.
    private readonly CallerDirectory _callers;
    /// <summary>Session managers, their reattach index, client holdings and key locks.</summary>
    private readonly SessionManagerRegistry _managerRegistry = new();
    private ConcurrentDictionary<string, SessionManagerInstance> _sessionManagers => _managerRegistry.Managers;

    /// <summary>The session-manager registry. Test seam.</summary>
    internal SessionManagerRegistry ManagerRegistryForTest => _managerRegistry;

    /// <summary>
    /// The live cwd of a session manager this daemon holds, or null. What <c>file.*</c> resolves a
    /// relative path against when a request names its session (<see cref="FileRpcHandler"/>).
    /// </summary>
    private string? ManagerCwd(string sessionManagerId)
        => _managerRegistry.TryGet(sessionManagerId, out var sm) ? sm.Cwd : null;

    /// <summary>Why a session manager's host cannot be worked on from this daemon (<see cref="HostWorkGuard"/>); null when it can. A test names one.</summary>
    internal Func<string, string?> HostWorkRefusalOf { get => _hostWorkRefusalOf ?? HeldHostWorkRefusal; set => _hostWorkRefusalOf = value; }
    private Func<string, string?>? _hostWorkRefusalOf;

    private string? HeldHostWorkRefusal(string sessionManagerId)
    {
        // One still to be rebuilt first: it is published before it leaves the pending ones.
        if (_pendingManagers.TryGetValue(sessionManagerId, out var pending))
            return !BeagleTerm.Sessions.ConnectionKinds.IsOnAnotherComputer(pending.ConnectionKind) ? null
                : BeagleTerm.Pty.Transport.TransportConfig.Parse(pending.ConnectionUri)?.HostWorkRefusal ?? OnAnotherComputerRefusal;
        if (_managerRegistry.TryGet(sessionManagerId, out var sm)) return sm.HostWorkRefusal;
        // Its session was not handed to this server, but its terminals say where they are.
        return _processHandler.LiveProcesses().Any(p => p.Model.SessionManagerId == sessionManagerId && OnAnotherComputer(p))
            ? OnAnotherComputerRefusal : null;
    }

    private const string OnAnotherComputerRefusal =
        "This tab's terminal runs on another computer. BeagleTerm can't open files, folders, repositories or agents there this way, " +
        "and nothing on this computer was used instead.";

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
    private Settings.SettingsFile<Settings.ServerSettings>? _serverSettings;
    private Settings.SettingsFile<Backlog.BacklogSettings>? _backlogSettings;
    private Timer? _settingsTimer;
    private ActivityPublisher? _activityPublisher;
    /// <summary>The Inbox follows what happens at each terminal (<see cref="InboxRule"/>); set in both constructors.</summary>
    private InboxFollow? _inboxFollow;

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

    /// <summary>The daemon's own methods, dispatched in <see cref="DispatchAsync"/> rather than by a handler.</summary>
    private static readonly string[] OwnMethods = ["health", "auth", "server.shutdown", UpgradeMethod, ClientSupersedeMethod, ServerCapabilities.Method];

    private RpcHandlerBase[] Handlers() =>
    [
        _sessionHandler, _psHandler, _smRuntimeHandler, _smHandler, _fileHandler,
        _processHandler, _operationHandler, _checkHandler, _eventHandler, _fleetHandler, _desktopHandler, _desktopHandler.Window, _messageHandler, _surfaceHandler, _copilotTranscripts, _acpHandler, _netHandler, _secretHandler, _webDeviceHandler,
        _projectHandler, _noticeHandler, _backlogHandler, _statusHandler,
        _browserWatchHandler, _provenanceHandler, _smartCdHandler,
        _shutdownHandler,
        _capabilities.Capabilities, _capabilities.FileTree, _capabilities.Git,
        _capabilities.Db, _capabilities.ProcessInfo, _capabilities.Paste, _capabilities.CodeIntel, _capabilities.Http,
        _projectSummaryHandler, _projectWorkHandler, _projectOverviewHandler, _projectGoalHandler, _projectTalkHandler, _machineOutlookHandler, _accountOutlookHandler, _agentCommandsHandler, _serveHandler, _uiActionHandler, _claudeAccountsHandler, _processHandler.Conversations, _startHandler, _firstTaskHandler,
        _telemetryHandler, _buildStatusHandler, _leftoverHandler, _lifetimeHandler, _containerHandler, _cleanupHandler, _conversationHandler, _mergedCleanupHandler, _proofHandler, _savedScreensHandler, _hubStepGuardHandler, _addonHandler, _serviceHandler, _formatsHandler, _promptCacheHandler, _commandPolicyHandler,
    ];

    /// <summary>
    /// Every method this daemon dispatches: its own (<c>health</c>, <c>auth</c>,
    /// <c>server.shutdown</c>, <c>server.capabilities</c>) and every handler's. The dispatch-ordering
    /// coverage test holds <see cref="DispatchOrdering"/> to it, and <c>server.capabilities</c>
    /// answers with it.
    /// </summary>
    internal IEnumerable<string> RegisteredMethods() =>
        OwnMethods.Concat(Handlers().SelectMany(h => h.RegisteredMethods));

    private Dictionary<string, RpcHandlerBase>? _routeByMethod;

    /// <summary>
    /// The handler that registered <paramref name="method"/>, or null. <see cref="DispatchAsync"/> routes by this and
    /// nothing else, so a registered method is a routed method: the table <c>server.capabilities</c> advertises is the
    /// table requests are dispatched by. Built once, like <see cref="WorkOf"/>; a method two handlers register is
    /// refused here (<c>DaemonRoutingTests</c> holds the daemon to none).
    /// </summary>
    internal RpcHandlerBase? HandlerFor(string method)
    {
        var map = _routeByMethod ??= BuildRoutes();
        return map.TryGetValue(method, out var h) ? h : null;
    }

    private Dictionary<string, RpcHandlerBase> BuildRoutes()
    {
        var map = new Dictionary<string, RpcHandlerBase>(StringComparer.Ordinal);
        foreach (var handler in Handlers())
            foreach (var method in handler.RegisteredMethods)
                if (!map.TryAdd(method, handler))
                    ServerLog.Log($"!! {method} is registered by {map[method].GetType().Name} and {handler.GetType().Name}; the first serves it");
        return map;
    }

    /// <summary>Methods more than one handler registers. Test seam: the daemon must have none.</summary>
    internal IEnumerable<string> AmbiguousMethods() =>
        Handlers().SelectMany(h => h.RegisteredMethods).GroupBy(m => m, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key);

    private Dictionary<string, RpcWork>? _workByMethod;

    /// <summary>
    /// What a method declared at its registration (<see cref="RpcWork"/>); the daemon's own methods are plumbing, and a
    /// method nobody registered is null. Built once: registrations happen in the handlers' constructors.
    /// </summary>
    internal RpcWork? WorkOf(string method)
    {
        var map = _workByMethod ??= RegisteredWork().ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        return map.TryGetValue(method, out var w) ? w : null;
    }

    /// <summary>Every registered method with what it declared (<see cref="RpcWork"/>), the daemon's own included.</summary>
    internal IEnumerable<KeyValuePair<string, RpcWork>> RegisteredWork() =>
        OwnMethods.Select(m => new KeyValuePair<string, RpcWork>(m, RpcWork.Plumbing))
            .Concat(Handlers().SelectMany(h => h.RegisteredWork))
            .GroupBy(kv => kv.Key, StringComparer.Ordinal).Select(g => g.First());

    /// <summary>
    /// Features of the daemon's own dispatch rather than a handler's. <see cref="RemoteWindowFeature"/>: this
    /// daemon reads <c>remote: true</c> beside <c>window: true</c> and keeps the local-window acts from a remote
    /// window (<see cref="ServerClient.IsLocalWindow"/>). A web host relays a phone to a daemon only when it
    /// says so — an older one would take the relay for the user's local window.
    /// </summary>
    private static readonly string[] OwnFeatures = [RemoteWindowFeature];

    /// <summary>See <see cref="OwnFeatures"/>.</summary>
    internal const string RemoteWindowFeature = "window.remote";

    /// <summary>Every option-level feature this daemon declares: its own, and every handler's (<see cref="RpcHandlerBase.RegisteredFeatures"/>).</summary>
    internal IEnumerable<string> RegisteredFeatures() => OwnFeatures.Concat(Handlers().SelectMany(h => h.RegisteredFeatures));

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
    private readonly SessionRpcHandler _sessionHandler;
    private readonly PsRpcHandler _psHandler;
    private readonly FileRpcHandler _fileHandler;
    /// <summary>The read-only legacy reader of Copilot SDK chat transcripts (<c>copilot.transcript</c>).</summary>
    private readonly LegacyCopilotTranscripts _copilotTranscripts;
    private readonly AcpRpcHandler _acpHandler;

    private readonly ProcessRpcHandler _processHandler;
    private readonly OperationStore _operations = new();

    /// <summary>Test seam: the runs it knows.</summary>
    internal OperationStore OperationsForTest => _operations;
    private readonly OperationRpcHandler _operationHandler;
    // The event bus (docs/design/process-model §4): producers below emit into it; events.* serves it.
    private readonly Events.EventBus _events = new();
    private Events.EventLog? _eventLog;
    private Events.EventRpcHandler _eventHandler = null!;
    /// <summary>A pending stop or replace of this daemon: the warning every terminal gets (Shutdown/).</summary>
    private Shutdown.ShutdownPlanner _shutdown = null!;
    /// <summary>The daemon's own notices about this host (shutdown, upgrade, busy), in the host's post queue.</summary>
    private Posts.HostNotices _hostNotices = null!;
    private Addons.AgentSetupOffer? _agentSetupOffer;
    private readonly UnsavedChoices _unsavedChoices = new();
    private Shutdown.ShutdownRpcHandler _shutdownHandler = null!;

    /// <summary>
    /// Test seam: the planner the DRAIN gate asks (<see cref="RefuseIfDrainingAsync"/>), so a test can put the daemon into a
    /// pending until-idle plan driven by a fake host instead of real working terminals. The shutdown RPCs keep the real one.
    /// </summary>
    internal void UseDrainPlannerForTests(Shutdown.ShutdownPlanner planner) => _shutdown = planner;

    /// <summary>
    /// Test seam, before the first request: a test daemon opens no vault, so a test that needs one gives it the handler over
    /// its own, made with this daemon's clients.
    /// </summary>
    internal void UseSecretsForTests(Func<ConcurrentDictionary<string, ServerClient>, Secrets.SecretRpcHandler> make) =>
        _secretHandler = make(_clients);
    /// <summary><c>check.*</c>: the build/test/lint runs this host's terminals ran (docs/features/checks.md).</summary>
    private Checks.CheckRpcHandler _checkHandler = null!;
    private Checks.CheckStore? _checkStore;
    private Capabilities.ProjectView.ProjectSummaryRpcHandler _projectSummaryHandler = null!;
    private Capabilities.ProjectWork.ProjectWorkRpcHandler _projectWorkHandler = null!;
    internal Capabilities.ProjectWork.HostWork ProjectWorkForTests => _projectWorkHandler.Host;
    private Capabilities.ProjectWork.ProjectOverviewRpcHandler _projectOverviewHandler = null!;
    private Capabilities.ProjectWork.ProjectGoalRpcHandler _projectGoalHandler = null!;
    private Capabilities.ProjectWork.ProjectTalkRpcHandler _projectTalkHandler = null!;
    private readonly Capabilities.MachineOutlook.MachineOutlookRpcHandler _machineOutlookHandler = new();
    private readonly Capabilities.AccountOutlook.AccountOutlookRpcHandler _accountOutlookHandler = new();
    private Capabilities.AgentCommands.AgentCommandsRpcHandler _agentCommandsHandler = null!;
    private Capabilities.Serve.ServeRpcHandler _serveHandler = null!;
    private Capabilities.UiActions.UiActionRpcHandler _uiActionHandler = null!;
    /// <summary><c>start.found</c>: what is on this computer to start with (docs/features/start-page.md).</summary>
    private readonly Capabilities.Start.StartRpcHandler _startHandler = new();
    /// <summary><c>firstTask.*</c>: whether the person's first task has happened, and what may be asked after it.</summary>
    private FirstTask.FirstTaskRpcHandler _firstTaskHandler = null!;
    private Capabilities.ClaudeAccounts.ClaudeAccountsRpcHandler _claudeAccountsHandler = null!;
    /// <summary><c>fleet.*</c>: owns the lease table on the local daemon, forwards through the window elsewhere.</summary>
    private Fleet.FleetRpcHandler _fleetHandler = null!;
    private readonly DesktopRpcHandler _desktopHandler;
    /// <summary><c>browser.watch</c>: browser panel telemetry pushed to watchers (docs/features/browser-watch.md).</summary>
    private readonly BrowserWatchRpcHandler _browserWatchHandler;
    /// <summary>
    /// The desktops database's store: one connection held open for the daemon's life, closed in
    /// <see cref="DisposeAsync"/>. Left open, Windows keeps <c>desktops.db</c> locked after dispose, so a
    /// test daemon's private state directory could not be removed.
    /// </summary>
    private readonly SessionStore _desktopStore;
    private readonly MessageRpcHandler _messageHandler;
    private readonly Provenance.ProvenanceRpcHandler _provenanceHandler;
    /// <summary>The smart cd across hosts (smartcd.lookup, and lookups relayed through the window).</summary>
    private readonly SmartCd.SmartCdRpcHandler _smartCdHandler;

    /// <summary>Usage counts kept in memory for the window's backend to collect (<c>telemetry.drain</c>).</summary>
    private readonly TelemetryRpcHandler _telemetryHandler = new();
    private readonly FormatsRpcHandler _formatsHandler;
    private PromptCache.PromptCacheRpcHandler _promptCacheHandler = null!;
    private Proof.ProofRpcHandler _proofHandler = null!;
    private Settings.SettingsFile<Proof.ProofSettings> _proofSettings = null!;
    private Settings.SettingsFile<CommandPolicy.CommandPolicySettings>? _commandPolicySettings;
    private CommandPolicy.CommandPolicyRpcHandler _commandPolicyHandler = null!;
    private readonly BuildStatus.BuildStatusRpcHandler _buildStatusHandler = new();
    /// <summary><c>guard.check</c>: the hub step guard's answer for a step a terminal's shim caught (HubGuard/HubStepGuard).</summary>
    private readonly HubGuard.HubStepGuardRpcHandler _hubStepGuardHandler = new();
    // Status-bar items (docs/features/status-items.md): pushed by terminals, and the window's configured commands.
    private readonly StatusItems.StatusRpcHandler _statusHandler = new();
    private Leftovers.LeftoverWatch? _leftovers;
    private Leftovers.LeftoverRpcHandler _leftoverHandler = null!;
    private Lifetimes.LifetimeRpcHandler _lifetimeHandler = null!;
    private Lifetimes.LifetimeKeeper? _wiredLifetimes;
    /// <summary>Throws before <see cref="WireLifetimes"/>: whoever was wired with nothing would record nothing, and nobody would notice.</summary>
    private Lifetimes.LifetimeKeeper _lifetimes => _wiredLifetimes ?? throw new InvalidOperationException("the lifetime records are wired after what needs them");
    private Settings.SettingsFile<Containers.ContainerSettings>? _containerSettings;
    private Containers.ContainerIdleStop? _containerStop;
    private Containers.ContainerRpcHandler _containerHandler = null!;
    private Settings.SettingsFile<Cleanup.CleanupSettings>? _cleanupSettings;
    private Cleanup.DiskCleanup? _diskCleanup;
    private Cleanup.CleanupRpcHandler _cleanupHandler = null!;
    private Conversations.ConversationRpcHandler _conversationHandler = null!;
    private Conversations.ConversationList _conversations = null!;
    private Branches.MergedCleanup? _mergedCleanup;
    private Branches.MergedCleanupRpcHandler _mergedCleanupHandler = null!;
    private Addons.AddonSupervisor? _addons;
    private Addons.AddonSupervisor? _services;
    private Addons.AddonRpcHandler _addonHandler = null!;
    private Addons.ServiceRpcHandler _serviceHandler = null!;
    private readonly Surfaces.SurfaceRpcHandler _surfaceHandler;
    private IDisposable? _autoContinueRegistration;
    private readonly Projects.ProjectRpcHandler _projectHandler;
    private readonly Posts.PostRpcHandler _noticeHandler;
    /// <summary><c>backlog.*</c>: this host's queue of agent sessions, started as capacity frees (docs/design/backlog/DESIGN.md).</summary>
    private Backlog.BacklogRpcHandler _backlogHandler = null!;
    // The open Program Question / Edit protocol over the posts (docs/protocols), and its endpoint (production only).
    private ProgramQuestion.ProgramQuestionService? _pqService;
    private ProgramQuestion.ProgramQuestionListener? _pqListener;
    private readonly SmRpcHandler _smHandler;

    /// <summary>The console prompts of this daemon's commands (tests shorten its budgets).</summary>
    internal ConsolePromptBroker ConsolePrompts => _smHandler.Prompts;

    /// <inheritdoc cref="SmRpcHandler.SendStop"/>
    internal Func<CancellationTokenSource, Task> SendStopForTest { set => _smHandler.SendStop = value; }
    // The daemon's one ready-built PowerShell host (SpareHostPool). Only Program enables it.
    private SpareHostPool<SpareHost>? _spareHosts;
    private readonly SmRuntimeRpcHandler _smRuntimeHandler;
    internal SmRuntimeRpcHandler SmRuntime => _smRuntimeHandler;
    private readonly NetRpcHandler _netHandler;
    private Secrets.SecretRpcHandler _secretHandler;
    private readonly WebDeviceRpcHandler _webDeviceHandler;
    private readonly Capabilities.CapabilityComposition _capabilities;
    /// <summary>
    /// Durable transcripts — console timelines, agent chats, pipes streams — so a daemon restart
    /// loses the processes but not the record of what they did. Null when switched off. An
    /// in-process test daemon (nonzero port) keeps these in a private
    /// temp directory (<see cref="_isolatedStateRoot"/>) that is removed on dispose, so a test
    /// never reads, or leaves, or races on a developer's real state — the same trap
    /// <c>SessionStore()</c> fell into with the live database.
    /// </summary>
    private readonly TranscriptStore? _transcripts;
    private readonly string? _isolatedStateRoot;
    private readonly bool _hubForTests;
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
    /// <summary>The SERVER lifetime: every client's read loop and every handler runs under it; cancelled by DisposeAsync only.</summary>
    private CancellationTokenSource? _acceptCts;
    /// <summary>
    /// The listener's own lifetime, under the server's. A live upgrade gives the endpoint to its successor by
    /// cancelling THIS (ReleaseEndpointAsync): the clients already connected — among them the one that asked for the
    /// upgrade and is waiting for its reply — keep being served. It used to cancel the server lifetime, which ended
    /// every client's loop and every handler mid-reply; the requester saw the daemon close without answering and the
    /// donor never ran its exit (found by the install test on a Windows box).
    /// </summary>
    private CancellationTokenSource? _listenCts;
    private Task? _acceptTask;
    private int _disposed;
    private readonly bool _localMode;

    public string SocketPath => _socketPath;

    /// <summary>Test seam: the directory this daemon reads agent templates from (its temp root's, for a test daemon).</summary>
    internal string TemplatesDirectoryForTest => _processHandler.Templates.Directory;

    /// <summary>
    /// The Unix domain socket path the server is listening on in local mode.
    /// Empty until <see cref="StartLocalAsync"/> has bound the socket.
    /// </summary>
    public string LocalSocketPath { get; private set; } = string.Empty;

    /// <summary>
    /// True while this daemon is the one serving its local socket: bound, not handed to a live upgrade's successor, not
    /// disposed. Only then may it (re)write the discovery entry, which names whoever serves the socket.
    /// </summary>
    public bool ServesLocalSocket => _localMode && _boundSocket && !HandedOver && Volatile.Read(ref _disposed) == 0;

    /// <summary>
    /// The authentication key that bridge clients must provide before issuing commands.
    /// In local mode this is unused because local clients are trusted.
    /// </summary>
    public string AuthKey { get; }

    /// <summary>The remote daemon. <paramref name="desktops"/> is the user's, opened by <see cref="DesktopStoreStart"/>, and this server's from here on.</summary>
    public SessionServer(SessionStore desktops) : this(isolatedStateRoot: null, desktops: desktops)
    {
    }

    /// <summary>
    /// A remote-mode daemon (auth key required, as on a WSL/SSH host) whose every persisted thing —
    /// the desktops database, the transcripts — lives in a private temp
    /// directory removed on dispose, under a socket name private to it. For in-process tests ONLY:
    /// the parameterless constructor opens the user's real <c>desktops.db</c> and runs migrations
    /// on it, so every in-process suite used to migrate the developer's live daemon database — and
    /// failed outright once a newer build had moved it to a schema this tree cannot read. The
    /// <c>SessionStore()</c> trap again; <c>TestHygieneInvariantTests.R7</c> keeps tests off the
    /// parameterless constructor.
    /// </summary>
    /// <summary>The review archive (<c>reviews.db</c>) beside this daemon's other data; a test daemon's in its temp root.</summary>
    /// <summary>
    /// This host's project registry (<c>projects.db</c>) beside its other data — a test daemon's in its
    /// temp root, or in memory for a seeded local test daemon with no root — fed by every repository
    /// identity the daemon reads and every program it starts.
    /// </summary>
    /// <summary>
    /// The agent each project last started on this host (D10): <c>acp-agents.db</c> beside <c>projects.db</c> (a test
    /// daemon's in its temp root), keyed by the project registry's key for a chat's directory.
    /// </summary>
    private void WireAcpLastAgents()
    {
        var dir = _isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        _acpHandler.LastAgents = new AcpLastAgentStore(Path.Combine(dir, "acp-agents.db"));
        var repos = _smHandler.Repos;
        _acpHandler.ProjectKeyOf = cwd => Projects.ProjectRegistry.KeyOf(repos.Get(cwd), cwd);
    }

    private static (Projects.ProjectRpcHandler Projects, Posts.PostRpcHandler Notices) OpenProjects(string? isolatedStateRoot,
        Capabilities.RepoIdentityCache repos, ProcessRpcHandler processes, UnsavedChoices unsaved)
    {
        var dir = isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        // A test daemon's projects are all in temp folders: it judges none unless the test does.
        var offer = isolatedStateRoot is null ? new Projects.ProjectOffer(Projects.FolderPlaces.ForThisHost()) : null;
        var handler = new Projects.ProjectRpcHandler(new Projects.ProjectRegistry(Path.Combine(dir, "projects.db"), offer: offer))
        {
            ResolveRepo = cwd => repos.Get(cwd),
        };
        repos.Observed = (cwd, identity) => handler.Observe(cwd, identity, opened: false);
        processes.Opened = (cwd, identity) => handler.Observe(cwd, identity, opened: true);
        // Everything posted to the user — each project's notices and every question asked beside a terminal — beside
        // the registry it is keyed by. posts.db imports notices.db and reviews.db once (copy, never move).
        var postsPath = Path.Combine(dir, "posts.db");
        var posts = new Posts.PostStore(postsPath,
            legacy: new Posts.PostLegacySources(Path.Combine(dir, "notices.db"), Path.Combine(dir, "reviews.db"), Posts.PostRpcHandler.LegacyProjectOf),
            disk: new DiskSpaceGuard(postsPath, DiskSpaceGuard.HostFloor, "post store writes"));
        offer?.Reasons.Add(new("unread notices", Keys: () => posts.IsPersistent ? posts.UnreadProjects() : null,
            Move: m => posts.MoveProject(m.From, m.To, m.ToName)));
        processes.TileStarts.OpenFile = posts.OpenFile;
        processes.TileStarts.Load();
        var notices = new Posts.PostRpcHandler(posts, handler)
        {
            // A terminal, or an /acp chat acting through BeagleTerm's MCP server (AgentChatCallers): the window
            // shows the chat as the sender.
            DescribeProcess = pid => processes.TryGetLiveProcess(pid, out var p)
                ? (processes.NameOf(pid) ?? p.Model.Name, p.DetectedAgent, p.LaunchCwd)
                : AgentChatCallers.Of(pid) is { } chat ? (chat.Name, chat.Agent, chat.Cwd) : null,
        };
        // A listed terminal names the project it was started in; "New terminal here" opens one in a project's checkout.
        processes.ProjectOfCwd = cwd => notices.ProjectFor(cwd, null) is var (key, name) && key != Posts.AnswerDelivery.UnfiledKey
            ? (key, name) : null;
        processes.BranchOfCwd = cwd => TerminalPlaceFacts.BranchOf(handler.ResolveRepo(cwd));
        processes.ProjectRoot = key => Projects.ProjectRegistry.RootOf(handler.Registry.Get(key));
        // Project-scoped tool config (docs/features/project-config.md): read here, trusted on first use
        // through a notice in the project's queue, the answers kept beside the registry.
        // The user's own config is ~/.beagleterm/config; a test daemon reads its own temp root, never the developer's.
        var userConfig = isolatedStateRoot is null ? BeagleTermPaths.UserToolConfigDirectory() : Path.Combine(isolatedStateRoot, "user-config");
        var config = new Projects.ProjectConfigService(
            new Projects.ProjectTrustStore(Path.Combine(dir, "project-trust.json"), unsaved: unsaved), notices.Store, handler.Registry,
            userDirectory: userConfig)
        {
            ResolveRepo = cwd => repos.Get(cwd),
        };
        handler.Config = config;
        processes.DockLinesFor = config.DockLinesFor;
        processes.RecognizersFor = cwd => config.RecognizersFor(cwd, ask: false);
        notices.Carries = config.Answer;
        return (handler, notices);
    }

    /// <summary>The mailboxes, kept in this daemon's <c>posts.db</c> beside the posts (<see cref="MailboxStore"/>).</summary>
    private static ProcessMailboxes OpenMailboxes(string? isolatedStateRoot)
    {
        var path = Path.Combine(isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "posts.db");
        return new ProcessMailboxes(new MailboxStore(path, new DiskSpaceGuard(path, DiskSpaceGuard.HostFloor, "mailbox writes")));
    }

    /// <param name="hub">As the daemon of the machine that keeps the turns others take.</param>
    internal static SessionServer CreateIsolatedForTests(bool hub = false) =>
        new(NewTestStateRoot("bt-daemon-remote-"), hub);

    /// <summary>
    /// Where test daemons' state roots go: the test run's own temp root, which the test assembly sets
    /// at load (its <c>TestTemp.Root</c>, removed when the run ends); the temp directory otherwise.
    /// </summary>
    internal static string? TestStateRootParent { get; set; }

    /// <summary>
    /// Where test daemons' sockets go: the test run's own short directory, which the test assembly sets at load and
    /// removes when the run ends; the per-user socket directory otherwise. Every daemon leaves its bind lock
    /// (<see cref="LocalSocketGuard.LockForBindAsync"/>) beside its socket, because deleting it would reopen the race it
    /// closes. A real daemon reuses one name; every test daemon has its own. A production daemon never reads this.
    /// </summary>
    internal static string? TestSocketRoot { get; set; }

    /// <summary>
    /// A test daemon's socket path, by the product's own rule with <see cref="TestSocketRoot"/> as the runtime root. One
    /// directory for all of them, not one each: two daemons of the same seed must name the same socket.
    /// </summary>
    private static string TestSocketPath(string name)
    {
        var inputs = BeagleTerm.Utilities.SocketPathBuilder.CurrentInputs(BeagleTerm.Utilities.PathSettings.Current);
        return BeagleTerm.Utilities.SocketPathBuilder.Build(name, TestSocketRoot is { } root ? inputs with { RuntimeRoot = root } : inputs);
    }

    /// <summary>
    /// A test daemon's private state root: a new, randomly named directory in the run's temp root, as
    /// <c>mktemp -d</c> makes one, removed on dispose — and with the run's root if a dispose never ran.
    /// Never a fixed shared parent: every root used to sit under <c>$TMPDIR/beagleterm-test-daemon/</c>,
    /// which every run on a machine shared, so each daemon a test failed to dispose stayed there for good.
    /// </summary>
    private static string NewTestStateRoot(string prefix)
    {
        var parent = TestStateRootParent ?? Path.GetTempPath();
        return Directory.CreateDirectory(Path.Combine(parent, prefix + Guid.NewGuid().ToString("N")[..12])).FullName;
    }

    /// <summary>
    /// A second test daemon over the SAME isolated root as <paramref name="donor"/>: the same socket
    /// path, data and transcripts, exactly as a successor on a real host — for live-upgrade tests.
    /// </summary>
    /// <summary>A test daemon's private state root (its ledger, data, transcripts), or null for a production one.</summary>
    internal string? IsolatedStateRootForTests => _isolatedStateRoot;

    /// <summary>Test seam: <c>firstTask.*</c> as this daemon wired it.</summary>
    internal FirstTask.FirstTaskRpcHandler FirstTaskForTests => _firstTaskHandler;

    /// <summary>Test seam: the mailboxes of this daemon.</summary>
    internal ProcessMailboxes MailboxesForTests => _messageHandler.Mailboxes;

    /// <summary>Test seam: the posts of this daemon.</summary>
    internal Posts.PostStore PostsForTests => _noticeHandler.Store;

    /// <summary>Test seam: what follows this daemon's agents to the process that resumes them.</summary>
    internal ConversationFollow FollowForTests => _follow;

    /// <summary>The <c>process.*</c> handler, for tests that check what it holds.</summary>
    internal ProcessRpcHandler ProcessHandlerForTests => _processHandler;

    /// <summary>The terminals of the older kind (<c>session.*</c>).</summary>
    internal SessionRpcHandler SessionHandlerForTests => _sessionHandler;

    /// <summary>Test seam: a chat whose agent runs, without one.</summary>
    internal void SeedChatForTests(string sessionId) => _acpHandler.SeedAttachedJournalSessionForTest(sessionId, "window");
    internal DesktopRpcHandler DesktopsForTests => _desktopHandler;

    internal System.Collections.Concurrent.ConcurrentDictionary<string, SessionManagerInstance> SessionManagersForTests => _sessionManagers;

    /// <summary>Test seam: the queue this daemon works off.</summary>
    internal Lifetimes.LifetimeKeeper LifetimesForTests => _lifetimes;
    internal Backlog.BacklogService BacklogForTests => _backlogHandler.Service;

    /// <summary>The <c>project.summary</c> handler as this daemon wired it, for tests.</summary>
    internal Capabilities.ProjectView.ProjectSummaryRpcHandler ProjectSummaryForTests => _projectSummaryHandler;

    /// <summary>Done once a pass over the conversations that began after this call has ended. Test seam.</summary>
    internal Task ConversationsSettledForTestsAsync() => _follow?.Schedule() ?? Task.CompletedTask;

    /// <summary>Test seam: every transcript write so far has landed (or <c>""</c> without a store).</summary>
    internal async Task FlushTranscriptsForTestsAsync()
    {
        if (_transcripts is { } t) await t.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Test seam: the store whose one writer puts every transcript and queue on disk.</summary>
    internal TranscriptStore? TranscriptsForTests => _transcripts;

    /// <summary>Test seam: a program that ends now keeps its resume record, as in a stop.</summary>
    internal bool KeepsResumeRecordsForTests => _transcripts?.DaemonStopping == true;

    /// <summary>Test seam: the text of every transcript file this daemon wrote, live and archived.</summary>
    internal string ReadAllTranscriptsForTests() => _transcripts is { } t && Directory.Exists(t.Root)
        ? string.Join("\n", Directory.EnumerateFiles(t.Root, "*", SearchOption.AllDirectories).Select(File.ReadAllText))
        : "";

    /// <summary>Test seam: leave the isolated state root on dispose, for a test that reads what the dispose wrote.</summary>
    internal bool KeepStateRootOnDisposeForTests { get; set; }

    internal static SessionServer CreateSuccessorForTests(SessionServer donor) =>
        new(donor._isolatedStateRoot ?? throw new InvalidOperationException("only an isolated test daemon has a test successor"), donor._hubForTests) { AdoptsFromDonor = true };

    private SessionServer(string? isolatedStateRoot, bool hubForTests = false, SessionStore? desktops = null)
    {
        _isolatedStateRoot = isolatedStateRoot;
        _hubForTests = hubForTests;
        _socketPath = isolatedStateRoot is null
            ? BeagleTerm.Utilities.SocketPathBuilder.Build("session-server")
            : TestSocketPath($"session-server-{Path.GetFileName(isolatedStateRoot)}");
        _pidPath = Path.ChangeExtension(_socketPath, ".pid");
        _authKeyPath = _socketPath + ".key";
        AuthKey = TerminalSocketAuth.GenerateKey();
        _transcripts = isolatedStateRoot is null
            ? OpenTranscripts()
            : new TranscriptStore(Path.Combine(isolatedStateRoot, "transcripts"));
        _psHandler = new PsRpcHandler(_managerRegistry);
        _fileHandler = new FileRpcHandler(ManagerCwd);
        _copilotTranscripts = new LegacyCopilotTranscripts(_transcripts);
        _acpHandler = new AcpRpcHandler(_clients, _transcripts);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients, _transcripts, _operations);
        // An /acp agent's commands run as terminals of this daemon (ACP client terminals: AcpTerminalHost).
        _acpHandler.UseProcesses(_processHandler);
        _operationHandler = new OperationRpcHandler(_operations, _processHandler, _clients);
        _desktopStore = desktops ?? new SessionStore(Path.Combine(isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "desktops.db"));
        _desktopHandler = new DesktopRpcHandler(new LayoutService(_desktopStore, msg => ServerLog.Log(msg), keepsAWindowTab: false));
        _messageHandler = new MessageRpcHandler(_processHandler, _desktopHandler.DesktopsByDaemonProcess, OpenMailboxes(isolatedStateRoot));
        _surfaceHandler = new Surfaces.SurfaceRpcHandler(_messageHandler.Resolve);
        _desktopHandler.DesktopClosed = _surfaceHandler.Store.ClosePicksOf;
        _callers = new CallerDirectory(_clients) { Consent = _surfaceHandler.Consent };
        _callers.NameOf = _processHandler.NameOf;
        _processHandler.ProcessGone = pid =>
        {
            _messageHandler.Inbox.Forget(pid);
            _messageHandler.OnProcessGone(pid);
            _surfaceHandler.OnProcessGone(pid);
            _inboxFollow?.ProcessGone(pid);
            _follow?.Changed(pid);
            _fleetHandler?.OnProcessGone(pid);
            _statusHandler.OnProcessGone(pid);
            _uiActionHandler?.OnProcessGone(pid);
        };
        // An /acp chat's identity ends with the chat (AgentChatCallers): what it asked goes as a terminal's does.
        _acpHandler.ChatCallerEnded = id => _processHandler.ProcessGone?.Invoke(id);
        _processHandler.CreateWindowDesktop = _desktopHandler.CreateForWindow;
        // `bctl term create --readonly --desktop D`: the windows place the new terminal (desktop.placeRequested).
        _processHandler.NotifyWindows = _desktopHandler.Feed.NotifyWindows;
        _messageHandler.Feed = _desktopHandler.Feed;
        // Where a process came from (docs/features/provenance.md): this host's terminals, and the window for the rest.
        _provenanceHandler = new Provenance.ProvenanceRpcHandler(_processHandler, _messageHandler, _desktopHandler.DesktopsByDaemonProcess)
        {
            HoldsShell = tab => _smHandler!.Holds(SmStopSelector.Key(tab)),
            Feed = _desktopHandler.Feed,
        };
        // A real daemon's engine only (Program): a test daemon answers smartcd.lookup with nothing.
        _smartCdHandler = new SmartCd.SmartCdRpcHandler(() => _isolatedStateRoot is null ? SmartCd.SmartCdEngine.Current : null)
        {
            Feed = _desktopHandler.Feed,
        };
        // A test daemon reads templates from its own temp root, never the developer's config.
        if (_isolatedStateRoot is { } templatesRoot)
            _processHandler.Templates = new Templates.AgentTemplateStore(() => Path.Combine(templatesRoot, "templates"));
        _processHandler.DesktopsOfProcesses = _desktopHandler.DesktopsByDaemonProcess;
        _processHandler.TileStarts.RowProcess = _desktopHandler.DaemonProcessOfTile;
        _processHandler.TileStarts.RowTile = _desktopHandler.TileOfDaemonProcess;
        _processHandler.TileStarts.HasConsole = _desktopHandler.HasProcess;
        _desktopHandler.TerminalRecorded = _processHandler.TileStarts.Recorded;
        _processHandler.RecordedOnDesktops = _desktopHandler.RecordedDaemonProcesses;
        // A terminal's name (docs/design/terminal-names.md): the user's names on this daemon's desktop rows, a rename's
        // way onto them, and each agent conversation's last title, kept beside desktops.db across restarts.
        _processHandler.UserNamedOnDesktops = _desktopHandler.UserNamedDaemonProcesses;
        _processHandler.RowsRenamed = _desktopHandler.NameRowsOf;
        _processHandler.NameMemory = new TerminalNameMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "terminal-names.json"));
        // The permission level the user last chose per agent and project (AcpPermissionMemory), beside it.
        _acpHandler.PermissionMemory = new AcpPermissionMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "acp-permissions.json"), unsaved: _unsavedChoices);
        _acpHandler.ReviewRules = new ReviewRuleStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "review-rules.json"));
        _acpHandler.ChatLevels = new AcpPermissionMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "acp-chat-permissions.json"),
            what: "the permission level of an agent chat", unsaved: _unsavedChoices);
        _desktopHandler.Window.HolderOf = _processHandler.HolderClientIdOf;
        _desktopHandler.Window.ProjectOf = _processHandler.ProjectKeyOf;
        _browserWatchHandler = new BrowserWatchRpcHandler(_desktopHandler.Window);
        _smHandler = new SmRpcHandler(_managerRegistry, _transcripts, _clients)
        {
            AdoptCommandTerminal = _processHandler.AdoptCommandTerminal,
            PlaceOfCwd = _processHandler.PlaceOfCwd,
        };
        _processHandler.Repos = _smHandler.Repos;
        _surfaceHandler.ResolveRepo = cwd => _smHandler.Repos.Get(cwd);
        (_projectHandler, _noticeHandler) = OpenProjects(_isolatedStateRoot, _smHandler.Repos, _processHandler, _unsavedChoices);
        WireChatPlaces();
        _inboxFollow = WireInboxFollow();
        WireNoticeAnswers();
        _follow = WireConversationFollow();
        WireAcpLastAgents();
        // desktop.shutdown ends the work its rows record here through the stop RPCs' own paths.
        _desktopHandler.ProjectConfig = _projectHandler.Config;
        _desktopHandler.WorkStop = new DesktopWorkStop(_smHandler, _acpHandler, localHost: _localMode, resumeStore: _transcripts,
            own: new OwnHostProof(Path.Combine(isolatedStateRoot ?? BeagleTermPaths.DataDirectory, OwnHostProof.LedgerFile), _transcripts,
                byAddress: OwnHostProof.AnswersSshHere(_localMode)), startOf: _processHandler.TileStarts.Of,
            tileOf: id => _desktopHandler.TileOfDaemonProcess(id) ?? _processHandler.TileStarts.TileOf(id),
            continuedBy: _processHandler.TileStarts.ContinuedBy, onAnother: _desktopHandler.IsOnAnotherDesktop,
            inlineOf: _processHandler.TileStarts.InlineOf)
            { Ended = ForgetForRestart };
        _smRuntimeHandler = new SmRuntimeRpcHandler(_sessionManagers);
        _netHandler = new NetRpcHandler();
        // A remote daemon has no vault: what it holds is leased to it, in memory (SPEC §5.2).
        _secretHandler = new Secrets.SecretRpcHandler(null, Secrets.SecretLeaseCache.Process, clients: _clients);
        _sessionHandler = new SessionRpcHandler(_sessions, _clients, _sessionManagers, _psHandler);
        // A new web device's approval card: asked by the web host, answered only in the local window.
        _webDeviceHandler = new WebDeviceRpcHandler(_clients);
        _capabilities = Capabilities.CapabilityComposition.Create(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, _unsavedChoices);
        _formatsHandler = new FormatsRpcHandler(new ViewerFormatsBook(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "viewer-formats.json")));
        _acpHandler.FindAttached = _capabilities.Paste.FindAttachedAsync;
        // `bctl http` opens its panel beside the calling terminal through the window relay.
        _capabilities.Http.OpenInWindow = _desktopHandler.Window.CallForAsync;
        WireEvents();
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
    /// <param name="desktops">The user's desktops, opened by <see cref="DesktopStoreStart"/>; null opens this server's own file.</param>
    public SessionServer(int port, SessionStore? desktops = null)
    {
        _localMode = true;
        _socketPath = port == 0
            ? BeagleTerm.Utilities.SocketPathBuilder.Build("local-server")
            : TestSocketPath($"local-server-{port}-{Environment.ProcessId}");
        _pidPath = string.Empty;
        _authKeyPath = string.Empty;
        AuthKey = string.Empty;
        if (port == 0)
        {
            _transcripts = OpenTranscripts();
        }
        else
        {
            // Unique per INSTANCE, not per seed: two daemons seeded alike in one process (the
            // live-socket refusal tests do exactly this) must not share a directory that the
            // first one to dispose deletes.
            _isolatedStateRoot = NewTestStateRoot($"bt-daemon-local-{port}-");
            _transcripts = new TranscriptStore(Path.Combine(_isolatedStateRoot, "transcripts"));
        }
        _psHandler = new PsRpcHandler(_managerRegistry);
        _fileHandler = new FileRpcHandler(ManagerCwd);
        _copilotTranscripts = new LegacyCopilotTranscripts(_transcripts);
        _acpHandler = new AcpRpcHandler(_clients, _transcripts);
        _processHandler = new ProcessRpcHandler(_sessionManagers, _clients, _transcripts, _operations);
        // An /acp agent's commands run as terminals of this daemon (ACP client terminals: AcpTerminalHost).
        _acpHandler.UseProcesses(_processHandler);
        _operationHandler = new OperationRpcHandler(_operations, _processHandler, _clients);
        _desktopStore = desktops ?? new SessionStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "desktops.db"));
        _desktopHandler = new DesktopRpcHandler(new LayoutService(_desktopStore, msg => ServerLog.Log(msg), keepsAWindowTab: false));
        _messageHandler = new MessageRpcHandler(_processHandler, _desktopHandler.DesktopsByDaemonProcess, OpenMailboxes(_isolatedStateRoot));
        _surfaceHandler = new Surfaces.SurfaceRpcHandler(_messageHandler.Resolve);
        _desktopHandler.DesktopClosed = _surfaceHandler.Store.ClosePicksOf;
        _callers = new CallerDirectory(_clients) { Consent = _surfaceHandler.Consent };
        _callers.NameOf = _processHandler.NameOf;
        _processHandler.ProcessGone = pid =>
        {
            _messageHandler.Inbox.Forget(pid);
            _messageHandler.OnProcessGone(pid);
            _surfaceHandler.OnProcessGone(pid);
            _inboxFollow?.ProcessGone(pid);
            _follow?.Changed(pid);
            _fleetHandler?.OnProcessGone(pid);
            _statusHandler.OnProcessGone(pid);
            _uiActionHandler?.OnProcessGone(pid);
        };
        // An /acp chat's identity ends with the chat (AgentChatCallers): what it asked goes as a terminal's does.
        _acpHandler.ChatCallerEnded = id => _processHandler.ProcessGone?.Invoke(id);
        _processHandler.CreateWindowDesktop = _desktopHandler.CreateForWindow;
        // `bctl term create --readonly --desktop D`: the windows place the new terminal (desktop.placeRequested).
        _processHandler.NotifyWindows = _desktopHandler.Feed.NotifyWindows;
        _messageHandler.Feed = _desktopHandler.Feed;
        // Where a process came from (docs/features/provenance.md): this host's terminals, and the window for the rest.
        _provenanceHandler = new Provenance.ProvenanceRpcHandler(_processHandler, _messageHandler, _desktopHandler.DesktopsByDaemonProcess)
        {
            HoldsShell = tab => _smHandler!.Holds(SmStopSelector.Key(tab)),
            Feed = _desktopHandler.Feed,
        };
        // A real daemon's engine only (Program): a test daemon answers smartcd.lookup with nothing.
        _smartCdHandler = new SmartCd.SmartCdRpcHandler(() => _isolatedStateRoot is null ? SmartCd.SmartCdEngine.Current : null)
        {
            Feed = _desktopHandler.Feed,
        };
        // A test daemon reads templates from its own temp root, never the developer's config.
        if (_isolatedStateRoot is { } templatesRoot)
            _processHandler.Templates = new Templates.AgentTemplateStore(() => Path.Combine(templatesRoot, "templates"));
        _processHandler.DesktopsOfProcesses = _desktopHandler.DesktopsByDaemonProcess;
        _processHandler.TileStarts.RowProcess = _desktopHandler.DaemonProcessOfTile;
        _processHandler.TileStarts.RowTile = _desktopHandler.TileOfDaemonProcess;
        _processHandler.TileStarts.HasConsole = _desktopHandler.HasProcess;
        _desktopHandler.TerminalRecorded = _processHandler.TileStarts.Recorded;
        _processHandler.RecordedOnDesktops = _desktopHandler.RecordedDaemonProcesses;
        // A terminal's name (docs/design/terminal-names.md): the user's names on this daemon's desktop rows, a rename's
        // way onto them, and each agent conversation's last title, kept beside desktops.db across restarts.
        _processHandler.UserNamedOnDesktops = _desktopHandler.UserNamedDaemonProcesses;
        _processHandler.RowsRenamed = _desktopHandler.NameRowsOf;
        _processHandler.NameMemory = new TerminalNameMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "terminal-names.json"));
        // The permission level the user last chose per agent and project (AcpPermissionMemory), beside it.
        _acpHandler.PermissionMemory = new AcpPermissionMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "acp-permissions.json"), unsaved: _unsavedChoices);
        _acpHandler.ReviewRules = new ReviewRuleStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "review-rules.json"));
        _acpHandler.ChatLevels = new AcpPermissionMemory(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "acp-chat-permissions.json"),
            what: "the permission level of an agent chat", unsaved: _unsavedChoices);
        _desktopHandler.Window.HolderOf = _processHandler.HolderClientIdOf;
        _desktopHandler.Window.ProjectOf = _processHandler.ProjectKeyOf;
        _browserWatchHandler = new BrowserWatchRpcHandler(_desktopHandler.Window);
        _smHandler = new SmRpcHandler(_managerRegistry, _transcripts, _clients)
        {
            AdoptCommandTerminal = _processHandler.AdoptCommandTerminal,
            PlaceOfCwd = _processHandler.PlaceOfCwd,
        };
        _processHandler.Repos = _smHandler.Repos;
        _surfaceHandler.ResolveRepo = cwd => _smHandler.Repos.Get(cwd);
        (_projectHandler, _noticeHandler) = OpenProjects(_isolatedStateRoot, _smHandler.Repos, _processHandler, _unsavedChoices);
        WireChatPlaces();
        _inboxFollow = WireInboxFollow();
        WireNoticeAnswers();
        _follow = WireConversationFollow();
        WireAcpLastAgents();
        // desktop.shutdown ends the work its rows record here through the stop RPCs' own paths.
        _desktopHandler.ProjectConfig = _projectHandler.Config;
        _desktopHandler.WorkStop = new DesktopWorkStop(_smHandler, _acpHandler, localHost: _localMode, resumeStore: _transcripts,
            own: new OwnHostProof(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, OwnHostProof.LedgerFile), _transcripts,
                byAddress: OwnHostProof.AnswersSshHere(_localMode)), startOf: _processHandler.TileStarts.Of,
            tileOf: id => _desktopHandler.TileOfDaemonProcess(id) ?? _processHandler.TileStarts.TileOf(id),
            continuedBy: _processHandler.TileStarts.ContinuedBy, onAnother: _desktopHandler.IsOnAnotherDesktop,
            inlineOf: _processHandler.TileStarts.InlineOf)
            { Ended = ForgetForRestart };
        _smRuntimeHandler = new SmRuntimeRpcHandler(_sessionManagers);
        _netHandler = new NetRpcHandler();
        // Only the production local daemon keeps the user's vault (docs/design/secrets/SPEC.md §4.1);
        // an in-process test daemon (nonzero seed) must never open the real one, and has nothing to lend.
        if (port == 0)
        {
            var (vault, problem) = Secrets.SecretRpcHandler.TryOpen(BeagleTermPaths.SecretsDirectory, BeagleTerm.Secrets.SecretKeyProtectors.ForInstance(BeagleTermPaths.InstanceName, Environment.GetEnvironmentVariable, m => ServerLog.Log(m)));
            // Its backups (SPEC §4.4): to the folder the user chose, with a failure posted to the Inbox, never silent.
            var backup = vault is null ? null : new Secrets.SecretBackupService(vault, BeagleTermPaths.SecretsDirectory,
                BeagleTermPaths.InstanceName, Environment.MachineName, Secrets.SecretLeaseCache.Process,
                Secrets.SecretBackupHook.DefaultLogPath());
            if (backup is not null) WireBackupAlerts(backup);
            _secretHandler = new Secrets.SecretRpcHandler(vault, Secrets.SecretLeaseCache.Process, vaultProblem: problem, clients: _clients,
                backup: backup);
            // psremote:// sessions: a credential may come from the vault, and a WinRM session id is
            // remembered so a restart reattaches the same remote session.
            _smHandler.RemoteSecret = _secretHandler.CredentialValue;
            _smHandler.RemoteLedger = PsRemote.PsRemoteLedger.In(BeagleTermPaths.DataDirectory);
        }
        else
        {
            _secretHandler = new Secrets.SecretRpcHandler(null, new Secrets.SecretLeaseCache(), clients: _clients);
        }
        _sessionHandler = new SessionRpcHandler(_sessions, _clients, _sessionManagers, _psHandler);
        // A new web device's approval card: asked by the web host, answered only in the local window.
        _webDeviceHandler = new WebDeviceRpcHandler(_clients);
        _capabilities = Capabilities.CapabilityComposition.Create(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, _unsavedChoices);
        _formatsHandler = new FormatsRpcHandler(new ViewerFormatsBook(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "viewer-formats.json")));
        _acpHandler.FindAttached = _capabilities.Paste.FindAttachedAsync;
        // `bctl http` opens its panel beside the calling terminal through the window relay.
        _capabilities.Http.OpenInWindow = _desktopHandler.Window.CallForAsync;
        WireEvents();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Each step (CreateDirectory / SetUnixFileMode / Bind / WritePidFile / WriteAuthKeyFile)
        // can throw before the socket is ready; log the failing step + exception before
        // rethrowing so the failure is diagnosable instead of a silent early exit.
        try
        {
            var dir = Path.GetDirectoryName(_socketPath)!;
            BeagleTerm.Utilities.PrivateDirectory.EnsureSocketDirectory(dir);

            using var bindLock = await LocalSocketGuard.LockForBindAsync(_socketPath, BindLockWait, cancellationToken);
            await LocalSocketGuard.ClearStaleOrThrowAsync(_socketPath, m => ServerLog.Log(m), cancellationToken);

            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            _listener.Listen(LocalSocketGuard.Backlog);
            bindLock?.Dispose();
            _boundSocket = true;

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_socketPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            WritePidFile();
            WriteAuthKeyFile();

            if (TakesCrashLeftovers) await RecoverFromCrashAsync().ConfigureAwait(false);
            HoldBacklogUntilAdopted();
            var cutOperations = SayWhatWasCutOff();
            StartCrashNotes(); // first: it says what may still run elsewhere, and a window asks at once
            StartAccepting();
            StartAbandonedSweep();
            StartRestartRecord();
            BringBackCutOperations(cutOperations);
            StartJobRecovery();
            // No runspace prewarm here. The daemon's Program warms a COMPLETE PowerShellHost in
            // the background (WarmPowerShellInBackground, gated by PowerShellWarmup); a bare
            // runspace open warmed 32ms of a ~6.5s cold session and measured as no improvement.

            PtyEnvironment.DaemonSocketPath = _socketPath;
            PtyEnvironment.ViewerFormats = _formatsHandler.Book;
            await StartProgramQuestionAsync(cancellationToken);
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
        BeagleTerm.Utilities.PrivateDirectory.EnsureSocketDirectory(dir);

        // Not for a live upgrade's successor: the entry names its donor, which has just given the path up for it. (A donor
        // re-binding after a failed successor is named by the entry itself, so it does not wait either.)
        if (!AdoptsFromDonor) await LocalSocketGuard.WaitForRecordedDaemonAsync(_socketPath, m => ServerLog.Log(m), cancellationToken);
        using var bindLock = await LocalSocketGuard.LockForBindAsync(_socketPath, BindLockWait, cancellationToken);
        await LocalSocketGuard.ClearStaleOrThrowAsync(_socketPath, m => ServerLog.Log(m), cancellationToken);

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        _listener.Listen(LocalSocketGuard.Backlog);
        bindLock?.Dispose();
        _boundSocket = true;

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_socketPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        LocalSocketPath = _socketPath;
        // Only the production local daemon names itself to its terminals; a test daemon must not
        // repoint a process-wide value under its siblings.
        if (_isolatedStateRoot is null)
        {
            PtyEnvironment.DaemonSocketPath = _socketPath;
            PtyEnvironment.ViewerFormats = _formatsHandler.Book;
        }
        await StartProgramQuestionAsync(cancellationToken);

        if (TakesCrashLeftovers) await RecoverFromCrashAsync().ConfigureAwait(false);
        HoldBacklogUntilAdopted();
        var cutOperations = SayWhatWasCutOff();
        StartCrashNotes(); // first: it says what may still run elsewhere, and a window asks at once
        StartAccepting();
        StartAbandonedSweep();
        StartRestartRecord();
        BringBackCutOperations(cutOperations);
        StartJobRecovery();

        await Task.CompletedTask;
    }

    /// <summary>
    /// No program that uses this host's files may run under another session server: none is still to be taken over, and this one was
    /// not succeeded, by an upgrade or by a server that took its place while it still had work.
    /// </summary>
    private bool KnowsWhatRuns => !HandedOver && !Displaced && _follow.Settled();

    /// <summary>
    /// When the oldest program that runs here began, null when none does: attached files stay as long as one may have been given them.
    /// <see cref="DateTime.MinValue"/> while a terminal that is not here may still run, and for one whose start is not known.
    /// What the daemon itself keeps running (add-ons, services) is no agent, and would hold every file for as long as the host is up.
    /// </summary>
    internal DateTime? OldestProgram()
    {
        // Asked before the list is read: a terminal taken over in between is then in it.
        if (!KnowsWhatRuns) return DateTime.MinValue;
        var oldest = _processHandler.LiveProcesses().Where(p => !_processHandler.IsSupervised(p.Id)).Select(p => (DateTime?)p.Model.StartedAt)
            .Concat(_acpHandler.AgentStarts().Select(at => (DateTime?)at))
            .Concat(_sessionHandler.HandoverCandidates().Select(s => (DateTime?)(s.StartUnknown ? DateTime.MinValue : s.Created)))
            .Min();
        // And again: one handed over in between was in no list.
        return KnowsWhatRuns ? oldest : DateTime.MinValue;
    }

    /// <summary>
    /// Starts the once-a-second activity tick (activity states, notifications, job-control stops).
    /// Part of every listening start; internal so a test server driven over injected streams, which
    /// never listens, can run it too — a stop no keystroke started is only ever seen by this tick.
    /// </summary>
    internal void StartActivityPublisher() => EnsureActivityPublisher().Start();

    /// <summary>
    /// The activity tick's state, whether or not it ticks yet: a crash recovery adopts terminals before this daemon
    /// serves, and what they were handed with goes in here.
    /// </summary>
    private ActivityPublisher EnsureActivityPublisher()
    {
        if (_activityPublisher is { } made) return made;
        var publisher = _activityPublisher = new ActivityPublisher(_processHandler)
        {
            Bus = _events,
            Ledger = _projectSummaryHandler.Activity,
            ReadOnArrival = (pid, outcome) => _inboxFollow?.ReadsAsItAppears(pid, outcome) ?? false,
            Summarizer = _stateSummarizer,
            AgentSeen = (agent, pastShim) => _agentSetupOffer?.Seen(agent, pastShim),
        };
        _processHandler.TurnStartedAt = publisher.TurnStartedAt;
        _processHandler.StateSince = publisher.StateSince;
        return publisher;
    }

    /// <summary>Starts the periodic sweep that reaps detached-but-never-reattached SMs.</summary>
    private void StartAbandonedSweep()
    {
        StartActivityPublisher();
        _promptCacheHandler.Start();
        StartBacklogLoops();
        _settingsTimer ??= new Timer(CallbackGuard.ForTimer("settings", m => ServerLog.Log(m), LookAtSettings), null,
            Settings.ServerSettings.LookEvery, Settings.ServerSettings.LookEvery);
        _follow.Schedule();
        _abandonedSweepTimer ??= new Timer(CallbackGuard.ForTimer("abandoned session sweep", m => ServerLog.Log(m), Sweep), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
    }

    /// <summary>Takes up what somebody changed in the settings files (docs/design/live-settings.md).</summary>
    internal void LookAtSettings()
    {
        _serverSettings?.Look();
        _backlogSettings?.Look();
        _proofSettings.Look();
        _containerSettings?.Look();
        _cleanupSettings?.Look();
        _commandPolicySettings?.Look();
    }

    /// <summary>What the sweep timer does.</summary>
    internal void Sweep()
    {
        SweepAbandonedSessionManagers();
        SweepExitedProcesses();
        _follow.Schedule();
        _ = _projectHandler.Registry.ReviewIfDue();
        // Not while a terminal may still come from another daemon: every file would be held and marked, after each upgrade again.
        if (KnowsWhatRuns) _capabilities.Paste.SweepFiles();
        _backlogHandler.Service.SweepFiles();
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
            // A stop that kept processes the caller did not name (SessionManagerStopRule) asked for
            // this manager to end once they are gone: no detach TTL, and a keyed shell too.
            var released = sm.ReleaseWhenIdle;
            if (!released && (sm.DisconnectedAt is not { } at || at >= cutoff))
                continue; // Reattach clears KeptAbandonedLoggedAt itself

            // A user's shell (a desktop pane's runspace) is kept until it is shut down: its
            // variables, functions, environment and directory are state nothing can rebuild.
            // Only an explicitly configured retention limit ends one, and that loss is recorded
            // for the next connect under its key — see DetachedShellRetention.
            var expiring = !released && sm.UserOwned && sm.DisconnectedAt is { } detachedAt
                && retention.HasExpired(detachedAt, now);
            if (sm.UserOwned && !expiring && !released)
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
            // its key's lock, so the verdict is re-read and acted on under that same lock. A lock
            // that is busy means a connect, a stop or a takeover for this key is in flight right
            // now — the manager is left for the next sweep rather than waited for.
            var reaped = false;
            _managerRegistry.TryWithKeyLock(SessionManagerRegistry.LockKeyOf(sm), () =>
            {
                if (sm.HasLiveWork) return;
                var stillAt = sm.DisconnectedAt;
                if (!sm.ReleaseWhenIdle)
                {
                    if (stillAt is null || stillAt >= cutoff) return;
                    if (sm.UserOwned && !retention.HasExpired(stillAt.Value, now)) return;
                }
                // By value, everywhere: only the manager that was judged, never a replacement
                // under its id or rebound to its reattach key (orphaning one of those from the
                // index made the next reconnect lose cwd/env/history and build a third runspace).
                if (!_managerRegistry.TryRemove(sm))
                    return;
                // Recorded under the key's lock, so the connect waiting behind it reports the loss.
                // A released manager was the user's own stop: not a loss to report.
                if (!sm.ReleaseWhenIdle && sm.UserOwned && sm.IndexKey is { } reattachKey && stillAt is { } expiredAt)
                    retention.RecordExpired(reattachKey, expiredAt, now);
                try { sm.Dispose(); } catch { /* best effort */ }
                reaped = true;
            });
            if (!reaped) continue;

            // SmRpcHandler keeps per-session-manager state (the failed-stop mark) that only its
            // own close path used to drop; a sweep left it behind for the daemon's lifetime.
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
        // Same window as the process itself: a client returning inside it learns the outcome either way.
        _operations.Reap(cutoff);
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

        // Agent chats (ACP / Claude) are retained past their agent's exit for the same
        // reason exited PTYs are: a GUI that was disconnected at that moment still learns of the
        // exit when it reattaches. Only the EXITED ones age out — a detached-but-running agent is
        // never swept, because reaping it is precisely the loss this retention exists to prevent.
        // Aging out retires the live entry to a recovered one; the transcript is never deleted.
        SweepExitedAgentSessions(cutoff);
    }

    /// <summary>
    /// Retires agent chat sessions whose agent exited before <paramref name="cutoff"/> to recovered
    /// entries (<see cref="AgentSessionJournal.PruneExited"/>; transcripts are kept).
    /// </summary>
    private void SweepExitedAgentSessions(DateTime cutoff)
    {
        try
        {
            var pruned = _acpHandler.PruneExitedSessions(cutoff);
            if (pruned > 0)
                ServerLog.Log($"Retired {pruned} exited acp session(s) from the live agent journal (transcripts kept)");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Agent journal prune failed for acp: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// A termination signal (SIGTERM, SIGINT) arrived: record what it cuts off in the shutdown ledger NOW, then save.
    /// <para>
    /// Dispose records the ledger too, but late — after the listeners and watches are torn down — and a signal sender
    /// does not wait for that: a TERM-then-KILL, a supervisor's short grace, a cgroup stop. A daemon on an SSH host took
    /// a SIGTERM from outside (2026-12-19), wrote nothing after it, and its inline <c>claude</c> died with it; with no
    /// ledger the next daemon had nothing to bring back, and the terminal stayed a tombstone the user had to resume by
    /// hand. Dispose does not record again after this (<see cref="_savedOnSignal"/>). Never throws: the
    /// caller still has the run loop to end.
    /// </para>
    /// </summary>
    public void RecordAndSaveOnSignal()
    {
        // First: a hand-over that has not told the successor yet stops here, and does not take away what is recorded next.
        lock (_endMarks) _goingDown = true;
        if (!HandedOver)
        {
            try { _shutdown?.RecordAtFinalStop(); }
            catch (Exception ex) { ServerLog.Log($"signal: ledger not recorded: {ex.GetType().Name}"); }
        }
        SaveState();
        // Last: it is the largest, and the sender may not wait.
        KeepWhatIsCutOff();
        _savedOnSignal = !HandedOver;
    }

    /// <summary>
    /// The teardown does not save again after <see cref="RecordAndSaveOnSignal"/>: when that took long, the sender has started the
    /// next server by then, and the ledger is that one's.
    /// </summary>
    private volatile bool _savedOnSignal;

    /// <summary>
    /// Lands what is still being written — queued messages, transcripts, smart cd visits, terminal
    /// names — and marks the programs that end from here on as taken down with the daemon.
    ///
    /// <para>
    /// Never throws: every caller is on its way OUT — dispose, <c>server.shutdown</c>, a signal
    /// handler — and each used to let a failed save skip what came next: the listener's close (the
    /// next daemon on that path failed with <c>SocketInUseException</c>), the acknowledged stop's
    /// hook, the signal handler's cancel. A save is best effort; the teardown is not.
    /// </para>
    /// </summary>
    public void SaveState() => SaveState(handingOver: false);

    /// <summary>State was saved for a stop: a hand-over that fails meanwhile does not take that back.</summary>
    private volatile bool _goingDown;

    /// <summary>
    /// Held while the marks are set or taken back that say what a program's end means: taken down with this daemon (its mail and
    /// its resume record are kept), or ended by itself.
    /// </summary>
    private readonly Lock _endMarks = new();

    private int _queuesSavedForStop;

    /// <param name="handingOver">The terminals are paused for a successor: nothing it does not read is waited for.</param>
    private void SaveState(bool handingOver)
    {
        // From here a child that exits is the daemon taking it down: its resume record and its mail are kept.
        lock (_endMarks)
        {
            if (!handingOver) _goingDown = true;
            if (_transcripts is { } stopping) stopping.DaemonStopping = true;
            _follow.Freeze();
            _messageHandler.Mailboxes.KeepAll();
        }
        _noticeHandler.Store.StopAlarm();
        if (!handingOver)
        {
            // Once, though a stop comes by here twice, and both at a time: whoever stops this server waits only a few seconds.
            if (Interlocked.Exchange(ref _queuesSavedForStop, 1) == 0)
                Parallel.Invoke(() => _processHandler.SaveQueuesBeforeStop(TimeSpan.FromSeconds(1)),
                    () => _acpHandler.SaveQueuesBeforeStop(TimeSpan.FromSeconds(1)),
                    () => _unsavedChoices.SaveBeforeStop(TimeSpan.FromSeconds(1)));
        }
        // The transcripts are written continuously; this only drains what is still queued, so a
        // signal-driven exit does not lose the last few seconds of every session.
        try { _transcripts?.FlushBlocking(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { ServerLog.Log($"SaveState: transcript flush failed: {ex.GetType().Name}: {ex.Message}"); }
        // Visits are recorded behind the command; land those still queued.
        if (SmartCd.SmartCdEngine.Current is { } smartCd && !smartCd.SaveVisits(TimeSpan.FromSeconds(2), waitForZoxide: !handingOver))
            ServerLog.Log("SaveState: the smart cd record was not complete on disk in 2s (slow disk, or visits still coming in?); the last visits may be lost");
        // Agent titles are written behind the activity tick; land the last change.
        if (!_processHandler.NameMemory.Flush(TimeSpan.FromSeconds(2)))
            ServerLog.Log("SaveState: terminal names did not finish writing in 2s (slow disk?); the last title change may be lost");
    }

    /// <summary>
    /// Opens the production transcript store and sweeps rewrite temp files a dead writer left.
    /// Transcripts themselves are never swept — they go only by the user's own act. Failure to
    /// open is logged and leaves the daemon memory-only: persistence is never a reason not to
    /// serve sessions.
    /// </summary>
    private static TranscriptStore? OpenTranscripts()
    {
        var store = TranscriptStore.OpenDefault();
        if (store is null) return null;
        try
        {
            var swept = store.SweepLeftovers();
            ServerLog.Log($"Transcript store at {store.Root}" + (swept > 0 ? $" (swept {swept} leftover temp files)" : ""));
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
        _idleTimer = new Timer(CallbackGuard.ForTimer("idle shutdown check", m => ServerLog.Log(m), CheckIdle), null, period, period);
        ServerLog.Log($"Idle self-shutdown armed: {idle.TotalSeconds:F0}s with no clients");
    }

    private void NoteClientConnected()
    {
        Volatile.Write(ref _idleSinceTicks, 0);
        _idleKeptLogged = false;
        _idleTrim?.Active();
    }

    // Compacts and trims memory once the daemon has been client-less for a while, and in a lull. Only Program
    // enables it, for the reason it alone enables the spare host: the suite creates servers
    // constantly, and each would schedule blocking collections in the test host.
    private IdleMemoryTrimmer? _idleTrim;

    internal void EnableIdleMemoryTrim()
    {
        if (!MemoryTrim.Enabled) return;
        _idleTrim = new IdleMemoryTrimmer(() => _clients.IsEmpty);
        _idleTrim.WatchForLulls();
    }

    private bool _idleKeptLogged;

    /// <summary>
    /// Whether anything a GUI could come back for is still running with nobody attached: a live
    /// PTY session (<c>session.*</c>), a session manager with live work — a PTY or pipes process
    /// (<c>/claude</c>), an executing command, a job — or a running ACP
    /// agent. Idle self-shutdown must never take any of these; it used to consult only
    /// the agents, so a detached htop or <c>/claude</c> died with the daemon after the window.
    /// </summary>
    internal bool HasLiveDetachedWork(out string what)
    {
        if (_acpHandler.HasRunningAgents) { what = "an ACP agent"; return true; }
        foreach (var (_, session) in _sessions)
        {
            if (session.IsRunning) { what = "a PTY session"; return true; }
        }
        foreach (var (_, sm) in _sessionManagers)
        {
            string? keeps;
            try { keeps = IdleKeeps(sm.UserOwned, sm.ReleaseWhenIdle, sm.HasLiveWork); }
            catch (ObjectDisposedException) { continue; }
            if (keeps is not null) { what = keeps; return true; }
        }
        what = "";
        return false;
    }

    /// <summary>
    /// What a session manager holds that idle self-shutdown must not end, or null. The same rule the
    /// abandonment sweep keeps (<see cref="SweepAbandonedSessionManagers"/>): live work always; and a
    /// user's shell (<see cref="SessionManagerInstance.UserOwned"/>) even idle, because its variables,
    /// functions, directory and environment are state nothing can rebuild and it is kept until it is
    /// shut down. A shell its owner already stopped (<see cref="SessionManagerInstance.ReleaseWhenIdle"/>)
    /// is not kept for itself. Exiting the daemon disposed every detached PowerShell tab's runspace
    /// the sweep had been careful to keep.
    /// </summary>
    internal static string? IdleKeeps(bool userOwned, bool releaseWhenIdle, bool hasLiveWork) =>
        hasLiveWork ? "a process or command in a session manager"
        : userOwned && !releaseWhenIdle ? "a user's shell (kept until it is shut down)"
        : null;

    /// <summary>Runs one idle check now. Test seam.</summary>
    internal void CheckIdleForTest() => CheckIdle();

    /// <summary>Registers a <c>session.*</c> PTY session directly. Test seam.</summary>
    internal void AddSessionForTest(ManagedSession session) => _sessions[session.Id] = session;

    private void NoteClientDisconnected()
    {
        // Only the transition to fully client-less (re)starts the idle clock.
        if (_clients.IsEmpty)
        {
            Volatile.Write(ref _idleSinceTicks, DateTime.UtcNow.Ticks);
            _idleTrim?.BecameIdle();
        }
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
    /// Gives <c>sm.connect</c> a spare host to adopt (see <see cref="SpareHostPool{TSpare}"/>); the server
    /// owns it from here and disposes it on shutdown. Call before the server starts accepting.
    /// Deliberately not in the constructor, for the reason the prewarm is not: the test suite
    /// creates servers constantly, and each would hold a runspace.
    /// </summary>
    internal void EnableSpareHosts(SpareHostPool<SpareHost> pool)
    {
        _spareHosts = pool;
        _smHandler.SpareHosts = pool;
    }

    private StateSummary.ScreenStateSummarizer? _stateSummarizer;

    /// <summary>
    /// Turns on the optional state summarizer (docs/features/state-summarizer.md) when this host has a model for it —
    /// the user's <c>claude</c> CLI — and <c>BEAGLE_STATE_SUMMARIZER</c> is not <c>off</c>. Production only, for the
    /// reason <see cref="EnableSpareHosts"/> is: a test server must never call a model. Finding the CLI may ask the
    /// user's shell for its PATH, so it runs off the start path; until it answers there is simply no summarizer.
    /// </summary>
    internal void EnableStateSummarizer() => _ = Task.Run(() =>
    {
        try
        {
            if (StateSummary.ScreenStateSummarizer.Create() is not { } summarizer) return;
            _stateSummarizer = summarizer;
            if (_activityPublisher is { } publisher) publisher.Summarizer = summarizer;
        }
        catch (Exception ex) { ServerLog.Log($"state summary: could not start ({ex.GetType().Name})"); }
    });

    private volatile ThreadJudgeModes? _threadJudgeModes;

    /// <summary>
    /// Marks waiting <c>/claude</c> messages that look like separate work (<see cref="ThreadJudge"/>). Real daemons only, as the
    /// summarizer: a test never starts the user's CLI. Off the start path, because finding the CLI asks the user's shell.
    /// </summary>
    internal void EnableThreadJudge() => _ = Task.Run(() =>
    {
        try
        {
            if (ThreadJudge.Create() is not { } judge) return;
            var counts = Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, ThreadJudgeCounts.FileName);
            var modes = Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, ThreadJudgeModes.FileName);
            var repos = _smHandler.Repos;
            _processHandler.UseThreadJudge(judge, new ThreadJudgeCounts(counts, m => ServerLog.Log(m)),
                _threadJudgeModes = new ThreadJudgeModes(modes, m => ServerLog.Log(m), _unsavedChoices), cwd => Projects.ProjectRegistry.KeyOf(repos.Get(cwd), cwd));
        }
        catch (Exception ex) { ServerLog.Log($"thread judge: could not start ({ex.GetType().Name})"); }
    });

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
        var immediately = request.GetParam("immediately") is { ValueKind: System.Text.Json.JsonValueKind.True };

        // A terminal's agent must not stop the server it runs under: a token marks the caller as one.
        if (Shutdown.ShutdownRpcHandler.WhyRefused(client, request, out var by) is { } refused)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused, new { reason = "terminal-refused" }, cancellationToken);
            return;
        }

        ServerLog.Log($"server.shutdown requested by client={client.Id[..8]}: {reason} " +
            $"(stopping={handler is not null}, immediately={immediately})");

        // Recorded NOW, before the reply, on every path: the caller may kill this process the moment it
        // has an answer (an installer's stop has a short, fixed patience), and whatever path follows —
        // a plan that waits, or the final stop — would then never run. Recording is idempotent per
        // terminal, so the later records add only what started since.
        if (handler is not null) _shutdown.RecordAtFinalStop();

        // Warned first, unless the caller said "immediately" (the force behaviour this method always had), there is
        // nothing running to warn, or the host cannot end its own run loop (an in-process test server).
        if (!immediately && handler is not null && _shutdown.HasTerminals())
        {
            var announced = await _shutdown.AnnounceAsync(new Shutdown.ShutdownRequest(Shutdown.ShutdownPlanner.ActionStop, reason,
                Shutdown.ShutdownRpcHandler.GraceOf(request) ?? Shutdown.ShutdownPlanner.DefaultGrace,
                WhenIdle: request.GetParam("whenIdle") is not { ValueKind: System.Text.Json.JsonValueKind.False },
                Immediately: false, ReplaceWith: null, by), cancellationToken);
            if (!request.IsNotification)
            {
                // `stopping` stays what it always meant (the daemon will end itself); `pending` says it will first wait.
                await client.WriteResponseAsync(request.Id, new
                {
                    stopping = true,
                    pending = announced.Plan.State == Shutdown.ShutdownPlanner.StatePending,
                    id = announced.Plan.Id,
                    deadline = announced.Plan.Deadline,
                    remainingMs = announced.Plan.RemainingMs,
                    graceSeconds = announced.Plan.GraceSeconds,
                    working = announced.Plan.Working,
                    instanceId = InstanceId,
                    pid = Environment.ProcessId,
                }, cancellationToken);
            }
            if (announced.FinalStop is { } finalStop) await finalStop();
            return;
        }

        if (!request.IsNotification)
        {
            await client.WriteResponseAsync(request.Id,
                new { stopping = handler is not null, pending = false, instanceId = InstanceId, pid = Environment.ProcessId },
                cancellationToken);
        }

        await FinalStopAsync(reason);
    }

    /// <summary>
    /// The final step of every stop: save FIRST, tell every attached client which instance is going, then hand the run
    /// loop to the host's stop hook. What <c>server.shutdown</c> has always done, now also what a shutdown plan runs when
    /// its wait is over.
    /// </summary>
    private async Task FinalStopAsync(string reason)
    {
        var handler = _onShutdownRequested;
        if (handler is null) return;

        // Save FIRST. The stopper gives this daemon a fixed grace (LocalServerDiscovery.GracePeriod)
        // before it kills, and the notification below used to go out first, awaited client by
        // client: one wedged GUI held its write for the full send timeout, the grace ran out, and
        // the daemon was killed before SaveState ever ran — the one thing a graceful stop is for.
        SaveState();
        // Whatever is still running is cut off by this stop: recorded so the next daemon brings it back.
        _shutdown.RecordAtFinalStop();
        // After what a stop must save, and after the answer: the caller waits only so long for that.
        KeepWhatIsCutOff();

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
    /// A button on the shutdown notice (<see cref="Posts.HostNotices"/>): the same choices the window's bar sends as
    /// <c>server.announceShutdown</c> / <c>server.cancelShutdown</c>, for the plan the notice was about and no other.
    /// </summary>
    private async Task ChooseShutdownAsync(string action, Shutdown.ShutdownNotice plan)
    {
        if (action == Posts.HostNotices.ActCancel) { _shutdown.Cancel(plan.Id, "window", null); return; }
        if (plan.Question is { } asked && action == Posts.HostNotices.ActGoOn(asked))
        {
            await _shutdown.GoOnWithoutAsync(plan.Id, [.. asked.Shells.Select(t => t.ProcessId)]).ConfigureAwait(false);
            return;
        }
        if (action is not (Posts.HostNotices.ActNow or Posts.HostNotices.ActIdle)) return;
        // Never starts a plan: a press that lands after the plan ended does nothing.
        if (_shutdown.Current() is not { State: Shutdown.ShutdownPlanner.StatePending } current || current.Id != plan.Id) return;
        var announced = await _shutdown.AnnounceAsync(new Shutdown.ShutdownRequest(plan.Action, plan.Reason, TimeSpan.Zero,
            WhenIdle: false, Immediately: action == Posts.HostNotices.ActNow, ReplaceWith: null, RequestedBy: "window",
            UntilIdle: action == Posts.HostNotices.ActIdle)).ConfigureAwait(false);
        if (announced.FinalStop is { } finalStop) await finalStop().ConfigureAwait(false);
    }

    private void WritePidFile()
    {
        BeagleTerm.Utilities.OwnerOnlyFile.WriteAllText(_pidPath, Environment.ProcessId.ToString());
    }

    private void WriteAuthKeyFile()
    {
        BeagleTerm.Utilities.OwnerOnlyFile.WriteAllText(_authKeyPath, AuthKey);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        lock (_endMarks)
        {
            if (_transcripts is { } stopping) stopping.DaemonStopping = true;
            // Nothing this teardown ends is mail: not a killed child's exit report, not the mailbox of a process killed here.
            _follow.Freeze();
            _follow.Dispose();
            _messageHandler.Mailboxes.Freeze();
        }
        // Before anything is taken down: a hand-over under way decides whose the terminals are.
        await HandoverDecidedAsync().ConfigureAwait(false);
        _noticeHandler.Store.StopAlarm();
        _errands.Dispose();
        _messageHandler.StopDeliveries();

        _acceptCts?.Cancel();
        _abandonedSweepTimer?.Dispose();
        _settingsTimer?.Dispose();
        _promptCacheHandler.Dispose();
        if (_serverSettings is { } hostSettings) Settings.ServerSettings.Forget(hostSettings);
        _crashNoteTimer?.Dispose();
        _restartRecordTimer?.Dispose();
        StopHostWatches();
        _backlogHandler?.Sources?.Dispose();
        _backlogHandler?.Service.Dispose();
        // Its models end with this daemon; whoever starts next has the texts written.
        _proofHandler?.Drafts?.HoldAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        _pqService?.Dispose();
        if (_pqListener is { } questions)
            await (_displaced || (_boundSocket && SomeoneElseClaimsEndpoint()) ? questions.LeaveAsync() : questions.DisposeAsync());
        _activityPublisher?.Dispose();
        _inboxFollow?.Dispose();
        _autoContinueRegistration?.Dispose();
        _leftovers?.Dispose();
        _containerStop?.Dispose();
        _diskCleanup?.Dispose();
        _mergedCleanup?.Dispose();
        // Before anything below ends a terminal: an add-on the teardown ends is not a crash to restart.
        _addons?.Dispose();
        _services?.Dispose();
        _fleetHandler?.Dispose();
        _statusHandler.Dispose();
        await RunDisposeStepAsync("project-overview", () => _projectOverviewHandler.DisposeAsync().AsTask());
        _idleTimer?.Dispose();
        _idleTrim?.Dispose();
        // Every way a daemon ends (SIGTERM, idle shutdown, the run loop's end) cuts off what still runs in
        // it: recorded for the next daemon, not only on server.shutdown — unless it was handed over live.
        if (!HandedOver && !_savedOnSignal && _shutdown is not null) RunDisposeStep("shutdown-ledger", _shutdown.RecordAtFinalStop);
        _shutdown?.Dispose();

        // Every step below is fault-isolated, the same shape as the per-client cleanup: one
        // throwing step used to skip the rest — including closing and unlinking the listener, so
        // the socket stayed bound and the next daemon on that path failed with
        // SocketInUseException. A teardown that stops halfway is worse than one that logs.

        // Save state for crash recovery before tearing down
        if (!_savedOnSignal)
        {
            RunDisposeStep("save-state", SaveState);
            RunDisposeStep("screens", () => KeepWhatIsCutOff());
        }

        // Dispose all sessions (kills PTY processes)
        RunDisposeStep("sessions", _sessionHandler.DisposeAll);

        // A WinRM session is let go, not ended: disconnected on the server, so the next daemon
        // reattaches it (PsRemoteLedger) with its state and any running command intact. The
        // manager's own dispose below then finds the channel already released.
        foreach (var (id, sm) in _sessionManagers)
        {
            if (sm.Remote is { CanReattach: true } remote)
                RunDisposeStep($"psremote release {id[..Math.Min(8, id.Length)]}", () => remote.ReleaseForReattach());
        }

        // Dispose all session managers
        foreach (var (id, sm) in _sessionManagers)
        {
            RunDisposeStep($"session-manager {id[..Math.Min(8, id.Length)]}", sm.Dispose);
        }
        _managerRegistry.Clear();

        // The spare is nobody's yet; one still building disposes itself when it finishes.
        if (_spareHosts is { } spares)
        {
            _smHandler.SpareHosts = null;
            RunDisposeStep("spare-host", spares.Dispose);
        }

        _unsavedChoices.Dispose();
        await RunDisposeStepAsync("acp", () => _acpHandler.DisposeAsync().AsTask());
        await RunDisposeStepAsync("claude queue", () => { _processHandler.DisposeChatQueue(); return Task.CompletedTask; });

        // Dispose all filetree watches (server shutdown)
        RunDisposeStep("claude logins", _claudeAccountsHandler.Dispose);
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

        // Whoever sent the stop signal may have waited only so long and started another server on this path: the socket, pid
        // and key files there are that one's by now.
        if (_boundSocket && SomeoneElseClaimsEndpoint())
        {
            _boundSocket = false;
            AbandonListener(_listener);
            _listener = null;
        }
        try { _listener?.Close(); } catch { }
        try { _listener?.Dispose(); } catch { }

        if (_acceptTask != null)
        {
            try { await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        _acceptCts?.Dispose();
        _listenCts?.Dispose();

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

        if (_eventLog is not null)
        {
            try { await _eventLog.DisposeAsync(); } catch { }
        }
        // Last: every handler above may still have enqueued a final line while disposing.
        if (_transcripts is not null)
        {
            try { await _transcripts.DisposeAsync(); } catch { }
        }
        // After every handler: the desktop handler's last writes go through this connection.
        RunDisposeStep("desktop-copies", () => _desktopCopies?.Dispose());
        RunDisposeStep("desktop-store", _desktopStore.Dispose);
        // A test daemon that handed over shares its root with its successor (CreateSuccessorForTests).
        if (_isolatedStateRoot is not null && !HandedOver && !KeepStateRootOnDisposeForTests)
        {
            try { if (Directory.Exists(_isolatedStateRoot)) Directory.Delete(_isolatedStateRoot, recursive: true); }
            catch { /* a test's temp dir; the OS reclaims it */ }
        }
    }
}
