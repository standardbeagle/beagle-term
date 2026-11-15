using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

/// <summary>
/// Converts PsBash PSTypeName objects (PsBash.LsEntry, PsBash.PsEntry, etc.)
/// into ObjectData for rendering with existing BeagleTerm widgets.
/// PsBash objects have BashText (string display) plus typed properties
/// that map to existing widget column definitions.
/// </summary>
internal sealed class PsBashObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var typeName = GetPsBashTypeName(psObject);
        if (typeName == null)
            return null;

        return typeName switch
        {
            "PsBash.LsEntry" => ConvertLsEntry(psObject),
            "PsBash.FindEntry" => ConvertFindEntry(psObject),
            "PsBash.StatEntry" => ConvertStatEntry(psObject),
            "PsBash.DuEntry" => ConvertDuEntry(psObject),
            "PsBash.PsEntry" => ConvertPsEntry(psObject),
            "PsBash.GrepMatch" => ConvertGrepMatch(psObject),
            "PsBash.TextOutput" => ConvertTextOutput(psObject),
            "PsBash.WcResult" => ConvertGeneric(psObject, "wc"),
            _ => ConvertGeneric(psObject, typeName)
        };
    }

    /// <remarks>
    /// Runs for EVERY pipeline object, strings included (each converter is asked in turn), so it
    /// walks the type names by index: <c>FirstOrDefault(lambda)</c> boxed an enumerator per object.
    /// </remarks>
    private static string? GetPsBashTypeName(PSObject psObject)
    {
        var names = psObject.TypeNames;
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] is { } t && t.StartsWith("PsBash.", StringComparison.Ordinal))
                return t;
        }
        return null;
    }

    // Column and action sets shared by every row of a kind. The records are immutable and shared;
    // each row gets its own List, since ObjectData reaches the user's runspace ($__LastObjects)
    // where a shared List<T> could be mutated for every later row. See ObjectTypeConverterHelpers.
    private static readonly ColumnDef[] LsColumns =
    [
        new ColumnDef { Name = "Name", Label = "Name" },
        new ColumnDef { Name = "Permissions", Label = "Permissions", Width = 11 },
        new ColumnDef { Name = "Owner", Label = "Owner", Width = 10 },
        new ColumnDef { Name = "Group", Label = "Group", Width = 10 },
        new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 }
    ];

    private static readonly ColumnDef[] FindColumns =
    [
        new ColumnDef { Name = "Path", Label = "Path" },
        new ColumnDef { Name = "Permissions", Label = "Permissions", Width = 11 },
        new ColumnDef { Name = "Owner", Label = "Owner", Width = 10 },
        new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 }
    ];

    private static readonly ColumnDef[] StatColumns =
    [
        new ColumnDef { Name = "Name", Label = "Name" },
        new ColumnDef { Name = "Permissions", Label = "Permissions", Width = 11 },
        new ColumnDef { Name = "OctalPerms", Label = "Octal", Width = 6 },
        new ColumnDef { Name = "Owner", Label = "Owner", Width = 10 },
        new ColumnDef { Name = "Group", Label = "Group", Width = 10 },
        new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 }
    ];

    private static readonly ColumnDef[] DuColumns =
    [
        new ColumnDef { Name = "Path", Label = "Path" },
        new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "SizeBytes", Label = "Bytes", Align = ColumnAlign.Right, Width = 12 }
    ];

    private static readonly ColumnDef[] PsColumns =
    [
        new ColumnDef { Name = "PID", Label = "PID", Align = ColumnAlign.Right, Width = 8 },
        new ColumnDef { Name = "User", Label = "User", Width = 12 },
        new ColumnDef { Name = "CPU", Label = "CPU%", Align = ColumnAlign.Right, Width = 8 },
        new ColumnDef { Name = "Memory", Label = "Mem%", Align = ColumnAlign.Right, Width = 8 },
        new ColumnDef { Name = "RSS", Label = "RSS", Align = ColumnAlign.Right, Width = 10 },
        new ColumnDef { Name = "TTY", Label = "TTY", Width = 8 },
        new ColumnDef { Name = "Stat", Label = "Stat", Width = 6 },
        new ColumnDef { Name = "Command", Label = "Command" }
    ];

    private static readonly ColumnDef[] GrepColumns =
    [
        new ColumnDef { Name = "FileName", Label = "File" },
        new ColumnDef { Name = "LineNumber", Label = "Line", Align = ColumnAlign.Right, Width = 6 },
        new ColumnDef { Name = "Line", Label = "Content" }
    ];

    private static readonly ObjectAction[] PsActions =
    [
        new ObjectAction
        {
            Icon = "⏹", Label = "Kill", Title = "Kill process",
            ActionType = "execute", Value = "Stop-Process -Force -Id", Arguments = ["PID"]
        }
    ];

    private static readonly ObjectAction[] DirEntryActions =
    [
        new() { Icon = "↵", Label = "CD", Title = "Change to this directory", ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullPath"] },
        new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
    ];

    private static readonly ObjectAction[] FileEntryActions =
    [
        new() { Icon = "👁", Label = "View", Title = "View file", ActionType = "view", Value = "{FullPath}" },
        new() { Icon = "✎", Label = "Edit", Title = "Edit file", ActionType = "edit", Value = "{FullPath}" },
        new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
    ];

    private static readonly ObjectAction[] DatabaseFileEntryActions =
        [.. FileEntryActions, ObjectTypeConverterHelpers.DatabaseAction("FullPath")];

    private static ObjectData ConvertLsEntry(PSObject psObject)
    {
        var name = GetPsProperty(psObject, "Name") ?? "unknown";
        var isDir = GetPsProperty(psObject, "IsDirectory") == "True";
        var fullPath = GetPsProperty(psObject, "FullPath");

        return BuildObjectData(psObject, ObjectKind.FileEntry, "fileGrid", name,
            columns: new(LsColumns),
            columnValues:
            [
                name,
                GetPsProperty(psObject, "Permissions") ?? "",
                GetPsProperty(psObject, "Owner") ?? "",
                GetPsProperty(psObject, "Group") ?? "",
                FormatSize(GetPsProperty(psObject, "SizeBytes")),
                GetPsProperty(psObject, "LastModified") ?? ""
            ],
            path: isDir ? fullPath : null,
            isExpandable: isDir,
            actions: BuildPsBashFileActions(isDir, fullPath));
    }

    private static ObjectData ConvertFindEntry(PSObject psObject)
    {
        var displayPath = GetPsProperty(psObject, "Path") ?? "unknown";
        var name = GetPsProperty(psObject, "Name") ?? displayPath;
        var isDir = GetPsProperty(psObject, "IsDirectory") == "True";
        var fullPath = GetPsProperty(psObject, "FullPath");

        return BuildObjectData(psObject, ObjectKind.FileEntry, "fileGrid", displayPath,
            columns: new(FindColumns),
            columnValues:
            [
                displayPath,
                GetPsProperty(psObject, "Permissions") ?? "",
                GetPsProperty(psObject, "Owner") ?? "",
                FormatSize(GetPsProperty(psObject, "SizeBytes")),
                GetPsProperty(psObject, "LastModified") ?? ""
            ],
            path: isDir ? fullPath : null,
            isExpandable: isDir,
            actions: BuildPsBashFileActions(isDir, fullPath));
    }

    private static ObjectData ConvertStatEntry(PSObject psObject)
    {
        var name = GetPsProperty(psObject, "Name") ?? "unknown";
        var isDir = GetPsProperty(psObject, "IsDirectory") == "True";
        var fullPath = GetPsProperty(psObject, "FullPath");

        return BuildObjectData(psObject, ObjectKind.FileEntry, "fileGrid", name,
            columns: new(StatColumns),
            columnValues:
            [
                name,
                GetPsProperty(psObject, "Permissions") ?? "",
                GetPsProperty(psObject, "OctalPerms") ?? "",
                GetPsProperty(psObject, "Owner") ?? "",
                GetPsProperty(psObject, "Group") ?? "",
                FormatSize(GetPsProperty(psObject, "SizeBytes")),
                GetPsProperty(psObject, "LastModified") ?? ""
            ],
            path: isDir ? fullPath : null,
            isExpandable: isDir,
            actions: BuildPsBashFileActions(isDir, fullPath));
    }

    private static ObjectData ConvertDuEntry(PSObject psObject)
    {
        var path = GetPsProperty(psObject, "Path") ?? "unknown";
        var sizeHuman = GetPsProperty(psObject, "SizeHuman") ?? "0 B";

        return BuildObjectData(psObject, ObjectKind.DiskUsageEntry, "fileGrid", $"{path} ({sizeHuman})",
            columns: new(DuColumns),
            columnValues:
            [
                path,
                sizeHuman,
                GetPsProperty(psObject, "SizeBytes") ?? "0"
            ]);
    }

    private static ObjectData ConvertPsEntry(PSObject psObject)
    {
        var command = GetPsProperty(psObject, "Command") ?? "unknown";
        var pid = GetPsProperty(psObject, "PID") ?? "?";

        return BuildObjectData(psObject, ObjectKind.ProcessEntry, "processGrid", $"{command} (PID: {pid})",
            columns: new(PsColumns),
            columnValues:
            [
                pid,
                GetPsProperty(psObject, "User") ?? "",
                GetPsProperty(psObject, "CPU") ?? "0",
                GetPsProperty(psObject, "Memory") ?? "0",
                GetPsProperty(psObject, "RSS") ?? "0",
                GetPsProperty(psObject, "TTY") ?? "",
                GetPsProperty(psObject, "Stat") ?? "",
                command
            ],
            actions: new(PsActions));
    }

    private static ObjectData ConvertGrepMatch(PSObject psObject)
    {
        var fileName = GetPsProperty(psObject, "FileName") ?? "";
        var lineNumber = GetPsProperty(psObject, "LineNumber") ?? "0";
        var displayName = string.IsNullOrEmpty(fileName)
            ? $"line {lineNumber}"
            : $"{fileName}:{lineNumber}";

        return BuildObjectData(psObject, ObjectKind.FileSearchResult, "fileGrid", displayName,
            columns: new(GrepColumns),
            columnValues:
            [
                fileName,
                lineNumber,
                GetPsProperty(psObject, "Line") ?? ""
            ]);
    }

    private static ObjectData ConvertTextOutput(PSObject psObject)
    {
        var text = GetPsProperty(psObject, "Text")
                   ?? GetPsProperty(psObject, "BashText")
                   ?? "";

        return BuildObjectData(psObject, ObjectKind.BashTextOutput, null, text,
            columns: [], columnValues: []);
    }

    /// <summary>
    /// Generic fallback for PsBash types without a specific widget mapping.
    /// Renders as a standard ObjectTable with all properties visible.
    /// </summary>
    private static ObjectData ConvertGeneric(PSObject psObject, string displayName)
    {
        var bashText = GetPsProperty(psObject, "BashText");
        var display = bashText ?? displayName;

        return BuildObjectData(psObject, ObjectKind.Generic, null, display,
            columns: [], columnValues: []);
    }

    private static string FormatSize(string? sizeBytes)
    {
        if (!long.TryParse(sizeBytes, out var bytes))
            return sizeBytes ?? "0";

        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):F1} GB"
        };
    }

    private static List<ObjectAction> BuildPsBashFileActions(bool isDir, string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return [];

        if (isDir)
            return new(DirEntryActions);

        return new(ObjectTypeConverterHelpers.IsDatabaseFile(fullPath) ? DatabaseFileEntryActions : FileEntryActions);
    }
}
