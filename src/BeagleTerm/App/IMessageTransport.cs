namespace BeagleTerm.App;

/// <summary>
/// Abstraction for message transport between frontend and backend.
/// Implemented by Photino (native) and WebSocket (dev mode).
/// </summary>
public interface IMessageTransport
{
    /// <summary>
    /// Send a message to the frontend. Implementations MUST be thread-safe —
    /// this method is called concurrently from 30+ event handlers on arbitrary
    /// thread pool threads (PTY output, process watcher, bridge notifications,
    /// session events, etc.). WebSocket-based transports must serialize sends
    /// because the CLR WebSocket API allows at most one outstanding SendAsync.
    /// </summary>
    void Send(string message);

    /// <summary>
    /// Event raised when a message is received from the frontend.
    /// </summary>
    event Action<string>? MessageReceived;

    /// <summary>
    /// Start the transport (e.g., start listening for connections).
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stop the transport.
    /// </summary>
    Task StopAsync();
}
