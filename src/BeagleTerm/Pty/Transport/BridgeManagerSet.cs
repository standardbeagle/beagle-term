namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The bridge managers a process connects through, and the one answer to "which of them serves
/// this config".
///
/// <para>
/// That answer was a <c>config switch</c> in three places — <c>TransportResolver</c>,
/// <c>SessionContextManager</c> and <c>SessionManagerBridgeResolver</c> — and they disagreed on
/// the case that matters: a config with NO session server (raw <c>ssh://</c>, <c>docker://</c>)
/// was null in one and the SSH manager in another, so the second would have opened a
/// session-server connection for a transport that has none.
/// </para>
/// </summary>
public sealed class BridgeManagerSet
{
    private readonly ISessionBridgeManager _workspace;
    private readonly ISessionBridgeManager _wsl;
    private readonly ISessionBridgeManager? _local;

    public BridgeManagerSet(
        ISessionBridgeManager workspace, ISessionBridgeManager wsl, ISessionBridgeManager? local = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _wsl = wsl ?? throw new ArgumentNullException(nameof(wsl));
        _local = local;
        All = local is null ? [workspace, wsl] : [workspace, wsl, local];
        Remote = [workspace, wsl];
    }

    /// <summary>Every manager, the local one included when this process has it.</summary>
    public IReadOnlyList<ISessionBridgeManager> All { get; }

    /// <summary>The managers whose session server is on another host.</summary>
    public IReadOnlyList<ISessionBridgeManager> Remote { get; }

    /// <summary>
    /// The manager that serves <paramref name="config"/>, or null when nothing does: a transport
    /// with no session server, or a local config in a process that has no local bridge.
    /// </summary>
    public ISessionBridgeManager? ManagerFor(TransportConfig? config) => config switch
    {
        // A config the local daemon serves itself (local://, and psremote://, whose remote runspace
        // the local daemon opens and owns) rides the local bridge.
        { ServedByLocalDaemon: true } => _local,
        WslTransportConfig => _wsl,
        WorkspaceTransportConfig => _workspace,
        _ => null,
    };

    /// <summary>
    /// As <see cref="ManagerFor"/>, for a config on another host only: null for a local config.
    /// </summary>
    public ISessionBridgeManager? RemoteManagerFor(TransportConfig? config)
        => config is null or { ServedByLocalDaemon: true } ? null : ManagerFor(config);
}
