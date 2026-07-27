namespace BeagleTerm.PowerShell.ServiceMgmt;

/// <summary>
/// Running state of a system service
/// </summary>
public enum ServiceStatus
{
    Running,
    Stopped,
    Starting,
    Stopping,
    Degraded,
    Unknown,
}

/// <summary>
/// How a service is configured to start
/// </summary>
public enum ServiceStartType
{
    Automatic,
    Manual,
    Disabled,
    Unknown,
}

/// <summary>
/// The service manager backend
/// </summary>
public enum ServiceTarget
{
    Local,
    Systemd,
    Docker,
}

/// <summary>
/// Field to sort service listings by
/// </summary>
public enum ServiceSortField
{
    Name,
    Status,
    StartType,
    Memory,
    Cpu,
    Uptime,
}

/// <summary>
/// A service with its metadata and optional resource metrics
/// </summary>
public record ServiceEntry
{
    public required string Name { get; init; }
    public string? DisplayName { get; init; }
    public ServiceStatus Status { get; init; }
    public ServiceStartType StartType { get; init; }
    public ServiceTarget Target { get; init; }
    public int? Pid { get; init; }
    public TimeSpan? Uptime { get; init; }
    public long? MemoryBytes { get; init; }
    public double? CpuPercent { get; init; }
    public int[] Ports { get; init; } = [];
    public string? Description { get; init; }
    public string? User { get; init; }
    public string? ExecStart { get; init; }
    public int? RestartCount { get; init; }
    public string? HealthStatus { get; init; }
}

/// <summary>
/// A single log entry from a service's journal
/// </summary>
public record ServiceLogEntry
{
    public required DateTime Timestamp { get; init; }
    public required string Level { get; init; }
    public required string Message { get; init; }
    public string? Unit { get; init; }
}
