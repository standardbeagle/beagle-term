namespace BeagleTerm.Store;

/// <summary>
/// A saved connection configuration (SSH, WSL, Docker, local).
/// </summary>
public sealed record ConnectionProfile
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string TransportKind { get; init; }
    public string? Hostname { get; init; }
    public int Port { get; init; } = 22;
    public string? Username { get; init; }
    public string? Distro { get; init; }
    public string? Container { get; init; }
    public string? AuthMethod { get; init; }
    public string? IdentityFiles { get; init; }
    public string? SshConfigHost { get; init; }
    public string? Color { get; init; }
    public string? Icon { get; init; }
    public int SortOrder { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// A persistent desktop layout (tab arrangement).
/// </summary>
public sealed record Desktop
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int SortOrder { get; init; }
    public bool IsActive { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// A process within a desktop.
/// </summary>
public sealed record DesktopProcess
{
    public required string Id { get; init; }
    public required string DesktopId { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public string? Command { get; init; }
    public string? ConnectionProfileId { get; init; }
    public string? SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public string? Cwd { get; init; }
    public string State { get; init; } = "running";
    public int? Pid { get; init; }
    public bool IsForeground { get; init; }
    public int SortOrder { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>
/// Links a live PTY session to the desktop that displays it.
///
/// A PTY started from the command line renders inline inside an execution block
/// rather than as a desktop process, so <see cref="DesktopProcess"/> never recorded
/// it. Without this link a reload had no way to know which desktop owned a surviving
/// server-side session, and dropped the tile instead of reattaching.
/// </summary>
public sealed record DesktopPtySession
{
    public required string SessionId { get; init; }
    public required string DesktopId { get; init; }
    /// <summary>The desktop process whose execution stream hosts this PTY, when known.</summary>
    public string? OwnerProcessId { get; init; }
    public required string Command { get; init; }
    public string? SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>
/// A persisted PTY session record for restore-on-restart.
/// </summary>
public sealed record PtySessionRecord
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required string Cwd { get; init; }
    public string Host { get; init; } = "local";
    public string TransportKind { get; init; } = "local";
    public int Pid { get; init; } = -1;
    public string State { get; init; } = "detached";
    public DateTime CreatedAt { get; init; }
    public DateTime LastAttachedAt { get; init; }
}

/// <summary>
/// A connection history entry for reconnect suggestions.
/// </summary>
public sealed record ConnectionHistoryEntry
{
    public long Id { get; init; }
    public string? ConnectionProfileId { get; init; }
    public required string SourceKind { get; init; }
    public string? SourceUri { get; init; }
    public string? Cwd { get; init; }
    public string? Command { get; init; }
    public DateTime UsedAt { get; init; }
}
