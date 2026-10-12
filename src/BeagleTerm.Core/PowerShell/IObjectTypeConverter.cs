using System.Management.Automation;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Converts PSObjects with specific BeagleXxx TypeNames into ObjectData.
/// Each implementation handles one cmdlet suite (Git, Api, Db, etc.).
/// </summary>
public interface IObjectTypeConverter
{
    ObjectData? TryConvert(PSObject psObject);
}

/// <summary>
/// Shared helpers for object type converters.
/// </summary>
internal static class ObjectTypeConverterHelpers
{
    /// <summary>
    /// Extract all gettable, non-PS-prefixed properties from a PSObject.
    /// </summary>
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

    /// <summary>
    /// Build an ObjectData from resolved kind, widget, display name, and table columns.
    /// </summary>
    internal static ObjectData BuildObjectData(
        PSObject psObject,
        ObjectKind kind,
        string? widget,
        string displayName,
        List<ColumnDef> columns,
        List<string> columnValues,
        string? path = null,
        bool isExpandable = false,
        List<ObjectAction>? actions = null)
    {
        return new ObjectData
        {
            Id = Guid.NewGuid().ToString(),
            TypeName = psObject.TypeNames.FirstOrDefault() ?? "PSCustomObject",
            DisplayName = displayName,
            Kind = kind,
            Properties = ExtractProperties(psObject),
            Path = path,
            IsExpandable = isExpandable,
            Widget = widget,
            Columns = columns,
            ColumnValues = columnValues,
            Actions = actions ?? []
        };
    }

    // --- Common action templates ---

    internal static readonly ObjectAction OpenFileAction = new()
    {
        Icon = "▶", Label = "Open", Title = "Open file",
        ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullName"]
    };

    internal static readonly ObjectAction EditFileAction = new()
    {
        Icon = "✎", Label = "Edit", Title = "Edit file",
        ActionType = "edit", Value = "{FullName}"
    };

    internal static readonly ObjectAction ViewFileAction = new()
    {
        Icon = "👁", Label = "View", Title = "View file",
        ActionType = "view", Value = "{FullName}"
    };

    internal static readonly ObjectAction CopyPathAction = new()
    {
        Icon = "📋", Label = "Copy Path", Title = "Copy path to clipboard",
        ActionType = "copy", Value = "{FullName}"
    };

    internal static readonly ObjectAction CdAction = new()
    {
        Icon = "↵", Label = "CD", Title = "Change to this directory",
        ActionType = "execute", Value = "Set-Location -LiteralPath", Arguments = ["FullName"]
    };

    internal static readonly ObjectAction OpenFolderAction = new()
    {
        Icon = "📂", Label = "Open", Title = "Open in file manager",
        ActionType = "execute", Value = "Invoke-Item -LiteralPath", Arguments = ["FullName"]
    };

    internal static readonly ObjectAction DownloadAction = new()
    {
        Icon = "⬇", Label = "Download", Title = "Download from remote",
        ActionType = "download", Value = "{FullName}"
    };

    internal static List<ObjectAction> FileActions => [OpenFileAction, ViewFileAction, EditFileAction, CopyPathAction];

    /// <summary>File extensions offered the "Database" (read-only SQLite browser) row action.</summary>
    private static readonly string[] DatabaseExtensions = [".sqlite", ".sqlite3", ".db"];

    /// <summary>
    /// Whether a file row should offer the database browser. By extension only: a listing must not
    /// open files to sniff headers, and db.connect checks the header itself before opening.
    /// </summary>
    internal static bool IsDatabaseFile(string? path) =>
        !string.IsNullOrEmpty(path)
        && DatabaseExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Opens the database browser on the row's path (ObjectTable → overlayManager.openDatabase).
    /// <paramref name="pathProperty"/> is the row's path property: FullName for FileInfo,
    /// FullPath for BeagleFileEntry / PsBash rows.
    /// </summary>
    internal static ObjectAction DatabaseAction(string pathProperty) => new()
    {
        Icon = "🗄", Label = "Database", Title = "Browse database (read-only)",
        ActionType = "database", Value = $"{{{pathProperty}}}"
    };

    /// <summary><see cref="FileActions"/>, plus the database browser for a SQLite file.</summary>
    internal static List<ObjectAction> FileActionsFor(string? path) =>
        IsDatabaseFile(path) ? [.. FileActions, DatabaseAction("FullName")] : FileActions;
    internal static List<ObjectAction> DirectoryActions => [CdAction, OpenFolderAction, CopyPathAction];

    /// <summary>
    /// Safely extract a property value from a PSObject as a string.
    /// </summary>
    internal static string? GetPsProperty(PSObject psObject, string propertyName)
    {
        return psObject.Properties[propertyName]?.Value?.ToString();
    }

    internal static object? ConvertPropertyValue(object? value)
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
            // A nested PSCustomObject's BaseObject.ToString() is the EMPTY STRING, not null,
            // so a plain `?? ps.ToString()` never fires and the nested value renders blank
            // (`@{outer=}` instead of `@{outer=@{inner=deep-value}}`). PSObject.ToString()
            // does the `@{k=v}` formatting PowerShell itself shows, so prefer whichever is
            // actually non-empty rather than whichever is non-null.
            PSObject ps => FirstNonEmpty(ps.BaseObject?.ToString(), ps.ToString()),
            System.Collections.IEnumerable enumerable when value is not string =>
                enumerable.Cast<object>().Take(10).Select(ConvertPropertyValue).ToList(),
            _ => value.ToString()
        };
    }

    /// <summary>
    /// Returns the first non-null, non-whitespace candidate, or "" when every candidate is empty.
    /// </summary>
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
