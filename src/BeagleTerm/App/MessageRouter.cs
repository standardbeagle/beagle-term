using BeagleTerm.App.Updates;
using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Notifications;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Plugins;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

public sealed class MessageRouter : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Set to <c>1</c> by a HEADLESS backend (the E2E harness) to replace a running session
    /// server on a different build without asking. See <c>RegisterCredentialHandlers</c>.
    /// </summary>
    public const string AutoReplaceServerEnvVar = "BEAGLE_AUTO_REPLACE_SERVER";

    private readonly MessageDispatcher _dispatcher;
    private readonly ServiceContainer _services;
    private UpdateHandler? _updateHandler;
    private MotionMessageHandler? _motionHandler;
    private PortLeases? _portLeases;
    private ClaudeAccounts.ClaudeAccountSwitcher? _claudeAccounts;
    private Telemetry.TelemetryMessageHandler? _telemetryHandler;
    private readonly EventBridge _eventBridge;
    private readonly ControlSocketHandler? _controlSocketHandler;
    private readonly MessageRouterOptions _options;
    private readonly WindowDeclaration _window;
    private readonly Browser.BrowserHub _browserHub;
    private readonly SessionManager _sessionManager;
    private readonly SessionTransportRegistry _sessionTransportRegistry;
    private readonly WindowAttention? _attention;

    /// <summary>Files on the hosts this backend reaches, for the web host's downloads.</summary>
    internal Transfers.HostFileSource HostFiles { get; private set; }
    /// <summary>Localhost ports on those hosts, for the web host's pages of dev servers.</summary>
    internal HostPorts HostPorts { get; private set; }

    private bool _disposed;

    /// <param name="attention">
    /// OS-level attention signalling (taskbar flash + tray notification). Optional so a router
    /// built without a window — tests, and any non-Photino host — still works; the handler is
    /// simply not registered and the frontend's attention messages fall through harmlessly.
    /// </param>
    /// <param name="options">
    /// What kind of backend this is (<see cref="MessageRouterOptions"/>): the desktop window by default; the
    /// web host owns no control socket, declares itself a remote window and gates every inbound type.
    /// </param>
    public MessageRouter(IMessageTransport transport, SessionManager sessionManager,
        WindowAttention? attention = null, MessageRouterOptions? options = null)
        : this(transport, sessionManager, attention, options, null) { }

    /// <summary>What a test puts in place of the user's own database, session servers and courier key.</summary>
    internal sealed record Seams(BeagleTerm.Store.SessionStore Store, Func<CancellationToken, Task<ISessionBridge?>> LocalBridge,
        Func<TransportConfig, ISessionBridgeManager?> RemoteManager, Func<string?> CourierKey);

    private readonly Seams? _seams;

    internal MessageRouter(IMessageTransport transport, SessionManager sessionManager,
        WindowAttention? attention, MessageRouterOptions? options, Seams? seams)
    {
        _seams = seams;
        _sessionManager = sessionManager;
        _attention = attention;
        _options = options ?? MessageRouterOptions.DesktopWindow;
        _window = WindowDeclaration.For(_options.RemoteWindow);
        _dispatcher = new MessageDispatcher(transport, _options.Gate);
        _services = new ServiceContainer(sessionManager, seams?.Store, controlSocket: _options.ControlSocket,
            localDaemonAttachOnly: !_options.StartsLocalDaemon);
        if (seams is not null) _services.LocalBridgeManager.BridgeFactory = seams.LocalBridge;

        // Registry is created here so EventBridge can fan-out sm:state-changed
        // when a connection transitions. Shared with RegisterDomainHandlers below.
        _sessionTransportRegistry = new SessionTransportRegistry();
        _eventBridge = new EventBridge(_dispatcher.Sender, _services, _sessionTransportRegistry) { Window = _window };
        _eventBridge.WireAll();

        _browserHub = new Browser.BrowserHub(_dispatcher.Sender);
        // Only the desktop window owns the control socket: binding it unlinks the window's, and even
        // disposing an unstarted one deletes the socket path and the discovery file bctl reads.
        if (_services.ControlSocket is not null)
        {
            _controlSocketHandler = new ControlSocketHandler(
                _services,
                _dispatcher.Sender,
                _browserHub);

            WireControlSocket();
            _ = StartControlSocketAsync();
        }

        RegisterDomainHandlers();
        RegisterCredentialHandlers();

        // A retired session-manager id (sm:disconnect, a desktop shutdown the daemon confirmed, a
        // reconnect that replaced it) takes its bridge session context with it, and the agent
        // routes that pointed at it. Before this only sm:disconnect retired the registry entry and
        // nothing ever retired the context: each desktop shutdown and each remote daemon restart
        // left a BridgeSessionContext — and its bridge subscriptions — for the life of the window.
        _retirement = SessionManagerRetirement.FollowRegistry(
            _sessionTransportRegistry, _services.SessionContextManager, sessionManagerId =>
            {
                _acpHandler.OnSessionManagerRetired(sessionManagerId);
            }, _acpHandler.OnSessionManagerReplaced);

        _ = InitializeLocalBridgeAsync();
    }

    private readonly IDisposable _retirement;

    /// <summary>The window.call hub; the host gives it the window's capturer (<see cref="WindowHub.Capturer"/>).</summary>
    internal WindowHub Windows => _browserHub.Windows;

    /// <summary>
    /// Sizes of the GUI backend's per-session tables, reported by <c>perf:snapshot</c>. Each of
    /// these used to grow for the life of the window; a number that climbs across a run is the
    /// leak, readable without a debugger.
    /// </summary>
    private IReadOnlyDictionary<string, int> CollectionCounts() => new Dictionary<string, int>
    {
        ["sessionManagers"] = _sessionTransportRegistry.Count,
        ["sessionContexts"] = _services.SessionContextManager.Count,
        ["sessionAliases"] = _services.SessionContextManager.AliasCount,
        ["smWiredBridges"] = _smHandler?.WiredBridgeCount ?? 0,
        ["processWiredBridges"] = _processHandler?.WiredBridgeCount ?? 0,
        ["perfBuckets"] = BeagleTerm.Services.Diagnostics.PerfTrace.BucketCount,
    };

    private void WireControlSocket()
    {
        _controlSocketHandler?.Wire();
    }

    /// <summary>
    /// Starts the control socket and advertises it ONLY if it actually came up.
    ///
    /// These env vars are inherited by what this process starts and are how the bctl CLI
    /// finds us. Publishing them unconditionally — as this did while StartAsync was fired
    /// fire-and-forget — meant a failed bind handed every terminal a socket path that never
    /// accepts, with the start exception lost on an unobserved task.
    /// </summary>
    private async Task StartControlSocketAsync()
    {
        if (_services.ControlSocket is not { } controlSocket) return;
        try
        {
            await controlSocket.StartAsync();

            if (!controlSocket.IsListening)
            {
                DiagnosticLog.Log(
                    "[MessageRouter] Control socket did not start — not advertising " +
                    "BEAGLE_CONTROL_SOCKET; the bctl CLI will be unavailable this session");
                return;
            }

            Environment.SetEnvironmentVariable(
                "BEAGLE_CONTROL_SOCKET", controlSocket.SocketPath);
            Environment.SetEnvironmentVariable(
                "BEAGLE_CONTROL_KEY", controlSocket.AuthKey);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[MessageRouter] Control socket start failed: {ex.Message}");
        }
    }

    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>
    /// Backoff while an attach-only backend waits for the window's daemon: quick at first (the window and the web host
    /// often start together), then every 15s for as long as it takes.
    /// </summary>
    internal static readonly TimeSpan[] AttachWaitBackoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    private async Task InitializeLocalBridgeAsync()
    {
        try
        {
            var success = await _services.LocalBridgeManager.TryInitializeAsync();
            if (!success && _services.LocalBridgeManager.AttachOnly)
            {
                // Attach-only (the web host where it may not start the daemon): wait for the window's, however long.
                // Each request a page makes meanwhile fails with "BeagleTerm is not running on this computer yet",
                // which the page shows; once the daemon appears this wires it exactly as a first connect would.
                DiagnosticLog.Log("[MessageRouter] No local session server yet; waiting for BeagleTerm's (attach-only)");
                var lifetime = _lifetime.Token;
                for (var attempt = 0; !success; attempt++)
                {
                    try { await Task.Delay(AttachWaitBackoff[Math.Min(attempt, AttachWaitBackoff.Length - 1)], lifetime); }
                    catch (OperationCanceledException) { return; }
                    success = await _services.LocalBridgeManager.TryInitializeAsync(lifetime);
                }
            }
            if (!success)
            {
                DiagnosticLog.Log("[MessageRouter] Local bridge not available — createSession will surface error");
                return;
            }

            DiagnosticLog.Log("[MessageRouter] Local SessionServer bridge ready");

            // The add-on an install or an update stopped starts again now that the daemon is up, never before:
            // started earlier it would race the window for the daemon (WebHostRestart).
            if (_options.ResumesWebHost) RemoteAccess.WebHostRestart.ResumePendingOnce(msg => DiagnosticLog.Log(msg));

            var bridge = await _services.LocalBridgeManager.GetOrCreateBridgeAsync(
                new LocalTransportConfig());
            _smHandler.WireIfNeeded(bridge);
            _processHandler.WireIfNeeded(bridge);
            _webDevices?.WireIfNeeded(bridge);
            if (_options.RemoteWindow) await AnnounceRemoteWindowAsync(bridge, null);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[MessageRouter] Local bridge initialization failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The web host is connected to this computer's session server (again): it carries the messages that wait between it and the
    /// hosts it is attached to, where no window does.
    /// </summary>
    internal void CarryMessagesOn(ISessionBridge home) => _phoneCourier?.Attach(null, home);

    /// <summary>
    /// The web host's router (a remote window) makes itself a window on the local daemon as soon as its bridge is
    /// up — and on each remote host <see cref="RemoteAccess.RemoteHostWatch"/> attaches to — and subscribes to what needs the user: the daemon then replays every terminal's current activity to it
    /// (an audience member that has not heard a state yet is sent it on the next tick) and pushes surface, post and
    /// project changes — before any phone has asked (docs/design/web-client/W3-contract.md §3.4-3.5). The replies
    /// are not needed here; a phone's own <c>*:list</c> returns the same state to it.
    /// </summary>
    private async Task AnnounceRemoteWindowAsync(ISessionBridge bridge, TransportConfig? host)
    {
        if (host?.Uri is { } uri) _phoneCourier?.Attach(uri, bridge);
        foreach (var method in new[] { "surface.list", "post.list", "project.list" })
        {
            try
            {
                await bridge.SendRequestAsync(method, _window.Into(new Dictionary<string, object?> { ["subscribe"] = true, ["pages"] = true }))
                    .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DiagnosticLog.Log($"[MessageRouter] {method} as the remote window failed: {ex.GetType().Name}");
            }
        }
    }

    private void RegisterDomainHandlers()
    {
        var transportResolver = new TransportResolver(_services.Bridges);

        _environmentHandler = new EnvironmentHandler(_dispatcher.Sender, _services.SessionContextManager, _dispatcher.JsonOptions);
        _pluginsHandler = new PluginsHandler(_dispatcher.Sender, _services.PluginService, _sessionManager);
        _smHandler = new SmHandler(_dispatcher.Sender, _services.LocalBridgeManager, transportResolver, _sessionTransportRegistry, _services.SessionStore) { Window = _window };
        // The vault is the local daemon's; leases reach remote hosts through the bridges this
        // backend holds (docs/design/secrets/SPEC.md §5.2).
        if (_options.SignsWindowGrants)
            _windowGrants = new BeagleTerm.Secrets.WindowGrantKey(
                BeagleTermPaths.WindowKeyDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current),
                BeagleTerm.Secrets.SecretKeyProtectors.ForInstance(BeagleTermPaths.InstanceName, Environment.GetEnvironmentVariable, m => DiagnosticLog.Log(m)));
        _secretConsent = new Secrets.SecretConsentService(_dispatcher.Sender);
        _secretBroker = new Secrets.SecretBroker(VaultBridgeAsync, _secretConsent)
        {
            WaitingChanged = waiting => _dispatcher.Sender.Send("secret:waitingChanged", new
            {
                waiting = waiting.Select(w => new { connectionKey = w.ConnectionKey, name = w.Name, denied = w.Denied, since = w.Since, ask = w.Ask }),
            }),
        };
        // The vault is lent to hosts by the window at the computer. The web host relays the user's other devices and
        // lends nothing: a host it attaches to for a phone learns no secret from it.
        if (!_options.RemoteWindow)
        {
            _hostBridges = new RemoteAccess.HostBridges();
            _smHandler.BridgeConnected = (bridge, config) =>
            {
                _secretBroker.OnBridgeConnected(bridge, config);
                // A web host on another computer is paired through that computer's session server: Settings → Remote
                // access asks it, and its new-device card arrives on this bridge (DESIGN.md, "Pairing from another computer").
                if (_hostBridges.Add(config, bridge) is { } host) _webDevices?.WireHost(host);
            };
        }
        _processHandler = new ProcessHandler(_dispatcher.Sender, _services.LocalBridgeManager, _sessionTransportRegistry, transportResolver)
        {
            Window = _window,
        };
        // Jobs and modules are a session manager's own state: ask the host that owns it.
        var runtimeResolver = new SessionManagerBridgeResolver(
            _services.LocalBridgeManager, transportResolver, _sessionTransportRegistry);
        HostFiles = new Transfers.HostFileSource(runtimeResolver);
        HostPorts = new HostPorts(runtimeResolver, _sessionTransportRegistry, WorkspaceConnectionManager.Default);
        // What is a host's own reaches the page by a link to that host, which lives as long as the connection. The web host's
        // phones ask for themselves.
        var hostLinks = _options.RemoteWindow ? null : new HostLinks(_sessionTransportRegistry, _dispatcher.Sender, (bridge, hostId) =>
        {
            _smHandler.WireHost(bridge, hostId);
            if (hostId is not null) _processHandler.WireIfNeeded(bridge);
            _secretBroker.OnHostLinked(bridge, hostId);
        }) { SavedScreens = _savedScreensOnHosts = new SavedScreensOnHosts() };
        // Desktops live on the daemon that owns them; this window relays to it. The default owner
        // is this computer's daemon, reached the way every local session is.
        if (_options.RemoteWindow)
            _phoneCourier = new RemoteAccess.PhoneCourier(Environment.MachineName, _seams?.CourierKey ?? (() => Messaging.CourierProof.Read(BeagleTermPaths.CourierKeyPath)));
        // Which hosts have desktops of their own, for the web host, which only reads it (SavedRemoteHostsAsync). Written off the
        // thread that listed, in the order things happened: a listing never waits for the database.
        var remembered = _options.RemoteWindow ? null : new RemoteAccess.RememberedHosts(_services.SessionStore);
        var rememberedWrites = new SerialChain();
        void Remember(Action<RemoteAccess.RememberedHosts> write)
        {
            if (remembered is null) return;
            _ = rememberedWrites.Enqueue(() =>
            {
                try { write(remembered); }
                catch (Exception ex) { DiagnosticLog.Log($"[RememberedHosts] not written: {ex.GetType().Name}"); }
            });
        }
        var desktopBackend = new DaemonDesktopBackend(async (host, ct) =>
        {
            TransportConfig config = new LocalTransportConfig();
            if (host is not null)
            {
                if (!transportResolver.TryParse(host, out var parsed) || parsed is null)
                    throw new ArgumentException("Invalid host");
                config = parsed;
            }
            var manager = runtimeResolver.ManagerFor(config)
                ?? throw new InvalidOperationException("No session server for that host");
            // A remote window (the web host) reads another host's desktops only over a bridge it already holds
            // (RemoteHostWatch attached it): a device naming a host must never make this process reach for one.
            if (_options.RemoteWindow && host is not null)
                return manager.TryGetConnectedBridge(config)
                    ?? throw new InvalidOperationException("That host is not attached");
            return await manager.GetOrCreateBridgeAsync(config, ct);
        },
        // desktop.changed and the window requests, relayed to this page; its bridge subscriptions
        // are dropped on Dispose (the bridges outlive this router).
        notify: (type, payload) => _dispatcher.Sender.Send(type, payload),
        // A daemon's window.call is performed in this page through the same round trip the
        // control socket's browser / window methods use.
        windows: _browserHub.Windows)
        {
            CourierKey = _options.RemoteWindow ? null : () => Messaging.CourierProof.ReadOrMake(BeagleTermPaths.CourierKeyPath),
            // The smart cd names another host as this window's console would target it (DaemonDesktopBackend.SmartCd).
            DescribeHost = host => DaemonDesktopBackend.IdentityOf(host is null
                ? new LocalTransportConfig()
                : transportResolver.TryParse(host, out var parsed) ? parsed : null),
            Window = _window,
            Links = hostLinks,
            OfferKey = _windowGrants is { } grants
                ? new WindowKeyHandOver(grants.PublicKey, (type, payload) => _dispatcher.Sender.Send(type, payload)).OfferAsync : null,
            // A remote window never reaches for a host, so nothing it opens lifts a disconnect either.
            HostOpenedByUser = _options.RemoteWindow ? null : (host, seen) =>
            {
                if (transportResolver.TryParse(host, out var at) && at?.ConnectionKey is { } key)
                    runtimeResolver.ManagerFor(at)?.OpenedByUser(key, seen);
            },
            HostListed = _options.RemoteWindow ? null : (host, any) =>
            {
                if (transportResolver.TryParse(host, out var at) && at is not null) Remember(hosts => hosts.Listed(at, any));
            },
        };
        _desktopBackend = desktopBackend;
        if (hostLinks is not null) desktopBackend.Follow(_services.BridgeManagers);
        // The user's goals are brought from host to host here, whatever page is open. The web host's devices change none.
        if (!_options.RemoteWindow)
        {
            _goalCarrier = new GoalCarrier(() => _dispatcher.Sender.Send("goal:changed", new Dictionary<string, object?>()));
            _goalCarrier.Follow(_services.BridgeManagers);
            // Work that no host was chosen for goes to one that has room, whatever page is open.
            _backlogAssigner = new BacklogHostAssigner(() => _services.LocalBridgeManager.CurrentBridge, runtimeResolver);
            _backlogAssigner.Start();
        }
        // How long a host that went away is worth probing: as long as a session or a desktop here uses it. The web
        // host is not told: its own watch (RemoteHostWatch) keeps asking.
        if (!_options.RemoteWindow)
            foreach (var manager in _services.Bridges.Remote)
            {
                manager.HostOpened = key => Remember(hosts => hosts.Opened(key));
                manager.HostNeeded = key =>
                    _sessionTransportRegistry.GetSessionManagerIdsForConnectionKey(key).Count > 0
                    || desktopBackend.UsesHost(key,
                        uri => transportResolver.TryParse(uri, out var at) ? at?.ConnectionKey : null);
            }
        // A held spawn that continued on the new server after its page went away is recorded where its block was.
        _processHandler.RecordAttachment = desktopBackend.RecordAttachmentAsync;
        // A daemon's browser watch is a lease on the bridge it came by (BrowserTelemetryRelay).
        desktopBackend.TelemetryRelay = _browserHub.Telemetry;
        // window.call's typed desktop reference is resolved by the one rule, over every host.
        _browserHub.Windows.ResolveDesktop = desktopBackend.ResolveDesktopRefAsync;
        // sm:disconnect names what a process ends from the desktop's layout record (DesktopStopNames).
        _smHandler.FindDesktop = id => desktopBackend.FindDesktopAsync(id);
        _terminalHandler = new TerminalExecutionHandler(
            _dispatcher.Sender, _sessionManager, _services.SessionContextManager,
            _services.NotificationService,
            desktopBackend,
            bridge =>
            {
                _smHandler.WireIfNeeded(bridge);
                _processHandler.WireIfNeeded(bridge);
            },
            _sessionTransportRegistry.Unregister,
            // Only for the browser tests: anywhere else a stray reset must not end terminals this page never named.
            !BeagleTermPaths.IsTestInstance(BeagleTermPaths.InstanceName) ? null
                : () => _sessionTransportRegistry.GetAll().Select(m =>
                    (m.SessionManagerId, runtimeResolver.ManagerFor(m.Config)?.TryGetConnectedBridge(m.Config))));

        var layoutHandler = new LayoutHandler(_dispatcher.Sender, desktopBackend,
            stopDesktop: new DesktopShutdown(_services.LocalBridgeManager, transportResolver,
                _sessionTransportRegistry).StopAsync);
        // A shutdown a CLI asked its own daemon for, whose desktop has work on hosts only this window reaches.
        desktopBackend.ShutdownForwarded = layoutHandler.ShutdownForwardedAsync;

        IMessageHandler?[] domainHandlers =
        [
            _smHandler,

            new SecretMessageHandler(_dispatcher.Sender, VaultBridgeAsync, _secretBroker, _secretConsent),
            new FleetMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver) { Window = _window, Home = desktopBackend.FleetHomeAsync, Grants = _windowGrants },
            new HostResourcesMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            // The containers each connected host's session server stops when nobody uses them, and starts again (container.*).
            new ContainerMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            new CleanupMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            new MergedCleanupMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            // What finished work shows for itself on each connected host, and the user's word on it (proof.*).
            new ProofMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver) { Window = _window },
            // Which of Claude's commands each connected host's session server lets run unasked (commandPolicy.*).
            new CommandPolicyMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver) { Window = _window },
            // The project view: every connected host's own project summary (project.summary), merged by the page.
            new ProjectSummaryMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver) { Window = _window },
            // The planning pages: projects, work, machines, accounts and the line of work of every connected host.
            new ProjectPlanMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            // The user's goals: read from every host, changed on one and carried to the others.
            new ProjectGoalMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver) { Window = _window, Carrier = _goalCarrier },
            // Which host takes one more agent best, and an item that goes to another host.
            new BacklogHostMessageHandler(_dispatcher.Sender, VaultBridgeAsync, runtimeResolver),
            _processHandler,
            // W5: a paired phone's terminal view and input (screen:*, msg:send); the web host's gate decides who may send them.
            _screenHandler = new ScreenHandler(_dispatcher.Sender, runtimeResolver, _sessionTransportRegistry,
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // A paired phone's /acp chats (chat:*): watched, never attached, so the window keeps the chats it shows.
            _agentChatHandler = new AgentChatHandler(_dispatcher.Sender, runtimeResolver, _sessionTransportRegistry,
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // Files to and from a terminal's host — a file dropped, pasted or attached into a terminal, and a phone's
            // download (files:*); the web host's gate gives them to a device only with the files scope.
            new FileTransferHandler(_dispatcher.Sender, runtimeResolver, () => _sessionTransportRegistry.DefaultSessionManagerId),
            new SurfaceMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(SurfaceMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            new ProjectMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(ProjectMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // Answers and settings for a host that is away, kept by this computer's daemon.
            _givenHandler = new GivenMessageHandler(_dispatcher.Sender, async ct =>
            {
                var bridge = await VaultBridgeAsync(ct);
                _smHandler.WireIfNeeded(bridge);
                return bridge;
            }, _seams?.CourierKey ?? (() => Messaging.CourierProof.Read(BeagleTermPaths.CourierKeyPath))) { Window = _window },
            // An /acp chat's permission level, from the chat header and from a paired phone (acp:setPermission,
            // routed to its host); the host decides who may set Allow all.
            new AcpPermissionMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(AcpPermissionMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // Settings > Add-ons: each host's add-ons, relayed to that host's daemon (addon.*).
            new AddonMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(AddonMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // Settings > Privacy: whether the last lines of the terminals are saved, here and on every connected host.
            new SavedScreensMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(SavedScreensMessageHandler)), _savedScreensOnHosts),
            new BacklogMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(BacklogMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            new CheckMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(CheckMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId),
            // Status-bar items (docs/features/status-items.md): each host's pushed and configured items.
            new StatusMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(StatusMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            // UI actions (docs/features/ui-actions.md): each host's actions for the menus and palette, and their runs.
            new ActionMessageHandler(_dispatcher.Sender,
                new BridgeRequestPipeline(runtimeResolver,
                    (bridge, sessionManagerId) => _smHandler.WireIfNeeded(bridge, sessionManagerId),
                    nameof(ActionMessageHandler)),
                () => _sessionTransportRegistry.DefaultSessionManagerId) { Window = _window },
            layoutHandler,
            hostLinks,
            new UiPreferencesHandler(_dispatcher.Sender, _services.SessionStore),
            new KeyConfigHandler(_dispatcher.Sender),
            new ObjectStyleHandler(_dispatcher.Sender),

            new Browser.BrowserMessageHandler(_dispatcher.Sender, _browserHub, profile: new(
                () => _services.SessionStore.GetUiPreference(Browser.LinkBrowserProfile.PreferenceKey), new ClaudeAccounts.ProfileBrowsers())),

            new PtyMessageHandler(_dispatcher.Sender, _services.SessionContextManager),

            new GitMessageHandler(_dispatcher.Sender, _services.SessionContextManager) { Window = _window },

            new DbMessageHandler(_dispatcher.Sender, _services.SessionContextManager),

            _workspaceHandler = new WorkspaceMessageHandler(
                _dispatcher.Sender, _services.SessionContextManager,
                transportResolver, _sessionTransportRegistry),

            // Local analog of the workspace reconcile: after the GUI bridge reconnects to a
            // restarted backend, ends the processes the daemon proves exited and reports the ones
            // a daemon restart took as an interruption (SessionReconciler).
            new SessionReconcileHandler(_dispatcher.Sender, _services.LocalBridgeManager, _sessionTransportRegistry),

            new ModuleMessageHandler(_dispatcher.Sender, runtimeResolver),

            new FileMessageHandler(_dispatcher.Sender, _services.SessionContextManager),

            new FileTreeMessageHandler(_dispatcher.Sender, _services.SessionContextManager, runtimeResolver),

            // "Serve" in the file explorers: what the session's host can serve a file or folder with (serve.detect).
            new ServeMessageHandler(_dispatcher.Sender, _services.SessionContextManager),

            // The start page: what is on this computer to start with (start.found on the local session server).
            new StartMessageHandler(_dispatcher.Sender, VaultBridgeAsync),

            _acpHandler = new AcpMessageHandler(
                _dispatcher.Sender, _services.AcpService,
                _services.SessionContextManager) { Window = _window },

            new JobMessageHandler(_dispatcher.Sender, runtimeResolver),

            new ViewMessageHandler(_dispatcher.Sender, _services.SessionContextManager, _services.MediaServer),

            new TransferMessageHandler(_dispatcher.Sender, _services.SessionContextManager),

            new ProfileMessageHandler(_dispatcher.Sender, _services.ConnectionProfileService, _services.SessionStore, remembered),

            new HistoryHandler(_dispatcher.Sender, _services.SessionContextManager),

            _environmentHandler,

            _processWatchHandler = new ProcessWatchHandler(_dispatcher.Sender, _services.SessionContextManager),

            new CodeIntelMessageHandler(_dispatcher.Sender, _services.SessionContextManager),
            new HttpClientMessageHandler(_dispatcher.Sender, _services.SessionContextManager, runtimeResolver),

            new NotificationHandler(_dispatcher.Sender, _services.NotificationService),

            // Null when the router has no window (tests / non-Photino hosts); filtered out below.
            _attention is not null ? new AttentionMessageHandler(_attention) : null,

            _pluginsHandler,

            new ConnectionHandler(_dispatcher.Sender, transportResolver),

            new ConfigHandler(_dispatcher.Sender),

            _updateHandler = _options.AppUpdates ? new UpdateHandler(_dispatcher.Sender, AppUpdates.Service, AppUpdates.Notice) : null,

            // What Windows starts at sign-in is this computer's own business: the desktop window's only.
            _options.RemoteWindow ? null : new SignInStartHandler(_dispatcher.Sender, SignInStart.Offered,
                new SignInStart(), Environment.ProcessPath ?? ""),

            new PerfMessageHandler(_dispatcher.Sender, CollectionCounts),

            new ReportMessageHandler(_dispatcher.Sender),

            // The window's build chip: this process's build plus the local daemon's build.status (docs/features/build-status.md).
            new BuildStatusHandler(_dispatcher.Sender, LocalDaemonBuildStatusAsync),

            // The window's motion tier (full / calm / static), decided here from the machine's power, load and
            // settings and the page's two facts. The desktop window's only: a paired device is not this machine.
            _motionHandler = _options.RemoteWindow ? null : new MotionMessageHandler(_dispatcher.Sender),

            // How this window's user reads dates and times, for the text its hosts write. The desktop window's only: a
            // paired device reads its own formats and does not choose a host's.
            _options.RemoteWindow ? null : new FormatsMessageHandler(desktopBackend),

            // Usage statistics and feedback: the window's router only (MessageRouterOptions.Telemetry). The
            // service is created on the page's first telemetry message, never by building a router.
            _telemetryHandler = _options.Telemetry && !_options.RemoteWindow
                ? new Telemetry.TelemetryMessageHandler(_dispatcher.Sender, () => Telemetry.AppTelemetry.Service,
                    _services.SessionStore, LocalDaemonTelemetryAsync, MayAskAfterFirstTaskAsync)
                : null,

            _portForwardHandler = new PortForwardMessageHandler(
                _dispatcher.Sender, _sessionTransportRegistry, WorkspaceConnectionManager.Default,
                new SessionStoreForwardPolicyStore(_services.SessionStore)),

            // Switching Claude accounts opens a page in a browser on this computer: the desktop window's only.
            _claudeAccounts = _options.RemoteWindow ? null : new ClaudeAccounts.ClaudeAccountSwitcher(_dispatcher.Sender,
                () => ClaudeAccounts.ClaudeAccountHost.Connected(VaultBridgeAsync, runtimeResolver, () => _portLeases),
                new ClaudeAccounts.ProfileBrowsers(),
                () => _services.SessionStore.GetUiPreference(ClaudeAccounts.ClaudeAccountSwitcher.PreferenceKey),
                json => _services.SessionStore.SetUiPreference(ClaudeAccounts.ClaudeAccountSwitcher.PreferenceKey, json))
            {
                HostOf = id => ClaudeAccounts.ClaudeAccountHost.Of(ClaudeAccounts.ClaudeAccountHost.Connected(VaultBridgeAsync, runtimeResolver, () => _portLeases), runtimeResolver, id),
            },

            _terminalHandler,

            // Settings → Remote access and the new-device approval card are the desktop window's: the web
            // host's router (a remote window) never builds them, and its gate would refuse them anyway.
            _options.RemoteWindow ? null : new RemoteAccessMessageHandler(_dispatcher.Sender, _services.SessionStore, hosts: _hostBridges) { Removed = id => CancelGivenByAsync(id, CancellationToken.None) },
            // The banner for a local socket held by a daemon the window will not use, and its "Stop it and start fresh".
            _options.RemoteWindow ? null : new LocalHolderHandler(_dispatcher.Sender, _services.LocalBridgeManager),
            _webDevices = _options.RemoteWindow ? null : new WebDeviceMessageHandler(_dispatcher.Sender, VaultBridgeAsync, _hostBridges) { Window = _window },

            // The web host's attach-only view of the user's WSL/SSH hosts for paired devices (W3-contract.md §3.3).
            _remoteHosts = _options.RemoteHosts && _options.RemoteWindow
                ? new RemoteAccess.RemoteHostWatch(_dispatcher.Sender,
                    SavedRemoteHostsAsync,
                    _seams?.RemoteManager ?? (config => _services.Bridges.ManagerFor(config)),
                    _sessionTransportRegistry,
                    (bridge, routeId) =>
                    {
                        _smHandler.WireIfNeeded(bridge, routeId);
                        _processHandler.WireIfNeeded(bridge, routeId);
                    },
                    AnnounceRemoteWindowAsync)
                : null,
        ];

        foreach (var handler in domainHandlers)
            handler?.Register(_dispatcher.RegisterHandler);
        _remoteHosts?.Start();
        // A remote window (the web host) is never handed a window.call, so it holds no ports for one.
        if (!_options.RemoteWindow) desktopBackend.Ports = _portLeases = new PortLeases(_portForwardHandler);
        desktopBackend.FirstTaskHappened = () => _ = AskFirstTaskAsync("firstTask.note", WindowDeclaration.Local.Params(), CancellationToken.None);
        desktopBackend.FirstTaskNoted = () => _ = _telemetryHandler?.AnnounceAsync();
        desktopBackend.ClaudeSwitchRequested = () => _claudeAccounts?.SwitchRequested();
        if (_claudeAccounts is { } accounts)
        {
            desktopBackend.ClaudeCall = accounts.AnswerAsync;
            accounts.Start();
        }

        _dispatcher.SetFallbackHandler(async (type, payload) =>
        {
            if (type.StartsWith("plugin:", StringComparison.Ordinal))
            {
                // Off the read thread: a plugin message builds the default PowerShell session on
                // first use and then runs pipelines on its runspace — the createSession trap.
                await HandlerYield.OffReadThread();
                _pluginsHandler.HandlePluginMessage(type, payload);
                return;
            }
            // One behaviour for an unknown type, owned by the dispatcher (code + ids). This used
            // to compose a code-less error of its own, which is what the frontend actually saw
            // while the dispatcher's structured branch was dead in production.
            _dispatcher.ReplyUnknownType(type, payload);
        });
    }

    private void RegisterCredentialHandlers()
    {
        // The SERVICE is per-router (it has to send over this router's transport); the state it
        // works over is not. A webview reload builds a new router, and with the pending map on the
        // instance the reply to a dialog that was already on screen arrived at a service that had
        // never heard of that requestId — so it was dropped, the connect sat out its full budget
        // and refused, and the user's click had visibly done nothing. CredentialPromptState.Shared
        // keeps the in-flight requests and the remembered answers across that boundary.
        var credentialPrompt = new CredentialPromptService(
            _dispatcher.Sender, CredentialPromptState.Shared);
        WorkspaceConnectionManager.Default.PasswordProviderFor = credentialPrompt.CreateCancellablePasswordProvider;
        WorkspaceConnectionManager.Default.CompressedOutput.Setting =
            () => _services.SessionStore.GetUiPreference(CompressedOutputWish.PreferenceKey) != "0";
        // "Remember this password" on an SSH login prompt keeps it in this computer's vault, so a
        // window that has no local vault of its own (a remote window) offers nothing to remember.
        if (!_options.RemoteWindow)
        {
            WorkspaceConnectionManager.Default.QuestionProviderFor = credentialPrompt.CreateQuestionProvider;
            SshLoginPasswords.Vault = VaultBridgeAsync;
        }

        // A Mosh start signs in over SSH outside any connection manager, so nothing else gives it
        // the dialog for a password or a key's passphrase. Same service, same dialog, same budgets.
        SshPtyTransport.DefaultPasswordProviderFor = credentialPrompt.CreateCancellablePasswordProvider;

        // Without this the replace-a-serving-daemon question had nobody to ask, so it was
        // answered NO by default and a genuinely stale daemon could never be replaced. Both
        // managers get the same confirmer: an explicit answer is remembered per (connection key,
        // question, remote build) across a reconnect storm rather than asked once per attempt.
        //
        // A HEADLESS backend (the E2E harness) has nobody to click, so the question times out,
        // is declined, and every connect after a rebuild attaches to the stale daemon — which
        // is how a green run tests last week's session server. The opt-in below is the
        // "decision on the record" IServerReplacementConfirmer describes: auto-approve, set
        // only by fixtures that must always run the build under test. Never default it.
        IServerReplacementConfirmer replacementConfirmer = credentialPrompt;
        var unattended = Environment.GetEnvironmentVariable(AutoReplaceServerEnvVar) is "1" or "true";
        if (unattended)
        {
            DiagnosticLog.Log($"[MessageRouter] {AutoReplaceServerEnvVar} set: a running session server on a different build is replaced without asking");
            replacementConfirmer = AllowServerReplacement.Instance;
        }
        foreach (var manager in _services.BridgeManagers)
        {
            manager.ReplacementConfirmer = replacementConfirmer;
            manager.InstallWithoutAsking = unattended; // the same nobody would have to agree to a first install
        }

        _dispatcher.RegisterHandler("auth:response", p =>
        {
            var requestId = p.TryGetProperty("requestId", out var rid) ? rid.GetString() : null;
            var credential = p.TryGetProperty("credential", out var cred) ? cred.GetString() : null;
            var remember = p.TryGetProperty("remember", out var rem) && rem.ValueKind == JsonValueKind.True;
            if (requestId is not null)
                credentialPrompt.HandleResponse(requestId, credential, remember);
            return Task.CompletedTask;
        });

        _dispatcher.RegisterHandler("auth:cancel", p =>
        {
            var requestId = p.TryGetProperty("requestId", out var rid) ? rid.GetString() : null;
            if (requestId is not null)
                credentialPrompt.HandleCancel(requestId);
            return Task.CompletedTask;
        });

        // Put any question that is still open back on screen. The page that was asked is gone; the
        // connect waiting on the answer is not. The PAGE asks for this as it mounts: this router
        // is built once per process, so nothing here can observe a reload.
        _dispatcher.RegisterHandler("auth:resync", _ =>
        {
            credentialPrompt.ResendPending();
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// The window's own life: `app:exit` closes the GUI and leaves sessions running; `app:closeAll`
    /// also stops the local daemon. Registered by the host, which owns the window — the router
    /// cannot close what it does not hold.
    /// </summary>
    internal void RegisterAppHandlers(Action<AppCommand> onCommand, Func<bool, string?, Task<string[]>>? pickPaths = null)
    {
        new DialogMessageHandler(_dispatcher.Sender, pickPaths).Register(_dispatcher.RegisterHandler);
        _dispatcher.RegisterHandler("app:exit", _ => { onCommand(AppCommand.Exit); return Task.CompletedTask; });
        _dispatcher.RegisterHandler("app:closeAll", _ => { onCommand(AppCommand.CloseAll); return Task.CompletedTask; });
    }

    public void HandleMessage(string message) => _dispatcher.HandleMessage(message);

    internal PluginService PluginService => _services.PluginService;
    internal ViewFileServer ViewFileServer => _services.ViewFileServer;
    internal SessionContextManager SessionContextManager => _services.SessionContextManager;
    internal ServiceContainer Services => _services;

    /// <summary>
    /// The local daemon's <c>build.status</c> result, or null: no daemon yet, an older daemon without the method, or an
    /// error reply. Exceptions from the bridge propagate to <see cref="BuildStatusHandler"/>, which reports them as
    /// <c>daemon-unavailable</c>.
    /// </summary>
    private async Task<JsonElement?> LocalDaemonBuildStatusAsync(CancellationToken ct)
    {
        if (_disposed || _services.LocalBridgeManager.CurrentBridge is not { } bridge) return null;
        var response = await bridge.SendRequestAsync("build.status", null, ct).ConfigureAwait(false);
        return response.IsError || response.Result is not { } r ? null : r;
    }

    /// <summary>
    /// The local daemon's usage counts (<c>telemetry.drain</c>, which resets them there), or null: no daemon
    /// yet, an older daemon without the method, or no answer in time. Never throws.
    /// </summary>
    private async Task<BeagleTerm.Telemetry.TallySnapshot?> LocalDaemonTelemetryAsync(CancellationToken ct)
    {
        if (_disposed || _services.LocalBridgeManager.CurrentBridge is not { } bridge) return null;
        try
        {
            var response = await bridge.SendRequestAsync("telemetry.drain", WindowDeclaration.Local.Params(), ct).ConfigureAwait(false);
            return response.IsError || response.Result is not { } r ? null : BeagleTerm.Telemetry.TelemetryPayload.TallyFromWire(r);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether the usage-statistics question may show now, as the local session server says; false while it cannot say.</summary>
    private async Task<bool> MayAskAfterFirstTaskAsync(Telemetry.FirstTaskQuestion question, CancellationToken ct) =>
        await AskFirstTaskAsync("firstTask.get", WindowDeclaration.Local.Into(new(StringComparer.Ordinal)
        {
            ["open"] = question.Open,
            ["forget"] = question.StartOver,
        }), ct).ConfigureAwait(false)
            is { } answer && answer.TryGetProperty("mayAsk", out var may) && may.ValueKind == JsonValueKind.True;

    /// <summary>Asks this computer's session server, which keeps the record for a task on any host.</summary>
    private async Task<JsonElement?> AskFirstTaskAsync(string method, object request, CancellationToken ct)
    {
        if (_disposed || _services.LocalBridgeManager.CurrentBridge is not { } bridge) return null;
        try
        {
            var response = await bridge.SendRequestAsync(method, request, ct).ConfigureAwait(false);
            return response.IsError ? null : response.Result;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or InvalidOperationException or JsonException)
        {
            DiagnosticLog.Log($"[MessageRouter] {method}: the local session server did not answer: {ex.GetType().Name}");
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Cancelled, not disposed: the attach wait may still be reading its token (a CTS with no timer holds nothing).
        _lifetime.Cancel();

        _remoteHosts?.Dispose();
        _phoneCourier?.Dispose();
        _savedScreensOnHosts?.Dispose();
        _goalCarrier?.Dispose();
        _backlogAssigner?.Dispose();
        _retirement.Dispose();
        _secretBroker?.Dispose();
        _windowGrants?.Dispose();
        _browserHub?.Dispose();
        _eventBridge?.Dispose();
        _updateHandler?.Dispose();
        _motionHandler?.Dispose();
        _portLeases?.Dispose();
        _claudeAccounts?.Dispose();
        _telemetryHandler?.Dispose();
        _dispatcher?.Dispose();
        // Detach bridge notification subscriptions — the bridge survives this MessageRouter
        // across GUI reconnects, so the routers must unsubscribe to avoid N-fold broadcast.
        _smHandler?.Dispose();
        _processHandler?.Dispose();
        _screenHandler?.Dispose();
        _agentChatHandler?.Dispose();
        // Subscribes to the WorkspaceConnectionManager.Default singleton, which outlives this
        // router — without this every reconnect adds another reconcile/doctor listener.
        _workspaceHandler?.Dispose();
        _acpHandler?.Dispose();
        _portForwardHandler?.Dispose();
        _webDevices?.Dispose();
        // Its watches poll session hosts on a timer; a reloaded page never unwatches.
        _processWatchHandler?.Dispose();
        // Subscribed to every bridge it reached (desktop.changed); the bridges outlive this router.
        _desktopBackend?.Dispose();
        _services.ControlSocket?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _services.Dispose();
    }

    /// <summary>
    /// <see cref="Dispose"/>, and returns once no message is being carried between hosts. The wait comes last, so a bridge
    /// that keeps it can never keep the rest from ending: the window gives its whole cleanup 3 seconds.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (_phoneCourier is { } phone) await phone.DisposeAsync().ConfigureAwait(false);
        if (_desktopBackend is { } desktops) await desktops.DisposeAsync().ConfigureAwait(false);
    }

    // Domain handlers referenced for cross-cutting concerns and late initialization
    private EnvironmentHandler _environmentHandler = null!;
    private PluginsHandler _pluginsHandler = null!;
    private TerminalExecutionHandler _terminalHandler = null!;
    private DaemonDesktopBackend? _desktopBackend;
    private RemoteAccess.RemoteHostWatch? _remoteHosts;
    /// <summary>Null in the web host.</summary>
    private GoalCarrier? _goalCarrier;
    /// <summary>Null in the web host.</summary>
    private BacklogHostAssigner? _backlogAssigner;
    /// <summary>The web host's courier; null in the window, whose desktop backend has its own.</summary>
    private RemoteAccess.PhoneCourier? _phoneCourier;
    private SmHandler _smHandler = null!;

    /// <summary>
    /// The remote hosts the user already has, from where the desktop window gets its host rows: the hosts this
    /// computer's desktops run work on (the local daemon's <c>desktop.list</c>, the record the window restores and
    /// keys each process's host by), then recent connections, saved profiles and the hosts
    /// the window remembers to have desktops of their own (<see cref="RemoteAccess.RemoteHostWatch.SavedHosts"/>).
    /// The GUI's own store used to be the only source, and on a machine whose desktops moved to the daemon it named
    /// nothing remote: the web host then watched no host at all and said nothing about it. A desktop list that cannot
    /// be read leaves the other sources and is named in <c>unread</c>.
    /// </summary>
    private async Task<RemoteAccess.HostCandidates> SavedRemoteHostsAsync(CancellationToken ct)
    {
        IEnumerable<string> desktopUris = [];
        var unread = new List<string>();
        try
        {
            var desktops = await _desktopBackend!.ListLocalAsync().WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            desktopUris = RemoteAccess.RemoteHostWatch.RecordedHostUris(desktops).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[RemoteHostWatch] reading this computer's desktops failed: {ex.GetType().Name}");
            unread.Add(RemoteAccess.RemoteHostWatch.SourceDesktops);
        }
        return RemoteAccess.RemoteHostWatch.SavedHosts(
            desktopUris,
            _services.SessionStore.GetRecentHistory(50).Select(h => h.SourceUri),
            _services.SessionStore.GetAllConnectionProfiles(),
            unread,
            new RemoteAccess.RememberedHosts(_services.SessionStore).Uris());
    }
    private Secrets.SecretBroker? _secretBroker;
    private BeagleTerm.Secrets.WindowGrantKey? _windowGrants;
    private Secrets.SecretConsentService? _secretConsent;

    /// <summary>The local daemon's bridge: where the secrets vault is.</summary>
    private Task<ISessionBridge> VaultBridgeAsync(CancellationToken ct) =>
        _services.LocalBridgeManager.GetOrCreateBridgeAsync(new LocalTransportConfig(), ct);
    private ProcessHandler _processHandler = null!;
    private ScreenHandler? _screenHandler;
    private GivenMessageHandler? _givenHandler;
    private SavedScreensOnHosts? _savedScreensOnHosts;

    /// <summary>The user removed a paired device: takes back what it gave for hosts that are away. False: to be asked again.</summary>
    internal Task<bool> CancelGivenByAsync(string device, CancellationToken ct) => _givenHandler?.CancelDeviceAsync(device, ct) ?? Task.FromResult(false);
    private AgentChatHandler? _agentChatHandler;
    private AcpMessageHandler _acpHandler = null!;
    private PortForwardMessageHandler _portForwardHandler = null!;
    private ProcessWatchHandler _processWatchHandler = null!;
    private WorkspaceMessageHandler _workspaceHandler = null!;
    private WebDeviceMessageHandler? _webDevices;
    /// <summary>The session servers on other computers this window is attached to (the desktop window only).</summary>
    private RemoteAccess.HostBridges? _hostBridges;
}
