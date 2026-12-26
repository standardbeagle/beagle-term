using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Management.Automation;
using System.Text.RegularExpressions;

namespace BeagleTerm.Tbl;

/// <summary>A cell as PowerShell would print it, and what its column sorts by.</summary>
internal static class CellText
{
    /// <summary>As <c>$FormatEnumerationLimit</c>: a collection's first four values, then dots.</summary>
    private const int ListedValues = 4;

    private static readonly Regex Escapes = new Regex("\u001b(?:\\[[0-?]*[ -/]*[@-~]|\\][^\u0007\u001b]*(?:\u0007|\u001b\\\\)|[@-_])");

    /// <summary>The text of <paramref name="value"/>. Never throws: a value that cannot be read is an empty cell, as in a table.</summary>
    public static string Of(object? value)
    {
        try { return Escapes.Replace(Text(value, nested: false), string.Empty).Trim(); }
        catch (Exception ex) when (ex is not PipelineStoppedException) { return string.Empty; }
    }

    private static string Text(object? value, bool nested)
    {
        var o = value is PSObject p ? p.BaseObject : value;
        switch (o)
        {
            case null: return string.Empty;
            case string s: return s;
            case PSCustomObject _: return value!.ToString();
            case double d: return d.ToString("F", CultureInfo.CurrentCulture);
            case float f: return f.ToString("F", CultureInfo.CurrentCulture);
            case decimal m: return m.ToString("F", CultureInfo.CurrentCulture);
            case Enum e: return e.ToString();
            case IFormattable formattable: return formattable.ToString(null, CultureInfo.CurrentCulture);
            case IEnumerable values when !nested:
                var shown = new List<string>();
                foreach (var v in values)
                {
                    if (shown.Count == ListedValues) { shown.Add("\u2026"); break; }
                    shown.Add(Text(v, nested: true));
                }
                return "{" + string.Join(", ", shown) + "}";
            default: return (value as PSObject ?? PSObject.AsPSObject(o)).ToString();
        }
    }

    /// <summary>A number to sort by, or null: the cell's own text orders it.</summary>
    public static double? SortOf(object? value)
    {
        var o = value is PSObject p ? p.BaseObject : value;
        double number;
        switch (o)
        {
            case null: case bool _: case char _: case Enum _: return null;
            case DateTime t: number = t.Ticks / (double)TimeSpan.TicksPerMillisecond; break;
            case DateTimeOffset t: number = t.UtcTicks / (double)TimeSpan.TicksPerMillisecond; break;
            case TimeSpan t: number = t.TotalMilliseconds; break;
            case IConvertible c when o.GetType().IsPrimitive || o is decimal: number = c.ToDouble(CultureInfo.InvariantCulture); break;
            default: return null;
        }
        return double.IsNaN(number) || double.IsInfinity(number) ? (double?)null : number;
    }

    /// <summary>A number a format view wrote as text ("1,234.50"), as it was written in this culture.</summary>
    public static double? Parse(string text) =>
        double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var n) && !double.IsNaN(n) && !double.IsInfinity(n) ? n : (double?)null;

    /// <summary>Whether a value prints as the plain whole number it is, so the cell can be sent as one.</summary>
    public static bool IsPlainInteger(object? value)
    {
        var o = value is PSObject p ? p.BaseObject : value;
        return o is int || o is short || o is ushort || o is byte || o is sbyte || o is uint
            || (o is long l && Math.Abs((double)l) < 9e15) || (o is ulong u && u < 9e15);
    }
}
