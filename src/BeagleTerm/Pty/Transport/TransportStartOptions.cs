namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Transport-neutral options for starting a PTY session.
/// </summary>
public sealed record TransportStartOptions
{
    public required string Command { get; init; }
    public string[] Args { get; init; } = [];
    public string? Cwd { get; init; }
    public int Cols { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public Dictionary<string, string> Environment { get; init; } = new();

    /// <summary>
    /// When set, the transport should attach to an existing remote session
    /// instead of creating a new one. Only meaningful for remote transports.
    /// </summary>
    public string? RemoteSessionId { get; init; }
}
