using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the start capability (docs/features/start-page.md).</summary>
public static class StartCapabilityMethods
{
    /// <summary>
    /// What is on this computer to start with: PowerShell versions, WSL distros, hosts in <c>~/.ssh/config</c> and agent
    /// CLIs, in the order the start page shows them. The first call starts a look and answers at once; a call that names
    /// the run and the revision it holds waits for the next change. Reads files, the registry and PATH; starts nothing
    /// and contacts nothing.
    /// </summary>
    public const string Found = "start.found";
}

/// <summary>Where a start entry came from (<see cref="StartSource.Id"/>), in the order the list has them.</summary>
public static class StartSources
{
    public const string PowerShell = "powershell";
    public const string Wsl = "wsl";
    public const string Ssh = "ssh";
    public const string Agents = "agents";
}

/// <summary>How one source stands (<see cref="StartSource.State"/>). Only <see cref="Nothing"/> says there is nothing.</summary>
public static class StartSourceStates
{
    public const string Pending = "pending";
    public const string Found = "found";
    /// <summary>It was read, and has nothing to offer.</summary>
    public const string Nothing = "nothing";
    /// <summary>It could not be read: what it holds is not known.</summary>
    public const string Failed = "failed";
    /// <summary>It did not answer within its limit: what it holds is not known.</summary>
    public const string TimedOut = "timedOut";
}

/// <summary>
/// Request for <c>start.found</c>. No <see cref="RunId"/>: a new look. <see cref="After"/>: answer when the run's revision
/// is past this one. <see cref="Retry"/>: read this source again, when it failed or did not answer in time.
/// </summary>
public sealed record StartFoundRequest(
    [property: JsonPropertyName("runId")] string? RunId = null,
    [property: JsonPropertyName("after")] long? After = null,
    [property: JsonPropertyName("retry")] string? Retry = null);

/// <summary>
/// The look as it stands. Once <see cref="Settled"/>, the entries already listed keep their places for good and a new one
/// only ever joins at the end. <see cref="Complete"/>: no source is still being read, so there is nothing to wait for.
/// </summary>
public sealed record StartFoundResponse(
    [property: JsonPropertyName("runId")] string RunId,
    [property: JsonPropertyName("revision")] long Revision,
    [property: JsonPropertyName("settled")] bool Settled,
    [property: JsonPropertyName("complete")] bool Complete,
    [property: JsonPropertyName("sources")] IReadOnlyList<StartSource> Sources,
    [property: JsonPropertyName("entries")] IReadOnlyList<StartEntry> Entries);

/// <summary>One place that was looked in. <see cref="Reason"/>: <c>no-distro</c> beside WSL's <c>nothing</c>, else null.</summary>
public sealed record StartSource(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("truncated")] bool Truncated = false);

/// <summary>
/// Something to start with. Exactly one of <see cref="Uri"/> (a computer to connect to) and <see cref="Command"/> (a line
/// for the command bar) is set. <see cref="Version"/> and <see cref="Address"/> are facts for the row's second line.
/// </summary>
public sealed record StartEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("address")] string? Address = null,
    [property: JsonPropertyName("uri")] string? Uri = null,
    [property: JsonPropertyName("command")] string? Command = null);
