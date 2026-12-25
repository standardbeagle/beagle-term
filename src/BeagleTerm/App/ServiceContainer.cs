using BeagleTerm.Layout;
using BeagleTerm.Notifications;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty;
using BeagleTerm.Pty.Transport;
using BeagleTerm.App.Handlers;
using BeagleTerm.Store;
using BeagleTerm.Terminal;

namespace BeagleTerm.App;

/// <summary>
/// Creates and owns all service instances. Provides them to handlers
/// and other components via exposed properties.
/// </summary>
internal sealed class ServiceContainer : IDisposable
{
    private readonly SessionManager _sessionManager;
    private readonly LocalSessionBridgeManager _localBridgeManager;
    private readonly bool _ownsSessionStore;
    private bool _disposed;

    /// <param name="sessionStore">
    /// The store to use. Defaults to this instance's real database. Tests MUST pass a temporary
    /// one: two of them did not, and every gate run therefore opened the developer's live
    /// database and migrated it — invisible until a migration first dropped a table.
    /// </param>
    /// <param name="controlSocket">
    /// Whether to create the GUI control socket. Only the desktop window's backend does
    /// (<see cref="MessageRouterOptions.ControlSocket"/>): even an unstarted one deletes the per-instance
    /// socket path and discovery file when it is disposed.
    /// </param>
    /// <param name="localDaemonAttachOnly">
    /// Never start the local daemon, only attach to a running one (<see cref="MessageRouterOptions.StartsLocalDaemon"/>).
    /// </param>
    public ServiceContainer(SessionManager sessionManager, SessionStore? sessionStore = null, bool controlSocket = true,
        bool localDaemonAttachOnly = false, BeagleTerm.Utilities.PathSettings? paths = null)
    {
        _sessionManager = sessionManager;
        _localBridgeManager = new LocalSessionBridgeManager { AttachOnly = localDaemonAttachOnly };
        BackgroundManager = new BackgroundProcessManager();
        PtySessionManager = new PtySessionManager();
        AcpService = new Acp.AcpService(msg => DiagnosticLog.Log(msg));
        NotificationService = new NotificationService(BackgroundManager, PtySessionManager, sessionManager.JobManager);
        PluginService = new PluginService();
        PluginService.ScanPlugins();
        TerminalSocketClient.Log ??= msg => DiagnosticLog.Log(msg);
        // The control socket and its discovery file follow `paths` (the process's settings when null; a test's own).
        ControlSocket = controlSocket ? new ControlSocket(paths) : null;
        SessionStore = sessionStore ?? OpenOwnStore();
        // Only a store this container created is a store it may dispose.
        _ownsSessionStore = sessionStore is null;
        // The engine registers built-in rules with their shipped defaults; the user's persisted
        // enable/disable overrides are applied on top, so a rule silenced last session stays
        // silenced this one.
        Handlers.WatchRuleHandler.ApplyPersistedRuleStates(
            NotificationService.WatchRuleEngine, SessionStore);
        // The composition root's one list of transports. Everything else is handed the set.
        Bridges = new BridgeManagerSet(
            WorkspaceConnectionManager.Default, WslConnectionManager.Default, _localBridgeManager);
        SessionContextManager = new SessionContextManager(Bridges, _localBridgeManager);
        ConnectionProfileService = new ConnectionProfileService(SessionStore);
        ViewFileServer = new();
        MediaServer = new MediaServer(ViewFileServer, SessionContextManager);
        LayoutService = new LayoutService(SessionStore, msg => DiagnosticLog.Log(msg));
    }

    private StoreCopyTimer? _storeCopies;

    private SessionStore OpenOwnStore()
    {
        var path = Utilities.BeagleTermPaths.SessionDatabasePath;
        var (store, recovered) = WindowStore.Open(path);
        if (recovered is not null) NotificationService.TellFirstPage(WindowStore.Replaced(recovered, DateTimeOffset.Now), recovered.Told);
        _storeCopies = new StoreCopyTimer(path, WindowStore.Log, () => NotificationService.Announce(WindowStore.Damaged(path)));
        return store;
    }

    public BackgroundProcessManager BackgroundManager { get; }
    public PtySessionManager PtySessionManager { get; }
    public Acp.AcpService AcpService { get; }
    public NotificationService NotificationService { get; }
    public PluginService PluginService { get; }
    /// <summary>The GUI control socket; null for a backend that must not own it (the web host).</summary>
    public ControlSocket? ControlSocket { get; }
    public SessionStore SessionStore { get; }
    public SessionContextManager SessionContextManager { get; }
    public ConnectionProfileService ConnectionProfileService { get; }
    public ViewFileServer ViewFileServer { get; }
    public MediaServer MediaServer { get; }
    public LayoutService LayoutService { get; }
    public LocalSessionBridgeManager LocalBridgeManager => _localBridgeManager;

    /// <summary>The bridge managers this process connects through, and which serves a config.</summary>
    public BridgeManagerSet Bridges { get; }

    /// <summary>
    /// Every bridge manager this process connects through: code that treats them alike (state
    /// forwarding, the replacement confirmer) iterates it instead of naming each manager.
    /// </summary>
    public IReadOnlyList<ISessionBridgeManager> BridgeManagers => Bridges.All;
    public SessionManager SessionManager => _sessionManager;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        PtySessionManager.DetachAllSessions();

        try
        {
            var sessionsToSave = PtySessionManager.ListSessions()
                .Select(s => s.ToSessionInfo())
                .ToList();
            if (sessionsToSave.Count > 0)
            {
                foreach (var s in sessionsToSave)
                {
                    SessionStore.UpsertPtySession(new Store.PtySessionRecord
                    {
                        Id = s.Id,
                        Name = s.Name,
                        Command = s.Command,
                        Cwd = s.Cwd,
                        Host = s.Host,
                        TransportKind = s.TransportKind,
                        Pid = s.Pid,
                        State = s.State.ToString().ToLowerInvariant(),
                        CreatedAt = s.Created,
                        LastAttachedAt = s.LastAttached,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Failed to save sessions on shutdown: {ex.Message}");
        }

        PtySessionManager.Dispose();
        AcpService.DisposeAsync().AsTask().GetAwaiter().GetResult();
        NotificationService.Dispose();
        MediaServer.Dispose();
        SessionContextManager.Dispose();
        _localBridgeManager.Dispose();
        // An injected store belongs to the caller — disposing it would close a connection the
        // test still needs, and in production there is only ever one owner anyway.
        _storeCopies?.Dispose();
        if (_ownsSessionStore) SessionStore.Dispose();
    }
}
