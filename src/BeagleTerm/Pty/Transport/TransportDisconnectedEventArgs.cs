namespace BeagleTerm.Pty.Transport;

/// <summary>Event args for transport disconnection.</summary>
public sealed class TransportDisconnectedEventArgs : EventArgs
{
    public string Reason { get; }
    public Exception? Exception { get; }

    public TransportDisconnectedEventArgs(string reason, Exception? exception = null)
    {
        Reason = reason;
        Exception = exception;
    }
}
