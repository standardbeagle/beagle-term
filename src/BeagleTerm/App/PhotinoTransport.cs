using Photino.NET;

namespace BeagleTerm.App;

/// <summary>
/// Message transport using Photino's native WebView bridge.
///
/// THREAD SAFETY: Send() is safe to call from any thread. WebView2 requires
/// all calls from the UI thread (STA model). Photino.Invoke() marshals the
/// call to the UI thread, preventing access violations from concurrent event
/// handlers (PTY output, process watcher, bridge notifications, etc.).
/// </summary>
public sealed class PhotinoTransport : IMessageTransport
{
    private readonly PhotinoWindow _window;

    public event Action<string>? MessageReceived;

    public PhotinoTransport(PhotinoWindow window)
    {
        _window = window;
        _window.RegisterWebMessageReceivedHandler(OnMessageReceived);
    }

    private void OnMessageReceived(object? sender, string message)
    {
        MessageReceived?.Invoke(message);
    }

    /// <summary>
    /// Send a message to the frontend via Photino's native bridge.
    /// Thread-safe: marshals to the UI thread via Invoke() because WebView2
    /// requires all calls from the STA UI thread. Without this, concurrent
    /// event handlers calling SendWebMessage from thread pool threads would
    /// cause access violations or silent data corruption.
    /// </summary>
    public void Send(string message)
    {
        _window.Invoke(() => _window.SendWebMessage(message));
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Photino transport is already started when window is created
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        return Task.CompletedTask;
    }
}
