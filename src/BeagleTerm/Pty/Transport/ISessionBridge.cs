using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Abstraction over a JSON-RPC channel to a remote workspace/session server.
/// Implemented by both SSH-based WorkspaceConnection and Process-based WslConnection.
/// </summary>
public interface ISessionBridge : IDisposable
{
    /// <summary>Display identifier for the connection (e.g., "user@host", "WSL:Ubuntu").</summary>
    string Host { get; }

    /// <summary>
    /// The id the daemon assigned to this connection's <c>ServerClient</c>, learned from the
    /// <c>health</c> reply; null until the first health round trip. A session holder is recorded
    /// under this id, so it is what an owner names in <c>takeover</c> when it re-attaches its own
    /// session from a replacement bridge after the old one died.
    /// </summary>
    string? ClientId => null;

    /// <summary>Sends a JSON-RPC request and waits for the response.</summary>
    Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default);

    /// <summary>Sends a JSON-RPC notification (fire-and-forget).</summary>
    Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default);

    /// <summary>Fired when a notification arrives from the session server.</summary>
    event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;

    /// <summary>Fired when the bridge connection is lost.</summary>
    event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
}

/// <summary>
/// Manages shared connections to session servers. One connection per host/distro key.
/// </summary>
public interface ISessionBridgeManager
{
    /// <summary>Gets or creates a bridge for the given config.</summary>
    Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default,
        IProgress<ConnectionProgress>? progress = null);

    /// <summary>Removes and disposes the bridge for the given config.</summary>
    void RemoveBridge(TransportConfig config);

    /// <summary>Fired when a connection is re-established after a drop.</summary>
    event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected;

    /// <summary>Fired when all reconnect attempts are exhausted.</summary>
    event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed;
}

/// <summary>Event args for bridge reconnection.</summary>
public sealed class SessionBridgeReconnectedEventArgs : EventArgs
{
    public string Key { get; }
    public ISessionBridge NewBridge { get; }

    public SessionBridgeReconnectedEventArgs(string key, ISessionBridge newBridge)
    {
        Key = key;
        NewBridge = newBridge;
    }
}

/// <summary>Event args for bridge reconnection failure.</summary>
public sealed class SessionBridgeReconnectFailedEventArgs : EventArgs
{
    public string Key { get; }
    public Exception LastException { get; }

    public SessionBridgeReconnectFailedEventArgs(string key, Exception lastException)
    {
        Key = key;
        LastException = lastException;
    }
}
