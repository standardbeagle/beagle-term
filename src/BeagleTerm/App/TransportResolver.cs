using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App;

/// <summary>
/// Default implementation of <see cref="ITransportResolver"/> that delegates to
/// <see cref="TransportConfig.Parse"/> and resolves bridge managers for workspace/WSL transports.
///
/// <para>
/// The by-key controls address the managers as a SET. A connection key belongs to at most one
/// manager, and a manager that does not own a key does nothing with it
/// (<see cref="ISessionBridgeManager"/>), so nothing here needs to know which transport a key is
/// on. This class used to downcast each manager to its concrete type to reach
/// <c>TriggerReconnect</c> / <c>CancelConnect</c>, which is what made a third transport a change
/// to every method below.
/// </para>
/// </summary>
internal sealed class TransportResolver : ITransportResolver
{
    private readonly BridgeManagerSet _bridges;
    private readonly IReadOnlyList<ISessionBridgeManager> _managers;

    public TransportResolver(
        ISessionBridgeManager workspaceManager,
        ISessionBridgeManager wslManager)
        : this(new BridgeManagerSet(workspaceManager, wslManager))
    {
    }

    public TransportResolver(BridgeManagerSet bridges)
    {
        _bridges = bridges;
        // All of them, this computer's included: "Start it again" and Reconnect on a local tab name its key here, and with
        // only the remote managers asked the press reached nobody. A control it does not have it ignores.
        _managers = bridges.All;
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
        => _bridges.RemoteManagerFor(config);

    public bool IsRemoteDaemon(TransportConfig? config) => GetBridgeManager(config) is not null;

    // local:// is served by the local daemon too, but it is not a host a tab is opened ON (a local
    // tab is createSession): it stays refused here, as before.
    public ISessionBridgeManager? GetServingManager(TransportConfig? config)
        => config is LocalTransportConfig ? null : _bridges.ManagerFor(config);

    public bool TriggerReconnect(string connectionKey)
    {
        // The first manager to say it restarted the connection owns the key, and the caller must
        // not acquire a bridge itself. A manager with no reconnect loop of its own (WSL) answers
        // false after cancelling any in-progress bootstrap — it holds the per-key connect lock,
        // and the caller's fresh GetOrCreateBridgeAsync would otherwise wait behind it.
        foreach (var manager in _managers)
        {
            if (manager.TriggerReconnect(connectionKey)) return true;
        }
        return false;
    }

    public bool ReplaceOlderServer(string connectionKey, ServerReplaceMode mode = ServerReplaceMode.Warned)
    {
        foreach (var manager in _managers)
        {
            if (manager.ReplaceOlderServer(connectionKey, mode)) return true;
        }
        return false;
    }

    public bool CancelPendingReplace(string connectionKey, string? planId = null)
    {
        var cancelled = false;
        foreach (var manager in _managers) cancelled |= manager.CancelPendingReplace(connectionKey, planId);
        return cancelled;
    }

    public async Task<System.Text.Json.JsonElement?> PreviewReplaceAsync(string connectionKey, CancellationToken ct)
    {
        foreach (var manager in _managers)
        {
            if (await manager.PreviewReplaceAsync(connectionKey, ct).ConfigureAwait(false) is { } preview) return preview;
        }
        return null;
    }

    public bool CancelConnect(string connectionKey)
    {
        var cancelled = false;
        foreach (var manager in _managers)
            cancelled |= manager.CancelConnect(connectionKey);
        return cancelled;
    }

    public bool SetInstallAllowed(string connectionKey, bool allowed)
    {
        var known = false;
        foreach (var manager in _managers) known |= manager.SetInstallAllowed(connectionKey, allowed);
        return known;
    }

    public IReadOnlyList<string>? PlainTerminal(string connectionKey)
    {
        foreach (var manager in _managers)
            if (manager.PlainTerminal(connectionKey) is { } terminal) return terminal;
        return null;
    }

    public void CancelReconnect(string connectionKey)
    {
        foreach (var manager in _managers)
            manager.CancelReconnect(connectionKey);
    }

    public void Disconnect(string connectionKey, string? disconnectId = null)
    {
        foreach (var manager in _managers)
            manager.Disconnect(connectionKey, disconnectId);
    }

    public IReadOnlyDictionary<string, string> DisconnectedByUser
    {
        get
        {
            var all = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var manager in _managers)
                foreach (var (key, id) in manager.DisconnectedByUser)
                    all[key] = id;
            return all;
        }
    }

    public IReadOnlyDictionary<string, BeagleTerm.Utilities.EarlyBuildMark> EarlyBuilds
    {
        get
        {
            var all = new Dictionary<string, BeagleTerm.Utilities.EarlyBuildMark>(StringComparer.Ordinal);
            foreach (var manager in _managers)
                foreach (var (key, mark) in manager.EarlyBuilds)
                    all[key] = mark;
            return all;
        }
    }

    public bool ConnectAgain(string connectionKey)
    {
        foreach (var manager in _managers)
            if (manager.ConnectAgain(connectionKey)) return true;
        return false;
    }
}
