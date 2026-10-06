using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// Default implementation of <see cref="ITransportResolver"/> that delegates to
/// <see cref="TransportConfig.Parse"/> and resolves bridge managers for workspace/WSL transports.
/// </summary>
internal sealed class TransportResolver : ITransportResolver
{
    private readonly ISessionBridgeManager _workspaceManager;
    private readonly ISessionBridgeManager _wslManager;

    public TransportResolver(
        ISessionBridgeManager workspaceManager,
        ISessionBridgeManager wslManager)
    {
        _workspaceManager = workspaceManager;
        _wslManager = wslManager;
    }

    public bool TryParse(string? host, out TransportConfig? config)
    {
        try
        {
            config = TransportConfig.Parse(host);
            return true;
        }
        catch (ArgumentException)
        {
            config = null;
            return false;
        }
    }

    public ISessionBridgeManager? GetBridgeManager(TransportConfig? config)
    {
        return config switch
        {
            WorkspaceTransportConfig => _workspaceManager,
            WslTransportConfig => _wslManager,
            _ => null
        };
    }

    public bool IsRemoteDaemon(TransportConfig? config)
    {
        return config is WorkspaceTransportConfig or WslTransportConfig;
    }

    public bool TriggerReconnect(string connectionKey)
    {
        // Workspace manager has a dedicated TriggerReconnect that cancels the current
        // reconnect loop and starts a fresh one with reset backoff. True means it owns the
        // key and the reconnect is under way, so the caller must not acquire a bridge itself.
        if (_workspaceManager is WorkspaceConnectionManager wsCm && wsCm.TriggerReconnect(connectionKey))
            return true;

        // Not a workspace key (or none cached): WSL manager auto-reconnects on disconnect, so a
        // manual reconnect is a fresh GetOrCreateBridgeAsync. Cancel any in-progress bootstrap
        // first — it holds the per-key connect lock, and the retry would otherwise wait behind
        // it. Return false: the caller still has to ACQUIRE the bridge (see SmHandler); only a
        // manager that restarted the connection itself may report true.
        if (_wslManager is WslConnectionManager wslCm)
            wslCm.CancelConnect(connectionKey);

        return false;
    }

    public bool CancelConnect(string connectionKey)
    {
        var cancelled = false;

        if (_workspaceManager is WorkspaceConnectionManager wsCm)
            cancelled |= wsCm.CancelConnect(connectionKey);

        if (_wslManager is WslConnectionManager wslCm)
            cancelled |= wslCm.CancelConnect(connectionKey);

        return cancelled;
    }
}
