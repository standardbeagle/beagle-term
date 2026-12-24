namespace BeagleTerm.App;

/// <summary>
/// What kind of GUI backend a <see cref="MessageRouter"/> is. The default is the desktop window. The
/// web host (<c>beagle-web</c>, src/BeagleTerm.Web, which <c>BeagleTerm --serve</c> launches) is a second backend on the same instance
/// and must not take what belongs to the window.
/// </summary>
public sealed record MessageRouterOptions
{
    /// <summary>The desktop window's router.</summary>
    public static MessageRouterOptions DesktopWindow { get; } = new();

    /// <summary>The installed app's own window (<see cref="AppHost"/>). It signs on Windows only in this version.</summary>
    public static MessageRouterOptions ForAppHost(bool isWindows) => DesktopWindow with { ResumesWebHost = true, SignsWindowGrants = isWindows };

    /// <summary>
    /// Whether this router owns the GUI control socket (bctl's <c>BEAGLE_CONTROL_SOCKET</c>). Only the
    /// window does: starting one unlinks and rebinds the per-instance socket path, and disposing one deletes
    /// that path and the discovery file — either would take bctl away from the running window. With this
    /// false no <c>ControlSocket</c> is created at all, so nothing can bind, unlink or delete it.
    /// </summary>
    public bool ControlSocket { get; init; } = true;

    /// <summary>
    /// Whether this backend declares itself a REMOTE window to every session server (<c>remote: true</c>
    /// beside <c>window: true</c>, <see cref="WindowDeclaration"/>).
    /// </summary>
    public bool RemoteWindow { get; init; }

    /// <summary>
    /// Whether this (remote-window) backend watches the user's saved WSL/SSH hosts and attaches to each one's
    /// running daemon for its devices (<see cref="RemoteAccess.RemoteHostWatch"/>). Only the web host does, and
    /// only after restricting the process's remote bridge managers to <c>RemoteConnectPolicy.AttachOnly</c>;
    /// the watch refuses any manager that is not.
    /// </summary>
    public bool RemoteHosts { get; init; }

    /// <summary>
    /// Whether this router owns the app's update service (<see cref="Updates.AppUpdates"/>: the schedule that
    /// checks the feed, downloads, and applies an update by stopping the local daemon). Only the window does.
    /// The web host is not a Velopack-installed app (<c>VelopackApp.Build().Run()</c> runs in the GUI's
    /// <c>Main</c> only), so building the service there threw at startup, and it must never stop the daemon
    /// for an update anyway. With this false no <c>UpdateHandler</c> exists and <c>AppUpdates.Service</c> is
    /// never touched.
    /// </summary>
    public bool AppUpdates { get; init; } = true;

    /// <summary>
    /// Whether this backend may START the local session server when none is running. The window always may: its
    /// session is the user's desktop session by definition. The web host may only where a daemon it starts is one the
    /// window can use — the user's interactive session, not elevated (<c>LocalDaemonPlacement</c>); elsewhere it only
    /// attaches, retrying until the window's daemon appears, and its pages say it is waiting for BeagleTerm. An install
    /// over ssh once started the web host in session 0, elevated, and the daemon it started there locked the window out.
    /// </summary>
    public bool StartsLocalDaemon { get; init; } = true;

    /// <summary>
    /// Whether this router starts again the web host add-on an install or an update stopped (<c>WebHostRestart</c>),
    /// once its local session server is up — never before, so the add-on attaches to the window's daemon instead of
    /// racing it. Only the desktop window does (<c>AppHost</c>).
    /// </summary>
    public bool ResumesWebHost { get; init; }

    /// <summary>
    /// Whether this router serves usage statistics and feedback (<see cref="Telemetry.AppTelemetry"/>): the
    /// consent card, Settings, and the one process that sends. Only the desktop window: the web host is a
    /// second backend of the same instance, and two senders would count every day twice.
    /// </summary>
    public bool Telemetry { get; init; } = true;

    /// <summary>
    /// Whether this backend signs what the user clicks (<see cref="BeagleTerm.Secrets.WindowGrantKey"/>), which lets a start-now
    /// pass a protected waiter. Only the desktop window does, and on Windows only in this version.
    /// </summary>
    public bool SignsWindowGrants { get; init; }

    /// <summary>Which inbound message types the dispatcher runs (<see cref="MessageGate"/>). Every type, by default.</summary>
    public MessageGate Gate { get; init; } = MessageGate.AllowAll;
}
