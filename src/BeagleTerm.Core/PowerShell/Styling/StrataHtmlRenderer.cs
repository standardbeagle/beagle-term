using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Net;
using System.Text;
using Strata;
using Strata.Adapters.PSObject;
using Strata.Core;
using Strata.Core.Properties;
using Strata.Properties.Styling;

namespace BeagleTerm.PowerShell.Styling;

/// <summary>What a render produced: the HTML, how many rows it holds, and whether rows or bytes were cut.</summary>
public sealed record StyledRender(string Html, int Rows, bool Truncated);

/// <summary>
/// Projects result objects through a Strata cascade to HTML: Strata has a Spectre and a Terminal.Gui projection but
/// no HTML one, so this is it (a candidate to move upstream as <c>Strata.Render.Html</c>).
///
/// <para>The tree the stylesheet sees:</para>
/// <code>
/// Result                       the whole result
///   &lt;Type&gt;                     one per object: Process, FileInfo, ServiceController … (the PSObject adapter's Kind),
///                                attributes are the object's own members ([CPU > 50], [Status="Stopped"])
///     Cell.&lt;Column&gt;            one per shown column; attributes Name, Value (the raw value) and Text
/// </code>
/// <para>
/// so <c>Process[CPU &gt; 100] { color: red }</c>, <c>ServiceController[Status="Stopped"] Cell.Status { font-style:
/// italic }</c> and <c>Cell:first-child { font-weight: bold }</c> all mean what they say.
/// </para>
///
/// <para>
/// The HTML is a table built here, never text from the stylesheet: every style is written from a TYPED computed
/// value (a parsed color, a length, a keyword from a closed set) and every text is HTML-encoded, so neither a
/// stylesheet nor an object can inject markup or a style the projection did not write. Theme colors stay themed:
/// an ANSI color name (<c>red</c>, <c>brightcyan</c>) is the terminal palette's CSS variable, not a fixed RGB.
/// </para>
///
/// <para>
/// Reads member values of live objects (attribute selectors, cell text), which can run script properties, so the
/// caller holds the session's runspace gate and sets the thread's default runspace.
/// </para>
/// </summary>
public static class StrataHtmlRenderer
{
    public const int MaxRows = 2_000;
    public const int MaxColumns = 64;
    public const int MaxCellChars = 512;
    public const int MaxHtmlChars = 2 * 1024 * 1024;

    private static readonly string[] AnsiNames =
    [
        "black", "red", "green", "yellow", "blue", "magenta", "cyan", "white",
        "bright-black", "bright-red", "bright-green", "bright-yellow", "bright-blue", "bright-magenta", "bright-cyan", "bright-white",
    ];

    /// <summary>The root object of the tree; its children are the rows.</summary>
    public sealed class StyledResult
    {
        internal StyledResult(IReadOnlyList<PSObject> rows) => Rows = rows;
        public IReadOnlyList<PSObject> Rows { get; }
        public int Count => Rows.Count;
    }

    /// <summary>One cell: a shown column of one row.</summary>
    public sealed class StyledCell
    {
        internal StyledCell(string name, object? value, string text) { Name = name; Value = value; Text = text; }
        public string Name { get; }
        public object? Value { get; }
        public string Text { get; }
    }

    /// <summary>
    /// Renders <paramref name="rows"/> with <paramref name="columns"/> (the grid's shown columns; when empty, the
    /// first row's properties) through <paramref name="sheet"/>. <paramref name="redact"/> is applied to every text.
    /// </summary>
    public static StyledRender Render(IReadOnlyList<PSObject> rows, IReadOnlyList<string> columns, ObjectStylesheet sheet,
        Func<string, string>? redact = null)
    {
        redact ??= static s => s;
        var truncated = rows.Count > MaxRows;
        var shown = truncated ? rows.Take(MaxRows).ToList() : rows.ToList();
        var cols = (columns.Count > 0 ? columns : DefaultColumns(shown)).Take(MaxColumns).ToList();

        var root = new PSObject(new StyledResult(shown));
        var cells = new Dictionary<PSObject, PSObject[]>(ReferenceEqualityComparer.Instance);
        foreach (var row in shown)
        {
            if (cells.ContainsKey(row)) continue;
            cells[row] = cols.Select(c =>
            {
                var value = ReadMember(row, c);
                return new PSObject(new StyledCell(c, value, redact(CellText(value))));
            }).ToArray();
        }

        var adapter = PsObjectTreeAdapter.Create(new PsObjectTreeAdapter.Options
        {
            Children = parent => parent.BaseObject switch
            {
                StyledResult r => r.Rows,
                StyledCell => [],
                _ => cells.TryGetValue(parent, out var list) ? list : [],
            },
            Kind = o => o.BaseObject switch
            {
                StyledResult => "Result",
                StyledCell => "Cell",
                _ => PsObjectTreeAdapter.DefaultKind(o),
            },
            KindHierarchy = o => o.BaseObject switch
            {
                StyledResult => ["Result"],
                StyledCell => ["Cell"],
                _ => PsObjectTreeAdapter.DefaultKindHierarchy(o),
            },
            Id = o => o.BaseObject is StyledResult or StyledCell ? null : SafeId(o),
            Classes = o => o.BaseObject is StyledCell cell ? [ClassName(cell.Name)] : [],
        });

        var tree = adapter.Wrap(root);
        var styles = new Cascade(ObjectStylesheet.Registry).Compute(tree, sheet.Sheet);

        var html = new StringBuilder();
        html.Append("<table class=\"strata-result\"").Append(StyleAttr(styles, tree)).Append('>');
        html.Append("<thead><tr>");
        foreach (var c in cols) html.Append("<th>").Append(WebUtility.HtmlEncode(redact(c))).Append("</th>");
        html.Append("</tr></thead><tbody>");
        var rendered = 0;
        foreach (var rowNode in tree.Children)
        {
            if (html.Length > MaxHtmlChars) { truncated = true; break; }
            rendered++;
            if (IsHidden(styles, rowNode)) continue;
            html.Append("<tr").Append(StyleAttr(styles, rowNode)).Append('>');
            foreach (var cellNode in rowNode.Children)
            {
                // The adapter may hand back the wrapper or the object it wraps.
                var cell = (StyledCell)(cellNode.Underlying is PSObject wrapped ? wrapped.BaseObject : cellNode.Underlying!);
                html.Append("<td");
                if (IsHidden(styles, cellNode)) html.Append(" hidden");
                html.Append(StyleAttr(styles, cellNode)).Append('>')
                    .Append(WebUtility.HtmlEncode(cell.Text)).Append("</td>");
            }
            html.Append("</tr>");
        }
        html.Append("</tbody></table>");
        return new StyledRender(html.ToString(), rendered, truncated);
    }

    private static IEnumerable<string> DefaultColumns(IReadOnlyList<PSObject> rows)
    {
        if (rows.Count == 0) return [];
        var first = rows[0];
        if (first.BaseObject is string || first.BaseObject.GetType().IsPrimitive) return ["Value"];
        try { return first.Properties.Select(p => p.Name).ToList(); }
        catch { return ["Value"]; }
    }

    private static object? ReadMember(PSObject row, string name)
    {
        if (name == "Value" && (row.BaseObject is string || row.BaseObject.GetType().IsPrimitive)) return row.BaseObject;
        try { return row.Properties[name]?.Value; }
        catch { return null; } // a getter that throws is an empty cell, not a failed render
    }

    private static string? SafeId(PSObject o)
    {
        try { return PsObjectTreeAdapter.DefaultId(o); }
        catch { return null; }
    }

    internal static string CellText(object? value)
    {
        var text = value switch
        {
            null => "",
            PSObject p when p.BaseObject is not PSCustomObject => CellText(p.BaseObject),
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.CurrentCulture),
            IEnumerable e => string.Join(", ", e.Cast<object?>().Take(16).Select(x => x?.ToString() ?? "")),
            _ => value.ToString() ?? "",
        };
        text = text.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length > MaxCellChars ? text[..MaxCellChars] + "…" : text;
    }

    /// <summary>A column name as a class selector can name it: letters, digits, '-' and '_', else '_'.</summary>
    internal static string ClassName(string column)
    {
        var sb = new StringBuilder(column.Length);
        foreach (var ch in column) sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        if (sb.Length == 0 || char.IsAsciiDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }

    private static bool IsHidden(ICascadeResult styles, ITreeNode node) =>
        styles.TryGetComputed<EnumValue>(node, LayoutProperties.Display, out var d) && d.Value == "none";

    /// <summary>The node's computed styles as an inline <c>style</c> attribute, written only from typed values.</summary>
    internal static string StyleAttr(ICascadeResult styles, ITreeNode node)
    {
        var css = new StringBuilder();
        if (Color(styles, node, StylingProperties.Color) is { } color) css.Append("color:").Append(color).Append(';');
        if (Color(styles, node, StylingProperties.Background) is { } bg) css.Append("background:").Append(bg).Append(';');

        var weight = Keyword(styles, node, StylingProperties.FontWeight);
        if (weight is "bold" or "bolder" || int.TryParse(weight, out var w) && w >= 600) css.Append("font-weight:700;");
        if (Keyword(styles, node, StylingProperties.FontStyle) is "italic" or "oblique") css.Append("font-style:italic;");
        switch (Keyword(styles, node, StylingProperties.TextDecoration))
        {
            case "underline": css.Append("text-decoration:underline;"); break;
            case "strikethrough" or "line-through": css.Append("text-decoration:line-through;"); break;
        }
        if (Keyword(styles, node, StylingProperties.TextAlign) is ("right" or "center") and var align)
            css.Append("text-align:").Append(align).Append(';');
        if (Keyword(styles, node, StylingProperties.Wrap) == "nowrap") css.Append("white-space:nowrap;");
        if (Keyword(styles, node, StylingProperties.Overflow) is ("hidden" or "ellipsis") and var overflow)
        {
            css.Append("overflow:hidden;");
            if (overflow == "ellipsis") css.Append("text-overflow:ellipsis;white-space:nowrap;");
        }

        AppendBox(css, styles, node, "padding",
            StylingProperties.PaddingTop, StylingProperties.PaddingRight, StylingProperties.PaddingBottom, StylingProperties.PaddingLeft);

        var border = Keyword(styles, node, StylingProperties.BorderStyle);
        if (border is not (null or "none" or "hidden"))
        {
            var lineStyle = border switch { "double" => "double", "dashed" => "dashed", "dotted" => "dotted", _ => "solid" };
            var width = border == "heavy" ? "2px" : "1px";
            var borderColor = Color(styles, node, StylingProperties.BorderColor) ?? "currentColor";
            css.Append("border:").Append(width).Append(' ').Append(lineStyle).Append(' ').Append(borderColor).Append(';');
            if (border == "rounded") css.Append("border-radius:4px;");
        }

        foreach (var (property, cssName) in new[]
                 {
                     (LayoutProperties.Width, "width"), (LayoutProperties.MinWidth, "min-width"), (LayoutProperties.MaxWidth, "max-width"),
                 })
        {
            if (Length(styles, node, property, horizontal: true) is { } len) css.Append(cssName).Append(':').Append(len).Append(';');
        }

        return css.Length == 0 ? "" : $" style=\"{css}\"";
    }

    private static void AppendBox(StringBuilder css, ICascadeResult styles, ITreeNode node, string name,
        string top, string right, string bottom, string left)
    {
        var t = Length(styles, node, top, horizontal: false);
        var r = Length(styles, node, right, horizontal: true);
        var b = Length(styles, node, bottom, horizontal: false);
        var l = Length(styles, node, left, horizontal: true);
        if (t is null && r is null && b is null && l is null) return;
        css.Append(name).Append(':').Append(t ?? "0").Append(' ').Append(r ?? "0").Append(' ')
            .Append(b ?? "0").Append(' ').Append(l ?? "0").Append(';');
    }

    /// <summary>A length in terminal cells as CSS: a cell is <c>1ch</c> across and <c>1lh</c>-ish (1.2em) down.</summary>
    private static string? Length(ICascadeResult styles, ITreeNode node, string property, bool horizontal)
    {
        if (!styles.TryGetComputed<LengthValue>(node, property, out var v)) return null;
        if (v.Value == 0 || double.IsNaN(v.Value) || double.IsInfinity(v.Value)) return null;
        var n = Math.Clamp(v.Value, -1000, 1000).ToString("0.##", CultureInfo.InvariantCulture);
        return v.Unit switch
        {
            LengthUnit.Cells => horizontal ? n + "ch" : (Math.Clamp(v.Value, -1000, 1000) * 1.2).ToString("0.##", CultureInfo.InvariantCulture) + "em",
            LengthUnit.Percent => n + "%",
            _ => null,
        };
    }

    private static string? Keyword(ICascadeResult styles, ITreeNode node, string property) =>
        styles.TryGetComputed<EnumValue>(node, property, out var v) ? v.Value : null;

    /// <summary>A color as CSS, or null for transparent (the initial "terminal default").</summary>
    internal static string? Color(ICascadeResult styles, ITreeNode node, string property)
    {
        if (!styles.TryGetComputed<ColorValue>(node, property, out var c) || c.A == 0) return null;
        if (c.AnsiIndex is { } i && i is >= 0 and < 16) return $"var(--ansi-{AnsiNames[i]})";
        return c.IsOpaque
            ? $"#{c.R:x2}{c.G:x2}{c.B:x2}"
            : $"rgba({c.R},{c.G},{c.B},{(c.A / 255.0).ToString("0.###", CultureInfo.InvariantCulture)})";
    }
}
