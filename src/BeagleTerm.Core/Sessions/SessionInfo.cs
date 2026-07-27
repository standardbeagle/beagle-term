namespace BeagleTerm.Sessions;

/// <summary>
/// Lifecycle state of a persistent session.
/// </summary>
public enum SessionState
{
    Running,
    Detached,
    Exited,
    Unreachable
}

/// <summary>
/// Metadata for a persistent terminal session, stored in the session registry.
/// </summary>
public sealed record SessionInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Cwd { get; init; }
    public string Host { get; init; } = "local";
    public string TransportKind { get; init; } = "local";
    public int Pid { get; init; } = -1;
    public SessionState State { get; set; } = SessionState.Detached;
    public DateTime Created { get; init; } = DateTime.UtcNow;
    public DateTime LastAttached { get; set; } = DateTime.UtcNow;
}
