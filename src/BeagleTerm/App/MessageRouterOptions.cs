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

    /// <summary>Which inbound message types the dispatcher runs (<see cref="MessageGate"/>). Every type, by default.</summary>
    public MessageGate Gate { get; init; } = MessageGate.AllowAll;
}
