namespace BeagleTerm.PowerShell.Process;

/// <summary>
/// Running state of a process
/// </summary>
public enum ProcessStatus
{
    Running,
    Sleeping,
    Stopped,
    Zombie,
    Idle,
    Unknown,
}

/// <summary>
/// Field to sort process listings by
/// </summary>
public enum ProcessSortField
{
    Name,
    Cpu,
    Memory,
    Threads,
    Handles,
    StartTime,
    Id,
}

/// <summary>
/// CPU, memory, I/O, and handle metrics for a single process
/// </summary>
public record ProcessResource
{
    public double CpuPercent { get; init; }
    public TimeSpan CpuTime { get; init; }
    public TimeSpan CpuUserTime { get; init; }
    public TimeSpan CpuKernelTime { get; init; }
    public long MemoryResident { get; init; }
    public long MemoryVirtual { get; init; }
    public long MemoryPrivate { get; init; }
    public double MemoryPercent { get; init; }
    public long IoReadBytes { get; init; }
    public long IoWriteBytes { get; init; }
    public int HandleCount { get; init; }
    public int ThreadCount { get; init; }
}

/// <summary>
/// Thread information within a process (named to avoid System.Diagnostics.ProcessThread conflict)
/// </summary>
public record ProcessThreadInfo
{
    public required int Id { get; init; }
    public string? Name { get; init; }
    public required string State { get; init; }
    public double CpuPercent { get; init; }
    public TimeSpan CpuTime { get; init; }
    public int Priority { get; init; }
    public string? WaitReason { get; init; }
}

/// <summary>
/// A network connection owned by a process
/// </summary>
public record ProcessConnection
{
    public required string Protocol { get; init; }
    public required string LocalAddress { get; init; }
    public int LocalPort { get; init; }
    public string? RemoteAddress { get; init; }
    public int? RemotePort { get; init; }
    public required string State { get; init; }
}

/// <summary>
/// A process with its metadata, resource usage, optional threads, and connections
/// </summary>
public record ProcessEntry
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public string? CommandLine { get; init; }
    public string? ExecutablePath { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }
    public ProcessStatus Status { get; init; }
    public DateTime? StartTime { get; init; }
    public TimeSpan? Uptime { get; init; }
    public int? Priority { get; init; }
    public int? ParentId { get; init; }
    public List<ProcessEntry>? Children { get; init; }
    public int TreeDepth { get; init; }
    public int? SessionId { get; init; }
    public ProcessResource Resource { get; init; } = new();
    public List<ProcessThreadInfo>? Threads { get; init; }
    public List<ProcessConnection>? Connections { get; init; }
}
