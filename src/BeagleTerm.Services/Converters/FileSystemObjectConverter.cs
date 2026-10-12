using System.Management.Automation;
using BeagleTerm.PowerShell.Types;
using static BeagleTerm.PowerShell.ObjectTypeConverterHelpers;

namespace BeagleTerm.PowerShell.Converters;

internal sealed class FileSystemObjectConverter : IObjectTypeConverter
{
    public ObjectData? TryConvert(PSObject psObject)
    {
        var (kind, widget) = GetObjectKind(psObject);
        if (kind == null)
            return null;

        var displayName = GetDisplayName(psObject, kind.Value);
        var (columns, columnValues) = GetTableColumns(psObject, kind.Value);

        var isDir = GetPsProperty(psObject, "IsDirectory") == "True";
        var fullPath = GetPsProperty(psObject, "FullPath");

        // FileEntry uses FullPath, remap to FullName for action templates
        var actions = BuildFileEntryActions(isDir, fullPath ?? GetPsProperty(psObject, "Name"));

        return BuildObjectData(psObject, kind.Value, widget, displayName, columns, columnValues,
            path: isDir ? fullPath : null,
            isExpandable: isDir,
            actions: actions);
    }

    private static (ObjectKind? kind, string? widget) GetObjectKind(PSObject psObject)
    {
        if (psObject.TypeNames.Any(t => t == "BeagleFileEntry"))
            return (ObjectKind.FileEntry, "fileGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleFileSearchResult"))
            return (ObjectKind.FileSearchResult, "fileGrid");
        if (psObject.TypeNames.Any(t => t == "BeagleDiskUsageEntry"))
            return (ObjectKind.DiskUsageEntry, "fileGrid");

        return (null, null);
    }

    private static string GetDisplayName(PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.FileEntry => GetPsProperty(psObject, "Name") ?? "unknown",
            ObjectKind.FileSearchResult => $"{GetPsProperty(psObject, "Name") ?? "unknown"}:{GetPsProperty(psObject, "MatchLineNumber") ?? "0"}",
            ObjectKind.DiskUsageEntry => $"{GetPsProperty(psObject, "Name") ?? "unknown"} ({GetPsProperty(psObject, "SizeHuman") ?? "0 B"})",
            _ => psObject.ToString() ?? "FileSystemObject"
        };
    }

    private static List<ObjectAction> BuildFileEntryActions(bool isDir, string? fullPath)
    {
        // FileEntry objects use FullPath (not FullName like FileInfo/DirectoryInfo)
        if (isDir)
            return [
                new() { Icon = "↵", Label = "CD", Title = "Change to this directory", ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullPath"] },
                new() { Icon = "📂", Label = "Open", Title = "Open in file manager", ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullPath"] },
                new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
            ];

        List<ObjectAction> actions = [
            new() { Icon = "▶", Label = "Open", Title = "Open file", ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullPath"] },
            new() { Icon = "👁", Label = "View", Title = "View file", ActionType = "view", Value = "{FullPath}" },
            new() { Icon = "✎", Label = "Edit", Title = "Edit file", ActionType = "edit", Value = "{FullPath}" },
            new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
        ];
        // .sqlite / .sqlite3 / .db rows open the read-only database browser.
        if (ObjectTypeConverterHelpers.IsDatabaseFile(fullPath))
            actions.Add(ObjectTypeConverterHelpers.DatabaseAction("FullPath"));
        return actions;
    }

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(
        PSObject psObject, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.FileEntry => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 },
                    new ColumnDef { Name = "Extension", Label = "Ext", Width = 8 },
                    new ColumnDef { Name = "Permissions", Label = "Permissions", Width = 10 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "SizeHuman") ?? "",
                    GetPsProperty(psObject, "Modified") ?? "",
                    GetPsProperty(psObject, "Extension") ?? "",
                    GetPsProperty(psObject, "Permissions") ?? ""
                ]
            ),
            ObjectKind.FileSearchResult => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 },
                    new ColumnDef { Name = "MatchLine", Label = "Match" },
                    new ColumnDef { Name = "MatchLineNumber", Label = "Line", Align = ColumnAlign.Right, Width = 6 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "SizeHuman") ?? "",
                    GetPsProperty(psObject, "Modified") ?? "",
                    GetPsProperty(psObject, "MatchLine") ?? "",
                    GetPsProperty(psObject, "MatchLineNumber") ?? ""
                ]
            ),
            ObjectKind.DiskUsageEntry => (
                [
                    new ColumnDef { Name = "Name", Label = "Name" },
                    new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "FileCount", Label = "Files", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "DirectoryCount", Label = "Dirs", Align = ColumnAlign.Right, Width = 8 }
                ],
                [
                    GetPsProperty(psObject, "Name") ?? "",
                    GetPsProperty(psObject, "SizeHuman") ?? "",
                    GetPsProperty(psObject, "FileCount") ?? "0",
                    GetPsProperty(psObject, "DirectoryCount") ?? "0"
                ]
            ),
            _ => ([], [])
        };
    }
}
