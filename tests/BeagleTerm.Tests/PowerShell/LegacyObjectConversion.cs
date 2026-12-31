using System.Management.Automation;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// A frozen, verbatim copy of the <c>sm.object</c> conversion as it stood before the allocation
/// work (<c>PowerShellExecutionEngine.TryConvertToObjectData</c>, its <c>GetTableColumns</c>, and
/// <c>ObjectTypeConverterHelpers.ExtractProperties</c> / <c>ConvertPropertyValue</c> /
/// <c>FileActionsFor</c>). It is the oracle <see cref="ObjectConversionGoldenTests"/> compares the
/// live code against, and the "before" side of the allocation measurement.
///
/// <para>
/// DO NOT "tidy" this file or route it through the production helpers: its only value is that it
/// is the old code. A wire change to ObjectData that is intended belongs in the golden literals
/// and in this file in the same commit, with the reason.
/// </para>
/// </summary>
internal static class LegacyObjectConversion
{
    internal static ObjectData? Convert(PSObject? psObject)
    {
        if (psObject is null)
            return null;

        var baseObject = psObject.BaseObject;

        var (kind, displayName, path, isExpandable, actions) = baseObject switch
        {
            System.IO.FileInfo fi => (ObjectKind.FileInfo, fi.Name, fi.FullName, false,
                FileActionsFor(fi.FullName)),
            System.IO.DirectoryInfo di => (ObjectKind.DirectoryInfo, di.Name, di.FullName, true,
                DirectoryActions),
            System.Diagnostics.Process p => (ObjectKind.Process, $"{p.ProcessName} ({p.Id})", null as string, false,
                new List<ObjectAction>
                {
                    new() { Icon = "⏹", Label = "Stop", Title = "Stop process",
                        ActionType = "execute", Value = "Stop-Process -Id", Arguments = ["Id"] }
                }),
            _ => (ObjectKind.Generic, null as string, null as string, false,
                new List<ObjectAction>())
        };

        if (kind == ObjectKind.Generic)
        {
            var typeName = psObject.TypeNames.FirstOrDefault() ?? baseObject.GetType().FullName ?? "Object";

            if (baseObject is string or ValueType)
            {
                return null;
            }

            var properties = psObject.Properties
                .Where(p => p.IsGettable && !p.Name.StartsWith("PS"))
                .Take(50)
                .ToList();

            if (properties.Count < 1)
            {
                return null;
            }

            displayName = psObject.ToString();
            if (string.IsNullOrWhiteSpace(displayName) || displayName == typeName)
            {
                displayName = typeName.Split('.').Last();
            }
        }

        var props = new Dictionary<string, object?>();
        foreach (var prop in psObject.Properties.Where(p => p.IsGettable && !p.Name.StartsWith("PS")))
        {
            try
            {
                var value = prop.Value;
                props[prop.Name] = ConvertPropertyValue(value);
            }
            catch
            {
                props[prop.Name] = "<error reading value>";
            }
        }

        if (kind == ObjectKind.Generic && displayName is not null && HasEmptyValueSlot(displayName))
        {
            displayName = "@{" + string.Join("; ", props.Select(p => $"{p.Key}={FormatSummaryValue(p.Value)}")) + "}";
        }

        var (columns, columnValues) = GetTableColumns(baseObject, kind);
        // Intended wire change: an object a script made has its properties as columns (it had none, so no grid).
        if (baseObject is PSCustomObject)
        {
            columns = props.Select(p => new ColumnDef
            {
                Name = p.Key,
                Label = p.Key,
                Align = p.Value is int or long or double or float or decimal ? ColumnAlign.Right : ColumnAlign.Left
            }).ToList();
            columnValues = props.Select(p => FormatSummaryValue(p.Value)).ToList();
        }

        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = psObject.TypeNames.FirstOrDefault() ?? baseObject.GetType().FullName ?? "Object",
            DisplayName = displayName ?? baseObject.ToString() ?? "Object",
            Kind = kind,
            Properties = props,
            Path = path,
            IsExpandable = isExpandable,
            Columns = columns,
            ColumnValues = columnValues,
            Actions = actions
        };
    }

    /// <summary>The old <c>ObjectTypeConverterHelpers.ExtractProperties</c>.</summary>
    internal static Dictionary<string, object?> ExtractProperties(PSObject psObject)
    {
        var props = new Dictionary<string, object?>();
        foreach (var prop in psObject.Properties.Where(p => p.IsGettable && !p.Name.StartsWith("PS")))
        {
            try
            {
                props[prop.Name] = ConvertPropertyValue(prop.Value);
            }
            catch
            {
                props[prop.Name] = "<error reading value>";
            }
        }
        return props;
    }

    /// <summary>The old <c>PsBashObjectConverter.ConvertLsEntry</c> (bash-mode <c>ls</c>), through the old BuildObjectData.</summary>
    internal static ObjectData ConvertPsBashLsEntry(PSObject psObject)
    {
        static string? Get(PSObject o, string n) => o.Properties[n]?.Value?.ToString();
        var name = Get(psObject, "Name") ?? "unknown";
        var isDir = Get(psObject, "IsDirectory") == "True";
        var fullPath = Get(psObject, "FullPath");

        List<ObjectAction> actions;
        if (string.IsNullOrEmpty(fullPath))
            actions = [];
        else if (isDir)
            actions =
            [
                new() { Icon = "↵", Label = "CD", Title = "Change to this directory", ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullPath"] },
                new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
            ];
        else
        {
            actions =
            [
                new() { Icon = "👁", Label = "View", Title = "View file", ActionType = "view", Value = "{FullPath}" },
                new() { Icon = "✎", Label = "Edit", Title = "Edit file", ActionType = "edit", Value = "{FullPath}" },
                new() { Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard", ActionType = "copy", Value = "{FullPath}" },
            ];
            if (IsDatabaseFile(fullPath))
                actions.Add(DatabaseAction("FullPath"));
        }

        static string FormatSize(string? sizeBytes)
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

        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = psObject.TypeNames.FirstOrDefault() ?? "PSCustomObject",
            DisplayName = name,
            Kind = ObjectKind.FileEntry,
            Properties = ExtractProperties(psObject),
            Path = isDir ? fullPath : null,
            IsExpandable = isDir,
            Widget = "fileGrid",
            Columns =
            [
                new ColumnDef { Name = "Name", Label = "Name" },
                new ColumnDef { Name = "Permissions", Label = "Permissions", Width = 11 },
                new ColumnDef { Name = "Owner", Label = "Owner", Width = 10 },
                new ColumnDef { Name = "Group", Label = "Group", Width = 10 },
                new ColumnDef { Name = "Size", Label = "Size", Align = ColumnAlign.Right, Width = 10 },
                new ColumnDef { Name = "Modified", Label = "Modified", Width = 20 }
            ],
            ColumnValues =
            [
                name,
                Get(psObject, "Permissions") ?? "",
                Get(psObject, "Owner") ?? "",
                Get(psObject, "Group") ?? "",
                FormatSize(Get(psObject, "SizeBytes")),
                Get(psObject, "LastModified") ?? ""
            ],
            Actions = actions
        };
    }

    private static bool HasEmptyValueSlot(string summary) =>
        System.Text.RegularExpressions.Regex.IsMatch(summary, @"=(?=[;}])");

    private static string FormatSummaryValue(object? value) => value switch
    {
        null => "",
        System.Collections.IEnumerable e when value is not string =>
            string.Join(", ", e.Cast<object?>().Select(v => v?.ToString() ?? "")),
        _ => value.ToString() ?? ""
    };

    private static (List<ColumnDef> columns, List<string> values) GetTableColumns(object obj, ObjectKind kind)
    {
        return kind switch
        {
            ObjectKind.FileInfo when obj is System.IO.FileInfo fi => (
                [
                    new ColumnDef { Name = "Mode", Label = "Mode", Width = 6 },
                    new ColumnDef { Name = "LastWriteTime", Label = "LastWriteTime", Width = 22 },
                    new ColumnDef { Name = "Length", Label = "Length", Align = ColumnAlign.Right, Width = 12 },
                    new ColumnDef { Name = "Name", Label = "Name" }
                ],
                [
                    GetFileMode(fi),
                    fi.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    fi.Length.ToString("N0"),
                    fi.Name
                ]
            ),
            ObjectKind.DirectoryInfo when obj is System.IO.DirectoryInfo di => (
                [
                    new ColumnDef { Name = "Mode", Label = "Mode", Width = 6 },
                    new ColumnDef { Name = "LastWriteTime", Label = "LastWriteTime", Width = 22 },
                    new ColumnDef { Name = "Length", Label = "Length", Align = ColumnAlign.Right, Width = 12 },
                    new ColumnDef { Name = "Name", Label = "Name" }
                ],
                [
                    GetDirectoryMode(di),
                    di.LastWriteTime.ToString("M/d/yyyy h:mm tt"),
                    "",
                    di.Name
                ]
            ),
            ObjectKind.Process when obj is System.Diagnostics.Process p => (
                [
                    new ColumnDef { Name = "Id", Label = "Id", Align = ColumnAlign.Right, Width = 8 },
                    new ColumnDef { Name = "CPU", Label = "CPU(s)", Align = ColumnAlign.Right, Width = 10 },
                    new ColumnDef { Name = "ProcessName", Label = "ProcessName" }
                ],
                [
                    p.Id.ToString(),
                    TryGetCpu(p),
                    p.ProcessName
                ]
            ),
            _ => ([], [])
        };
    }

    private static string GetFileMode(System.IO.FileInfo fi)
    {
        var mode = new char[6];
        mode[0] = fi.Attributes.HasFlag(System.IO.FileAttributes.Directory) ? 'd' : '-';
        mode[1] = fi.Attributes.HasFlag(System.IO.FileAttributes.Archive) ? 'a' : '-';
        mode[2] = fi.Attributes.HasFlag(System.IO.FileAttributes.ReadOnly) ? 'r' : '-';
        mode[3] = fi.Attributes.HasFlag(System.IO.FileAttributes.Hidden) ? 'h' : '-';
        mode[4] = fi.Attributes.HasFlag(System.IO.FileAttributes.System) ? 's' : '-';
        mode[5] = fi.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint) ? 'l' : '-';
        return new string(mode);
    }

    private static string GetDirectoryMode(System.IO.DirectoryInfo di)
    {
        var mode = new char[6];
        mode[0] = 'd';
        mode[1] = di.Attributes.HasFlag(System.IO.FileAttributes.Archive) ? 'a' : '-';
        mode[2] = di.Attributes.HasFlag(System.IO.FileAttributes.ReadOnly) ? 'r' : '-';
        mode[3] = di.Attributes.HasFlag(System.IO.FileAttributes.Hidden) ? 'h' : '-';
        mode[4] = di.Attributes.HasFlag(System.IO.FileAttributes.System) ? 's' : '-';
        mode[5] = di.Attributes.HasFlag(System.IO.FileAttributes.ReparsePoint) ? 'l' : '-';
        return new string(mode);
    }

    private static string TryGetCpu(System.Diagnostics.Process p)
    {
        try
        {
            return p.TotalProcessorTime.TotalSeconds.ToString("F2");
        }
        catch
        {
            return "-";
        }
    }

    // --- the old ObjectTypeConverterHelpers members the conversion used ---

    private static readonly ObjectAction OpenFileAction = new()
    {
        Icon = "▶", Label = "Open", Title = "Open file",
        ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullName"]
    };

    private static readonly ObjectAction EditFileAction = new()
    {
        Icon = "✎", Label = "Edit", Title = "Edit file",
        ActionType = "edit", Value = "{FullName}"
    };

    private static readonly ObjectAction ViewFileAction = new()
    {
        Icon = "👁", Label = "View", Title = "View file",
        ActionType = "view", Value = "{FullName}"
    };

    private static readonly ObjectAction CopyPathAction = new()
    {
        Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard",
        ActionType = "copy", Value = "{FullName}"
    };

    private static readonly ObjectAction CdAction = new()
    {
        Icon = "↵", Label = "CD", Title = "Change to this directory",
        ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullName"]
    };

    private static readonly ObjectAction OpenFolderAction = new()
    {
        Icon = "📂", Label = "Open", Title = "Open in file manager",
        ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullName"]
    };

    private static List<ObjectAction> FileActions => [OpenFileAction, ViewFileAction, EditFileAction, CopyPathAction];

    private static readonly string[] DatabaseExtensions = [".sqlite", ".sqlite3", ".db"];

    private static bool IsDatabaseFile(string? path) =>
        !string.IsNullOrEmpty(path)
        && DatabaseExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private static ObjectAction DatabaseAction(string pathProperty) => new()
    {
        Icon = "🗄", Label = "Database", Title = "Browse database (read-only)",
        ActionType = "database", Value = $"{{{pathProperty}}}"
    };

    private static List<ObjectAction> FileActionsFor(string? path) =>
        IsDatabaseFile(path) ? [.. FileActions, DatabaseAction("FullName")] : FileActions;

    private static List<ObjectAction> DirectoryActions => [CdAction, OpenFolderAction, CopyPathAction];

    private static object? ConvertPropertyValue(object? value)
    {
        return value switch
        {
            null => null,
            string s => s,
            bool b => b,
            int i => i,
            long l => l,
            double d => d,
            float f => f,
            decimal dec => dec,
            DateTime dt => dt.ToString("O"),
            DateTimeOffset dto => dto.ToString("O"),
            TimeSpan ts => ts.ToString(),
            Enum e => e.ToString(),
            PSObject ps => FirstNonEmpty(ps.BaseObject?.ToString(), ps.ToString()),
            System.Collections.IEnumerable enumerable when value is not string =>
                enumerable.Cast<object>().Take(10).Select(ConvertPropertyValue).ToList(),
            _ => value.ToString()
        };
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }
        return "";
    }
}
