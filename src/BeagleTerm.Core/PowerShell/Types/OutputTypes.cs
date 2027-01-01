using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.PowerShell.Types;

/// <summary>
/// Writes an enum as its camelCase name — the spelling the frontend's string unions use — and
/// still reads the ordinal an older daemon wrote.
/// <para>
/// On the type, not in an options list, because these types cross a wire whose options have no
/// enum converter: the daemon's JSON-RPC (<c>JsonRpcProtocol</c>) sent <c>kind: 1</c> where the
/// GUI's own sender and the transcript wrote <c>"fileInfo"</c>. Every check the frontend makes is
/// against the name, so a live listing from any session silently lost its Download action, the
/// process watch, column alignment and stderr styling — while the same listing replayed from a
/// transcript had them.
/// </para>
/// </summary>
public sealed class CamelCaseEnumConverter<TEnum> : JsonStringEnumConverter<TEnum> where TEnum : struct, Enum
{
    public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase) { }
}

/// <summary>
/// Represents a text output from PowerShell execution
/// </summary>
public record OutputBlock
{
    public required string Content { get; init; }
    public required OutputStream Stream { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}

[JsonConverter(typeof(CamelCaseEnumConverter<OutputStream>))]
public enum OutputStream
{
    Stdout,
    Stderr,
    Warning,
    Verbose,
    Debug,
    Information
}

/// <summary>
/// Represents a rich object from PowerShell that can be explored
/// </summary>
public record ObjectData
{
    public required string Id { get; init; }
    public required string TypeName { get; init; }
    public required string DisplayName { get; init; }
    public required ObjectKind Kind { get; init; }
    public Dictionary<string, object?> Properties { get; init; } = new();
    public List<ObjectData>? Children { get; init; }

    /// <summary>
    /// Widget type for rich interactive rendering (e.g., "gitStatus", "gitDag")
    /// </summary>
    public string? Widget { get; init; }

    /// <summary>
    /// Full path for filesystem objects (enables child fetching)
    /// </summary>
    public string? Path { get; init; }

    /// <summary>
    /// Whether this object can have children (directories, containers)
    /// </summary>
    public bool IsExpandable { get; init; }

    /// <summary>
    /// Column definitions for table view (ordered)
    /// </summary>
    public List<ColumnDef> Columns { get; init; } = new();

    /// <summary>
    /// Values for table columns (matches Columns order)
    /// </summary>
    public List<string> ColumnValues { get; init; } = new();

    /// <summary>
    /// Data-driven actions available for this object.
    /// </summary>
    public List<ObjectAction> Actions { get; init; } = new();

    /// <summary>
    /// True when <see cref="Properties"/> leaves members of the object out (<see cref="ListingRows"/>); who shows them all
    /// asks for them (<c>sm.grid.details</c>). Null, and absent on the wire, for a whole row.
    /// </summary>
    public bool? Partial { get; init; }
}

/// <summary>
/// Defines a column for table display
/// </summary>
public record ColumnDef
{
    public required string Name { get; init; }
    public required string Label { get; init; }
    public ColumnAlign Align { get; init; } = ColumnAlign.Left;
    public int? Width { get; init; }
}

[JsonConverter(typeof(CamelCaseEnumConverter<ColumnAlign>))]
public enum ColumnAlign
{
    Left,
    Right,
    Center
}

[JsonConverter(typeof(CamelCaseEnumConverter<ObjectKind>))]
public enum ObjectKind
{
    Generic,
    FileInfo,
    DirectoryInfo,
    Process,
    Service,
    Module,
    Command,
    Variable,
    Error,
    GitCommit,
    GitBranch,
    GitRemote,
    GitStatus,
    GitDiff,
    GitStash,
    GitReflog,
    GitBlame,
    GitTag,
    GitDag,
    GitBisect,
    GitConflict,
    GitHistory,
    Plugin,
    ApiSession,
    ApiResponse,
    ApiHistoryEntry,
    DbSession,
    DbQueryResult,
    DbTable,
    FileEntry,
    FileSearchResult,
    DiskUsageEntry,
    ProcessEntry,
    ProcessTree,
    ServiceEntry,
    ServiceLog,
    ConnectionEntry,
    ListenerEntry,
    InterfaceEntry,
    PingResult,
    TraceHop,
    PortTestResult,
    CodeSymbolEntry,
    CodeFunctionEntry,
    CodeTypeEntry,
    CodeSearchResult,
    CodeComplexityReport,
    // ps-bash types
    BashLsEntry,
    BashFindEntry,
    BashGrepMatch,
    BashPsEntry,
    BashStatEntry,
    BashDuEntry,
    BashTextOutput,
}

/// <summary>
/// An action that can be performed on an object (e.g., Open, Edit, Copy Path).
/// Actions are data-driven so any converter or module can provide them.
/// </summary>
public record ObjectAction
{
    public required string Icon { get; init; }
    public required string Label { get; init; }
    public required string Title { get; init; }

    /// <summary>
    /// "execute" = run a PS command, "copy" = copy Value to clipboard, "edit" / "view" /
    /// "database" = open Value's path in that overlay, "download" = fetch the row's file.
    /// </summary>
    public required string ActionType { get; init; }

    /// <summary>
    /// For "execute": the command WITHOUT its data — fixed text written here, never a template
    /// (<c>Invoke-Item -LiteralPath</c>). The row's data arrives through <see cref="Arguments"/>.
    /// For every other type: a template whose {PropertyName} placeholders are resolved against
    /// the object's properties; the result is used as a value, never run.
    /// </summary>
    public required string Value { get; init; }

    /// <summary>
    /// For "execute": the properties whose values are appended to <see cref="Value"/>, each as one
    /// single-quoted PowerShell literal. A file name, branch name or service name is data the
    /// user did not write, and substituting it into command text let it BE command text:
    /// <c>Invoke-Item "{FullName}"</c> evaluated a <c>$(...)</c> in a file's name when its Open
    /// button was clicked. A literal cannot be evaluated, whatever it holds.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

/// <summary>
/// Command history entry
/// </summary>
public record HistoryEntry
{
    public required int Index { get; init; }
    public required string Command { get; init; }
    public required DateTime Timestamp { get; init; }
    public TimeSpan? Duration { get; init; }
    public int? ExitCode { get; init; }
}

/// <summary>
/// Tab completion result from PowerShell
/// </summary>
public record TabCompletionResult
{
    public required int ReplacementIndex { get; init; }
    public required int ReplacementLength { get; init; }
    public required List<TabCompletionItem> Completions { get; init; }
}

/// <summary>
/// A single completion item
/// </summary>
public record TabCompletionItem
{
    public required string CompletionText { get; init; }
    public required string ListItemText { get; init; }
    public required string ResultType { get; init; }
    public string? ToolTip { get; init; }

    /// <summary>
    /// Kind of smart completion: "pipelineFilter", "pipelineProperty", "pipelineSort", "pipelineForEach".
    /// Null for standard TabExpansion2 completions.
    /// </summary>
    public string? CompletionKind { get; init; }

    /// <summary>
    /// Source type name for pipeline-aware completions (e.g., "FileInfo", "Process").
    /// Used for UI grouping in the dropdown.
    /// </summary>
    public string? SourceTypeName { get; init; }
}
