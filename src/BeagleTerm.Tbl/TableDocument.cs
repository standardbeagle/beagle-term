using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management.Automation;
using System.Text;

namespace BeagleTerm.Tbl;

/// <summary>
/// The document <c>bctl widget publish</c> takes (docs/features/surfaces.md, Published widgets), inside the session
/// server's own limits, so a large output is shown in part rather than refused. Whatever is cut, the caption says so.
/// </summary>
internal static class TableDocument
{
    public const int MaxRows = 500;
    public const int MaxColumns = 24;
    public const int MaxCellChars = 500;
    public const int MaxLabelChars = 80;
    /// <summary>Under the session server's 256 KiB, which also counts what it adds.</summary>
    public const int MaxChars = 240 * 1024;

    public static string Build(string title, List<TableColumn> columns, IReadOnlyList<PSObject> kept, long seen)
    {
        var shown = columns.Take(MaxColumns).ToList();
        var numeric = new int[shown.Count];
        var filled = new int[shown.Count];
        var rows = new StringBuilder();
        var count = 0;
        var cut = 0;
        // Room for the columns, the title and the caption, which are written once the rows are known.
        var room = MaxChars - 2000 - shown.Sum(c => 6 * Math.Min(c.Label.Length, MaxLabelChars) + 60);
        for (; count < kept.Count; count++)
        {
            var row = Row(count, kept[count], shown, numeric, filled, ref cut);
            if (rows.Length + row.Length + 1 > room && count > 0) break;
            if (count > 0) rows.Append(',');
            rows.Append(row);
        }

        var json = new StringBuilder(rows.Length + 4000);
        json.Append("{\"kind\":\"table\",\"title\":").Append(Json.Text(title)).Append(",\"columns\":[");
        for (var i = 0; i < shown.Count; i++)
        {
            var label = shown[i].Label;
            var align = shown[i].Align ?? (filled[i] > 0 && numeric[i] == filled[i] ? "right" : null);
            json.Append(i == 0 ? "" : ",").Append("{\"key\":\"c").Append(i).Append("\",\"label\":")
                .Append(Json.Text(label.Length > MaxLabelChars ? label.Substring(0, MaxLabelChars) : label));
            if (align is not null) json.Append(",\"align\":\"").Append(align).Append('"');
            json.Append('}');
        }
        json.Append("],\"rows\":[").Append(rows).Append(']');
        var caption = Caption(count, seen, shown.Count, columns.Count, cut);
        if (caption.Length > 0) json.Append(",\"caption\":").Append(Json.Text(caption));
        return json.Append('}').ToString();
    }

    private static string Row(int index, PSObject o, List<TableColumn> columns, int[] numeric, int[] filled, ref int cut)
    {
        var cells = new StringBuilder();
        var sorts = new StringBuilder();
        for (var i = 0; i < columns.Count; i++)
        {
            object? value;
            try { value = columns[i].Value(o); }
            catch (Exception ex) when (ex is not PipelineStoppedException) { continue; } // PowerShell leaves such a cell empty too
            var worded = value as Worded;
            var text = CellText.Of(worded is null ? value : worded.Shown);
            if (text.Length == 0) continue;
            filled[i]++;
            var sort = worded is null ? CellText.SortOf(value) : CellText.SortOf(worded.Property) ?? CellText.SortOf(worded.Shown) ?? CellText.Parse(text);
            if (sort is not null) numeric[i]++;
            cells.Append(cells.Length == 0 ? "" : ",").Append("\"c").Append(i).Append("\":");
            if (worded is null && CellText.IsPlainInteger(value))
            {
                cells.Append(sort!.Value.ToString("R", CultureInfo.InvariantCulture));
                continue;
            }
            if (text.Length > MaxCellChars)
            {
                cut++;
                var end = char.IsHighSurrogate(text[MaxCellChars - 2]) ? MaxCellChars - 2 : MaxCellChars - 1;
                text = text.Substring(0, end) + "\u2026";
            }
            cells.Append(Json.Text(text));
            if (sort is { } number)
                sorts.Append(sorts.Length == 0 ? "" : ",").Append("\"c").Append(i).Append("\":").Append(number.ToString("R", CultureInfo.InvariantCulture));
        }
        var row = new StringBuilder("{\"id\":\"").Append(index).Append("\",\"cells\":{").Append(cells).Append('}');
        if (sorts.Length > 0) row.Append(",\"sort\":{").Append(sorts).Append('}');
        return row.Append('}').ToString();
    }

    internal static string Caption(int rows, long seen, int columns, int allColumns, int cut)
    {
        var said = new List<string>();
        if (rows < seen) said.Add("Showing the first " + N(rows) + " of " + N(seen) + " rows.");
        if (columns < allColumns) said.Add("Showing the first " + N(columns) + " of " + N(allColumns) + " columns.");
        if (cut > 0) said.Add(cut == 1 ? "1 long value was shortened." : N(cut) + " long values were shortened.");
        return string.Join(" ", said);
    }

    private static string N(long n) => n.ToString("N0", CultureInfo.CurrentCulture);
}

/// <summary>JSON text in plain ASCII, so no console encoding can change it on its way.</summary>
internal static class Json
{
    public static string Text(string s)
    {
        var b = new StringBuilder(s.Length + 2).Append('"');
        foreach (var c in s)
        {
            // What the session server's own writer escapes too: its size limit is counted on the escaped text.
            if (c < ' ' || c > '~' || c == '"' || c == '\\' || c == '<' || c == '>' || c == '&' || c == '\'' || c == '+' || c == '`')
                b.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else b.Append(c);
        }
        return b.Append('"').ToString();
    }
}
