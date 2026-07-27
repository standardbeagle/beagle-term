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
        // reconnect loop and starts a fresh one with reset backoff.
        if (_workspaceManager is WorkspaceConnectionManager wsCm)
            return wsCm.TriggerReconnect(connectionKey);

        // WSL manager auto-reconnects on disconnect; for a manual reconnect we
        // delegate to GetOrCreateBridgeAsync via the WslConnectionManager directly.
        if (_wslManager is WslConnectionManager wslCm)
        {
            // Cancel any in-progress bootstrap so GetOrCreateBridgeAsync can start fresh.
            wslCm.CancelConnect(connectionKey);
            return true;
        }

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
