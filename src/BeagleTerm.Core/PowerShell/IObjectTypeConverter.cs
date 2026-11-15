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
        var buffer = RentPropertyBuffer();
        try
        {
            CollectGettableProperties(psObject, buffer);
            return ReadProperties(buffer);
        }
        finally
        {
            ReturnPropertyBuffer(buffer);
        }
    }

    /// <summary>
    /// The members a converted object shows: gettable, and not PowerShell's own <c>PS*</c>
    /// bookkeeping (PSPath, PSParentPath, ...). Enumerated from the INSTANCE every time, never
    /// cached per type: a NoteProperty added to one object (<c>Add-Member</c>, Select-Object's
    /// calculated properties) is part of that object only.
    /// </summary>
    internal static void CollectGettableProperties(PSObject psObject, List<PSPropertyInfo> into)
    {
        foreach (var prop in psObject.Properties)
        {
            if (prop.IsGettable && !prop.Name.StartsWith("PS", StringComparison.Ordinal))
                into.Add(prop);
        }
    }

    /// <summary>
    /// Reads and converts <paramref name="properties"/> into the wire's property bag, in order.
    /// Sized up front: an unsized dictionary regrows 3 → 7 → 17 → 37 for a FileInfo's ~25
    /// members, and those discarded arrays were most of what a listing row allocated.
    /// Enumeration order is insertion order either way, so the JSON is unchanged.
    /// </summary>
    internal static Dictionary<string, object?> ReadProperties(List<PSPropertyInfo> properties)
    {
        var props = new Dictionary<string, object?>(properties.Count);
        foreach (var prop in properties)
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

    // One scratch list per thread for the property walk. Taken, not borrowed: converting a value
    // can run script (a ScriptProperty, a PSObject's ToString) that emits pipeline output, and that
    // output is converted on this same thread before the outer conversion finishes — a re-entrant
    // call finds the slot empty and allocates its own.
    [ThreadStatic] private static List<PSPropertyInfo>? t_propertyBuffer;

    internal static List<PSPropertyInfo> RentPropertyBuffer()
    {
        var buffer = t_propertyBuffer ?? new List<PSPropertyInfo>(64);
        t_propertyBuffer = null;
        return buffer;
    }

    internal static void ReturnPropertyBuffer(List<PSPropertyInfo> buffer)
    {
        // Cleared so a pooled list never pins the last object's members (and through them the
        // object) past its conversion.
        buffer.Clear();
        if (buffer.Capacity <= 1024) t_propertyBuffer = buffer;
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

    // The action and column sets every row of a kind shares. The ELEMENTS are shared (immutable
    // records, like the action singletons above); each row still gets its own List, because
    // ObjectData is handed to the user's runspace as $__LastObjects / $__History / $__Screen, and a
    // List<T> there is mutable — one script's `.Actions.Clear()` on a shared list would strip the
    // actions from every later listing in every session of the daemon. A per-row copy of a
    // template is one array; building the elements per row was most of the cost.
    private static readonly ObjectAction[] FileActionTemplate = [OpenFileAction, ViewFileAction, EditFileAction, CopyPathAction];
    private static readonly ObjectAction[] DatabaseFileActionTemplate = [.. FileActionTemplate, DatabaseAction("FullName")];
    private static readonly ObjectAction[] DirectoryActionTemplate = [CdAction, OpenFolderAction, CopyPathAction];

    /// <summary>A fresh list per call (see the templates above); callers may keep it.</summary>
    internal static List<ObjectAction> FileActions => new(FileActionTemplate);

    /// <summary>File extensions offered the "Database" (read-only SQLite browser) row action.</summary>
    private static readonly string[] DatabaseExtensions = [".sqlite", ".sqlite3", ".db"];

    /// <summary>
    /// Whether a file row should offer the database browser. By extension only: a listing must not
    /// open files to sniff headers, and db.connect checks the header itself before opening.
    /// </summary>
    internal static bool IsDatabaseFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        // A loop, not .Any(lambda): the lambda captured `path`, a closure per listed file.
        foreach (var ext in DatabaseExtensions)
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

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
        new(IsDatabaseFile(path) ? DatabaseFileActionTemplate : FileActionTemplate);

    /// <summary>A fresh list per call (see the templates above); callers may keep it.</summary>
    internal static List<ObjectAction> DirectoryActions => new(DirectoryActionTemplate);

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
            System.Collections.IEnumerable enumerable when value is not string => ConvertFirstItems(enumerable),
            _ => value.ToString()
        };
    }

    /// <summary>
    /// The first <see cref="MaxEnumeratedItems"/> items, converted — what
    /// <c>Cast&lt;object&gt;().Take(10).Select(ConvertPropertyValue).ToList()</c> produced, without its
    /// three iterators and delegate. Same reads: it stops after the tenth item without asking the
    /// source for an eleventh (a lazy source may be expensive, or endless).
    /// </summary>
    private static List<object?> ConvertFirstItems(System.Collections.IEnumerable enumerable)
    {
        var items = new List<object?>();
        foreach (var item in enumerable)
        {
            items.Add(ConvertPropertyValue(item));
            if (items.Count == MaxEnumeratedItems) break;
        }
        return items;
    }

    private const int MaxEnumeratedItems = 10;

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
