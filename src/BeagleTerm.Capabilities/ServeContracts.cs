using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods exposed by the serve capability (docs/features/serve.md).</summary>
public static class ServeCapabilityMethods
{
    /// <summary>
    /// What a file or folder on this host can be served with: a static server for a page, and one entry per
    /// runnable command its web-app config names (package.json scripts, deno tasks, Procfile, Django, .NET web,
    /// Makefile targets…), each with the command it runs and whether it is already running there.
    /// </summary>
    public const string Detect = "serve.detect";

    /// <summary>
    /// Waits until a serve entry that was just started is listening, and says on which port: the terminal running it
    /// (found by its folder and command) listens, or — for the static server, whose port the daemon chose — the port
    /// accepts a connection. Bounded; answers <c>listening: false</c> with a reason rather than waiting forever.
    /// </summary>
    public const string WaitListening = "serve.waitListening";
}

/// <summary>Request for <c>serve.detect</c>: an absolute path on the daemon's host, a file or a folder.</summary>
public sealed record ServeDetectRequest(
    [property: JsonPropertyName("path")] string Path);

/// <summary>
/// Response to <c>serve.detect</c>. <see cref="Directory"/> is the folder everything runs in (the file's own folder
/// for a page). <see cref="Static"/> is null when nothing here is a page a browser renders. <see cref="Commands"/>
/// are the config's runnable commands, the serve-like ones first; empty when the folder is no web-app root.
/// <see cref="Notes"/> say what was skipped and why (a config too large, invalid, or a link out of the folder).
/// </summary>
public sealed record ServeDetectResponse(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("directory")] string Directory,
    [property: JsonPropertyName("isDirectory")] bool IsDirectory,
    [property: JsonPropertyName("static")] ServeStatic? Static,
    [property: JsonPropertyName("commands")] IReadOnlyList<ServeCommand> Commands,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes);

/// <summary>
/// One runnable command a config names. <see cref="Command"/> and <see cref="Args"/> are the argv to start (never a
/// shell line, except where the config itself is one: a Procfile entry runs under the host's shell);
/// <see cref="Display"/> is how the menu shows it (<c>pnpm dev</c>); <see cref="Title"/> names the terminal
/// (<c>pnpm dev · web</c>). <see cref="Source"/> is the config it came from. <see cref="Running"/> is set when the
/// same command is already running in this folder on this host.
/// </summary>
public sealed record ServeCommand(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] IReadOnlyList<string> Args,
    [property: JsonPropertyName("display")] string Display,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("serveLike")] bool ServeLike,
    [property: JsonPropertyName("running")] ServeRunning? Running = null);

/// <summary>
/// The static server for a page or a folder with an <c>index.html</c>, on a loopback port the daemon chose.
/// <see cref="Command"/> is null when the host has no static server (<see cref="Reason"/> says what to install);
/// <see cref="Url"/> opens the page itself (the file, or the folder's index).
/// </summary>
public sealed record ServeStatic(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("command")] string? Command,
    [property: JsonPropertyName("args")] IReadOnlyList<string> Args,
    [property: JsonPropertyName("display")] string Display,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("running")] ServeRunning? Running = null);

/// <summary>
/// The terminal already running an entry: the daemon's process id (what "Go to terminal" finds on a desktop) and the
/// ports its process tree listens on (empty where this host cannot tell, or it is not listening yet).
/// </summary>
public sealed record ServeRunning(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("ports")] IReadOnlyList<int> Ports);

/// <summary>Request for <c>serve.waitListening</c>: the path and entry id <c>serve.detect</c> answered with.</summary>
public sealed record ServeWaitListeningRequest(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("entryId")] string EntryId,
    [property: JsonPropertyName("port")] int? Port = null,
    [property: JsonPropertyName("timeoutMs")] int? TimeoutMs = null);

/// <summary>
/// Response to <c>serve.waitListening</c>. <see cref="Reason"/> when not listening: <c>timeout</c>, <c>exited</c>
/// (the terminal ended first), <c>not-running</c> (no terminal runs the entry) or <c>unknown-entry</c>.
/// </summary>
public sealed record ServeWaitListeningResponse(
    [property: JsonPropertyName("listening")] bool Listening,
    [property: JsonPropertyName("ports")] IReadOnlyList<int> Ports,
    [property: JsonPropertyName("processId")] string? ProcessId,
    [property: JsonPropertyName("reason")] string? Reason = null);
