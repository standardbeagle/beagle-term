using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods exposed by the process-info capability.</summary>
public static class ProcessInfoCapabilityMethods
{
    /// <summary>One reading of a set of processes on the host the daemon runs on.</summary>
    public const string Sample = "procinfo.sample";

    /// <summary>
    /// The directory a Claude Code conversation was started in, read from the conversation's own
    /// file on this host (<c>~/.claude/projects/&lt;dir&gt;/&lt;id&gt;.jsonl</c>). What a restart of a
    /// lost terminal runs in when its record predates recorded start directories.
    /// </summary>
    public const string ClaudeSessionCwd = "procinfo.claudeSessionCwd";

    /// <summary>
    /// What the daemon's host is using: busy cores and memory against its capacity, its busiest processes,
    /// and its containers (docker or podman) with each one's limit, or none. Measured on that host.
    /// </summary>
    public const string Host = "procinfo.host";
}

/// <summary>Request for <c>procinfo.host</c>.</summary>
/// <param name="Containers">Whether to read the host's containers (a <c>stats</c> call costs ~2s; cached briefly).</param>
public sealed record HostResourcesRequest(
    [property: JsonPropertyName("containers")] bool Containers = true);

/// <summary>
/// Response to <c>procinfo.host</c>: one reading of the host the daemon runs on. Figures it could not
/// read are null — never zero. <see cref="CpuCores"/> is busy cores over a short window (0..<see cref="LogicalCores"/>);
/// <see cref="MemUsedMb"/> is memory in use (total less available). <see cref="Wsl"/> names the distro when
/// the host is a WSL VM, whose figures are the VM's. <see cref="Containers"/> is null when the host has no
/// container runtime this daemon can use (none installed, or no access) — not an error.
/// </summary>
public sealed record HostResourcesResponse(
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("wsl")] string? Wsl,
    [property: JsonPropertyName("logicalCores")] int LogicalCores,
    [property: JsonPropertyName("memTotalMb")] long? MemTotalMb,
    [property: JsonPropertyName("cpuCores")] double? CpuCores,
    [property: JsonPropertyName("memUsedMb")] long? MemUsedMb,
    [property: JsonPropertyName("measuredAtMs")] long MeasuredAtMs,
    [property: JsonPropertyName("processes")] IReadOnlyList<HostProcessUse> Processes,
    [property: JsonPropertyName("containers")] HostContainers? Containers,
    [property: JsonPropertyName("pressure")] HostPressure? Pressure = null,
    [property: JsonPropertyName("disks")] IReadOnlyList<HostDiskIo>? Disks = null,
    [property: JsonPropertyName("volumes")] IReadOnlyList<HostVolume>? Volumes = null,
    [property: JsonPropertyName("alerts")] IReadOnlyList<HostAlert>? Alerts = null);

/// <summary>
/// How starved the host is, as its own kernel says (Linux PSI <c>/proc/pressure/*</c>, the <c>avg60</c> figures, percent
/// of the last minute some or all tasks waited), or, on Windows, its processor queue length. Null figures were not readable.
/// </summary>
public sealed record HostPressure(
    [property: JsonPropertyName("cpuSome")] double? CpuSome = null,
    [property: JsonPropertyName("memorySome")] double? MemorySome = null,
    [property: JsonPropertyName("memoryFull")] double? MemoryFull = null,
    [property: JsonPropertyName("ioSome")] double? IoSome = null,
    [property: JsonPropertyName("ioFull")] double? IoFull = null,
    [property: JsonPropertyName("processorQueue")] double? ProcessorQueue = null);

/// <summary>One physical disk's load over the sample window: percent of the time it was busy, and its queue (Windows).</summary>
public sealed record HostDiskIo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("busyPercent")] double? BusyPercent,
    [property: JsonPropertyName("queue")] double? Queue = null);

/// <summary>A volume that matters (the root/system drive, the ones holding home, caches, temp and work): its size, what is free, and the verdict.</summary>
public sealed record HostVolume(
    [property: JsonPropertyName("mount")] string Mount,
    [property: JsonPropertyName("totalMb")] long TotalMb,
    [property: JsonPropertyName("freeMb")] long FreeMb,
    [property: JsonPropertyName("level")] string Level);

/// <summary>
/// The daemon's verdict on something wrong with the host (HostHealth): <c>kind</c> is <c>cpu</c>, <c>memory</c>, <c>io</c> or
/// <c>disk</c>; <c>level</c> is <c>warning</c> or <c>error</c>; <c>reason</c> says why in words ("CPU 96% / PSI 57").
/// Absent when all is well — a window shows nothing for a host with no alerts.
/// </summary>
public sealed record HostAlert(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>One of the host's busiest processes: name only (never its command line), busy cores, resident memory.</summary>
public sealed record HostProcessUse(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cpuCores")] double CpuCores,
    [property: JsonPropertyName("memMb")] long MemMb);

/// <summary>The host's running containers, as its container runtime reported them at <see cref="MeasuredAtMs"/>.</summary>
public sealed record HostContainers(
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("measuredAtMs")] long MeasuredAtMs,
    [property: JsonPropertyName("items")] IReadOnlyList<HostContainer> Items);

/// <summary>
/// One running container: busy cores and memory in use, and its limits. A null <see cref="CpuLimitCores"/> is a
/// container with NO cpu limit (<see cref="Uncapped"/>): it competes with everything else on the host.
/// </summary>
public sealed record HostContainer(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cpuCores")] double? CpuCores,
    [property: JsonPropertyName("memMb")] long? MemMb,
    [property: JsonPropertyName("cpuLimitCores")] double? CpuLimitCores,
    [property: JsonPropertyName("memLimitMb")] long? MemLimitMb)
{
    [JsonPropertyName("uncapped")]
    public bool Uncapped => CpuLimitCores is null;
}

/// <summary>Request for <c>procinfo.claudeSessionCwd</c>: one conversation id (a UUID).</summary>
public sealed record ClaudeSessionCwdRequest(
    [property: JsonPropertyName("sessionId")] string SessionId);

/// <summary>
/// Response to <c>procinfo.claudeSessionCwd</c>. <see cref="Cwd"/> is set only when the host proved
/// it: the conversation's file was found under the projects directory, a line in it recorded this
/// session id with a <c>cwd</c>, and that directory exists. Otherwise null, and <see cref="Reason"/>
/// says why (<c>invalid-id</c>, <c>not-found</c>, <c>no-cwd</c>, <c>missing-dir</c>).
/// </summary>
public sealed record ClaudeSessionCwdResponse(
    [property: JsonPropertyName("cwd")] string? Cwd,
    [property: JsonPropertyName("reason")] string Reason);

/// <summary>Request for <c>procinfo.sample</c>: the process ids to read, on the daemon's host.</summary>
public sealed record ProcessSampleRequest(
    [property: JsonPropertyName("pids")] IReadOnlyList<int> Pids);

/// <summary>
/// One process as the host saw it. <see cref="CpuTimeMs"/> is CUMULATIVE processor time, not a
/// rate: the caller turns two readings into a percentage against <see cref="ProcessSampleResponse.TimestampMs"/>,
/// so the rate is measured on the host's clock and not skewed by how long a reply took to travel.
/// It is null when the host would not disclose it (another user's process on Windows).
/// </summary>
public sealed record ProcessSample(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cpuTimeMs")] double? CpuTimeMs,
    [property: JsonPropertyName("workingSet")] long WorkingSet,
    [property: JsonPropertyName("threadCount")] int ThreadCount,
    [property: JsonPropertyName("handleCount")] int HandleCount);

/// <summary>
/// Response to <c>procinfo.sample</c>. <see cref="Exited"/> lists the requested ids that name no
/// running process; an id that is running but could not be read at all appears in neither list.
/// </summary>
public sealed record ProcessSampleResponse(
    [property: JsonPropertyName("timestampMs")] long TimestampMs,
    [property: JsonPropertyName("processes")] IReadOnlyList<ProcessSample> Processes,
    [property: JsonPropertyName("exited")] IReadOnlyList<int> Exited);
