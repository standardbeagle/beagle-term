using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// A <b>published widget</b>: a named table, list or chart another program keeps in the window — agnt's
/// incident list, its proxy table, its process table (docs/features/surfaces.md § Published widgets).
///
/// <para>
/// It is a surface (<see cref="SurfaceRecord.Published"/>), so ownership, placement, the broadcast, the
/// window's drawing and every store bound are the surface store's. What publishing adds is that the
/// document is TYPED: the daemon validates it against one schema per kind and rebuilds it from what it
/// accepted — unknown fields dropped, text stripped of control characters and cut to length, cells only
/// scalars — so the window renders a document it can trust the shape of, never one it has to tolerate.
/// And it outlives its publisher: when the owner exits the widget stays, read-only and marked ended,
/// inside the store's ended-record bounds (<see cref="SurfaceStore.MaxEnded"/>, <see cref="SurfaceStore.EndedTtl"/>).
/// </para>
/// <para>
/// Anything malformed is REFUSED with what was wrong, never silently half-shown: a publisher learns its
/// table did not land rather than the user seeing a different one.
/// </para>
/// </summary>
internal static class PublishedWidget
{
    internal const int MaxColumns = 24;
    internal const int MaxRows = 500;
    internal const int MaxItems = 500;
    internal const int MaxSeries = 12;
    internal const int MaxPoints = 2000;
    internal const int MaxCellChars = 500;
    internal const int MaxLabelChars = 80;
    internal const int MaxDetailChars = 500;
    internal const int MaxCaptionChars = 500;
    internal const int MaxRowIdChars = 128;

    internal static readonly string[] Kinds = ["table", "list", "chart"];

    /// <summary>The status a row or item may carry; the window colours it, nothing else reads it.</summary>
    internal static readonly string[] Statuses = ["ok", "info", "warn", "error", "muted"];

    private static readonly string[] Aligns = ["left", "right", "center"];
    private static readonly string[] ChartTypes = ["line", "area", "bar", "scatter", "pie"];

    /// <summary>What a document came to: the surface it is stored as, or what was wrong with it.</summary>
    internal sealed record Outcome(string? Kind, string? Title, JsonElement Data, JsonElement? Actions, string? Error);

    private static Outcome Bad(string error) => new(null, null, default, null, error);

    /// <summary>
    /// Validates <paramref name="doc"/> and rebuilds it from what was accepted. The result's
    /// <see cref="Outcome.Data"/> is what the window is sent; <see cref="Outcome.Actions"/> is passed
    /// to the surface action parser unchanged (it has its own bounds and refusals).
    /// </summary>
    internal static Outcome Sanitize(JsonElement? doc)
    {
        if (doc is not { ValueKind: JsonValueKind.Object } d) return Bad("'document' must be a JSON object");
        var kind = Str(d, "kind") ?? "table";
        if (!Kinds.Contains(kind)) return Bad($"document.kind must be one of {string.Join(", ", Kinds)}");

        var data = new JsonObject();
        var error = kind switch
        {
            "table" => Table(d, data),
            "list" => List(d, data),
            _ => Chart(d, data),
        };
        if (error is not null) return Bad(error);
        if (d.TryGetProperty("caption", out var cap))
        {
            if (cap.ValueKind != JsonValueKind.String) return Bad("document.caption must be a string");
            data["caption"] = Clean(cap.GetString(), MaxCaptionChars);
        }
        string? title = null;
        if (d.TryGetProperty("title", out var t))
        {
            if (t.ValueKind != JsonValueKind.String) return Bad("document.title must be a string");
            title = t.GetString();
        }
        JsonElement? actions = d.TryGetProperty("actions", out var a) && a.ValueKind != JsonValueKind.Null ? a : null;
        return new(kind, title, JsonSerializer.SerializeToElement(data), actions, null);
    }

    private static string? Table(JsonElement d, JsonObject data)
    {
        if (!d.TryGetProperty("columns", out var cols) || cols.ValueKind != JsonValueKind.Array)
            return "a table needs document.columns: [{key, label}]";
        var colCount = cols.GetArrayLength();
        if (colCount is 0 or > MaxColumns) return $"a table needs 1-{MaxColumns} columns";
        if (!d.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return "a table needs document.rows: [{id?, status?, cells}]";
        if (rows.GetArrayLength() > MaxRows) return $"a table holds at most {MaxRows} rows";

        var columns = new JsonArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in cols.EnumerateArray())
        {
            string? key, label;
            string? align = null;
            if (c.ValueKind == JsonValueKind.String) key = label = c.GetString();
            else if (c.ValueKind == JsonValueKind.Object)
            {
                key = Str(c, "key");
                label = Str(c, "label") ?? key;
                align = Str(c, "align");
                if (align is not null && !Aligns.Contains(align)) return $"column '{key}': align must be left, right or center";
            }
            else return "each column must be a {key, label} object or a key string";
            if (!SurfaceRpcHandler.IsCleanId(key)) return "each column needs a 'key' of 1-64 letters, digits, '-', '_', '.' or ':'";
            if (!keys.Add(key!)) return $"column '{key}' is named twice";
            var col = new JsonObject { ["key"] = key, ["label"] = Clean(label, MaxLabelChars) };
            if (align is not null) col["align"] = align;
            columns.Add(col);
        }

        var outRows = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var r in rows.EnumerateArray())
        {
            n++;
            if (r.ValueKind != JsonValueKind.Object) return $"row {n}: each row must be an object {{id?, status?, cells}}";
            var row = new JsonObject();
            if (RowId(r, ids, $"row {n}", out var idError) is { } id) row["id"] = id;
            else if (idError is not null) return idError;
            if (StatusOf(r, $"row {n}", out var statusError) is { } status) row["status"] = status;
            else if (statusError is not null) return statusError;
            if (!r.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Object)
                return $"row {n}: needs 'cells': {{<column key>: value}}";
            var outCells = new JsonObject();
            foreach (var p in cells.EnumerateObject())
            {
                if (!keys.Contains(p.Name)) continue; // a cell no column shows: dropped, never drawn
                switch (p.Value.ValueKind)
                {
                    case JsonValueKind.String: outCells[p.Name] = Clean(p.Value.GetString(), MaxCellChars); break;
                    case JsonValueKind.Number:
                        if (!p.Value.TryGetDouble(out var num) || !double.IsFinite(num)) return $"row {n}: cell '{p.Name}' is not a finite number";
                        outCells[p.Name] = JsonValue.Create(num);
                        break;
                    case JsonValueKind.True: outCells[p.Name] = true; break;
                    case JsonValueKind.False: outCells[p.Name] = false; break;
                    case JsonValueKind.Null: break;
                    default: return $"row {n}: cell '{p.Name}' must be a string, number, boolean or null";
                }
            }
            row["cells"] = outCells;
            if (r.TryGetProperty("sort", out var sort) && sort.ValueKind != JsonValueKind.Null)
            {
                if (sort.ValueKind != JsonValueKind.Object) return $"row {n}: 'sort' must be {{<column key>: number}}";
                var outSort = new JsonObject();
                foreach (var p in sort.EnumerateObject())
                {
                    if (!keys.Contains(p.Name)) continue;
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetDouble(out var by) || !double.IsFinite(by))
                        return $"row {n}: sort '{p.Name}' must be a finite number";
                    outSort[p.Name] = JsonValue.Create(by);
                }
                if (outSort.Count > 0) row["sort"] = outSort;
            }
            outRows.Add(row);
        }
        data["columns"] = columns;
        data["rows"] = outRows;
        return null;
    }

    private static string? List(JsonElement d, JsonObject data)
    {
        if (!d.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return "a list needs document.items: [{id?, label, detail?, badge?, status?}]";
        if (items.GetArrayLength() > MaxItems) return $"a list holds at most {MaxItems} items";
        var outItems = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var n = 0;
        foreach (var it in items.EnumerateArray())
        {
            n++;
            if (it.ValueKind != JsonValueKind.Object) return $"item {n}: each item must be an object";
            var item = new JsonObject();
            if (RowId(it, ids, $"item {n}", out var idError) is { } id) item["id"] = id;
            else if (idError is not null) return idError;
            var label = Clean(Str(it, "label"), MaxCellChars);
            if (string.IsNullOrEmpty(label)) return $"item {n}: needs a 'label'";
            item["label"] = label;
            if (Clean(Str(it, "detail"), MaxDetailChars) is { Length: > 0 } detail) item["detail"] = detail;
            if (Clean(Str(it, "badge"), MaxLabelChars) is { Length: > 0 } badge) item["badge"] = badge;
            if (StatusOf(it, $"item {n}", out var statusError) is { } status) item["status"] = status;
            else if (statusError is not null) return statusError;
            outItems.Add(item);
        }
        data["items"] = outItems;
        return null;
    }

    private static string? Chart(JsonElement d, JsonObject data)
    {
        var type = Str(d, "type") ?? "line";
        if (!ChartTypes.Contains(type)) return "document.type must be line, area, bar, scatter or pie";
        if (!d.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Array)
            return "a chart needs document.series: [{name, points: [[x, y], …]}]";
        var count = series.GetArrayLength();
        if (count is 0 or > MaxSeries) return $"a chart needs 1-{MaxSeries} series";
        var outSeries = new JsonArray();
        var n = 0;
        foreach (var s in series.EnumerateArray())
        {
            n++;
            if (s.ValueKind != JsonValueKind.Object) return $"series {n}: must be an object {{name, points}}";
            if (!s.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
                return $"series {n}: needs 'points'";
            if (points.GetArrayLength() > MaxPoints) return $"series {n}: at most {MaxPoints} points";
            var outPoints = new JsonArray();
            foreach (var p in points.EnumerateArray())
            {
                JsonElement x, y;
                if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2) { x = p[0]; y = p[1]; }
                else if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("x", out x) && p.TryGetProperty("y", out y)) { }
                else return $"series {n}: each point is [x, y] or {{x, y}}";
                if (y.ValueKind != JsonValueKind.Number || !y.TryGetDouble(out var yv) || !double.IsFinite(yv))
                    return $"series {n}: y must be a finite number";
                JsonNode xNode;
                if (x.ValueKind == JsonValueKind.String) xNode = JsonValue.Create(Clean(x.GetString(), MaxLabelChars))!;
                else if (x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var xv) && double.IsFinite(xv)) xNode = JsonValue.Create(xv);
                else return $"series {n}: x must be a finite number or a category string";
                outPoints.Add(new JsonArray(xNode, JsonValue.Create(yv)));
            }
            outSeries.Add(new JsonObject
            {
                ["name"] = Clean(Str(s, "name"), MaxLabelChars) is { Length: > 0 } name ? name : $"series {n}",
                ["points"] = outPoints,
            });
        }
        data["type"] = type;
        data["series"] = outSeries;
        foreach (var axis in new[] { "x", "y" })
            if (d.TryGetProperty(axis, out var a) && a.ValueKind == JsonValueKind.Object && Clean(Str(a, "label"), MaxLabelChars) is { Length: > 0 } label)
                data[axis] = new JsonObject { ["label"] = label };
        return null;
    }

    private static string? RowId(JsonElement obj, HashSet<string> seen, string where, out string? error)
    {
        error = null;
        if (!obj.TryGetProperty("id", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        var id = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
        if (id is not { Length: > 0 and <= MaxRowIdChars } || id.Any(char.IsControl))
        {
            error = $"{where}: 'id' must be 1-{MaxRowIdChars} printable characters";
            return null;
        }
        if (!seen.Add(id))
        {
            error = $"{where}: id '{id}' is used twice";
            return null;
        }
        return id;
    }

    private static string? StatusOf(JsonElement obj, string where, out string? error)
    {
        error = null;
        if (!obj.TryGetProperty("status", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (s is null || !Statuses.Contains(s))
        {
            error = $"{where}: status must be one of {string.Join(", ", Statuses)}";
            return null;
        }
        return s;
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Control characters out (a cell is one line of text), trimmed, cut to <paramref name="max"/>.</summary>
    internal static string? Clean(string? s, int max)
    {
        if (s is null) return null;
        var t = new string(s.Select(c => c is '\t' or '\n' or '\r' ? ' ' : c).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }
}
