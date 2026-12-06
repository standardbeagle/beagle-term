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

    /// <summary>
    /// Whether this router owns the GUI control socket (beaglectl's <c>BEAGLE_CONTROL_SOCKET</c>). Only the
    /// window does: starting one unlinks and rebinds the per-instance socket path, and disposing one deletes
    /// that path and the discovery file — either would take beaglectl away from the running window. With this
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

    /// <summary>Which inbound message types the dispatcher runs (<see cref="MessageGate"/>). Every type, by default.</summary>
    public MessageGate Gate { get; init; } = MessageGate.AllowAll;
}
