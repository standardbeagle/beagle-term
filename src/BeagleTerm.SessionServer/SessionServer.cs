using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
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

    /// <summary>A chat's place (§6.3): one reader for both chat surfaces, over the daemon's repository cache.</summary>
    private void WireChatPlaces()
    {
        var places = new ChatPlaces((cwd, refresh) => _smHandler.Repos.Get(cwd, refresh), _processHandler.PlaceOfCwd);
        _acpHandler.Places = places;
        _processHandler.ChatPlaces = places;
    }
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

    /// <summary>
    /// A failed backup or after-backup command is an Inbox notice (one per kind, replaced while it keeps
    /// failing, resolved by the next success) as well as a warning in Settings › Secrets.
    /// </summary>
    private void WireBackupAlerts(Secrets.SecretBackupService backup)
    {
        const string category = "secrets-backup";
        backup.Alert = (key, title, body) => RaiseAlert(category, key, title, body);
        backup.ClearAlert = key => ClearAlert(category, key);
    }

    /// <summary>
    /// A chat taken over after a crash is not read until this daemon can replace the secrets it was given: said while it
    /// lasts, or the chat would stand still for no reason anybody can see.
    /// </summary>
    private void SayWhenChatsWaitForSecrets()
    {
        const string category = "chat-waits-for-secrets";
        // A server that went down while it said so left it standing, and a chat that ended since is not asked about again.
        ClearAlert(category);
        _processHandler.ChatWaitsForSecrets = (chat, names) =>
        {
            if (names is null) ClearAlert(category, chat.Id);
            else RaiseAlert(category, chat.Id, "A chat is waiting for its secrets",
                $"BeagleTerm's background service was restarted while {chat.GivenName ?? chat.Model.Name} was running. What the chat "
                + $"writes is not read until the service has {string.Join(", ", names)} again, so that no value ends up in the saved conversation. "
                + "If a window asks whether to share them with this computer, allow it, or open Settings > Secrets and make them available. "
                + "Without them the chat stays as it is; of what it writes meanwhile, the oldest may be lost.");
        };
    }

    /// <summary>A standing problem of this daemon's own, one per key, shown in the Inbox until <see cref="ClearAlert"/> (with no key, all of its category).</summary>
    private void RaiseAlert(string category, string key, string title, string body) =>
        _noticeHandler.Store.Add(new Posts.Post("", Posts.AnswerDelivery.UnfiledKey, Posts.AnswerDelivery.UnfiledName,
            "action", "warning", category, key, title, body, null, [], new Posts.PostFrom(null, "BeagleTerm", null),
            default, default, null, null));

    private void ClearAlert(string category, string? key = null)
    {
        var store = _noticeHandler.Store;
        var open = store.List(Posts.AnswerDelivery.UnfiledKey)
            .Where(p => p.Category == category && (key is null || p.Key == key) && p.From.ProcessId is null && p.Resolved is null)
            .Select(p => p.Id).ToList();
        if (open.Count > 0) store.Resolve(open, "fixed");
    }

    /// <summary>
    /// <see cref="InboxFollow"/> over this daemon's notices, fed by the user's typing, surface answers and the
    /// windows' looks. A typed key reaches it only when the terminal has something open, and on the thread
    /// pool: a notice's write to <c>notices.db</c> must never sit on the input path.
    /// </summary>
    private InboxFollow WireInboxFollow()
    {
        var follow = new InboxFollow(_noticeHandler.Store)
        {
            SettleOutcome = (pid, at) => _processHandler.SettleOutcome?.Invoke(pid, at) ?? false,
            OutcomeOf = pid => _activityPublisher?.OutcomeOf(pid),
        };
        void Heard(string pid, Action<string> act)
        {
            if (!follow.HasOpenItems(pid)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { act(pid); }
                catch (Exception ex) { ServerLog.Log($"inbox follow: act on {pid} failed ({ex.GetType().Name})"); }
            });
        }
        _processHandler.UserActed = pid => Heard(pid, follow.Acted);
        _surfaceHandler.Answered = pid => Heard(pid, follow.Answered);
        _processHandler.Looked = follow.Look;
        return follow;
    }

    /// <summary>
    /// A post answered in place reaches its poster the way every answer to an agent does: through the one
    /// <see cref="Posts.AnswerDelivery"/> (a surface event, what <c>surface.waitEvent</c> returns, as for
    /// <c>surface_ask</c>), a reply to a post without a question goes to the poster's mailbox, and a wait on the answer
    /// is a wait on the user.
    /// </summary>
    private void WireNoticeAnswers()
    {
        // One answer path: the surface handler and the post handler share one delivery over one post store.
        _noticeHandler.UseDelivery(_surfaceHandler.UsePosts(_noticeHandler.Store));
        _noticeHandler.Pages = _surfaceHandler.Pages;
        // A terminal, or an /acp chat while it runs (AgentChatCallers): a question either posted is still waiting on it.
        _noticeHandler.Delivery.IsLive = pid => _processHandler.TryGetLiveProcess(pid, out _) || AgentChatCallers.IsLive(pid);
        _noticeHandler.SurfacePostsRemoved = _surfaceHandler.ArchiveRemoved;
        // A post can be about another terminal than its poster's, on any host a window told this daemon about.
        _noticeHandler.LocateTerminal = _surfaceHandler.LocateTerminal = who => _desktopHandler.LocateTerminal(who, TerminalAt,
            name => _processHandler.LiveProcesses().Where(p => string.Equals(_processHandler.NameOf(p.Id), name, StringComparison.OrdinalIgnoreCase))
                .Select(p => TerminalAt(p.Id)).OfType<Posts.PostTerminal>());
        Posts.PostTerminal? TerminalAt(string id) =>
            _messageHandler.Resolve(id) is { } peer ? new(peer.Id, _processHandler.NameOf(peer.Id) ?? peer.Name, peer.PaneId) : null;
        _noticeHandler.MailReply = async (pid, sender, text, id, ct) =>
            (await _messageHandler.SendFromDaemonAsync(pid, sender, text, typed: false, ct, id).ConfigureAwait(false)).Delivered;
        _messageHandler.WireAnswers(_noticeHandler.Delivery, _noticeHandler.Delivery.IsLive);
        _surfaceHandler.WaitOnChat = _acpHandler.BeginUserWait;
        _noticeHandler.WaitOnUser = (pid, thread, question, callerGone) =>
        {
            if (!_processHandler.TryGetLiveProcess(pid, out var p))
                return _acpHandler.BeginUserWait(pid, thread, question, callerGone) is { } end ? _ => end() : null;
            var wait = p.BeginUserWait(thread, $"Waiting for your answer: {question}");
            return answered => p.EndUserWait(wait, answered, DateTime.UtcNow);
        };
        var settleTerminal = _noticeHandler.Delivery.QuestionSettled;
        _noticeHandler.Delivery.QuestionSettled = (owner, thread) =>
        {
            settleTerminal?.Invoke(owner, thread);
            _acpHandler.SettleUserWait(owner, thread);
        };
        _pqService = new ProgramQuestion.ProgramQuestionService(_noticeHandler, settled: () => _follow?.Settled() == true)
        {
            AgentAsking = (processId, asker) => _processHandler.TryGetLiveProcess(processId, out var p)
                ? AgentProcessDetector.AgentAsking(p.Model.Pid ?? 0, asker, AgentProcessDetector.Snapshot()) : null,
        };
    }

    /// <summary>What waits for an agent that is closed and resumed follows it to its new process (docs/features/process-messaging.md).</summary>
    private readonly ConversationFollow _follow;

    /// <summary>False in a daemon that was started to take another's terminals, until it has them: "not here" is not "ended" before.</summary>
    private volatile bool _hasHandedTerminals;

    /// <summary>How what the user has to do elsewhere stands (a release to approve on GitHub).</summary>
    private Posts.ErrandWatch _errands = null!;

    private ConversationFollow WireConversationFollow()
    {
        _errands = new Posts.ErrandWatch(_noticeHandler.Store, new Capabilities.ProjectWork.GitHubCli());
        _noticeHandler.ErrandPosted = _errands.Soon;
        var follow = ConversationFollow.Over(_processHandler, _messageHandler, _surfaceHandler, _noticeHandler);
        follow.Settled = () => (!AdoptsFromDonor || _hasHandedTerminals) && (!TakesCrashLeftovers || _crashRecoveryOver)
            // Holders of remote terminals too: what one that is silent holds has no name yet, and mail for it is not dropped.
            && !_holderScanDue && NothingLeft && _heldElsewhere.IsEmpty;
        _messageHandler.Settled = _noticeHandler.Store.Settled = follow.Settled;
        _messageHandler.StillRunning = () => LeftRunning.StillRunning;
        _messageHandler.Hold = _noticeHandler.Hold = new TakeOverHold { Leaving = () => Volatile.Read(ref _upgrading) == 1 || Volatile.Read(ref _disposed) == 1 };
        follow.OnSettled = () =>
        {
            _messageHandler.StartDeliveries();
            _messageHandler.MailUnheardAnswers(_noticeHandler.Delivery);
            _noticeHandler.Store.PutAwayReadQuestions();
            _noticeHandler.Store.SettlePages();
            // A terminal that ended while no daemon ran, or before this rule: what it asked is told so now.
            foreach (var pid in _noticeHandler.Store.GonePosters()) PosterGone(pid);
            // What the user put off until a time that passed while no daemon ran.
            _noticeHandler.Store.WakeDue();
            _errands.Start();
            _ = Task.Run(ForgetPastConversations);
        };
        void PosterGone(string pid)
        {
            _noticeHandler.Delivery.OwnerGone(pid);
            _inboxFollow?.ProcessGone(pid);
        }
        follow.LetGo = pid =>
        {
            _noticeHandler.Delivery.LetGo(pid);
            _inboxFollow?.ProcessGone(pid);
        };
        if (_transcripts is { } records) records.ResumeRecorded = follow.Seen;
        return follow;
    }

    /// <summary>
    /// Opens the Program Question endpoint beside this daemon's socket and names it to its terminals. A production
    /// daemon only — like <see cref="PtyEnvironment.DaemonSocketPath"/>, the endpoint is process-wide. A failure
    /// leaves the daemon running without the protocol (programs fall back), never stops it.
    /// </summary>
    private async Task StartProgramQuestionAsync(CancellationToken ct)
    {
        if (_isolatedStateRoot is not null || _pqService is null) return;
        try
        {
            var listener = new ProgramQuestion.ProgramQuestionListener(_pqService,
                ProgramQuestion.ProgramQuestionListener.EndpointFor(_socketPath));
            await listener.StartAsync(ct);
            _pqListener = listener;
            PtyEnvironment.ProgramQuestionEndpoint = listener.Endpoint;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"program question: endpoint not opened ({ex.GetType().Name}: {ex.Message}); programs fall back");
        }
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
    /// Connects the event bus to its producers and its log. One place for both constructors: a producer
    /// wired in one and missed in the other is an event a remote daemon (or a local one) never raises.
    /// </summary>
    private void WireEvents()
    {
        // Files the user attached to an answer: here, because the constructors make the capabilities after the answers are wired.
        _noticeHandler.FileSource = _surfaceHandler.FileSource = _capabilities.Paste;
        _fileHandler.StagedUploads = _capabilities.Paste.StagedUploadOf;
        _fileHandler.MakeRoomForUploads = _capabilities.Paste.MakeRoom;
        _capabilities.Paste.PostBehind = question => Posts.AnswerFiles.PageKeyOf(question, _noticeHandler.Store.OpenIn);
        _capabilities.Paste.OldestProgram = OldestProgram;
        SayWhenChatsWaitForSecrets();
        _eventLog = _isolatedStateRoot is null
            ? Events.EventLog.Open(BeagleTermPaths.DataDirectory)
            : new Events.EventLog(Path.Combine(_isolatedStateRoot, "events"));
        if (_eventLog is not null) (_events.Sink, _smHandler.EndsOf) = (_eventLog.Append, _eventLog.EndsOfAsync);
        _processHandler.ServerStopping = () => IsEnding;
        _events.DesktopOf = pid => _desktopHandler.DesktopsByDaemonProcess().TryGetValue(pid, out var d) ? d.Id : null;
        _eventHandler = new Events.EventRpcHandler(_events, pid => _processHandler.TryGetLiveProcess(pid, out _))
        {
            Log = _eventLog,
        };
        // What a stop or replace cuts off, kept for the daemon that comes next (and read from the one before).
        var ledger = Shutdown.ShutdownLedger.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory);
        _processHandler.Ledger = ledger;
        ledger.MayStillRun = MayStillRun;
        ledger.WhenGone = DonorGoneAsync;
        ledger.FileIsAnothers = () => _displaced;
        _smHandler.Ledger = ledger;
        _processHandler.LeftRunning = _smHandler.LeftRunning = () => LeftRunning;
        _processHandler.RetryLeft = _smHandler.RetryLeft = RetryLeftAsync;
        _acpHandler.Ledger = ledger;
        WireRestartRecord(ledger);
        // The host's own notices are posts the daemon writes; the window renders them from the post feed.
        _hostNotices = new Posts.HostNotices(_noticeHandler.Store) { ShutdownChoice = ChooseShutdownAsync };
        _processHandler.UndeclaredFailed = (name, command, code) => _hostNotices.Addon(name, code is null ? $"{name} ended, and nobody saw how" : $"{name} ended with exit code {code}",
            $"It ran in the background and is not a declared service, so nothing starts it again:\n\n{UserConsent.CommandBlock(Addons.AddonRules.ShownArgs(command))}",
            about: "ended.", prefix: Posts.HostNotices.ServiceKeyPrefix);
        _unsavedChoices.FilesAreAnothers = () => _displaced;
        _unsavedChoices.Tell = _hostNotices.ChoicesNotSaved;
        // A console prompt nobody answered at once is said where a phone sees it, with where to answer it.
        _smHandler.Prompts.Waiting = (id, question) => _hostNotices.PromptWaiting(id, question);
        _smHandler.Prompts.Closed = (id, outcome, on) => _hostNotices.PromptClosed(id, outcome, on);
        _messageHandler.GaveUp = _hostNotices.MailGivenUp;
        // What the user gives for a host that is away, and what they gave elsewhere for this one (MessageRpcHandler.Given).
        _messageHandler.GivenEnded = end => _hostNotices.GivenEnded(end.Id, end.Title, end.Body);
        _noticeHandler.Given = _messageHandler.Deliveries;
        _messageHandler.GiveAnswer = _noticeHandler.AnswerAsync;
        _messageHandler.ApplySetting = (kind, key, seen, value) => kind switch
        {
            DeliveryKinds.DesktopName => _desktopHandler.RenameIf(key, seen, value),
            DeliveryKinds.ProjectPin => _projectHandler.PinIf(key, seen, value),
            _ => new(MessageRpcHandler.SettingState.NotFound),
        };
        _messageHandler.SameIdElsewhere = _hostNotices.SameId;
        _hostNotices.NewId = _messageHandler.TakeNewHostId;
        // One window acts on it: the page must open once. NotifyOneWindow finds the local one, never a phone's.
        _hostNotices.ClaudeSwitch = () => _desktopHandler.Feed.NotifyOneWindow(BeagleTerm.Capabilities.ClaudeAccountMethods.SwitchRequested, new { }) is not null;
        _noticeHandler.Pressed = _hostNotices.OnPressed;
        _noticeHandler.RefusesPress = Posts.HostNotices.OnlyOnThisComputer;
        _shutdown = new Shutdown.ShutdownPlanner(new Shutdown.DaemonShutdownHost(_processHandler, _messageHandler, _events,
            () => _clients.Values.ToArray(), FinalStopAsync,
            // Not terminals, cut off all the same: PowerShell commands still running, and agent chats.
            () => [.. _smHandler.RunningWork(), .. _acpHandler.LiveChats()],
            // What a live upgrade would hand over: the plan waits for nothing that keeps running (LiveUpgradeReadiness).
            ReadinessForLiveUpgrade, _hostNotices.Shutdown, moved => SaveBeforeUpdateAsync(moved),
            () => _restartScreens.IsWanted, SavesTextOf,
            // An upgrade under way hands them over: none is told to leave then, whatever another plan says.
            leaveServices: () => Volatile.Read(ref _upgrading) == 1 ? Task.CompletedTask : _services?.LeaveAsync() ?? Task.CompletedTask,
            stayServices: () => _services?.Stay(), comesBack: id => _services?.ComesBack(id) == true), ledger: ledger);
        // A plan lives only in its daemon's memory: a shutdown notice an earlier daemon left behind is about one that is over.
        _hostNotices.ClearStale();
        _shutdownHandler = new Shutdown.ShutdownRpcHandler(_shutdown);
        // A pending upgrade (or any shutdown plan) holds every chat's prompt queue at turn end, so a busy queue
        // never starves it; the queue drains when the plan is cancelled. Read through the field: tests swap it.
        _acpHandler.UpgradeHolds = () => _shutdown?.HoldsQueues == true;
        _processHandler.QueueUpgradeHolds = () => _shutdown?.HoldsQueues == true;
        _processHandler.Bus = _events;
        _operationHandler.Bus = _events;
        _messageHandler.Bus = _events;
        _desktopHandler.Feed.Bus = _events;
        WireChecks();
        WireProjectSummary();
        // The smart cd offers this host's projects by name (SmartCdResolver), and every other host's through the
        // window (SmartCdRpcHandler); a test daemon's registry is its own and it has no engine.
        if (_isolatedStateRoot is null && SmartCd.SmartCdEngine.Current is { } smartCd)
        {
            smartCd.Projects = () => _projectHandler.Registry.List();
            smartCd.OtherHosts = _smartCdHandler.ForwardLookupAsync;
        }
        WireAgentCommands();
        WireServe();
        WireStart();
        WireClaudeAccounts();
        _serverSettings = Settings.ServerSettings.Use(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
        WirePromptCache();
        _commandPolicySettings = CommandPolicy.CommandPolicySettings.In(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
        _commandPolicyHandler = new CommandPolicy.CommandPolicyRpcHandler(_commandPolicySettings);
        WireLifetimes(); // before every maker and every clean-up: each is given the records
        WireJobs();
        WireBacklog();
        WireUiActions();
        WireFleet();
        WireLeftovers();
        WireContainers();
        WireCleanup();
        WireConversations();
        WireAddons();
        WireServices();
        WireHistoryTests();
        _capabilities.Git.Terminals = _processHandler;
        // Auto-continue (AutoContinue): the coordinator, its pinned note's action, and the spawn param.
        _autoContinueRegistration = _processHandler.WireAutoContinue(new AutoContinue(), _surfaceHandler);
        // Tags outlast a restart on the desktop row (docs/features/events.md): a change is mirrored
        // onto the rows bound to the process, and a row bound to a new process gives its tags back.
        _processHandler.MirrorTagsOnto(_desktopHandler.Layout);
    }

    /// <summary>
    /// Check recognition (docs/features/checks.md): the tracker follows recognised terminals from spawn to exit,
    /// the store keeps the runs and mirrors the finished ones to <c>BeagleTermPaths.ChecksPath</c> (a test
    /// daemon's private root), and <c>check.*</c> serves them. Called from <see cref="WireEvents"/>, so both
    /// constructors wire it.
    /// </summary>
    private void WireLeftovers()
    {
        // The watch exists wherever /proc does, so leftover.list answers; it SWEEPS only once Program starts it on the
        // real daemon (StartLeftoverWatch). An in-process test daemon shares the developer's host and must never judge it.
        _leftovers = Leftovers.LinuxLeftoverHost.Create() is { } host && _isolatedStateRoot is null
            ? new Leftovers.LeftoverWatch(host,
                () => _processHandler.LiveProcesses().Select(p => p.Id).ToHashSet(StringComparer.Ordinal),
                () => _processHandler.LiveProcesses().Select(p => p.Model.Pid).OfType<int>().ToHashSet(),
                settingsPath: BeagleTermPaths.LeftoverSettingsPath, envMode: Environment.GetEnvironmentVariable(Leftovers.LeftoverWatch.EnvVar),
                settled: KnowsItsTerminals)
            { Notices = _hostNotices, FateOf = FateOfTerminal, RunOver = Leftovers.TmanRunStore.IsOver, RecordsNow = _lifetimes.WhyKeptNow, Unproven = found => _processHandler.Allocations?.NoteUnproven(found.Pid, found.Command, found.Reason),
                Tell = async (terminal, text, ct) =>
                    (await _messageHandler.SendFromDaemonAsync(_processHandler.AgentOver(terminal), "BeagleTerm", text, typed: false, ct).ConfigureAwait(false)).Delivered }
            : null;
        _leftoverHandler = new Leftovers.LeftoverRpcHandler(_leftovers);
        var earlier = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            _lifetimes.Store.Forget(BeagleTerm.Lifetimes.Thing.Terminal(id));
            earlier?.Invoke(id, code);
        };
        if (_leftovers is not { } watch) return;
        // A terminal that ended: what it left is provably its leftovers, swept at once (after the backlog's observer).
        var before = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            before?.Invoke(id, code);
            watch.OnTerminalEnded(id);
        };
    }

    /// <summary>
    /// Whose what this server makes is, and what ends it (docs/features/lifetimes.md): every maker gets the one place it is put down, and
    /// every clean-up what it says.
    /// </summary>
    private void WireLifetimes()
    {
        var store = new BeagleTerm.Lifetimes.LifetimeStore(
            Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, BeagleTermPaths.LifetimesFolderName), log: m => ServerLog.Log(m));
        _wiredLifetimes = new Lifetimes.LifetimeKeeper(store)
        {
            TerminalRuns = RecordedTerminalRuns,
            TerminalFound = id => _leftovers?.NoteFound(id),
        };
        _managerRegistry.Lifetimes = _sessionHandler.Lifetimes = store;
        _processHandler.Lifetimes = _capabilities.Git.Lifetimes = _lifetimes;
        _lifetimeHandler = new Lifetimes.LifetimeRpcHandler(_lifetimes, _processHandler.RunsAgent);
    }

    /// <summary>Goes through the records of what is gone. Called by Program for the real daemon only: a test daemon shares the developer's temporary folder.</summary>
    internal void StartLifetimeSweep() => _ = Task.Run(() => _lifetimes.RunAsync(KnowsItsTerminals, CancellationToken.None));

    /// <summary>
    /// Every terminal of this computer that is to be this server's is, and none is on its way to another: only then does "not one of
    /// mine" say anything about a process. A holder of remote terminals that is silent does not matter here; <see cref="FateOfTerminal"/> asks for it.
    /// </summary>
    internal bool KnowsItsTerminals() => Volatile.Read(ref _upgrading) == 0 && !HandedOver && !_displaced && Volatile.Read(ref _disposed) == 0
        && (!AdoptsFromDonor || _hasHandedTerminals) && (!TakesCrashLeftovers || _crashRecoveryOver) && NothingLeftHere;

    /// <summary>What became of a terminal this server neither runs nor saw end: asked of the holders that still run some, then of what was saved.</summary>
    internal Leftovers.TerminalFate FateOfTerminal(string id)
    {
        var left = LeftRunning;
        if (left.StillRunning.Contains(id) || left.Remote.Contains(id)) return Leftovers.TerminalFate.Open;
        // One that cannot be named yet may be this one.
        if (left.Unnamed || left.UnnamedRemote || !_heldElsewhere.IsEmpty) return Leftovers.TerminalFate.Unknown;
        // A chat has a transcript, cut-off work a ledger record, and the watch saves the id of every terminal it sees.
        return _leftovers?.HasSeen(id) == true || (_transcripts is { } kept && ChatRecord.OfClaude(kept, id).Exists) || _processHandler.Ledger?.Peek(id) is not null || WasOnRecord(id)
            ? Leftovers.TerminalFate.Ended : Leftovers.TerminalFate.Unknown;
    }

    private bool? RecordedTerminalRuns(BeagleTerm.Lifetimes.LifetimeRecord record)
    {
        var id = record.Thing.Name;
        if ((_processHandler.Runs(id) ?? _sessionHandler.Runs(id)) is { } runs) return runs;
        if (!KnowsItsTerminals() || IsInOtherHands(record)) return null;
        return FateOfTerminal(id) switch { Leftovers.TerminalFate.Open => true, Leftovers.TerminalFate.Ended => false, _ => null };
    }

    /// <summary>
    /// Not listed here, and no sign of an end: this server is starting it or never learned whether it started, or the one that made it runs still, as one does that was
    /// displaced and keeps its terminals.
    /// </summary>
    private bool IsInOtherHands(BeagleTerm.Lifetimes.LifetimeRecord record) =>
        record.By == BeagleTerm.Lifetimes.ProcessIdentity.This ? _lifetimes.IsBeingMade(record) || _lifetimes.Store.IsUnsure(record.Thing) : record.By.Runs;

    private bool WasOnRecord(string id)
    {
        try { return _lifetimes.Store.Get(BeagleTerm.Lifetimes.Thing.Terminal(id)) is { } record && !IsInOtherHands(record); }
        catch (IOException) { return false; }
    }

    /// <summary>Starts the leftover-process sweep (<see cref="Leftovers.LeftoverWatch"/>). Called by Program for the real daemon only.</summary>
    internal void StartLeftoverWatch() => _leftovers?.Start();

    /// <summary>
    /// Stopping containers nobody uses (docs/features/container-idle-stop.md). As with the leftovers, <c>container.list</c> answers
    /// wherever a container's use can be seen, passes are made only once Program starts them, and a test daemon has none: the
    /// containers are the developer's.
    /// </summary>
    private void WireContainers()
    {
        if (_isolatedStateRoot is null && Containers.LinuxContainerHost.Create() is { } host)
        {
            var settings = _containerSettings = Containers.ContainerSettings.In(BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
            _containerStop = new Containers.ContainerIdleStop(host, () => settings.Now, BeagleTermPaths.ContainerStopSettingsPath,
                BeagleTermPaths.ContainerStopsPath, envMode: Environment.GetEnvironmentVariable(Containers.ContainerIdleStop.EnvVar),
                settled: () => !HandedOver)
            { SettingsProblem = () => settings.Problem };
            _containerStop.LiveRuns = Fleet.TmanLiveRuns.ReadAsync;
        }
        _containerHandler = new Containers.ContainerRpcHandler(_containerStop);
    }

    /// <summary>Starts the passes that stop idle containers (<see cref="Containers.ContainerIdleStop"/>). Called by Program for the real daemon only.</summary>
    internal void StartContainerIdleStop() => _containerStop?.Start();

    /// <summary>
    /// Trimming old transcripts and removing old temporary folders (docs/features/disk-cleanup.md). Only the default instance's server
    /// does it: the folders are the host's, and two would take the same things. A test daemon has none.
    /// </summary>
    private void WireCleanup()
    {
        if (_isolatedStateRoot is null && BeagleTermPaths.IsDefaultInstance && Cleanup.LinuxCleanupHost.Create() is { } host)
        {
            var settings = _cleanupSettings = Cleanup.CleanupSettings.In(BeagleTermPaths.DataDirectory, m => ServerLog.Log(m, "settings"));
            _diskCleanup = new Cleanup.DiskCleanup(host, () => settings.Now, Cleanup.OpenThreads.OfThisHost(),
                new Cleanup.CleanupPlaces(BeagleTermPaths.DiskCleanupSettingsPath, BeagleTermPaths.DiskCleanupRecordsPath, BeagleTermPaths.DiskCleanupOriginalsDirectory),
                _lifetimes, envMode: Environment.GetEnvironmentVariable(Cleanup.DiskCleanup.EnvVar), settled: () => !HandedOver)
            {
                SettingsProblem = () => settings.Problem,
                Unproven = (path, why) => _processHandler.Allocations?.NoteUnprovenLeftover(path, why),
            };
        }
        _cleanupHandler = new Cleanup.CleanupRpcHandler(_diskCleanup);
    }

    /// <summary>The conversations open panels have (docs/features/conversations.md). A test daemon reads its own folder only.</summary>
    private void WireConversations()
    {
        var own = _isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        _conversations = new(() => _isolatedStateRoot is { } root ? [new(root, Path.Combine(root, "transcripts"))] : Conversations.PanelRecords.PlacesOfThisHost(),
            own, LivePanels, WriteConversations, () => KnowsWhatRuns);
        _conversationHandler = new(_conversations);
    }

    /// <summary>What the list reads from disk is there: the conversations, and the records that are queued to be written or deleted.</summary>
    private bool WriteConversations()
    {
        try { if (_transcripts?.WrittenAsync().Wait(TranscriptsWritten) == false) return false; }
        catch (AggregateException) { return false; }
        return _follow.Save();
    }

    /// <summary>How long the list waits for the transcripts' writer, which a full disk can hold up.</summary>
    private static readonly TimeSpan TranscriptsWritten = TimeSpan.FromSeconds(10);

    private IReadOnlyList<Conversations.LivePanel> LivePanels() =>
    [
        .. _processHandler.LiveProcesses().Where(p => !IsOnAnotherComputer(p)).Select(p =>
        {
            var (agent, conversation) = p.CurrentResume is { } resume ? Conversations.PanelRecords.AgentOf(resume) : default;
            return new Conversations.LivePanel(p.Id, p.DetectedAgent ?? agent ?? Conversations.PanelRecords.ProgramOf(p.Model.Command),
                conversation ?? ConversationIn(p).Conversation, _processHandler.WorkCwdOf(p));
        }),
        .. _processHandler.LiveProcesses().Where(IsOnAnotherComputer).Select(p => new Conversations.LivePanel(p.Id, null, null, null,
            _managerRegistry.TryGet(p.Model.SessionManagerId, out var m) && m.HostLabelElsewhere is { } host ? host : "another computer")),
        .. _acpHandler.LiveChats().Select(c => new Conversations.LivePanel(c.ProcessId, AgentCatalog.AcpChat.Program, c.ConversationKey, c.Folder)),
    ];

    /// <summary>How long a past conversation is kept at least: what leads to it may be on its way from another server.</summary>
    private static readonly TimeSpan PastConversationsKept = TimeSpan.FromDays(30);

    /// <summary>Once per server: past conversations that no panel leads to any more go. None when that can't be told.</summary>
    internal void ForgetPastConversations()
    {
        try
        {
            if (_conversations.Look() is { Complete: true, Forgotten.Count: > 0 } look) _follow.ForgetPast(look.Forgotten, DateTime.UtcNow - PastConversationsKept);
        }
        catch (Exception ex) { ServerLog.Log($"past conversations: not looked through ({ex.GetType().Name})"); }
    }

    /// <summary>Starts the passes that clean up the disk (<see cref="Cleanup.DiskCleanup"/>). Called by Program for the real daemon only.</summary>
    internal void StartDiskCleanup() => _diskCleanup?.Start();

    /// <summary>
    /// Add-ons (docs/features/addons.md): the programs this host's <c>addons.kdl</c> says start with the server. A test
    /// daemon's file and state live in its private root, so no test reads the user's file or starts the user's add-ons;
    /// nothing starts until <see cref="StartAddons"/>, which only Program calls, after a live upgrade's terminals are taken.
    /// </summary>
    private void WireAddons()
    {
        var settings = BeagleTerm.Utilities.PathSettings.Current;
        var configPath = _isolatedStateRoot is { } root
            ? Path.Combine(root, BeagleTermPaths.AddonsFileName)
            : BeagleTermPaths.AddonsConfigPathFor(BeagleTermPaths.InstanceName, settings);
        var statePath = _isolatedStateRoot is { } root2
            ? Path.Combine(root2, BeagleTermPaths.AddonsStateFileName)
            : BeagleTermPaths.AddonsStatePathFor(BeagleTermPaths.InstanceName, settings);
        var host = AddonHostFor(Addons.SupervisedKind.Addon);
        _addons = new Addons.AddonSupervisor(host, configPath, new Addons.AddonStateFile(statePath));
        _addons.SwitchesChanged = off =>
        {
            _statusHandler.Runner.SetOff(off.Where(id => id.StartsWith(Addons.HookedItems.StatusPrefix, StringComparison.Ordinal))
                .Select(id => id[Addons.HookedItems.StatusPrefix.Length..]).ToHashSet(StringComparer.Ordinal));
            _uiActionHandler.Store.SetOff(off.Where(id => id.StartsWith(Addons.HookedItems.ActionPrefix, StringComparison.Ordinal))
                .Select(id => id[Addons.HookedItems.ActionPrefix.Length..]).ToHashSet(StringComparer.Ordinal));
            // The environment of every terminal this process starts is built in one static place; a test daemon leaves it be.
            if (_isolatedStateRoot is null)
            {
                AgentPluginEnvironment.OffHere = off.Where(id => id.StartsWith(Addons.HookedItems.AgentPrefix, StringComparison.Ordinal))
                    .Select(id => id[Addons.HookedItems.AgentPrefix.Length..]).ToHashSet(StringComparer.Ordinal);
                PromptTable.OffHere = off.Contains(Addons.HookedItems.PromptTableId);
            }
        };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var offers = _isolatedStateRoot is { } root3
            ? Path.Combine(root3, Addons.AddonCatalog.OffersDirectoryName)
            : Path.Combine(BeagleTermPaths.PluginsDirectory(settings), Addons.AddonCatalog.OffersDirectoryName);
        var agents = _isolatedStateRoot is null ? new Addons.AgentIntegrations(AcpMcpOffer.BctlPath(ServerImage.ToolDirectory)) : null;
        if (agents is not null)
        {
            _agentSetupOffer = new Addons.AgentSetupOffer(agents, _hostNotices, Path.Combine(BeagleTermPaths.DataDirectory, "agent-setup.json"),
                () => AcpMcpOffer.SwitchedOff(Environment.GetEnvironmentVariable) ? null : _addons.Off, unsaved: _unsavedChoices);
            _hostNotices.AgentSetupChoice = _agentSetupOffer.Pressed;
        }
        _addonHandler = new Addons.AddonRpcHandler(_addons, new Addons.HookedSources
        {
            StatusItems = _statusHandler.Store.List,
            StatusCommands = () => _statusHandler.Runner.Specs,
            Actions = _uiActionHandler.Store.All,
            ShowAction = _uiActionHandler.Store.Show,
            RunStatusCommand = _statusHandler.Runner.RunNow,
            NameOf = _processHandler.NameOf,
            OperationOf = _processHandler.OperationCommandOf,
            EndTerminal = host.StopAsync,
            OutputOf = pid => _processHandler.TryGetLiveProcess(pid, out var m)
                ? (m.Preview(), m.LastOutputAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null) : (null, null),
            HostName = ShownHostName(),
            HasPromptTable = () => _isolatedStateRoot is null && PromptTable.Shipped(ServerImage.ToolDirectory),
            Agents = agents,
            AgentAnswered = (agent, on) => _agentSetupOffer?.Switched(agent, on),
            AgentPluginSwitchedOff = () => AcpMcpOffer.SwitchedOff(Environment.GetEnvironmentVariable),
            Offers = () => Addons.AddonCatalog.List(offers, [Path.Combine(home, ".local", "bin"), Path.Combine(home, "bin")], host.Resolve),
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your add-ons", title, md, ct),
        });
    }

    /// <summary>What a supervisor of <paramref name="kind"/> asks of this daemon.</summary>
    private Addons.DaemonAddonHost AddonHostFor(Addons.SupervisedKind kind) => new(_processHandler, _operations, SpawnAsSelfAsync,
        stopping: () => Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _upgrading) == 1 || HandedOver,
        draining: () => _shutdown?.Draining()?.PlanId,
        _hostNotices, _processHandler.Ledger, _statusHandler.Store, kind);

    /// <summary>A Windows machine name has no case of its own; the window shows it in small letters.</summary>
    private static string ShownHostName() =>
        OperatingSystem.IsWindows() ? Posts.PostRpcHandler.HostName().ToLowerInvariant() : Posts.PostRpcHandler.HostName();

    private HistoryTests.DaemonHistoryTestHost? _historyTestHost;

    /// <summary>The tests of a rebase draft's commits run in this daemon's terminals.</summary>
    private void WireHistoryTests()
    {
        _historyTestHost = new HistoryTests.DaemonHistoryTestHost(SpawnAsSelfAsync, AddonHostFor(HistoryTests.DaemonHistoryTestHost.Kind));
        _capabilities.Git.Tests = new HistoryTests.HistoryTestRuns(
            Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "history-tests"), _historyTestHost);
    }

    /// <summary>
    /// Services (docs/features/services.md): the add-ons' supervisor again, over <c>services.kdl</c>. Started, isolated in a
    /// test daemon and stopped with the add-ons (<see cref="WireAddons"/>).
    /// </summary>
    private void WireServices()
    {
        var settings = BeagleTerm.Utilities.PathSettings.Current;
        var configPath = _isolatedStateRoot is { } root
            ? Path.Combine(root, BeagleTermPaths.ServicesFileName)
            : BeagleTermPaths.ServicesConfigPathFor(BeagleTermPaths.InstanceName, settings);
        var statePath = _isolatedStateRoot is { } root2
            ? Path.Combine(root2, BeagleTermPaths.ServicesStateFileName)
            : BeagleTermPaths.ServicesStatePathFor(BeagleTermPaths.InstanceName, settings);
        _services = new Addons.AddonSupervisor(AddonHostFor(Addons.SupervisedKind.Service), configPath,
            new Addons.AddonStateFile(statePath), kind: Addons.SupervisedKind.Service);
        _serviceHandler = new Addons.ServiceRpcHandler(_services, new Addons.HookedSources
        {
            NameOf = _processHandler.NameOf,
            HostName = ShownHostName(),
            IsStartedBy = _processHandler.IsStartedBy,
            MarkOutside = _processHandler.TagOutsideService,
            Undeclared = _processHandler.UndeclaredServices,
            LocateTerminal = who => _surfaceHandler.LocateTerminal(who),
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your services", title, md, ct),
        });
    }

    /// <summary>One daemon client for <paramref name="work"/>'s requests to the daemon's own handlers, let go of afterwards.</summary>
    private async Task<string> SpawnAsSelfAsync(Func<Func<string, object, Task<System.Text.Json.JsonElement>>, Task<string>> work)
    {
        var self = new Shutdown.DaemonSelfClient(_callers);
        try
        {
            return await work(async (method, p) =>
            {
                var (request, reply) = self.Make(method, p);
                await DispatchAsync(self.Client, request, _acceptCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                return reply();
            }).ConfigureAwait(false);
        }
        finally { await CleanupDisconnectedClientAsync(self.Client).ConfigureAwait(false); }
    }

    /// <summary>Starts the add-ons and the services (<see cref="Addons.AddonSupervisor"/>). Called by Program for the real daemon only.</summary>
    internal void StartAddons()
    {
        // Looked up now, so that none of this daemon's own is among them.
        var leftTests = _historyTestHost!.Running();
        _ = Task.Run(async () =>
        {
            try
            {
                // A folder in use stays until the next start.
                foreach (var process in leftTests) if (!await _historyTestHost.StopAsync(process).ConfigureAwait(false)) return;
                _capabilities.Git.Tests!.ClearLeftovers();
            }
            catch (Exception ex) { ServerLog.Log($"history tests: what an earlier server left could not be removed ({ex.GetType().Name}: {ex.Message})"); }
        });
        _addons?.Start();
        _services?.Start();
    }

    /// <summary>The git requests as this daemon answers them, with its terminals behind the tests of a draft.</summary>
    internal Capabilities.GitRpcHandler GitForTests => _capabilities.Git;

    /// <summary>The attached files of this daemon.</summary>
    internal Capabilities.PasteRpcHandler PasteForTests => _capabilities.Paste;

    /// <summary>The add-on supervisor, for tests that drive it on an isolated daemon.</summary>
    internal Addons.AddonSupervisor? AddonsForTests => _addons;

    /// <summary>The same for the services' supervisor.</summary>
    internal Addons.AddonSupervisor? ServicesForTests => _services;

    private void WireChecks()
    {
        var file = new Checks.CheckRecordFile(_isolatedStateRoot is null
            ? BeagleTermPaths.ChecksPath
            : Path.Combine(_isolatedStateRoot, "checks.json"));
        string? RepoRootOf(string? cwd) => string.IsNullOrEmpty(cwd) ? null : _smHandler.Repos.Get(cwd).Root;
        // Config recognizers first (a trusted project's, then the user's), then the built-in table.
        var tracker = new Checks.CheckTracker(new Checks.CheckStore(file), RepoRootOf, _projectHandler.Config is { } config ? config.RecognizersFor : null);
        _processHandler.Checks = tracker;
        _checkStore = tracker.Store;
        _checkStore.Beginning = folder => _projectHandler?.Registry.UseAt(folder);
        _checkHandler = new Checks.CheckRpcHandler(tracker, RepoRootOf) { Bus = _events };
    }

    /// <summary>
    /// The project view's data (<c>project.summary</c>, <c>turn.report</c>; docs/features/project-view.md): this host's
    /// projects aggregated from its own terminals, activity tick, check store, operations, notices and turn ledger.
    /// Called from <see cref="WireEvents"/> after <see cref="WireChecks"/>, so both constructors wire it.
    /// </summary>
    private void WireProjectSummary()
    {
        var registry = _projectHandler.Registry;
        var repos = _smHandler.Repos;
        var checks = _checkStore;
        var posts = _noticeHandler.Store;
        _projectSummaryHandler = new Capabilities.ProjectView.ProjectSummaryRpcHandler
        {
            Live = () => _processHandler.LiveProcesses().Where(p => !p.IsReadOnly).Select(_processHandler.ProjectTerminalOf),
            ResolveProject = (dir, fresh) =>
            {
                var id = fresh ? repos.GetCurrent(dir) : repos.Get(dir);
                if (Projects.ProjectRegistry.KeyOf(id, dir) is not { } key) return null;
                var entry = registry.Get(key);
                // A folder counts only where the registry keeps it: a shell in the home directory is in no project.
                if (id.State != BeagleTerm.Capabilities.RepoIdentityStates.Repo && entry is null) return null;
                var name = entry?.Name ?? Projects.ProjectRegistry.NameOf(id, Projects.ProjectRegistry.NormalizeFolder(dir));
                var kind = entry?.Kind ?? (id.State == BeagleTerm.Capabilities.RepoIdentityStates.Repo
                    ? Projects.ProjectRegistry.KindGit : Projects.ProjectRegistry.KindFolder);
                return (new Capabilities.ProjectView.ProjectRef(key, name, kind,
                    registry.Offer?.ListedByRuns(entry, id, dir!) ?? true), id);
            },
            CheckRuns = () => checks?.List(history: true) ?? [],
            Operations = () => _operations.List(),
            HasOpenQuestion = id => posts.OpenFrom(id).Any(InboxRule.IsQuestion),
            UnreadNotices = key => posts.List(key, unreadOnly: true).Count,
            Stood = (terminal, project, repo) => _projectWorkHandler.Host.Stood(terminal, project, repo),
        };
        _capabilities.Catalog.Register(_projectSummaryHandler);
        WireProjectWork();
    }

    /// <summary>
    /// <c>project.work</c>, <c>project.attention</c>, <c>project.overview</c> and the goals, over one read of each repository. A folder this host has not seen yet is identified and
    /// recorded, as opening it would.
    /// </summary>
    private void WireProjectWork()
    {
        var registry = _projectHandler.Registry;
        var repos = _smHandler.Repos;
        var host = new Capabilities.ProjectWork.HostWork
        {
            Live = () => _processHandler.LiveProcesses().ToDictionary(p => p.Model.Id, p => p.DetectedAgent, StringComparer.Ordinal),
            Sightings = new Capabilities.ProjectWork.WorkSightings(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "work.db")),
            Goals = new Capabilities.ProjectWork.GoalStore(Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "goals.db")),
            Items = () => _backlogHandler.Service.List(), // wired after this one
            Projects = registry.ListOffered,
            Review = registry.ReviewIfDue,
            Everywhere = _projectSummaryHandler.EveryTerminalAsync,
            Asking = WhatAsks,
            Waited = id => _projectSummaryHandler.Activity.Get(id) is { } time ? (time.Start, time.NeedsInputMs) : null,
            Resting = _processHandler.RestingThreads,
            Zone = () => ViewerFormatsBook.Here.ZoneOrUtc(),
        };
        registry.Offer?.Reasons.Add(new("thread choices", Move: m => _threadJudgeModes?.MoveProject(m.From, m.To)));
        registry.Offer?.Reasons.Add(new("goals", Keys: host.Goals.LinkedProjects, Move: m => host.Goals.MoveProject(m.From, m.To)));
        registry.Offer?.Reasons.Add(new("work sightings", Move: m => host.Sightings.MoveProject(m.From, m.To)));
        _projectWorkHandler = new Capabilities.ProjectWork.ProjectWorkRpcHandler(host)
        {
            // Asked for by name, so a temp folder counts too, as opening it would.
            Find = reference => registry.FindNow(reference, folder => repos.Get(folder), (folder, repo) => registry.Record(folder, repo, opened: true)),
        };
        _capabilities.Catalog.Register(_projectWorkHandler);
        _projectOverviewHandler = new Capabilities.ProjectWork.ProjectOverviewRpcHandler(host);
        _capabilities.Catalog.Register(_projectOverviewHandler);
        _projectGoalHandler = new Capabilities.ProjectWork.ProjectGoalRpcHandler(host) { Find = _projectWorkHandler.Find };
        _capabilities.Catalog.Register(_projectGoalHandler);
        _capabilities.Catalog.Register(_projectTalkHandler = new Capabilities.ProjectWork.ProjectTalkRpcHandler(host)
        {
            Find = _projectWorkHandler.Find,
            SettingsOf = agent => _acpHandler.LastAgents?.SettingsOf(agent) ?? AcpAgentSettings.Unknown,
            // Wired after this one.
            WhyWaits = item => _backlogHandler.WhyWaits(item),
            IsPaused = project => _backlogHandler.Service.Pause.Blocks(project),
        });
        _machineOutlookHandler.Measure = ct => _capabilities.ProcessInfo.Meter.MeasureAsync(withContainers: false, ct);
        _capabilities.Catalog.Register(_machineOutlookHandler);
        _capabilities.Catalog.Register(_accountOutlookHandler);
    }

    /// <summary>
    /// <c>agentcmd.list</c>: a terminal's agent is the one this daemon detected in it, and its directory the one its
    /// shell is in now (<c>/proc</c>), else the one it was started in. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireAgentCommands()
    {
        _agentCommandsHandler = new Capabilities.AgentCommands.AgentCommandsRpcHandler
        {
            Resolve = id =>
            {
                var p = _processHandler.LiveProcesses().FirstOrDefault(p => p.Model.Id == id);
                if (p is null) return null;
                var cwd = p.Model.Pid is int pid and > 0 ? ProcResumeInspector.Instance.Cwd(pid) : null;
                return (p.DetectedAgent, cwd ?? p.LaunchCwd);
            },
        };
        _capabilities.Catalog.Register(_agentCommandsHandler);
    }

    /// <summary>
    /// <c>serve.detect</c> / <c>serve.waitListening</c> (docs/features/serve.md): an entry is running when one of this
    /// daemon's live terminals runs its command in its folder. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireServe()
    {
        _serveHandler = new Capabilities.Serve.ServeRpcHandler
        {
            Live = () => _processHandler.LiveProcesses()
                .Where(p => !p.IsReadOnly && p.IsRunning)
                .Select(p => new Capabilities.Serve.ServeLiveTerminal(p.Model.Id, _processHandler.NameOf(p.Model.Id) ?? p.Model.Name,
                    p.LaunchCwd, p.Model.Command, p.Model.Args, p.Model.Pid)),
        };
        _capabilities.Catalog.Register(_serveHandler);
    }

    /// <summary>The start page: what is found here, and what waits for the first task (docs/features/start-page.md). Called from <see cref="WireEvents"/>.</summary>
    private void WireStart()
    {
        _capabilities.Catalog.Register(_startHandler);
        _firstTaskHandler = new FirstTask.FirstTaskRpcHandler(
            // The question is this computer's: a daemon on another host only tells the window that started the task.
            new FirstTask.FirstTaskRecord(_localMode ? Path.Combine(_isolatedStateRoot ?? BeagleTermPaths.DataDirectory, "first-task") : null),
            (window, method, payload) => _desktopHandler.Feed.NotifyWindow(window, method, payload),
            (method, payload) => _desktopHandler.Feed.NotifyWindows(method, payload));
        _smHandler.PersonsTask = _processHandler.PersonsTask = _firstTaskHandler.WatchFor;
    }

    /// <summary><c>claudeacct.*</c> (docs/features/claude-accounts.md). Called from <see cref="WireEvents"/>.</summary>
    private void WireClaudeAccounts()
    {
        _claudeAccountsHandler = new Capabilities.ClaudeAccounts.ClaudeAccountsRpcHandler
        {
            Terminals = () => _processHandler.LiveProcesses()
                .Where(p => !p.IsReadOnly && p.IsRunning && p.Model.Pid is > 0)
                .Select(p => new Capabilities.ClaudeAccounts.ClaudeTerminal(p.Model.Id, _processHandler.NameOf(p.Model.Id) ?? p.Model.Name,
                    p.Model.Pid ?? 0, () => p.CurrentActivity(DateTime.UtcNow) is not { State: ActivityClassifier.Working, Busy: true }
                        && Capabilities.ClaudeAccounts.ClaudeAccountRules.SaysLimit(p.ScreenTextForSummary(LimitLines))))
                .ToList(),
            Type = async (id, text, ct) =>
            {
                if (!_processHandler.TryGetLiveProcess(id, out var live)) return "gone";
                var typed = await _processHandler.Input.WriteAsync(live, InputPayload.Line(text, submit: true, 100), InputPolicy.UserResume, caller: null, ct);
                return typed.Written ? typed.Submitted == false ? InputOutcome.NotSubmitted : null : typed.Reason ?? "failed";
            },
            Notice = n => _hostNotices.ClaudeAccountLow(n),
            ChatFolder = id => _processHandler.ClaudeChatFolder(id),
            SignedIn = dir => _processHandler.ClaudeSignedIn(dir),
        };
        _capabilities.Catalog.Register(_claudeAccountsHandler);
        _capabilities.Catalog.Register(_processHandler.Conversations);
    }

    /// <summary>How much of a Claude session's screen end is read for its limit message: the message, the input box and its hints.</summary>
    private const int LimitLines = 14;

    /// <summary>
    /// UI actions (docs/features/ui-actions.md): the user's installed ones under the plugins directory (a test daemon's in its
    /// temp root), the bundled ones, the runs started as unheld terminals and their results placed in the window. A run ends
    /// when its terminal exits, observed after the observers before it. Called from <see cref="WireEvents"/>.
    /// </summary>
    private void WireUiActions()
    {
        var dir = _isolatedStateRoot is { } root ? Path.Combine(root, "actions") : BeagleTermPaths.ActionsDirectory(PathSettings.Current);
        var files = new Capabilities.UiActions.UiActionFiles(dir,
            space: new DiskSpaceGuard(dir, DiskSpaceGuard.HostFloor, "installed action writes"));
        // The bundled actions run bctl by its full path, never a bare name: the run's cwd is the folder clicked, and a
        // bare name there could be a program that folder carries. No bctl beside the daemon: no bundled actions.
        var bctl = AcpMcpOffer.BctlPath(ServerImage.ToolDirectory);
        if (bctl is null) ServerLog.Log("actions: no bctl beside the daemon; the bundled actions are not offered");
        var store = new Capabilities.UiActions.UiActionStore(files,
            bctl is null ? [] : Capabilities.UiActions.UiActionBundled.For(bctl));
        var runner = new Capabilities.UiActions.UiActionRunner
        {
            SpawnHeadless = _processHandler.SpawnActionAsync,
            SpawnPlaced = _processHandler.SpawnPlacedForActionAsync,
            TailOf = _processHandler.ScreenTailOf,
        };
        _uiActionHandler = new Capabilities.UiActions.UiActionRpcHandler(store, runner)
        {
            NameOf = _processHandler.NameOf,
            ClientById = id => _clients.TryGetValue(id, out var c) ? c : null,
            WindowHolding = pid => _processHandler.TryGetOwnerClient(pid, out var c) && c.IsWindow ? c : null,
            LocalWindows = () => _clients.Values.Where(c => c.IsLocalWindow),
            IsLive = pid => _processHandler.TryGetLiveProcess(pid, out _) || AgentChatCallers.IsLive(pid),
            CanStart = () => _processHandler.CanStartActions,
            AskUser = (clientId, pid, title, md, ct) =>
                _surfaceHandler.Consent.AskOnceAsync(clientId, pid, "change your actions", title, md, ct),
        };
        _processHandler.IsActionRunProcess = runner.IsRunProcess;
        var before = _processHandler.ExitObserved;
        _processHandler.ExitObserved = (id, code) =>
        {
            before?.Invoke(id, code);
            runner.OnExited(id, code);
        };
        _capabilities.Catalog.Register(_uiActionHandler);
    }

    /// <summary>
    /// The fleet's leases (docs/features/fleet-leases.md). The inventory's hub owns the table when it
    /// names one, else the LOCAL daemon — the one beside the window (<c>FleetHome</c> decides); its
    /// resources and leases live beside <c>BeagleTermPaths.FleetResourcesPath</c> (an isolated test daemon
    /// keeps them in its private root, and reads no inventory); every other daemon forwards through the
    /// window. Called from <see cref="WireEvents"/>, so both constructors wire it.
    /// </summary>
    private void WireFleet()
    {
        var home = _isolatedStateRoot is null ? Fleet.FleetHome.FromInventory(_localMode, BeagleTermPaths.FleetMachinesPath) : Fleet.FleetHome.Fixed(_localMode || _hubForTests);
        Fleet.FleetLeaseTable? table = null;
        Fleet.FleetResourceFile? file = null;
        if (home.MayOwn)
        {
            file = new Fleet.FleetResourceFile(_isolatedStateRoot is null
                ? BeagleTermPaths.FleetResourcesPath
                : Path.Combine(_isolatedStateRoot, "fleet-resources.json"), _unsavedChoices);
            table = new Fleet.FleetLeaseTable(resources: file.Load());
        }
        // Fleet allocation (docs/features/fleet-allocation.md): every production daemon gates agent
        // terminals on its host's tman; the table's owner also aggregates the fleet. A test daemon
        // runs none of it — it would spawn tman — and BEAGLE_FLEET=off switches it off.
        Fleet.FleetAllocations? allocations = null;
        if (_isolatedStateRoot is null && !string.Equals(Environment.GetEnvironmentVariable("BEAGLE_FLEET"), "off", StringComparison.OrdinalIgnoreCase))
        {
            allocations = new Fleet.FleetAllocations(aggregates: _localMode, BeagleTermPaths.FleetMachinesPath)
            {
                Agents = _processHandler.FleetAgentFacts,
            };
        }
        _fleetHandler = new Fleet.FleetRpcHandler(table, file, _desktopHandler.Feed,
            pid => _processHandler.TryGetLiveProcess(pid, out _), _processHandler.NameOf, allocations: allocations, home: home)
        {
            Bus = _events,
            HolderOf = _processHandler.HolderClientIdOf,
            StartersOf = _processHandler.StartersOf,
            ProjectOf = pid => _processHandler.TryGetLiveProcess(pid, out var p) ? _processHandler.ProjectOf(p)?.Name : null,
            ProgramOf = pid => _processHandler.TryGetLiveProcess(pid, out var p) ? CommandLog.Program(p.Model.Command) : null,
        };
        _processHandler.Allocations = allocations;
        if (allocations is not null) _backlogHandler.Service.Capacity = new Fleet.FleetBacklogCapacity(allocations);
        if (allocations is not null) _machineOutlookHandler.Source = new Fleet.FleetMachineOutlook(allocations);
        allocations?.StartOveruseCheck(_processHandler, _messageHandler, _surfaceHandler, _events);
        allocations?.StartProvenance(_provenanceHandler);
        allocations?.StartRestCheck(RestFactsOf, pid => _processHandler.TryGetLiveProcess(pid, out _), _processHandler.OnlyWaits);
    }

    /// <summary>
    /// The backlog (docs/design/backlog/DESIGN.md): <c>backlog.db</c> beside this daemon's other data (a test daemon's in
    /// its temp root), starting items as terminals through the process handler and finishing them when they exit. A
    /// capacity provider, when one is installed, registers itself on <see cref="Backlog.BacklogService.Capacity"/>.
    /// </summary>
    private void WireBacklog()
    {
        // A chat started in a project (acp.create {project}) starts where the project's terminals do.
        _acpHandler.ProjectRoot = key => Projects.ProjectRegistry.RootOf(_projectHandler.Registry.Get(key));
        var dir = _isolatedStateRoot ?? BeagleTermPaths.DataDirectory;
        // This host's own choice (backlog.kdl); without one no plans, two agents at once.
        var settings = _backlogSettings = Backlog.BacklogSettings.In(dir, Environment.GetEnvironmentVariable, m => ServerLog.Log(m, "backlog"));
        // A test's server does not ask the ai-usage of the computer it runs on.
        var accounts = _processHandler.AgentAccounts = _isolatedStateRoot is null ? new(new()) : null;
        var main = new Backlog.BacklogMain(merged: new(Path.Combine(dir, "branches", "merged.json")));
        Backlog.BacklogService? backlog = null;
        // A test's server acts on the repositories it is given, and its settings stay with it.
        var merged = _mergedCleanup = new Branches.MergedCleanup(_isolatedStateRoot is null ? BeagleTermPaths.MergedCleanupSettingsPath : Path.Combine(dir, "merged-cleanup.json"),
            envMode: _isolatedStateRoot is null ? Environment.GetEnvironmentVariable(Branches.MergedCleanup.EnvVar) : null, settled: () => !HandedOver)
        {
            HeldOpen = Branches.MergedCleanup.OpenOnThisHost(),
            Unproven = (path, why) => _processHandler.Allocations?.NoteUnprovenLeftover(path, why),
        };
        var ledger = new Branches.BranchLedger(main, new Branches.BranchDrops(Path.Combine(dir, "branches", "dropped")))
        {
            FoldersOf = key => _projectHandler.Registry.Get(key) is { } p
                ? [.. p.Checkouts.Select(c => c.Root).Prepend(p.MainRoot).OfType<string>().Distinct(StringComparer.Ordinal)] : [],
            RequestsOf = async (key, ct) =>
            {
                var origin = _projectHandler.Registry.Get(key)?.OriginUrl;
                await _projectWorkHandler.Host.GitHub.BackgroundAsync(origin, refresh: false).WaitAsync(ct);
                return _projectWorkHandler.Host.GitHub.Peek(origin);
            },
            // Asked only once the backlog is there: it is the backlog that looks at branches.
            BasesOf = key => backlog?.BaseBranchesIn(key) ?? Branches.BaseBranches.None,
            WorkersOf = WorkersOn,
            Quiet = settings.Now.LeftoverAfter,
            Lifetimes = _lifetimes,
            Merged = merged,
        };
        _mergedCleanupHandler = new Branches.MergedCleanupRpcHandler(ledger);
        var told = new Branches.BranchesTold(Path.Combine(dir, "branches", "told.json"));
        _processHandler.CheckoutOf = key => Projects.ProjectRegistry.MainCheckoutOf(_projectHandler.Registry.Get(key));
        var service = new Backlog.BacklogService(new Backlog.BacklogStore(Path.Combine(dir, "backlog.db")), maxRunning: settings.Now.MaxRunning, plansFirst: settings.Now.PlansFirst,
            owner: Backlog.BacklogOwner.ThisProcess())
        {
            SettingsFile = settings,
            Files = new Backlog.BacklogFiles(Path.Combine(dir, "backlog-files")),
            Main = main,
            BranchesOf = item => item.ProcessId is { } pid
                ? [.. _projectWorkHandler.Host.Sightings.Of(item.Project).Where(s => s.ProcessId == pid).Select(s => s.Branch).Distinct(StringComparer.Ordinal)] : [],
            Terminals = () => [.. _processHandler.LiveProcesses().Where(p => !p.IsReadOnly)
                .Select(p => (p.Id, Folder: _processHandler.CurrentCwdOf(p) ?? p.LaunchCwd, At: p.LastOutputAt ?? p.Model.StartedAt)).Where(t => t.Folder is not null).Select(t => (t.Id, t.Folder!, t.At))],
            PlanFolders = new Backlog.GitBacklogWorktrees(Backlog.GitBacklogWorktrees.PlanPrefix) { Lifetimes = _lifetimes },
            AskAccountShort = ct => _accountOutlookHandler.ShortageAsync(Backlog.BacklogAgents.Claude, ct),
            AskShortage = _accountOutlookHandler.ShortageAsync,
            Accounts = accounts,
            AskSpareShort = ct => _accountOutlookHandler.ShortageAsync(Backlog.BacklogAgents.Agy, ct),
            Start = _processHandler.StartBacklogItemAsync,
            IsLive = _processHandler.RunsOrEndIsUntold,
            ActivityOf = _processHandler.ActivityStateOf,
            WhyOf = _processHandler.BacklogWhyOf,
            FactsOf = RestFactsOf,
            BeginOf = _processHandler.BacklogBeginOf,
            TellsBeginning = _processHandler.TellsBeginning,
            CloseFactsOf = _processHandler.CloseFactsOf,
            CloseTerminal = _processHandler.CloseFinishedAsync,
            AtLimit = _processHandler.StandsAtLimit,
            ProjectRoot = _processHandler.CheckoutOf,
            Worktrees = new Backlog.GitBacklogWorktrees { Main = main, Lifetimes = _lifetimes, Merged = merged },
            CanKeepAgyRules = folder => Backlog.AgyAutoRules.CanBeKept(folder, _processHandler.AgySettingsFile, OperatingSystem.IsWindows()),
            AgentFolders = () => _processHandler.AgentFolders().Concat(_acpHandler.AgentFolders()),
            HasSession = () => _processHandler.CanStartBacklogItem,
            ServerEnds = () => IsEnding,
            Branches = ledger,
            Told = told,
            FollowedProjects = () => [.. FollowedProjects().Select(p => (p.Key, p.Name))],
            AskAgent = async (pid, text, ct) => (await _messageHandler.SendFromDaemonAsync(pid, "BeagleTerm backlog", text, typed: true, ct)).Taken,
            TellAgent = async (pid, text, ct) => (await _messageHandler.SendFromDaemonAsync(pid, "BeagleTerm backlog", text, typed: true, ct, whenReady: true)).Taken,
        };
        backlog = service;
        service.BranchesSeen = (seen, name) => _hostNotices.BranchesLeft(seen.Project, name, [.. seen.Leftovers.Select(b => b.Facts.Name)], Branches.BranchFacts.Lacking(seen.Leftovers.Select(b => b.Facts)), told.News(seen));
        _processHandler.ThreadWorkLeft = async thread =>
        {
            if (thread.Root is not { } root) return null;
            var (left, problem) = await ledger.LeftAsync(_projectHandler.Registry.FindNow(root, path => _projectHandler.ResolveRepo(path)).Entry?.Key, root, name => name == thread.Branch, CancellationToken.None);
            return problem is not null ? "Whether its work is on main can't be told: " + problem : left is [var work, ..] ? Backlog.BacklogService.LeftText(work) : null;
        };
        // What finished work shows for itself: asked of each agent as it starts, before how it says that it is done.
        var proof = new Proof.ProofService(new Proof.ProofStore(Path.Combine(dir, "proof")), _proofSettings = Proof.ProofSettings.In(dir, m => ServerLog.Log(m, "proof")));
        _proofHandler = new Proof.ProofRpcHandler(proof, service.Store.Get, _processHandler.WindowClients) { TellAgent = service.TellSentBackAsync };
        var drafts = _proofHandler.Drafts = new Proof.ProofDrafts(Path.Combine(dir, "proof", "texts"), proof.Store, _proofSettings, Proof.ProofModelName.Of);
        service.AgentIsFinished = id => _ = Task.Run(() => { if (service.Store.Get(id) is { } item && Proof.ProofService.IsFinished(item)) proof.Finished(id); });
        FindPlanWriters();
        // Read by every count of agents: the backlog's, the chat threads' and the one behind the capacity provider.
        _processHandler.FreeWaitsAtOnce = () => settings.Now.FreeWaitsAtOnce;
        settings.Changed = () =>
        {
            FindPlanWriters();
            service.Configure(settings.Now);
        };
        // Looked for when plans are first wanted: a host without them needs neither program.
        void FindPlanWriters()
        {
            if (!settings.Now.PlansFirst || service.PlanWriter is not null) return;
            service.PlanWriter = Backlog.ClaudePlanWriter.Detect(accounts);
            if (service.PlanWriter is not null) service.SparePlanWriter = Backlog.AgyPlanWriter.Detect();
        }
        _projectHandler.Registry.Offer?.Reasons.AddRange(
        [
            new("backlog", Keys: () => service.Store.IsPersistent
                ? service.List().Select(i => i.Project).Concat(_backlogHandler.Sources!.List().Select(s => s.Project)) : null,
                Move: m => service.MoveProject(m.From, m.To, m.ToName)),
            new("dropped branches", Move: m => ledger.Drops.MoveProject(m.From, m.To)),
            new("branches told", Move: m => told.MoveProject(m.From, m.To)),
            new("proof", Move: m =>
            {
                if (Proof.ProofSettings.MoveProject(_proofSettings, m.From, m.To) is { } problem) ServerLog.Log($"proof: what a moved project wants could not be kept: {problem}");
                proof.MoveProject(m.From, m.To, m.ToName);
                drafts.MoveProject(m.From, m.To, m.ToName);
            }),
            new("running terminals", Folders: () => _processHandler.LiveProcesses().Where(p => !p.IsReadOnly)
                .Select(p => _processHandler.CurrentCwdOf(p) ?? p.LaunchCwd).OfType<string>()),
            new("running chats", Folders: _acpHandler.AgentFolders),
            new("running operations", Folders: () => _operations.List(runningOnly: true).Select(o => o.Cwd).OfType<string>()),
            new("running checks", Folders: () => (_checkStore?.List() ?? []).Where(r => r.State == Checks.CheckStates.Running)
                .Select(r => r.Cwd ?? r.RepoRoot).OfType<string>()),
        ]);
        _processHandler.HasOpenQuestion = HasOpenQuestion;
        // Its sources (DESIGN.md §8): other systems' work, imported and leased just before each item starts. The adapter
        // starts nothing until a source of its kind is configured.
        var sources = new Backlog.BacklogSources(service, [new Backlog.WorktrackSource()]);
        var (closingNote, questions) = (service.StartNote, new Backlog.BacklogPlanQuestions(service, _noticeHandler.Store));
        service.StartNote = item => proof.Begin(item) + closingNote(item);
        _proofHandler.Notices = new Proof.ProofNotices(proof.Store, _noticeHandler.Store);
        // Apart: a look at the backlog does not wait for the texts' files.
        proof.Looked = now => { _proofHandler.Notices.CatchUp(now); _ = Task.Run(drafts.CatchUp); };
        _noticeHandler.AnswerItemRound = questions.Answer;
        _backlogHandler = new Backlog.BacklogRpcHandler(service, _projectHandler.Registry, sources)
        {
            ResolveRepo = cwd => _smHandler.Repos.Get(cwd),
            Opened = (cwd, identity) => _projectHandler.Observe(cwd, identity, opened: true),
            NameOfTerminal = _processHandler.NameOf,
            Questions = questions,
            Proof = proof,
            PlanNotices = new Backlog.BacklogPlanNotices(service, _noticeHandler.Store),
            BeginNotices = new Backlog.BacklogBeginNotices(service, _noticeHandler.Store),
            Uploads = _capabilities.Paste,
            Choices = new Backlog.BacklogChoices(Path.Combine(dir, "backlog-choices.json")),
            Measure = ct => _capabilities.ProcessInfo.Meter.MeasureAsync(withContainers: false, ct),
        };
        _serverSettings!.Changed = () => sources.PullInterval = _serverSettings.Now.BacklogSourcePoll;
        _processHandler.ExitObserved = (pid, code) => service.OnExited(pid, code);
        _noticeHandler.Store.WorkOf = service.WorkOf;
        service.ConversationOf = _follow.ConversationRunBy;
        _follow.RunsConversation = service.Runs;
        // An answer whose asker is gone goes on to its item.
        _noticeHandler.HandOn(_follow, _messageHandler, service.CarriersOf, given => service.Carry(given,
            project => _backlogHandler.Choices.Projects.FirstOrDefault(c => c.Project == project)?.Agent));
        // The threads a /claude chat starts share the backlog's count of agents.
        _processHandler.ThreadSlots = service;
        service.RecountThreads = _processHandler.LookAtThreads;
        // Off the caller's thread: a slot is also freed under a chat's gate.
        service.RoomChanged = () => _ = Task.Run(_processHandler.RetryWaitingThreads);
    }

    /// <summary>What the owners of notices, surfaces and terminals say waits now, for <see cref="Capabilities.ProjectWork.NeedsYou"/>.</summary>
    private Capabilities.ProjectWork.NeedsYou.Facts WhatAsks(
        IReadOnlyList<(Capabilities.ProjectView.LiveTerminal Terminal, Capabilities.ProjectView.ProjectRef? Project, BeagleTerm.Capabilities.RepoIdentity Repo)> everywhere)
    {
        var processes = _processHandler.LiveProcesses().ToDictionary(p => p.Model.Id, StringComparer.Ordinal);
        return new(_noticeHandler.Store.List(), _surfaceHandler.Store.List(), [.. everywhere.Select(t =>
        {
            var id = t.Terminal.ProcessId;
            return new Capabilities.ProjectWork.NeedsYou.Terminal(t.Terminal, t.Project, _activityPublisher?.OutcomeOf(id),
                processes.GetValueOrDefault(id)?.CurrentSurface().Inferred,
                _processHandler.AttentionOf?.Invoke(id) is { } a && (a.Cleared || a.Ignored));
        })]);
    }

    /// <summary>
    /// The projects whose branches are followed without anybody asking: those with work in the backlog, and those the user pinned. A
    /// repository a terminal only once looked into is not one to bring notices about.
    /// </summary>
    private IEnumerable<Projects.ProjectEntry> FollowedProjects()
    {
        var used = _backlogHandler.Service.List().Select(i => i.Project).Concat(_backlogHandler.Sources!.List().Select(s => s.Project)).ToHashSet(StringComparer.Ordinal);
        return _projectHandler.Registry.List().Where(p => p.Pinned || used.Contains(p.Key));
    }

    /// <summary>Who has a branch's folder open and works there now, and who was on the branch last.</summary>
    private Branches.BranchWorkers WorkersOn(string project, Branches.BranchFacts branch)
    {
        var last = _projectWorkHandler.Host.Sightings.Of(project).Where(s => s.Branch == branch.Name).MaxBy(s => s.LastSeen);
        var agent = last is null ? null : string.IsNullOrEmpty(last.Name) ? last.Agent : last.Name;
        var backlog = _backlogHandler.Service;
        DateTime?[] times = [backlog.LastWorkOn(branch.Name), last is null || backlog.IsSettler(last.ProcessId) ? null : last.LastSeen];
        var lastAt = times.Max();
        if (branch.Worktree is not { } folder) return new([], false, agent, lastAt);
        bool Inside(string? cwd) => cwd is not null && Projects.ProjectRegistry.Within(cwd, folder);
        var there = _processHandler.LiveProcesses().Where(p => !p.IsReadOnly && Inside(_processHandler.CurrentCwdOf(p) ?? p.LaunchCwd)).Select(p => p.Id).ToList();
        var inChat = _acpHandler.AgentFolders().Any(Inside);
        // One that is open has worked until it went idle by its own word, else until now, and a chat's agent does not say. One that is gone was there
        // for as long after its last sighting as it takes to note another.
        var now = DateTime.UtcNow;
        var worked = there.Select(id => RestFactsOf(id) is { } f ? f.IdleSince ?? now : (DateTime?)null)
            .Concat(_projectWorkHandler.Host.Sightings.Of(project).Where(s => s.Branch == branch.Name && !there.Contains(s.ProcessId)).Select(s => (DateTime?)(s.LastSeen + Capabilities.ProjectWork.WorkSightings.TouchInterval)))
            .Append(backlog.LastWorkOn(branch.Name)).Append(inChat ? now : null);
        return new([.. there.Where(id => RestFactsOf(id) is { } f && (f.Activity == "working" || f.InBackground || f.Helpers))],
            there.Count > 0 || inChat || _processHandler.ThreadFolders().Any(Inside), agent, lastAt) { WorkedUntil = worked.Max() };
    }

    /// <summary>What is known about an agent's rest, its open questions included: one account for every count of agents.</summary>
    private Backlog.BacklogAgentFacts? RestFactsOf(string processId) =>
        _processHandler.BacklogFactsOf(processId) is { } facts ? facts with { OpenQuestion = HasOpenQuestion(processId) } : null;

    /// <summary>Whether a question or a review a terminal posted still waits for the user.</summary>
    private bool HasOpenQuestion(string processId) =>
        _noticeHandler.Store.OpenFrom(processId).Any(InboxRule.IsQuestion)
        || _surfaceHandler.Store.List().Any(s => s.OwnerProcessId == processId && !s.Finished && s.Review?.State == Surfaces.SurfaceReview.Pending);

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

    /// <summary>What answering a paused agent costs, of this host's terminals and chats alike.</summary>
    private void WirePromptCache()
    {
        var board = new PromptCache.PromptCacheBoard(() => _processHandler.PromptCacheAgents().Concat(_acpHandler.PromptCacheAgents()),
            _processHandler.ClaudeProjectsRootOf, () => Settings.ServerSettings.Current.PromptCacheWarnTokens, TimeProvider.System);
        _processHandler.PromptCacheOf = board.Of;
        _promptCacheHandler = new PromptCache.PromptCacheRpcHandler(board, _processHandler.WindowClients)
        {
            WriteThreshold = value => _serverSettings!.Write(Settings.ServerSettings.PromptCacheWarnTokensName, value),
        };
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

    /// <summary>The places its connections hold: a window's are never taken by programs.</summary>
    private readonly ClientPlaces _places = new();

    /// <summary>Test seam: the places in use.</summary>
    internal ClientPlaces PlacesForTest => _places;

    /// <summary>
    /// Starts the accept loop over the bound listener. The server lifetime is made once and kept across a re-bind
    /// (ReclaimEndpointAsync), so clients connected before it stay under the token DisposeAsync cancels.
    /// </summary>
    private void StartAccepting()
    {
        _acceptCts ??= new CancellationTokenSource();
        _listenCts?.Dispose();
        _listenCts = CancellationTokenSource.CreateLinkedTokenSource(_acceptCts.Token);
        _acceptTask = AcceptLoopAsync(_listenCts.Token, _acceptCts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken listening, CancellationToken cancellationToken)
    {
        while (!listening.IsCancellationRequested)
        {
            var arrived = false; // the room taken for the next connection is that connection's
            try
            {
                await _places.ArriveAsync(listening);
                arrived = true;
                var clientSocket = await _listener!.AcceptAsync(listening);
                // The socket's directory keeps other users out; this checks the connection itself (Windows: the
                // peer's process token). The rule is WhyRefuseClient's.
                if (_listener.AddressFamily == AddressFamily.Unix && LocalDaemonProof.WhyRefuseClient(clientSocket, () => PrivateDirectory.IsOpenToOthers(Path.GetDirectoryName(_socketPath)!)) is { } notUs)
                {
                    ServerLog.Log($"Refusing a client: {notUs}");
                    try { clientSocket.Dispose(); } catch (ObjectDisposedException) { }
                    continue;
                }
                var client = new ServerClient(clientSocket) { Callers = _callers };
                client.Place = _places.Enter(none => _ = RefuseSilentAsync(client, none));
                arrived = false;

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
                    client.Place.Dispose();
                    await client.DisposeAsync();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception) when (listening.IsCancellationRequested) { break; } // the listener was closed under us
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Accept error: {ex.Message}");
            }
            finally
            {
                if (arrived) _places.NobodyArrived();
            }
        }
    }

    /// <summary>
    /// Ends a connection that never said anything and that there is no place for. It asked nothing, so there is no id to
    /// answer: it is told why in a notification. Disposing it ends its read loop, which cleans up as for any other.
    /// </summary>
    private static async Task RefuseSilentAsync(ServerClient client, NoPlace none)
    {
        ServerLog.Log($"No place for client {client.Id[..8]}, which has said nothing: {none.Message}");
        try
        {
            await client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("server.clientLimitReached",
                new { message = none.Message, maxClients = none.Limit }), CancellationToken.None);
        }
        catch { /* best effort: it is closed either way */ }
        finally { await client.DisposeAsync(); }
    }

    /// <summary>
    /// Registers a stream-backed client and processes it. Used by in-process test harnesses.
    /// </summary>
    internal async Task HandleStreamClientAsync(ServerClient client, CancellationToken cancellationToken)
    {
        client.Callers ??= _callers;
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
        // A third, narrower token: one request the client has abandoned ($/cancelRequest). Only
        // side-effect-free reads get one; see ClientRequestCancellations.
        var cancellations = new ClientRequestCancellations();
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

                // On the read loop, before anything is started for it: a request without a place has done nothing.
                if (client.Place?.For(request, client.IsAuthenticated) is { } none)
                {
                    ServerLog.Log($"No place for client {client.Id[..8]} ({request.Method}): {none.Message}");
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, none.Message, none.Data, cancellationToken);
                    if (client.Place.Kind == PlaceKind.Arriving) break;
                    continue;
                }

                // Handled on the read loop itself, never queued: a cancel that waited on the chain
                // of the request it cancels would arrive after that request had already run.
                if (request.Method == ClientRequestCancellations.CancelMethod)
                {
                    cancellations.Cancel(request);
                    continue;
                }
                // The same: it says when the next output may be written.
                if (request.Method == OutputTurns.ReceivedMethod)
                {
                    client.HeardReceived(request);
                    continue;
                }

                if (request.Method is "process.input" or "session.input" or "acp.input") _idleTrim?.Typed();

                // NOT awaited: this loop is the only reader of the connection, so awaiting a
                // handler here made every slow request block the ones behind it — an agent turn
                // waiting on a rate-limited API held up a new tab's sm.connect until the client's
                // own deadline killed it. The scheduler keeps order where order is meaningful
                // (a PTY's keystrokes, a session's command queue, one agent conversation) and
                // lets unrelated streams proceed. See ClientDispatchScheduler.
                var orderingKey = DispatchOrdering.KeyFor(request, client.IsAuthenticated,
                    _managerRegistry.IndexKeyOf);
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
                var abandon = cancellations.Begin(request, cancellationToken);
                // A wait nobody is left to hear ends with the connection: it kept its execution slot for up to an hour.
                var handlerToken = abandon?.Token
                    ?? (DispatchOrdering.EndsWithItsConnection(request.Method) ? disconnect.Token : cancellationToken);
                Func<ValueTask>? cleanup = progress is null && abandon is null ? null : async () =>
                {
                    cancellations.End(request, abandon);
                    if (progress is not null) await progress.DisposeAsync();
                };
                try
                {
                    // A request the scheduler has no room for is ANSWERED (a scrubbed busy error
                    // echoing its id) and the loop goes on reading. It used to surface as an
                    // exception that ended this loop, which disconnected the client — and with it
                    // released every session it held — because one stream was backed up.
                    //
                    // An abandoned request is skipped when it reaches the head of its chain rather
                    // than dropped from the chain: the requests behind it still wait for the ones
                    // ahead of it, so cancelling cannot reorder a stream.
                    await scheduler.RunAsync(orderingKey,
                        () => abandon is { IsCancellationRequested: true }
                            ? Task.CompletedTask
                            : DispatchAsync(client, request, handlerToken, progress),
                        disconnect.Token, cleanup, line.Length,
                        onBusy: () => ReplyBusyAsync(client, request, disconnect.Token),
                        bypassExecutionSlot: DispatchOrdering.IsByteStreamInput(request.Method),
                        serverSlots: _dispatchCapacity.SlotsFor(client.Place?.Kind));
                }
                catch
                {
                    if (cleanup is not null) await cleanup();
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
            // First of all, before the drain: from here this client holds nothing a live client
            // should be refused for (ServerClient.IsLiveHolder).
            if (client.BeforeReadLoopEndedForTest is { } hold) await hold();
            client.MarkReadLoopEnded();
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
        // like its PTY sessions and PTY processes, and it reclaims them with acp.attach
        // on reconnect. See .claude/rules/tmux-architecture.md.
        RunCleanupStep("modules", () => _smRuntimeHandler.CleanupClient(client.Id));
        RunCleanupStep("acp", () => _acpHandler.CleanupClient(client.Id));

        // Also a release, for the same reason: this drops the client's OWNERSHIP claims so a
        // later process.exited is not addressed to a dead connection, and deliberately leaves
        // the process index intact so the processes stay resolvable for process.attach.
        RunCleanupStep("process", () => _processHandler.CleanupClient(client.Id));
        RunCleanupStep("operation", () => _operationHandler.CleanupClient(client.Id));
        RunCleanupStep("check", () => _checkHandler.CleanupClient(client.Id));
        RunCleanupStep("events", () => _eventHandler.CleanupClient(client.Id));
        RunCleanupStep("desktop", () => _desktopHandler.CleanupClient(client.Id));
        // After "desktop", which takes a window off the list of those that can be asked: what this gives back goes to another.
        RunCleanupStep("fleet", () => _fleetHandler.CleanupClient(client.Id));
        RunCleanupStep("msg", () => _messageHandler.CleanupClient(client.Id));
        RunCleanupStep("provenance", () => _provenanceHandler.CleanupClient(client.Id));
        RunCleanupStep("smartcd", () => _smartCdHandler.CleanupClient(client.Id));
        RunCleanupStep("browser", () => _browserWatchHandler.CleanupClient(client.Id));
        RunCleanupStep("surface", () => _surfaceHandler.CleanupClient(client.Id));
        RunCleanupStep("project", () => _projectHandler.CleanupClient(client.Id));
        RunCleanupStep("backlog", () => _backlogHandler.CleanupClient(client.Id));
        RunCleanupStep("proof", () => _proofHandler.CleanupClient(client.Id));
        RunCleanupStep("notice", () => _noticeHandler.CleanupClient(client.Id));
        RunCleanupStep("status", () => _statusHandler.CleanupClient(client.Id));
        RunCleanupStep("actions", () => _uiActionHandler.CleanupClient(client.Id));
        RunCleanupStep("inbox", () => _inboxFollow?.CleanupClient(client.Id));
        RunCleanupStep("secret", () => _secretHandler.CleanupClient(client.Id));
        RunCleanupStep("webdevice", () => _webDeviceHandler.CleanupClient(client.Id));
        RunCleanupStep("formats", () => _formatsHandler.CleanupClient(client.Id));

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
            client.Place?.Dispose();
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

    /// <summary>Test seam: execution slots that waiting programs hold.</summary>
    internal int WaitSlotsHeldForTest => DispatchCapacity.DefaultMaxExecuting - _dispatchCapacity.WaitSlots.CurrentCount;

    private Task ReplyBusyAsync(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        ServerLog.Log($"!! busy: {request.Method} id={request.Id} client={client.Id[..8]} not admitted");
        // The user hears of a dropped notification from the host's notice (HostNotices.Busy), written off the read loop.
        if (request.IsNotification && _hostNotices is { } notices)
        {
            var method = request.Method;
            ThreadPool.QueueUserWorkItem(_ => notices.Busy(method));
        }
        // A notification carries no id, so an error REPLY would name nothing — but sending
        // nothing is how a refused keystroke or permission answer died silently. Answer with a
        // notification of its own so the GUI can say what was dropped and why.
        return request.IsNotification
            ? client.WriteLineAsync(JsonRpcProtocol.SerializeNotification("server.busy",
                new { method = request.Method }), cancellationToken)
            : client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError,
                ClientDispatchScheduler.BusyMessage, new { reason = ClientDispatchScheduler.BusyReason }, cancellationToken);
    }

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
        // Flow-control acks arrive many times a second under a flood: same treatment.
        if (request.Method is not "session.input" and not "process.input"
            and not "process.ackOutput")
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

        // A daemon draining for a replace starts no new work (DrainPolicy): the request is refused with the plan id, and
        // the window's backend holds it for the replacement. Checked after auth — an unauthenticated caller learns nothing.
        if (await RefuseIfDrainingAsync(client, request, cancellationToken)) return;

        // Taking terminals over by live upgrade: no answer before it has them all.
        if (!await WaitForAdoptionAsync(client, request, cancellationToken)) return;

        // Just adopted by live upgrade: the session managers the terminals belong to are still being rebuilt.
        await WaitForHandoverRebuildAsync(request);

        // From a terminal whose program is already running and which is not listed yet.
        await ProcessTokens.WhenStartedAsync(ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param)), cancellationToken);

        try
        {
            if (DispatchFaultHookForTest is { } faultHook) await faultHook(request);
            if (HostWorkGuard.RefusalFor(request, HostWorkRefusalOf) is { } refusal)
            {
                if (!request.IsNotification)
                    await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refusal,
                        new { code = BeagleTerm.Pty.Transport.HostWorkUnavailableException.Code }, cancellationToken);
                return;
            }
            // While this daemon hands over, a request that changes what it hands over is served by whichever daemon serves next.
            var rule = HandoverRuleOf(request);
            await _handoverGate.RunAsync(rule, request.Method,
                () => ServeAsync(client, request, cancellationToken),
                () => PassOnAsync(client, request, rule, cancellationToken),
                () => RefuseUpgradingAsync(client, request, cancellationToken));
            // A remote window (the phone client) is counted once per connection, after it declared itself.
            _telemetryHandler.NoteClient(client);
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
            _telemetryHandler.NoteError(ex);
            if (!request.IsNotification)
            {
                // Opaque public message only — raw detail (paths, IO internals) stays in ServerLog.
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError,
                    RpcErrorScrub.PublicInternalError, cancellationToken);
            }
        }
    }

    /// <summary>The request itself, by the method that names it.</summary>
    private async Task ServeAsync(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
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
            case UpgradeMethod:
                await HandleServerUpgrade(client, request, cancellationToken);
                break;
            case ClientSupersedeMethod:
                await HandleClientSupersede(client, request, cancellationToken);
                break;
            case ServerCapabilities.Method:
                if (!request.IsNotification)
                    await client.WriteResponseAsync(request.Id,
                        ServerCapabilities.Build(RegisteredMethods(), RegisteredFeatures(),
                            _desktopHandler.Feed.HasWindow, InstanceId), cancellationToken);
                break;
            case var m when HandlerFor(m) is { } owner:
                // Every handler method is routed by the table it registered into (RouteByMethod), never by a
                // prefix: project.summary sat behind the "project." prefix's handler and turn.report behind no
                // prefix at all, so both answered "method not found" on every daemon while their handler was
                // registered, advertised by server.capabilities and green in its own tests.
                await owner.HandleAsync(m, client, request, cancellationToken);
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

    /// <summary>
    /// Refuses a request that would start new work while an until-idle plan drains this daemon (<see cref="DrainPolicy"/>,
    /// <see cref="Shutdown.ShutdownPlanner.Draining"/>), unless it carries the user's override for that very plan. True when
    /// it was refused (and answered).
    /// </summary>
    private async Task<bool> RefuseIfDrainingAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return false;
        var work = WorkOf(request.Method);
        if (work is null or RpcWork.Plumbing) return false;
        if (_shutdown?.Draining() is not { } drain) return false;
        if (DrainPolicy.Overrides(request, drain.PlanId))
        {
            ServerLog.Log($"drain {drain.PlanId}: {request.Method} started anyway (the user's override)");
            return false;
        }
        if (!DrainPolicy.IsNewWork(request, work, key => _managerRegistry.TryGetIndexed(key, out _))) return false;
        _shutdown.NoteRefused(drain.PlanId);
        ServerLog.Log($"drain {drain.PlanId}: refused {request.Method} id={request.Id} client={client.Id[..8]} " +
            $"({drain.Working} working, {drain.NeedsInput} needs-input)");
        await client.WriteErrorAsync(request.Id, DrainPolicy.DrainingCode, DrainPolicy.Message(drain.Working, drain.NeedsInput), new
        {
            reason = DrainPolicy.DrainingReason,
            code = DrainPolicy.DrainingReason,
            planId = drain.PlanId,
            action = drain.Action,
            working = drain.Working,
            needsInput = drain.NeedsInput,
            daemonInstanceId = InstanceId,
        }, ct);
        return true;
    }

    internal const string ClientSupersedeMethod = "client.supersede";

    /// <summary>
    /// <c>client.supersede {clientIds, window: true}</c>: a window says that these connections were
    /// ITS OWN, from before its link to this host dropped and came back, and are dead. Each named
    /// connection that is a window of the same origin is faulted here, and the ordinary disconnect
    /// cleanup releases everything it held, at once.
    ///
    /// <para>
    /// Why: a GUI's SSH link dropped and reconnected in seconds, but this host never saw the old
    /// connection end — its relay sat half-open for six minutes — so it stayed the live holder of
    /// every terminal. The window's own new connection was refused as "held by another window", the
    /// user was offered a takeover of terminals nobody else had, and typing did nothing until each
    /// pane was taken over by hand. A window that names its predecessor gains nothing it did not
    /// already have: naming a holder in a takeover is already enough to displace it.
    /// </para>
    /// <para>
    /// Only a window may ask, and only windows of its own origin are faulted: a terminal's or an
    /// agent's connection is never ended this way, and a remote window (the user's phone) cannot end
    /// the desktop's connection, nor the reverse.
    /// </para>
    /// </summary>
    private async Task HandleClientSupersede(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        // "This connection is a terminal's" (HandoverForwarder). Taken from anyone: it only ever allows less.
        if (request.GetParam("process") is { ValueKind: System.Text.Json.JsonValueKind.True })
        {
            client.MarkProcessCaller();
            if (!request.IsNotification) await client.WriteResponseAsync(request.Id, new { superseded = 0 }, ct);
            return;
        }
        if (!client.TryDeclareWindow(request))
        {
            if (!request.IsNotification)
                await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                    "Only a window may supersede its earlier connections", ct);
            return;
        }

        var superseded = ClientSupersession.Apply(client, request, _clients);
        if (!request.IsNotification)
            await client.WriteResponseAsync(request.Id, new { superseded }, ct);
    }

    private async Task HandleHealth(ServerClient client, JsonRpcRequest request,
        CancellationToken cancellationToken)
    {
        client.TakeOutputCodec(request);
        await client.OfferTurnsAsync(request);
        if (request.IsNotification)
            return;

        var (status, reason) = ProbeReadiness();
        // Serving, with the terminals it took over, while it still builds the PowerShell sessions they ran under. A
        // field and not a status: every window that predates it reads any status but "ok" as a broken server.
        var starting = !_handoverRebuild.IsCompleted;

        // Capacity, not just liveness: the probe proves a NEW runspace can open, but the
        // degradation mode that motivated these counts is _sessionManagers growing without
        // bound while status stays "ok" — invisible until sm.connect starts failing. The two
        // counts are how a future runaway is read off a number instead of inferred from
        // failing tests.
        var sessionManagers = _sessionManagers.Count;
        var detachedSessionManagers = _sessionManagers.Values.Count(sm => sm.DisconnectedAt is not null);

        // Recovery after a restart depends on the transcript store. Its writes are best effort
        // (a full queue drops them), so a daemon that is "ok" can still be losing history; the
        // count makes that readable instead of discovered after the restart that needed it.
        var persistence = new
        {
            enabled = _transcripts is not null,
            droppedWrites = _transcripts?.DroppedWrites ?? 0L
        };
        var events = new
        {
            subscriptions = _events.SubscriptionCount,
            droppedDeliveries = _events.Dropped,
            log = _eventLog is not null,
            droppedLogWrites = _eventLog?.Dropped ?? 0L,
        };

        var resources = HealthResources.Snapshot(_sessionManagers.Values, _operations,
            _capabilities.FileTree.WatchCount, _capabilities.Db.ClientContainerCount,
            _smHandler.TrackedExecutionCount);
        var memory = HealthResources.Memory();
        var places = _places.Snapshot();

        if (reason is not null)
        {
            await client.WriteResponseAsync(request.Id,
                new { status, reason, starting, pid = Environment.ProcessId, instanceId = InstanceId, predecessorInstanceId = PredecessorInstanceId, predecessorInstanceIds = PredecessorInstanceIds, hostName = ComputerName.Current, clientId = client.Id, shutdown = ShutdownFlag(),
                    sessionManagers, detachedSessionManagers, persistence, events, resources, memory, places },
                cancellationToken);
        }
        else
        {
            await client.WriteResponseAsync(request.Id,
                new { status, starting, pid = Environment.ProcessId, instanceId = InstanceId, predecessorInstanceId = PredecessorInstanceId, predecessorInstanceIds = PredecessorInstanceIds, hostName = ComputerName.Current, clientId = client.Id, shutdown = ShutdownFlag(),
                    sessionManagers, detachedSessionManagers, persistence, events, resources, memory, places },
                cancellationToken);
        }
    }

    /// <summary>
    /// What <c>health</c> says about a pending stop or replace: null when none, else the plan's id, action, reason, state and
    /// deadline (no terminal list: <c>server.shutdownStatus</c> has that). The flag a status line reads.
    /// </summary>
    private object? ShutdownFlag() => _shutdown.Current() is { } plan
        ? new { id = plan.Id, action = plan.Action, reason = plan.Reason, state = plan.State, deadline = plan.Deadline, remainingMs = plan.RemainingMs, whenIdle = plan.WhenIdle, working = plan.Working }
        : null;

    // Process-wide, as the probe it replaces was: readiness is a fact about this process's
    // PowerShell SDK, not about one SessionServer instance.
    private static readonly ReadinessProbe Readiness = ReadinessProbe.CreateDefault();

    /// <summary>
    /// Whether the server can still create new sessions: ("ok", null), or ("degraded", reason)
    /// when the process is alive but cannot serve new sessions. Recent evidence answers first,
    /// and a real probe never blocks the caller — see <see cref="ReadinessProbe"/>.
    /// </summary>
    internal static (string Status, string? Reason) ProbeReadiness() => Readiness.Check();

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
        ServerLog.Log($"{context}: {CommandLog.Fault(ex)}");

    /// <summary>
    /// Logs the raw fault server-side and writes an InternalError to the client: opaque, except for a fault
    /// whose type carries one fixed sentence for the user (<see cref="PublicMessage"/>).
    /// </summary>
    public static Task WriteInternalErrorAsync(ServerClient client, object? id,
        string context, Exception ex, CancellationToken cancellationToken)
    {
        LogFault(context, ex);
        return PublicReason(ex) is { } reason
            ? client.WriteErrorAsync(id, JsonRpcProtocol.InternalError, PublicMessage(ex), new { reason }, cancellationToken)
            : client.WriteErrorAsync(id, JsonRpcProtocol.InternalError, PublicMessage(ex), cancellationToken);
    }

    /// <summary>What the client may read. Allowlisted by type, never by text: the type fixes its message.</summary>
    internal static string PublicMessage(Exception ex) =>
        ex is BuiltInProvidersMissingException or PtyHost.PtyHostSpawnUnsureException or BeagleTerm.Lifetimes.LifetimeNotRecordedException ? ex.Message : PublicInternalError;

    /// <summary>The <c>data.reason</c> that goes with it, for a caller that must act on which fault it was.</summary>
    internal static string? PublicReason(Exception ex) =>
        ex is PtyHost.PtyHostSpawnUnsureException ? PtyHost.PtyHostSpawnUnsureException.Reason : null;
}

/// <summary>Where a window connection is (<see cref="ServerClient.WindowOrigin"/>).</summary>
internal enum WindowOrigin
{
    /// <summary>The desktop window on this computer.</summary>
    Local,
    /// <summary>A window on another of the user's devices, relayed by the web host (<c>BeagleTerm --serve</c>).</summary>
    Remote,
}

internal sealed class ServerClient : IAsyncDisposable
{
    private readonly Socket? _socket;
    private readonly NetworkStream? _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    // Where UTF-8 frames (WriteUtf8Async) go: the socket's stream, or the test writer's own.
    private readonly Stream _rawOut;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    /// <summary>
    /// Safety cap on writes queued behind the one in progress. NOT the dead-peer detector — that
    /// is <see cref="SendTimeout"/> on the write itself, plus the byte budget below. Notifications
    /// are fire-and-forget single writes (one <c>sm.output</c> per line, a filetree flush of up to
    /// 256 events, a burst of agent deltas), so a legitimate burst behind one slow write runs to
    /// hundreds or thousands; at 64 this cap dropped healthy clients mid-burst. It exists only to
    /// bound the queued closures of responses, whose text is not counted until serialized.
    /// </summary>
    internal const int MaxPendingWrites = 32_768;

    /// <summary>
    /// Bytes of queued frames a client may hold before it is dropped, counted as what they
    /// retain: a queued string line is two bytes a char, a UTF-8 frame one a byte. It was 128M
    /// CHARS (~256 MB of strings per client) when every frame was a string; PTY output now waits
    /// as UTF-8 and each pump keeps at most one frame in flight, so 32 MB still clears any real
    /// burst while bounding what one stalled client can pin.
    /// </summary>
    internal const long MaxPendingWriteBytes = 32L * 1024 * 1024;

    /// <summary>Per-instance byte budget; <see cref="MaxPendingWriteBytes"/> unless a test narrows it.</summary>
    internal long PendingWriteByteBudget { get; init; } = MaxPendingWriteBytes;
    private int _pendingWrites;
    private long _pendingWriteBytes;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    // One send-timeout source per client, re-armed per write under _writeLock, instead of a new
    // CancellationTokenSource and timer for every frame. Replaced only once it has fired.
    private CancellationTokenSource? _sendTimeout;

    /// <summary>The clock the send timeout runs on. A test replaces it to stall a write past the timeout without waiting it out.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Ceiling on a single newline-delimited frame. Sized to clear the largest legitimate inbound
    /// request — a <c>file.write</c> at <c>FileRpcHandler.MaxFileBytes</c> (50 MB of UTF-8), whose
    /// JSON-escaped form is a little larger for ordinary text — while still bounding what an
    /// authenticated client can make the daemon accumulate. Content that escapes pathologically
    /// (a max-size file of control characters) is refused at this layer; that is the trade.
    /// </summary>
    internal const int MaxFrameChars = JsonRpcProtocol.MaxFrameChars;

    /// <summary>
    /// The longest frame this client is SENT: the reader on the other end stops at <see cref="MaxFrameChars"/> and drops
    /// the whole connection, so a longer reply is answered <see cref="JsonRpcProtocol.FrameTooLarge"/> for its request
    /// instead, and a longer notification is left out and logged. A test narrows it.
    /// </summary>
    internal int MaxSendChars { get; init; } = MaxFrameChars;

    // Manual line framing state for ReadLineAsync. Single-consumer: the per-client read loop is
    // the only caller, so no synchronization is needed.
    private readonly Memory<char> _readBuffer = new char[8192];
    // Bytes are read from the stream and decoded here, never through StreamReader.ReadAsync: that treats a read
    // that filled its byte buffer as "more is coming" and reads again, so a frame of exactly its buffer's size on
    // an open connection sat unread until the client gave up waiting for the answer. The char buffer holds every
    // char one byte read can decode to, plus what the decoder carried over from the read before.
    private readonly byte[] _readBytes = new byte[4096];
    private Decoder? _decoder;
    private int _readPos;
    private int _readLen;

    private int _authenticated; // 0 = no, 1 = yes (lock-free via Volatile)
    private int _disposed;
    private int _faulted; // 1 = transport is dead; stop writing and let the read loop unwind

    public string Id { get; }

    /// <summary>The place it holds (<see cref="ClientPlaces"/>). Null for one that came by no socket.</summary>
    internal ClientPlaces.Place? Place { get; set; }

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

    private int _readLoopEnded; // 1 = the server will read nothing more from this client

    /// <summary>
    /// Whether this client can still be the HOLDER of something — the one question every takeover
    /// check asks (agent attach, a PTY's claim, an <c>sm.exec</c> takeover). False from the moment
    /// its read loop ends, which is BEFORE the bounded handler drain and the disconnect cleanup
    /// that follow it, and long before the client leaves the registry at the end of that cleanup.
    ///
    /// <para>
    /// The checks used to read three different things, each wrong in its own window:
    /// <c>clients.ContainsKey</c> (agents) stayed true for the drain (up to 5s) plus an awaited
    /// Copilot cleanup (up to 10s), so a restore's attach was refused "another window holds this
    /// chat" and offered a takeover against a client that no longer existed; <c>!IsFaulted</c>
    /// (PTYs) misses a plain EOF, which does not fault anything until the final dispose; and
    /// <see cref="DisconnectCleanupStarted"/> comes after the drain. A client that will never send
    /// another request holds nothing a live one should be refused for.
    /// </para>
    /// </summary>
    public bool IsLiveHolder => Volatile.Read(ref _readLoopEnded) == 0 && !DisconnectCleanupStarted && !IsFaulted;

    /// <summary>The read loop has ended (EOF, fault, cancellation). See <see cref="IsLiveHolder"/>.</summary>
    internal void MarkReadLoopEnded()
    {
        Interlocked.Exchange(ref _readLoopEnded, 1);
        _turns?.End(); // it will not say any more what it received, and its terminals must be free for the next window
        _readLoopOver.TrySetResult();
    }

    private readonly TaskCompletionSource _readLoopOver = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done once the read loop has ended.</summary>
    internal Task ReadLoopOver => _readLoopOver.Task;

    /// <summary>How long a request waits for a holder's read loop to catch up; then the holder is judged as it stands.</summary>
    internal TimeSpan ClosedNoticeBound { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Before a request is refused for what <paramref name="holderId"/> holds: when that connection has something its read loop
    /// has not taken yet, its end or a last message before it, waits until it has. A window that is started again connects within
    /// milliseconds of the end of the last one, and was refused its own shell for a holder that had gone. Returns at once for a
    /// connection that is open and silent, for <paramref name="caller"/>'s own, for one that has left, and when
    /// <paramref name="request"/> names the holder to take over from: that is answered yes whether it is there or not.
    /// </summary>
    /// <exception cref="OperationCanceledException">The caller left while it waited: it must not come to hold anything.</exception>
    internal static Task SettleIfClosedAsync(
        System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient>? clients, string? holderId,
        ServerClient caller, JsonRpcRequest request, CancellationToken ct)
    {
        CallerIdentity.Of(caller, request); // a terminal's program cannot take over from the user's window by naming it
        return holderId is not null && holderId != caller.Id && clients is not null && clients.TryGetValue(holderId, out var holder)
               && !(Names(request, holderId) && !OwnershipGuard.IsUserHeld(holderId, caller))
            ? holder.SettleIfClosedAsync(caller, ct)
            : Task.CompletedTask;
    }

    private static bool Names(JsonRpcRequest request, string holderId) =>
        AttachTakeover.Parse(request) == holderId || OwnershipGuard.ParseForce(request) == holderId;

    private async Task SettleIfClosedAsync(ServerClient caller, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        // The socket only decides whether to wait: a message from a window that is there looks the same as the end of one that
        // is not. That the client is gone is said by the read loop alone (IsLiveHolder).
        while (IsLiveHolder && HasUnread() && waited.Elapsed < ClosedNoticeBound)
        {
            WaitsForItsEndForTest?.Invoke();
            await Task.WhenAny(_readLoopOver.Task, Task.Delay(50, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (caller.DisconnectCleanupStarted) throw new OperationCanceledException("the client left while it waited");
        }
    }

    /// <summary>The socket holds bytes, or its end, that the read loop has not taken.</summary>
    private bool HasUnread()
    {
        if (_socket is null) return false; // a test's streams
        try { return _socket.Poll(0, SelectMode.SelectRead); }
        catch (SocketException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>Test seam: runs after the last read and before <see cref="IsLiveHolder"/> says so.</summary>
    internal Func<Task>? BeforeReadLoopEndedForTest { get; set; }

    /// <summary>Test seam: a request waits for this client's end.</summary>
    internal Action? WaitsForItsEndForTest { get; set; }

    /// <summary>
    /// Whether <paramref name="clientId"/> names a registered client that is still a live holder.
    /// An id that is not registered at all is no holder either.
    /// </summary>
    internal static bool IsLiveHolderId(
        System.Collections.Concurrent.ConcurrentDictionary<string, ServerClient> clients, string clientId)
        => clients.TryGetValue(clientId, out var c) && c.IsLiveHolder;

    /// <summary>
    /// Marks the client as authenticated.
    /// </summary>
    public void SetAuthenticated()
    {
        Volatile.Write(ref _authenticated, 1);
    }

    private int _window;        // 1 = declared itself a window (desktop.subscribe / surface.list {window:true})
    private int _remoteWindow;  // 1 = declared itself a REMOTE window ({window:true, remote:true}), sticky
    private int _processCaller; // 1 = has presented a terminal's process token (ProcessTokens)

    /// <summary>
    /// Whether this connection is a window — the user — and may act as one (<c>by:"user"</c>, a
    /// surface action, an answer to a consent request). A connection that has ever presented a
    /// terminal's token is a terminal's, never a window, whatever it declared. See AGENTS.md
    /// "Caller identity" for what this claim does and does not prove.
    /// </summary>
    public bool IsWindow => Volatile.Read(ref _window) == 1 && Volatile.Read(ref _processCaller) == 0;

    /// <summary>
    /// Where the window this connection declared is: <c>Local</c> for the
    /// desktop window on this computer, <c>Remote</c> for a window the user
    /// opened from another device through the web host (<c>BeagleTerm --serve</c>). Remote is sticky: a
    /// connection that said remote once is never a local window again, whatever it declares later.
    /// </summary>
    public WindowOrigin WindowOrigin => Volatile.Read(ref _remoteWindow) == 1 ? WindowOrigin.Remote : WindowOrigin.Local;

    /// <summary>
    /// Whether this connection is the user's LOCAL window: a window (<see cref="IsWindow"/>) that did not
    /// declare itself remote. A remote window is still the user — it hears activity, surfaces and notices,
    /// and may answer for the user where a phone may — but the acts that must happen in front of the
    /// computer ask this instead: approving a secret store, releasing another's lease as the user, being
    /// handed a <c>window.call</c> or a forwarded desktop edit, acting as another terminal.
    /// <c>WindowAuthorityInvariantTests</c> lists every site and fails on one it has not been told about.
    /// </summary>
    public bool IsLocalWindow => IsWindow && Volatile.Read(ref _remoteWindow) == 0;

    /// <summary>Declares this connection a window. False (and nothing changes) for a terminal's connection.</summary>
    internal bool TryDeclareWindow(WindowOrigin origin = WindowOrigin.Local)
    {
        if (Volatile.Read(ref _processCaller) == 1) return false;
        // Remote first, so there is no moment at which a remote declaration reads as a local window.
        if (origin == WindowOrigin.Remote) Interlocked.Exchange(ref _remoteWindow, 1);
        Interlocked.Exchange(ref _window, 1);
        return Volatile.Read(ref _processCaller) == 0;
    }

    /// <summary>
    /// The one reading of a request's window declaration: <c>window: true</c> declares a window, and
    /// <c>remote: true</c> beside it says the window is remote (<see cref="WindowOrigin"/>). <c>remote</c>
    /// alone declares nothing. A connection that has presented a terminal's token is never a window: true
    /// only when this request declared a window and the connection now is one.
    /// </summary>
    internal bool TryDeclareWindow(JsonRpcRequest request)
    {
        if (request.GetParam("window") is not { ValueKind: System.Text.Json.JsonValueKind.True }) return false;
        // A terminal's token in this very request counts: its program cannot say it is the window in its first call.
        if (ProcessTokens.ProcessOf(request.GetStringParam(ProcessTokens.Param)) is not null) MarkProcessCaller();
        var remote = request.GetParam("remote") is { ValueKind: System.Text.Json.JsonValueKind.True };
        return TryDeclareWindow(remote ? WindowOrigin.Remote : WindowOrigin.Local);
    }

    private int _firstTaskTold;

    /// <summary>True the first time only: a connection whose person's task is done is told of once (<c>firstTask.happened</c>).</summary>
    internal bool MarkFirstTaskTold() => Interlocked.Exchange(ref _firstTaskTold, 1) == 0;

    /// <summary>It did not listen: the next task of its person's tells it.</summary>
    internal void FirstTaskNotTold() => Volatile.Write(ref _firstTaskTold, 0);

    private int _telemetryCounted;

    /// <summary>True the first time only: a connection is counted once for usage statistics (<see cref="TelemetryRpcHandler.NoteClient"/>).</summary>
    internal bool MarkTelemetryCounted() => Interlocked.Exchange(ref _telemetryCounted, 1) == 0;

    /// <summary>This connection presented a terminal's token: it is that terminal's, sticky.</summary>
    internal void MarkProcessCaller() => Interlocked.Exchange(ref _processCaller, 1);

    private (long Since, TimeProvider Clock)? _returning;
    private readonly Lock _returningLock = new();

    /// <summary>
    /// It took something kept for the user's window after a live upgrade and showed no terminal's token: it is taken for that window.
    /// A window claims its sessions and terminals before it has said what it is, and they are not anyone's in between.
    /// </summary>
    internal void TakeForReturningWindow(TimeProvider clock) { lock (_returningLock) _returning ??= (clock.GetTimestamp(), clock); }

    /// <summary>
    /// Taken for the user's window (<see cref="TakeForReturningWindow"/>), for <see cref="PtyOutputPump.WindowReturnLimit"/> at most. It
    /// guards what it holds as a window's and lets it act on what is kept for the window; it is no window in any other respect.
    /// </summary>
    internal bool IsReturningWindow
    {
        get
        {
            if (IsProcessCaller || Volatile.Read(ref _window) == 1) return false; // it has said what it is
            lock (_returningLock) return _returning is { } r && r.Clock.GetElapsedTime(r.Since) < PtyOutputPump.WindowReturnLimit;
        }
    }

    /// <summary>Whether this connection has ever presented a terminal's token.</summary>
    internal bool IsProcessCaller => Volatile.Read(ref _processCaller) == 1;

    /// <summary>
    /// The daemon itself (<see cref="Shutdown.DaemonSelfClient"/>): an in-process client no socket can be. The only caller
    /// that may set a tag the daemon reserves for its own decisions (an add-on's, <see cref="ProcessRpcHandler.IsReservedTag"/>).
    /// </summary>
    internal bool IsDaemonSelf { get; init; }

    /// <summary>The daemon's directory of its clients; null for a bare test client.</summary>
    internal CallerDirectory? Callers { get; set; }

    public ServerClient(Socket socket)
    {
        _socket = socket;
        Id = Guid.NewGuid().ToString("N");
        _stream = BeagleTerm.Utilities.LocalSocketStream.Over(socket, ownsSocket: false);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
        _rawOut = _stream;
    }

    /// <summary>
    /// Creates a stream-backed client for in-process testing (no socket needed).
    /// </summary>
    internal ServerClient(StreamReader reader, StreamWriter writer)
    {
        Id = Guid.NewGuid().ToString("N");
        _reader = reader;
        _writer = writer;
        _rawOut = writer.BaseStream;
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
                    _readLen = await ReadCharsAsync(cancellationToken);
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
                    MarkFaulted($"a frame exceeded {MaxFrameChars} chars without a newline");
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

    /// <summary>
    /// Whatever the stream has now, decoded: 0 only at end of stream. A read that decodes to no char (the first byte of
    /// a character split across two reads) reads again.
    /// </summary>
    private async Task<int> ReadCharsAsync(CancellationToken cancellationToken)
    {
        _decoder ??= _reader.CurrentEncoding.GetDecoder();
        while (true)
        {
            var n = await _reader.BaseStream.ReadAsync(_readBytes, cancellationToken);
            var chars = _decoder.GetChars(_readBytes.AsSpan(0, n), _readBuffer.Span, flush: n == 0);
            if (chars > 0 || n == 0) return chars;
        }
    }

    private static string TrimCr(string line) =>
        line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    public async Task WriteResponseAsync(object? id, object? result,
        CancellationToken cancellationToken = default)
    {
        await WriteCoreAsync(() => FitReply(id, JsonRpcProtocol.SerializeResponse(id, result)), null, default, null, 0, cancellationToken);
    }

    /// <summary>
    /// <paramref name="frame"/>, or a <see cref="JsonRpcProtocol.FrameTooLarge"/> error for <paramref name="id"/> when the
    /// frame is longer than the other side reads. The caller learns at once, in words, and the connection carries on: the
    /// reply used to be written whole, the reader threw on it, and the bridge went down with every request in flight.
    /// </summary>
    private string FitReply(object? id, string frame)
    {
        if (frame.Length <= MaxSendChars) return frame;
        ServerLog.Log($"Client {Id}: reply to request {id} is {frame.Length} chars, over the {MaxSendChars}-char frame limit; answered too-large");
        return JsonRpcProtocol.SerializeFrameTooLarge(id, "reply", frame.Length, MaxSendChars);
    }

    public async Task WriteErrorAsync(object? id, int code, string message,
        CancellationToken cancellationToken = default)
    {
        await WriteCoreAsync(() => JsonRpcProtocol.SerializeErrorResponse(id, code, message), null, default, null, 0, cancellationToken);
    }

    /// <summary>
    /// Error with a structured <c>data</c> member. <paramref name="data"/> is for facts the caller
    /// can act on (an id, a state), never for exception text — the message stays allowlisted.
    /// </summary>
    public async Task WriteErrorAsync(object? id, int code, string message, object? data,
        CancellationToken cancellationToken)
    {
        await WriteCoreAsync(() => FitReply(id, JsonRpcProtocol.SerializeErrorResponse(id, code, message, data)), null, default, null, 0, cancellationToken);
    }

    // The reply forms: a JSON-RPC notification carries no id and must get no answer, so these
    // answer the request itself and say nothing to a notification.

    public Task ReplyAsync(JsonRpcRequest request, object? result, CancellationToken cancellationToken = default)
        => request.IsNotification ? Task.CompletedTask : WriteResponseAsync(request.Id, result, cancellationToken);

    public Task ReplyErrorAsync(JsonRpcRequest request, int code, string message,
        CancellationToken cancellationToken = default)
        => request.IsNotification ? Task.CompletedTask : WriteErrorAsync(request.Id, code, message, cancellationToken);

    /// <inheritdoc cref="WriteErrorAsync(object?, int, string, object?, CancellationToken)"/>
    public Task ReplyErrorAsync(JsonRpcRequest request, int code, string message, object? data,
        CancellationToken cancellationToken)
        => request.IsNotification ? Task.CompletedTask : WriteErrorAsync(request.Id, code, message, data, cancellationToken);

    public Task WriteLineAsync(string line, CancellationToken cancellationToken)
        => WriteCoreAsync(null, line, default, null, 2L * line.Length, cancellationToken);

    /// <summary>
    /// Writes one already-framed, newline-terminated UTF-8 line (<see cref="OutputNotificationFrame"/>)
    /// straight to the transport, under the same write lock, budget and send timeout as every other
    /// frame, so it is ordered against them and torn by none. The caller keeps
    /// <paramref name="frame"/> alive until the returned task completes and may reuse it after.
    /// Like <see cref="WriteLineAsync"/> it never throws for a dead transport: check
    /// <see cref="IsFaulted"/> afterwards.
    /// </summary>
    public Task WriteUtf8Async(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        => WriteCoreAsync(null, null, frame, null, frame.Length, cancellationToken);

    private volatile bool _wantsCompressedOutput;
    private OutputCompressor? _compressor; // under _writeLock

    /// <summary>
    /// What this client's <c>health</c> request says about compressed output. A client that never says anything gets plain output;
    /// a later request that says nothing changes nothing.
    /// </summary>
    internal void TakeOutputCodec(JsonRpcRequest request)
    {
        if (request.GetStringParam(CompressedOutput.Param) is { } codec) _wantsCompressedOutput = codec == CompressedOutput.Brotli;
    }

    /// <summary>
    /// Sends a terminal's output: compressed when the client asked for it and this host's user did not switch it off, else as
    /// <paramref name="frame"/>'s notification. It is compressed when its turn to be written has come, so the lines of a stream are
    /// written in the order they were made. The caller keeps <paramref name="output"/> until the task completes; as with
    /// <see cref="WriteUtf8Async"/>, <see cref="IsFaulted"/> says afterwards whether it was sent.
    /// </summary>
    /// <param name="stop">Cancelled when the terminal's reader is to end: its output then waits for no turn (<see cref="OutputTurns"/>).</param>
    internal async Task WriteOutputAsync(OutputNotificationFrame frame, ReadOnlyMemory<byte> output, long? number, CancellationToken stop = default)
    {
        if (_turns is not { } turns)
        {
            await WriteOutputNowAsync(frame, output, number);
            return;
        }
        var inTurn = await turns.TakeAsync(frame.Id, output.Length, stop);
        try { await WriteOutputNowAsync(frame, output, number); }
        finally { if (inTurn) turns.Written(); }
    }

    private volatile OutputTurns? _turns;
    internal OutputTurns? Turns => _turns;

    /// <summary>A window that offers to say what it receives is told to, once, and its terminals take turns from then on.</summary>
    internal async Task OfferTurnsAsync(JsonRpcRequest request)
    {
        if (request.GetParam(OutputTurns.Param) is not { ValueKind: System.Text.Json.JsonValueKind.True }
            || Interlocked.Exchange(ref _turnsOffered, 1) == 1) return;
        var turns = new OutputTurns(Time);
        // Under the write lock, so that both sides count from the same line on.
        await WriteCoreAsync(null, null, default, () => CountReceivedLine, 0, CancellationToken.None, written: () =>
        {
            turns.Start();
            _turns = turns;
        });
        if (IsFaulted || Volatile.Read(ref _readLoopEnded) == 1) turns.End();
    }

    private int _turnsOffered;

    private static readonly ReadOnlyMemory<byte> CountReceivedLine =
        Encoding.UTF8.GetBytes(JsonRpcProtocol.SerializeNotification(OutputTurns.CountMethod, new { }) + "\n");

    internal void HeardReceived(JsonRpcRequest request)
    {
        if (request.GetParam("bytes") is { ValueKind: System.Text.Json.JsonValueKind.Number } said && said.TryGetInt64(out var bytes))
            _turns?.Received(bytes);
    }

    /// <summary>The user typed in a terminal: its output goes first from here on.</summary>
    internal void TypedIn(string terminal) => _turns?.TypedIn(terminal);

    private async Task WriteOutputNowAsync(OutputNotificationFrame frame, ReadOnlyMemory<byte> output, long? number)
    {
        if (_wantsCompressedOutput && output.Length <= CompressedOutput.MaxOutputBytes && Settings.ServerSettings.Current.CompressOutput)
        {
            await WriteCoreAsync(null, null, default, () => (_compressor ??= new OutputCompressor())
                .Encode(frame, frame.Method, frame.IdName, frame.Id, output.Span, number), output.Length, CancellationToken.None);
            return;
        }
        int length;
        var plain = number is { } n ? frame.Rent(output.Span, n, out length) : frame.Rent(output.Span, out length);
        try { await WriteUtf8Async(plain.AsMemory(0, length), CancellationToken.None); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(plain); }
    }

    /// <summary>
    /// The one write path. Exactly one of <paramref name="serialize"/> (a response, serialized only
    /// once the writer is free), <paramref name="line"/> (a string line),
    /// <paramref name="utf8"/> (a UTF-8 frame) or <paramref name="encode"/> (UTF-8 frames made once the writer is free,
    /// good until the next ones are) is the frame.
    /// </summary>
    private async Task WriteCoreAsync(Func<string>? serialize, string? line, ReadOnlyMemory<byte> utf8, Func<ReadOnlyMemory<byte>>? encode,
        long retainedBytes, CancellationToken cancellationToken, Action? written = null)
    {
        if (Volatile.Read(ref _disposed) == 1 || Volatile.Read(ref _faulted) == 1) return;

        // A frame larger than the whole budget could never be queued: that is this frame's fault, not a backlog's,
        // so it alone is refused and said. It used to fault the client, cutting every terminal and chat on the
        // connection for one oversized notification.
        if (serialize is null && retainedBytes > PendingWriteByteBudget)
        {
            var method = FrameMethod(line, utf8);
            Console.Error.WriteLine($"Client {Id}: a {method ?? "frame"} of {retainedBytes} bytes is over the " +
                $"{PendingWriteByteBudget}-byte write budget; sent {FrameTooLargeMethod} in its place");
            await WriteCoreAsync(null, JsonRpcProtocol.SerializeNotification(FrameTooLargeMethod,
                new { method, bytes = retainedBytes, limit = PendingWriteByteBudget }), default, null, 0, cancellationToken);
            return;
        }

        var count = Interlocked.Increment(ref _pendingWrites);
        var bytes = Interlocked.Add(ref _pendingWriteBytes, retainedBytes);
        var lockTaken = false;
        try
        {
            if (count > MaxPendingWrites || bytes > PendingWriteByteBudget)
            {
                MarkFaulted($"outbound backlog exceeded ({count} writes, {bytes} bytes)");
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

            // Bound the send: a half-open client (GUI died / VPN dropped without a FIN) leaves
            // the socket write blocked once its buffer fills. Without a timeout that write — and
            // thus _writeLock — never returns, freezing the PTY output pump forever even after
            // the GUI reattaches. On timeout, treat the client as dead so it gets reaped.
            //
            // The caller's token governs the wait for the lock, never the write itself: a frame
            // that has started is written whole. A handler token can now be one request's
            // cancellation ($/cancelRequest), and cutting a write there would leave half a JSON
            // line on a connection that stays open — every later frame unparseable.
            //
            // Only a socket has a peer that can go half-open. A stream-backed client (the
            // in-process transport tests speak, a relaunch's reply capture) writes to a pipe or a
            // buffer in this process, and on Windows an anonymous pipe's WriteAsync is queued to
            // the thread pool and checks its token when it starts: a pool stall past the timeout
            // cancelled a frame to a healthy peer before it began, faulted the client, and every
            // later frame was dropped (ServerClientStalledWriteTests).
            var timeout = _socket is null ? CancellationToken.None : ArmSendTimeout();
            if (serialize is null && line is null)
            {
                // Past the StreamWriter, so whatever it holds must reach the stream first. The
                // production writer auto-flushes every line, so this is only a test writer's case.
                if (!_writer.AutoFlush) await _writer.FlushAsync(timeout);
                var bytesOut = encode?.Invoke() ?? utf8;
                // Before the write: the window may say it has the line before the write returns.
                _turns?.Sending(bytesOut.Length);
                await _rawOut.WriteAsync(bytesOut, timeout);
                written?.Invoke();
            }
            else
            {
                line ??= serialize!();
                if (line.Length > MaxSendChars)
                {
                    // Not a reply (those are fitted above): a notification nobody waits on. Sending it would end the
                    // connection at the reader, so it is left out, and said where someone will look.
                    ServerLog.Log($"Client {Id}: a {line.Length}-char notification is over the {MaxSendChars}-char frame limit; not sent");
                    return;
                }
                _turns?.Sending(Encoding.UTF8.GetByteCount(line) + 1);
                await _writer.WriteLineAsync(line.AsMemory(), timeout);
            }
        }
        catch (OperationCanceledException) when (lockTaken)
        {
            // Only the send timeout can cancel once the lock is held.
            MarkFaulted($"a write did not finish within {SendTimeout.TotalSeconds:0}s");
        }
        catch (IOException ex)
        {
            MarkFaulted($"a write failed: {ex.GetType().Name}: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
            MarkFaulted("its transport was closed during a write");
        }
        catch (Exception ex) when (encode is not null)
        {
            // The compressor has taken in output the client will never get: nothing after it could be read.
            MarkFaulted($"output could not be compressed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _pendingWrites);
            Interlocked.Add(ref _pendingWriteBytes, -retainedBytes);
            // Semaphore may already be disposed if DisposeAsync raced us; swallow that.
            if (lockTaken)
            {
                if (IsFaulted) DropCompressorLocked();
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>Under the write lock, once nothing more is sent: its memory is not the garbage collector's.</summary>
    private void DropCompressorLocked()
    {
        _compressor?.Dispose();
        _compressor = null;
    }

    /// <summary>Sent in place of a frame too large to send: <c>{method, bytes, limit}</c>, bytes as held while queued.</summary>
    internal const string FrameTooLargeMethod = "$/frameTooLarge";

    /// <summary>The <c>method</c> a frame's head names, if it names one: for saying which frame was refused.</summary>
    internal static string? FrameMethod(string? line, ReadOnlyMemory<byte> utf8)
    {
        var head = line is not null
            ? line[..Math.Min(line.Length, 512)]
            : System.Text.Encoding.UTF8.GetString(utf8.Span[..Math.Min(utf8.Length, 512)]);
        var m = System.Text.RegularExpressions.Regex.Match(head, "\"method\"\\s*:\\s*\"([^\"\\\\]{1,128})\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// The send timeout for the write about to start. Under <see cref="_writeLock"/> only.
    /// <see cref="CancellationTokenSource.TryReset"/> stops the previous write's timer and fails
    /// only if it ever fired — then that source is spent and a new one replaces it, so a timer
    /// already queued can never cancel the next frame.
    /// </summary>
    private CancellationToken ArmSendTimeout()
    {
        if (_sendTimeout is null || !_sendTimeout.TryReset()) _sendTimeout = new CancellationTokenSource(Timeout.InfiniteTimeSpan, Time);
        _sendTimeout.CancelAfter(SendTimeout);
        return _sendTimeout.Token;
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
    /// <summary>
    /// Ends this connection because the window it belonged to has a new one to the same host
    /// (<c>client.supersede</c>). The same as a dead transport: the read loop unwinds and the
    /// disconnect cleanup releases — never closes — what it held.
    /// </summary>
    internal void Supersede() => MarkFaulted("superseded by a newer connection from its window");

    /// <summary>
    /// Gives up on this client, says why in the daemon log, and closes its connection BOTH ways, so the peer reads an end
    /// at once rather than silence: whatever it is waiting for fails now, as a closed connection.
    /// </summary>
    private void MarkFaulted(string why)
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 1) return;
        _turns?.End();
        ServerLog.Log($"client {Id[..8]}: {why}; its connection is closed");

        if (_socket is not null)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _socket.Dispose(); } catch { }
        }
        else
        {
            // Stream-backed (in-process) client with no socket: dispose the reader to unblock the
            // pending ReadLineAsync so the read loop can unwind the same way, and the writer's
            // stream so the peer reads an end. With the reader alone the peer saw silence: a
            // faulted test window waited out 2 minutes for a reply that would never come
            // (FaultedClientClosesTests). The stream, not the StreamWriter: disposing a writer
            // with a write in flight throws instead of closing. A frame in flight fails on it,
            // which is already the fault being handled.
            try { _reader.Dispose(); } catch { }
            try { _rawOut.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _turns?.End();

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
        // A write in progress holds the lock and drops it itself.
        if (_writeLock.Wait(0))
        {
            DropCompressorLocked();
            _writeLock.Release();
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
