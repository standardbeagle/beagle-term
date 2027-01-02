using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the machine-outlook capability.</summary>
public static class MachineOutlookCapabilityMethods
{
    /// <summary>
    /// The machines work can run on: what each has free, what runs and waits there and when that is likely to start and
    /// end, and when it is taken for maintenance. A host on its own answers for itself, from what it measures.
    /// </summary>
    public const string Outlook = "machines.outlook";
}

/// <summary>What <see cref="OutlookMachine.State"/> can be.</summary>
public static class OutlookMachineStates
{
    /// <summary>It answers; the figures are current.</summary>
    public const string Ok = "ok";
    /// <summary>It does not answer, or runs in another mode now. What is shown of it is the last known.</summary>
    public const string Away = "away";
    /// <summary>It is there, but nothing says what it has free.</summary>
    public const string Unknown = "unknown";
}

/// <summary>What <see cref="OutlookRun.State"/> can be.</summary>
public static class OutlookRunStates
{
    public const string Running = "running";
    /// <summary>It takes the room without running anything, until whoever has it lets it go.</summary>
    public const string Held = "held";
    public const string Waiting = "waiting";
}

/// <summary>Response to <c>machines.outlook</c>. Times are milliseconds since 1970.</summary>
/// <param name="Schedules">Whether something here decides what runs when; false for a computer on its own, where no run is listed.</param>
/// <param name="Text">What a reader must know about the whole answer, or null.</param>
public sealed record MachineOutlookResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("schedules")] bool Schedules,
    [property: JsonPropertyName("machines")] IReadOnlyList<OutlookMachine> Machines,
    [property: JsonPropertyName("text")] string? Text = null);

/// <summary>One machine. A figure that is absent is unknown, never zero.</summary>
/// <param name="Text">Why it is not <c>ok</c>, what holds it back, or what is left out of it.</param>
/// <param name="AsOf">When it was last read; absent when it never was.</param>
/// <param name="RunsTotal">All of its runs; <paramref name="Runs"/> holds at most 200.</param>
/// <param name="Host">The computer it is a side of: a Linux and the Windows beside it have the same. Absent where nobody knows.</param>
/// <param name="Os"><c>linux</c> or <c>windows</c>: which side of it.</param>
public sealed record OutlookMachine(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("asOf")] long? AsOf,
    [property: JsonPropertyName("cores")] double? Cores,
    [property: JsonPropertyName("memMb")] long? MemMb,
    [property: JsonPropertyName("freeCores")] double? FreeCores,
    [property: JsonPropertyName("freeMemMb")] long? FreeMemMb,
    [property: JsonPropertyName("runs")] IReadOnlyList<OutlookRun> Runs,
    [property: JsonPropertyName("runsTotal")] int RunsTotal,
    [property: JsonPropertyName("maintenance")] IReadOnlyList<OutlookMaintenance> Maintenance,
    [property: JsonPropertyName("host")] string? Host = null,
    [property: JsonPropertyName("os")] string? Os = null);

/// <summary>
/// One run on a machine. The expected times are estimates, never a promise; absent means there is no basis for one.
/// </summary>
/// <param name="State">One of <see cref="OutlookRunStates"/>.</param>
/// <param name="ExpectedStartAt">When the runs before it are likely to have made room, so it is no better known than their ends.</param>
/// <param name="ExpectedEndAt">Its start, or expected start, and <paramref name="ExpectedSeconds"/>. Absent once it has run longer.</param>
/// <param name="ExpectedSeconds">What this work took before, at the longer end; absent with fewer than three runs to go by.</param>
/// <param name="BasisRuns">How many times this work ran before.</param>
/// <param name="Place">Its place in the machine's line, 1 first.</param>
/// <param name="Priority">−9 to 9; higher goes first.</param>
/// <param name="HoldsPlace">Later runs that would delay it are held back, until <paramref name="HoldsPlaceUntil"/>.</param>
public sealed record OutlookRun(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("kind")] string? Kind = null,
    [property: JsonPropertyName("project")] string? Project = null,
    [property: JsonPropertyName("terminal")] OutlookTerminal? Terminal = null,
    [property: JsonPropertyName("cores")] double? Cores = null,
    [property: JsonPropertyName("memMb")] long? MemMb = null,
    [property: JsonPropertyName("queuedAt")] long? QueuedAt = null,
    [property: JsonPropertyName("startedAt")] long? StartedAt = null,
    [property: JsonPropertyName("expectedStartAt")] long? ExpectedStartAt = null,
    [property: JsonPropertyName("expectedEndAt")] long? ExpectedEndAt = null,
    [property: JsonPropertyName("expectedSeconds")] long? ExpectedSeconds = null,
    [property: JsonPropertyName("basisRuns")] int? BasisRuns = null,
    [property: JsonPropertyName("place")] int? Place = null,
    [property: JsonPropertyName("priority")] int? Priority = null,
    [property: JsonPropertyName("waitingOn")] string? WaitingOn = null,
    [property: JsonPropertyName("holdsPlace")] bool? HoldsPlace = null,
    [property: JsonPropertyName("holdsPlaceUntil")] long? HoldsPlaceUntil = null);

/// <summary>The terminal a run was started from.</summary>
public sealed record OutlookTerminal(
    [property: JsonPropertyName("host")] string? Host,
    [property: JsonPropertyName("processId")] string? ProcessId,
    [property: JsonPropertyName("name")] string? Name);

/// <summary>A time the machine is taken for maintenance.</summary>
public sealed record OutlookMaintenance(
    [property: JsonPropertyName("from")] long From,
    [property: JsonPropertyName("until")] long Until,
    [property: JsonPropertyName("what")] string? What);
