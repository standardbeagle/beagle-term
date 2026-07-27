namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Reports a named stage during workspace/WSL connection setup.
/// Sent to the frontend as <c>workspace:progress</c> messages so the user
/// can see exactly where the connection is (SSH handshake, deploy, daemon start, etc.).
/// </summary>
public record ConnectionProgress(string Stage, string Message);

/// <summary>
/// Like <see cref="Progress{T}"/> but invokes the callback synchronously on the
/// calling thread instead of posting to <see cref="System.Threading.SynchronizationContext"/>.
/// This ensures progress messages are sent immediately, not deferred.
/// </summary>
internal sealed class SyncProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public SyncProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
