using System;
using System.Collections.Generic;
using System.Linq;
using System.Management.Automation;

namespace BeagleTerm.Tbl;

/// <summary>One column: its heading, and how a row's value is read.</summary>
internal sealed class TableColumn
{
    public TableColumn(string label, string? align, Func<PSObject, object?> value, bool computed)
    {
        Label = label;
        Align = align;
        Value = value;
        Computed = computed;
    }

    public string Label { get; }
    /// <summary><c>left</c>, <c>right</c>, <c>center</c>, or null: by what the column holds.</summary>
    public string? Align { get; }
    public Func<PSObject, object?> Value { get; }
    /// <summary>The value is text a format view made, so a number has to be read back out of it to sort by.</summary>
    public bool Computed { get; }
}

/// <summary>
/// Which columns a table gets: what <c>Format-Table</c> would show. The type's table view, else its default display
/// properties, else every property. As there, the first object decides for all of them.
/// </summary>
internal static class TableColumns
{
    private const string Deserialized = "Deserialized.";

    public static List<TableColumn> For(PSObject first, Func<string, IEnumerable<PSObject>> formatViews)
    {
        if (IsScalar(first.BaseObject)) return new List<TableColumn> { new TableColumn("Value", null, o => o, computed: false) };
        foreach (var type in first.TypeNames.ToArray())
        {
            // An object from another computer is shown as the live one is.
            var name = type.StartsWith(Deserialized, StringComparison.Ordinal) ? type.Substring(Deserialized.Length) : type;
            if (name == "System.Object" || name == "System.Management.Automation.PSCustomObject") continue;
            var table = formatViews(name).Select(v => v.BaseObject).OfType<ExtendedTypeDefinition>()
                .SelectMany(d => d.FormatViewDefinition).Select(v => v.Control).OfType<TableControl>().FirstOrDefault();
            if (table is not null && FromView(table) is { Count: > 0 } columns) return columns;
        }
        var names = DefaultDisplayProperties(first) ?? first.Properties.Where(p => p.IsGettable).Select(p => p.Name).ToList();
        return names.Count > 0
            ? names.Select(n => new TableColumn(n, null, Property(n), computed: false)).ToList()
            : new List<TableColumn> { new TableColumn("Value", null, o => o, computed: false) };
    }

    private static List<TableColumn> FromView(TableControl table)
    {
        var columns = new List<TableColumn>();
        if (table.Rows.Count == 0) return columns;
        for (var i = 0; i < table.Rows[0].Columns.Count; i++)
        {
            var column = table.Rows[0].Columns[i];
            var header = i < table.Headers.Count ? table.Headers[i] : null;
            var entry = column.DisplayEntry;
            var label = string.IsNullOrWhiteSpace(header?.Label) ? entry.Value.Trim() : header!.Label;
            var align = AlignOf(column.Alignment) ?? AlignOf(header?.Alignment ?? Alignment.Undefined);
            if (entry.ValueType == DisplayEntryValueType.Property)
            {
                columns.Add(new TableColumn(label, align, Property(entry.Value), computed: false));
                continue;
            }
            var script = ScriptBlock.Create(entry.Value);
            var property = Property(label);
            columns.Add(new TableColumn(label, align, o =>
            {
                var shown = script.InvokeWithContext(null, new List<PSVariable> { new PSVariable("_", o) }).FirstOrDefault();
                // A view that only words a property of the same name ("LastWriteTime") still sorts by the property.
                return new Worded(shown, Try(property, o));
            }, computed: true));
        }
        return columns;
    }

    private static string? AlignOf(Alignment a) =>
        a == Alignment.Left ? "left" : a == Alignment.Right ? "right" : a == Alignment.Center ? "center" : null;

    private static Func<PSObject, object?> Property(string name) => o => o.Properties[name]?.Value;

    private static object? Try(Func<PSObject, object?> read, PSObject o)
    {
        try { return read(o); }
        catch (Exception ex) when (ex is not PipelineStoppedException) { return null; }
    }

    private static List<string>? DefaultDisplayProperties(PSObject o) =>
        o.Members["PSStandardMembers"] is PSMemberSet standard
        && standard.Members["DefaultDisplayPropertySet"] is PSPropertySet { ReferencedPropertyNames: { Count: > 0 } names }
            ? names.ToList() : null;

    private static bool IsScalar(object value) =>
        value is string || value is decimal || value is DateTime || value is DateTimeOffset || value is TimeSpan || value is Guid
        || value is Enum || value is Uri || value is Version || value.GetType().IsPrimitive;
}

/// <summary>What a view's script made of a row, and the property it words, if any.</summary>
internal sealed class Worded
{
    public Worded(object? shown, object? property)
    {
        Shown = shown;
        Property = property;
    }

    public object? Shown { get; }
    public object? Property { get; }
}
