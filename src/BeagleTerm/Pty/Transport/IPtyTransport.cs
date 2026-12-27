namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Abstraction over different PTY transport mechanisms (local, SSH, Docker, WSL).
/// Each transport provides stream-based I/O and lifecycle management.
/// </summary>
public interface IPtyTransport : IDisposable
{
    /// <summary>Process ID of the remote or local shell, or -1 if unavailable.</summary>
    int Pid { get; }

    /// <summary>Readable stream of PTY output.</summary>
    Stream ReaderStream { get; }

    /// <summary>
    /// The output ends by itself once the program has ended, so all of it can be read however much there is. False for a
    /// terminal of this machine, which the program's children may go on writing to (<c>PtyHost.ExitDrain</c>).
    /// </summary>
    bool OutputEndsWithProgram => false;

    /// <summary>Writable stream for PTY input.</summary>
    Stream WriterStream { get; }

    /// <summary>Transport kind identifier: "local", "ssh", "docker", "wsl".</summary>
    string TransportKind { get; }

    /// <summary>Display label (e.g., "local", "user@host", "container-name", "Ubuntu").</summary>
    string Host { get; }

    /// <summary>Fired when the remote process exits with an exit code.</summary>
    event EventHandler<int>? ProcessExited;

    /// <summary>Fired when the transport connection is lost unexpectedly.</summary>
    event EventHandler<TransportDisconnectedEventArgs>? Disconnected;

    /// <summary>Start the transport and open the PTY channel.</summary>
    Task StartAsync(TransportStartOptions options, CancellationToken ct = default);

    /// <summary>Resize the remote PTY window.</summary>
    void Resize(int cols, int rows);

    /// <summary>Kill the remote process.</summary>
    void Kill();

    /// <summary>Wait for the remote process to exit.</summary>
    bool WaitForExit(int timeoutMs);
}

/// <summary>Event args for transport disconnection.</summary>
public sealed class TransportDisconnectedEventArgs : EventArgs
{
    public string Reason { get; }
    public Exception? Exception { get; }

    /// <summary>
    /// The transport attaches again by itself and goes on with the same output stream, so whoever reads it keeps reading.
    /// If it can't, <see cref="ISessionVerifyingTransport.SessionUnverified"/> says so.
    /// </summary>
    public bool ComesBack { get; init; }

    public TransportDisconnectedEventArgs(string reason, Exception? exception = null)
    {
        Reason = reason;
        Exception = exception;
    }
}
