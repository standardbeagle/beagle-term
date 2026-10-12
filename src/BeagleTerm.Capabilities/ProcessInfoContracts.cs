using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods exposed by the process-info capability.</summary>
public static class ProcessInfoCapabilityMethods
{
    /// <summary>One reading of a set of processes on the host the daemon runs on.</summary>
    public const string Sample = "procinfo.sample";
}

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
