using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the UI-action capability (docs/features/ui-actions.md).</summary>
public static class UiActionMethods
{
    /// <summary>A terminal adds (or replaces) an action; <c>install</c> keeps it across restarts.</summary>
    public const string Register = "action.register";

    /// <summary>Removes an action: the owner its own, anyone the user's installed ones; a bundled one is hidden.</summary>
    public const string Remove = "action.remove";

    /// <summary>The host's actions; with <c>target</c>/<c>path</c>, which apply there; <c>subscribe</c> sends each change.</summary>
    public const string List = "action.list";

    /// <summary>Runs an action on this host with the context it was chosen in.</summary>
    public const string Run = "action.run";

    /// <summary>A run, and with <c>waitMs</c> its end.</summary>
    public const string Get = "action.get";

    /// <summary>A run's own command reports what to show: a toast, and a terminal to open.</summary>
    public const string Result = "action.result";

    /// <summary>Broadcast to subscribers: the host's whole list.</summary>
    public const string Changed = "action.changed";

    /// <summary>To the window that started a run: the run, when it reports a result and when it ends.</summary>
    public const string Resulted = "action.resulted";
}

/// <summary>The places an action can be offered, the folder conditions, the sources, and the bounds.</summary>
public static class UiActionRules
{
    public const string TargetPalette = "palette";
    public const string TargetFolder = "folder";
    public const string TargetProject = "project";
    public const string TargetWorktree = "worktree";
    public const string TargetHost = "host";

    public static readonly IReadOnlyList<string> Targets = [TargetPalette, TargetFolder, TargetProject, TargetWorktree, TargetHost];

    public const string WhenAny = "any";
    public const string WhenRepo = "repo";
    public const string WhenWorktree = "worktree";

    public static readonly IReadOnlyList<string> Whens = [WhenAny, WhenRepo, WhenWorktree];

    public const string SourceTerminal = "terminal";
    public const string SourceInstalled = "installed";
    public const string SourceBundled = "bundled";

    public const string PlacementTile = "tile";
    public const string PlacementDesktop = "desktop";

    public static readonly IReadOnlyList<string> Tones = ["ok", "info", "warn", "bad"];

    public const int MaxIdChars = 64;
    public const int MaxTitleChars = 80;
    public const int MaxDescriptionChars = 300;
    public const int MaxArgs = 32;
    public const int MaxArgChars = 1024;
    public const int MaxCommandChars = 8 * 1024;
    public const int MaxPathChars = 4096;
    public const int MaxToastChars = 200;
    public const int MaxPerTerminal = 32;
    public const int MaxTerminalActions = 128;
    public const int MaxInstalled = 64;
    public const int MaxInstalledFileBytes = 16 * 1024;
    public const int MaxKeptRuns = 64;
    public const int MaxWaitMs = 600_000;
}

/// <summary>One action as the window and bctl see it.</summary>
public sealed record UiActionWire(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("targets")] IReadOnlyList<string> Targets,
    [property: JsonPropertyName("when")] string When,
    [property: JsonPropertyName("command")] IReadOnlyList<string> Command,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("ownerProcessId")] string? OwnerProcessId,
    [property: JsonPropertyName("ownerName")] string? OwnerName,
    [property: JsonPropertyName("installedBy")] string? InstalledBy,
    [property: JsonPropertyName("applicable")] bool? Applicable = null,
    [property: JsonPropertyName("reason")] string? Reason = null);

/// <summary>
/// Where an action was chosen, as the daemon resolved it from the window's facts: the folder (canonical, on this host),
/// its repository, where in the window, and who asked.
/// </summary>
public sealed record UiActionContext(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("repoRoot")] string? RepoRoot,
    [property: JsonPropertyName("mainRoot")] string? MainRoot,
    [property: JsonPropertyName("branch")] string? Branch,
    [property: JsonPropertyName("isWorktree")] bool IsWorktree,
    [property: JsonPropertyName("desktopId")] string? DesktopId,
    [property: JsonPropertyName("paneId")] string? PaneId,
    [property: JsonPropertyName("processId")] string? ProcessId,
    [property: JsonPropertyName("by")] string By,
    [property: JsonPropertyName("callerProcessId")] string? CallerProcessId);

/// <summary>What a run's command asked to be shown (<c>action.result</c>), as carried out.</summary>
public sealed record UiActionResultWire(
    [property: JsonPropertyName("toast")] string? Toast,
    [property: JsonPropertyName("tone")] string? Tone,
    [property: JsonPropertyName("opened")] UiActionOpenedWire? Opened);

/// <summary>The terminal a result opened, and where the window was asked to show it.</summary>
public sealed record UiActionOpenedWire(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("placement")] string Placement,
    [property: JsonPropertyName("desktop")] string? Desktop);

/// <summary>One run of an action.</summary>
public sealed record UiActionRunWire(
    [property: JsonPropertyName("runId")] string RunId,
    [property: JsonPropertyName("actionId")] string ActionId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("processId")] string? ProcessId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("exitCode")] int? ExitCode,
    [property: JsonPropertyName("startedAt")] DateTime StartedAt,
    [property: JsonPropertyName("endedAt")] DateTime? EndedAt,
    [property: JsonPropertyName("context")] UiActionContext Context,
    [property: JsonPropertyName("result")] UiActionResultWire? Result,
    [property: JsonPropertyName("error")] string? Error);
