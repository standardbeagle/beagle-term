namespace BeagleTerm.Sessions;

/// <summary>
/// Metadata for a desktop with multiple processes, stored in the desktop registry.
/// </summary>
public sealed record DesktopInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public List<DesktopProcessInfo> Processes { get; init; } = [];
    public string? ForegroundProcessId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Process info nested within a desktop.
/// </summary>
public sealed record DesktopProcessInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Type { get; init; } // "powershell" | "pty"
    public required string SourceKind { get; init; } // "local" | "ssh" | "workspace" | "wsl" | "docker"
    public string? SourceUri { get; init; }
    public string? SourceHostname { get; init; }
    public string? Cwd { get; init; }
    public required string State { get; init; } // "running" | "backgrounded" | "suspended" | "detached" | "exited"
    public int Pid { get; init; } = -1;
}
