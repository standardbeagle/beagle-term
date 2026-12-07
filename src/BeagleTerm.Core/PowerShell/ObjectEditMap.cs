using System.Globalization;
using System.Management.Automation;

namespace BeagleTerm.PowerShell;

/// <summary>A cell a grid may offer to edit: its property, the kind of value it takes, and (enums) the choices.</summary>
public sealed record EditableProperty(string Property, string Kind, IReadOnlyList<string>? Values = null);

/// <summary>
/// The answer to "change this cell to that": the exact command that would do it, or why it cannot be done. The
/// command is what the confirm card shows and what runs — through <c>sm.exec</c>, like anything typed, so it is
/// in the history and the transcript.
/// </summary>
public sealed record EditPlan(bool Editable, string? Command = null, string? Reason = null)
{
    public static EditPlan No(string reason) => new(false, Reason: reason);
}

/// <summary>
/// Which cells of which objects can be written back, and through which <c>Set-*</c> cmdlet. The one table; a
/// grid asks it (<c>sm.grid.editable</c>, <c>sm.grid.editPlan</c>) and never decides for itself. A property not
/// in it is not editable — there is no generic "assign the property" fallback, because assigning a .NET property
/// of a live object (a <c>Process</c>'s priority, a <c>FileInfo</c>'s attributes) bypasses everything a cmdlet
/// checks, and the user would be told nothing ran when something did.
///
/// <para>
/// Every value that reaches the command line is a single-quoted literal (quotes doubled, PowerShell's typographic
/// quotes included), a validated enum name, a <c>$true</c>/<c>$false</c>, an integer or a <c>[datetime]</c> cast of
/// an invariant timestamp — never text spliced in raw. The identity (the file's full path, the service's name) is
/// read from the live object, never from the grid's cells.
/// </para>
/// </summary>
public static class ObjectEditMap
{
    private delegate string? Build(PSObject obj, string property, string literal);

    private sealed record Entry(
        Func<PSObject, bool> Matches,
        string? Property,
        Func<PSObject, string, string?> KindOf,
        IReadOnlyList<string>? Values,
        Build Command,
        Func<string, string?>? Validate = null);

    private static readonly string[] ServiceTypes = ["System.ServiceProcess.ServiceController"];
    private static readonly string[] FileTypes = ["System.IO.FileInfo"];
    private static readonly string[] DirectoryTypes = ["System.IO.DirectoryInfo"];
    private static readonly string[] StartupTypes = ["Automatic", "AutomaticDelayedStart", "Manual", "Disabled"];
    private static readonly string[] ServiceStatuses = ["Running", "Stopped", "Paused"];

    private static readonly Entry[] Entries =
    [
        // Services: Set-Service.
        new(o => Is(o, ServiceTypes), "StartType", Fixed("enum"), StartupTypes,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Service -Name {n} -StartupType {v}" : null),
        new(o => Is(o, ServiceTypes), "Status", Fixed("enum"), ServiceStatuses,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Service -Name {n} -Status {v}" : null),
        new(o => Is(o, ServiceTypes), "DisplayName", Fixed("string"), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Service -Name {n} -DisplayName {v}" : null, NotEmpty),
        new(o => Is(o, ServiceTypes), "Description", Fixed("string"), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Service -Name {n} -Description {v}" : null),

        // Files and folders: Rename-Item, Set-ItemProperty.
        new(o => Is(o, FileTypes) || Is(o, DirectoryTypes), "Name", Fixed("string"), null,
            (o, _, v) => Ident(o, "FullName") is { } p ? $"Rename-Item -LiteralPath {p} -NewName {v}" : null, ValidFileName),
        new(o => Is(o, FileTypes), "IsReadOnly", Fixed("bool"), null,
            (o, _, v) => Ident(o, "FullName") is { } p ? $"Set-ItemProperty -LiteralPath {p} -Name IsReadOnly -Value {v}" : null),
        new(o => Is(o, FileTypes) || Is(o, DirectoryTypes), "LastWriteTime", Fixed("datetime"), null,
            (o, _, v) => Ident(o, "FullName") is { } p ? $"Set-ItemProperty -LiteralPath {p} -Name LastWriteTime -Value {v}" : null),
        new(o => Is(o, FileTypes) || Is(o, DirectoryTypes), "CreationTime", Fixed("datetime"), null,
            (o, _, v) => Ident(o, "FullName") is { } p ? $"Set-ItemProperty -LiteralPath {p} -Name CreationTime -Value {v}" : null),

        // Aliases and variables of the session: Set-Alias, Set-Variable.
        new(o => Is(o, ["System.Management.Automation.AliasInfo"]), "Definition", Fixed("string"), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Alias -Name {n} -Value {v} -Scope Global" : null, NotEmpty),
        new(o => Is(o, ["System.Management.Automation.PSVariable"]), "Value",
            (o, p) => ScalarKind(o.Properties[p]?.Value, allowNull: true), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-Variable -Name {n} -Value {v} -Scope Global" : null),

        // Environment variables (Get-ChildItem Env:): Set-Item on the Env: drive.
        new(o => ProviderOf(o) == "Environment" && Is(o, ["System.Collections.DictionaryEntry"]), "Value", Fixed("string"), null,
            (o, _, v) => Ident(o, "Key", "Env:") is { } n ? $"Set-Item -LiteralPath {n} -Value {v}" : null),

        // Local accounts (Get-LocalUser): Set-LocalUser.
        new(o => Is(o, ["Microsoft.PowerShell.Commands.LocalUser"]), "Description", Fixed("string"), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-LocalUser -Name {n} -Description {v}" : null),
        new(o => Is(o, ["Microsoft.PowerShell.Commands.LocalUser"]), "FullName", Fixed("string"), null,
            (o, _, v) => Ident(o, "Name") is { } n ? $"Set-LocalUser -Name {n} -FullName {v}" : null),

        // Registry values (Get-ItemProperty HKCU:\…): every value property, by its current type.
        new(o => ProviderOf(o) == "Registry" && o.Properties["PSPath"]?.Value is string, null,
            (o, p) => p.StartsWith("PS", StringComparison.Ordinal) ? null : ScalarKind(o.Properties[p]?.Value, allowNull: false), null,
            (o, p, v) => Ident(o, "PSPath") is { } path ? $"Set-ItemProperty -LiteralPath {path} -Name {Quote(p)} -Value {v}" : null),
    ];

    /// <summary>The cells of <paramref name="obj"/> that can be edited (empty: none).</summary>
    public static IReadOnlyList<EditableProperty> EditableFor(PSObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var result = new List<EditableProperty>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Entries)
        {
            if (!SafeMatch(entry, obj)) continue;
            if (entry.Property is { } named)
            {
                if (obj.Properties[named] is null || !seen.Add(named)) continue;
                if (entry.KindOf(obj, named) is { } kind) result.Add(new EditableProperty(named, kind, entry.Values));
                continue;
            }
            foreach (var p in obj.Properties)
            {
                if (seen.Contains(p.Name)) continue;
                if (entry.KindOf(obj, p.Name) is { } kind && seen.Add(p.Name))
                    result.Add(new EditableProperty(p.Name, kind, entry.Values));
                if (result.Count >= 64) break;
            }
        }
        return result;
    }

    /// <summary>The command that sets <paramref name="property"/> of <paramref name="obj"/> to <paramref name="value"/>.</summary>
    public static EditPlan Plan(PSObject obj, string property, string? value)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (string.IsNullOrEmpty(property)) return EditPlan.No("No property named");
        value ??= "";
        if (value.Length > MaxValueChars) return EditPlan.No($"The value is longer than {MaxValueChars} characters");
        if (value.IndexOfAny(['\r', '\n', '\0']) >= 0) return EditPlan.No("The value cannot span lines");

        foreach (var entry in Entries)
        {
            if (!SafeMatch(entry, obj)) continue;
            string actual;
            if (entry.Property is { } named)
            {
                if (!string.Equals(named, property, StringComparison.OrdinalIgnoreCase)) continue;
                actual = named;
            }
            else
            {
                var p = obj.Properties[property];
                if (p is null) continue;
                actual = p.Name;
            }
            if (entry.KindOf(obj, actual) is not { } kind) continue;

            if (entry.Validate?.Invoke(value) is { } invalid) return EditPlan.No(invalid);
            if (Literal(kind, value, entry.Values, out var literal) is { } bad) return EditPlan.No(bad);
            var command = entry.Command(obj, actual, literal);
            return command is null
                ? EditPlan.No("The object does not say which item it is")
                : new EditPlan(true, command);
        }
        return EditPlan.No($"'{property}' cannot be edited here: no Set- command is known for it");
    }

    internal const int MaxValueChars = 4096;

    /// <summary>A PowerShell single-quoted literal of <paramref name="s"/> (every kind of single quote doubled).</summary>
    public static string Quote(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 2);
        sb.Append('\'');
        foreach (var c in s)
        {
            sb.Append(c);
            // ' and PowerShell's other single quotes (‘ ’ ‚ ‛) all close a literal; doubling escapes each.
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        sb.Append('\'');
        return sb.ToString();
    }

    private static string? Literal(string kind, string value, IReadOnlyList<string>? values, out string literal)
    {
        literal = "";
        switch (kind)
        {
            case "string":
                literal = Quote(value);
                return null;
            case "enum":
                var match = values?.FirstOrDefault(v => string.Equals(v, value.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match is null) return $"'{value}' is not one of: {string.Join(", ", values ?? [])}";
                literal = match;
                return null;
            case "bool":
                switch (value.Trim().ToLowerInvariant())
                {
                    case "true" or "$true" or "1" or "yes": literal = "$true"; return null;
                    case "false" or "$false" or "0" or "no": literal = "$false"; return null;
                    default: return "Expected true or false";
                }
            case "int":
                if (!long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                    return "Expected a whole number";
                literal = n.ToString(CultureInfo.InvariantCulture);
                return null;
            case "datetime":
                if (!DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)
                    && !DateTime.TryParse(value.Trim(), CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out d))
                    return "Expected a date and time (for example 2024-05-01 14:30)";
                literal = $"([datetime]'{d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)}')";
                return null;
            default:
                return "Not editable";
        }
    }

    private static Func<PSObject, string, string?> Fixed(string kind) => (_, _) => kind;

    private static string? ScalarKind(object? value, bool allowNull)
    {
        if (value is PSObject p) value = p.BaseObject;
        return value switch
        {
            null => allowNull ? "string" : null,
            string => "string",
            bool => "bool",
            int or long or short or uint or ushort or byte => "int",
            _ => null,
        };
    }

    private static bool SafeMatch(Entry entry, PSObject obj)
    {
        try { return entry.Matches(obj); }
        catch { return false; }
    }

    private static bool Is(PSObject obj, IReadOnlyList<string> typeNames)
    {
        foreach (var name in obj.TypeNames)
        {
            var bare = name.StartsWith("Deserialized.", StringComparison.Ordinal) ? name["Deserialized.".Length..] : name;
            foreach (var t in typeNames)
                if (string.Equals(bare, t, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string? ProviderOf(PSObject obj)
    {
        var provider = obj.Properties["PSProvider"]?.Value;
        if (provider is PSObject p) provider = p.BaseObject;
        var name = provider switch
        {
            ProviderInfo info => info.Name,
            null => null,
            _ => provider.ToString(),
        };
        if (name is null) return null;
        // "Microsoft.PowerShell.Core\Registry" or "Registry".
        var slash = name.LastIndexOf('\\');
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    /// <summary>The quoted identity value read from the live object, or null when it has none.</summary>
    private static string? Ident(PSObject obj, string property, string prefix = "")
    {
        var value = obj.Properties[property]?.Value;
        if (value is PSObject p) value = p.BaseObject;
        var text = value?.ToString();
        if (string.IsNullOrEmpty(text) || text.IndexOfAny(['\r', '\n', '\0']) >= 0) return null;
        return Quote(prefix + text);
    }

    private static string? NotEmpty(string value) => string.IsNullOrWhiteSpace(value) ? "The value cannot be empty" : null;

    private static string? ValidFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "A name cannot be empty";
        if (value is "." or "..") return "That is not a name";
        if (value.IndexOfAny(['/', '\\']) >= 0) return "A new name cannot contain a path separator";
        return null;
    }
}
