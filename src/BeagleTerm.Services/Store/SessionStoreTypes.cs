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
/// Links a live session to the desktop that displays it — an inline PTY, or an agent chat.
///
/// Neither is a <see cref="DesktopProcess"/>: a PTY started from the command line renders inline
/// inside an execution block, and an agent chat renders as an overlay. Without this link a reload
/// had no way to know which desktop owned a surviving server-side session, and dropped the tile
/// instead of reattaching.
///
/// <para>
/// Agent chats share the table rather than getting their own because they need exactly the same
/// four facts — which desktop, which owning process, which host, and what it was started as — and
/// the restore path that reads them is the same walk over one desktop's attachments.
/// <see cref="Kind"/> is what keeps the two from being restored down each other's path.
/// </para>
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

    /// <summary>
    /// What kind of session this row names: <c>pty</c> (the original and the default, so every
    /// pre-existing row keeps its meaning), or an agent surface — <c>acp</c>, <c>copilot</c>.
    /// Restore dispatches on it; a row of the wrong kind sent down the PTY path would be looked
    /// up in the process id-space, not found, and silently forgotten.
    /// </summary>
    public string Kind { get; init; } = "pty";

    /// <summary>
    /// The daemon instance that owned this session when it was recorded, or null for rows written
    /// before daemons reported one.
    ///
    /// <para>
    /// This is what lets restore tell two very different situations apart. A recorded session that
    /// is not in the live list either exited on its own while the GUI was away — forget it, or
    /// dead tiles pile up forever — or is a casualty of the daemon restarting, which took every
    /// session with it. Same observation, opposite correct response. Without this the second case
    /// was treated as the first, so a restart silently DELETED every linkage row and the desktop's
    /// contents eroded to nothing across restarts.
    /// </para>
    /// </summary>
    public string? DaemonInstanceId { get; init; }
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
