using System.Globalization;
using System.Text.Json;

namespace BeagleTerm.SessionServer.StatusItems;

/// <summary>A value out of a maximum, shown as a small bar: <c>{value, max}</c>, value clamped to 0..max.</summary>
internal sealed record StatusMeter(double Value, double Max)
{
    public object Wire() => new { value = Value, max = Max };
}

/// <summary>One part of a segmented item: its own text, tone, tooltip and click.</summary>
internal sealed record StatusSegment(string Text, string? Tone, string? Title, string? Click, string? Icon, StatusMeter? Meter)
{
    public object Wire() => new { text = Text, tone = Tone, title = Title, click = Click, icon = Icon, meter = Meter?.Wire() };
}

/// <summary>One row of a structured tooltip: a label, a value, an optional meter and tone.</summary>
internal sealed record StatusTooltipRow(string Label, string? Value, string? Tone, StatusMeter? Meter)
{
    public object Wire() => new { label = Label, value = Value, tone = Tone, meter = Meter?.Wire() };
}

/// <summary>One section of a structured tooltip: a heading, rows, and a muted note under them.</summary>
internal sealed record StatusTooltipSection(string? Heading, IReadOnlyList<StatusTooltipRow> Rows, string? Note)
{
    public object Wire() => new { heading = Heading, rows = Rows.Select(r => r.Wire()).ToArray(), note = Note };
}

/// <summary>
/// What a pushed item may carry beyond its one line of text (docs/features/status-items.md, "Rich items"): an icon, a
/// meter, a short and a long variant of the text for the window to choose from by the room it has, segments that each
/// have their own tone, tooltip and click, and a structured tooltip. Every part is optional and bounded, and every
/// string is cleaned with <see cref="StatusItemText"/>'s rules, so the window renders text, never markup.
///
/// The plain <c>text</c> stays required and is what an older window shows: a rich item degrades to a plain one.
/// </summary>
internal sealed record StatusItemRich(
    string? Icon,
    string? Short,
    string? Long,
    StatusMeter? Meter,
    IReadOnlyList<StatusSegment> Segments,
    IReadOnlyList<StatusTooltipSection> Tooltip)
{
    public const string FeatureName = "status.items.rich";

    public const int MaxIconTextElements = 2;
    public const int MaxIconChars = 16;
    public const int MaxShortChars = 24;
    public const int MaxLongChars = 160;
    public const int MaxSegments = 6;
    public const int MaxSegmentChars = 40;
    public const int MaxSections = 8;
    public const int MaxRowsPerSection = 12;
    public const int MaxRows = 40;
    public const int MaxHeadingChars = 80;
    public const int MaxRowLabelChars = 40;
    public const int MaxRowValueChars = 120;
    public const int MaxNoteChars = 300;

    public bool IsEmpty => Icon is null && Short is null && Long is null && Meter is null && Segments.Count == 0 && Tooltip.Count == 0;

    /// <summary>The wire fields, merged into the item's own.</summary>
    public void WriteInto(IDictionary<string, object?> wire)
    {
        wire["icon"] = Icon;
        wire["short"] = Short;
        wire["long"] = Long;
        wire["meter"] = Meter?.Wire();
        wire["segments"] = Segments.Count == 0 ? null : Segments.Select(s => s.Wire()).ToArray();
        wire["tooltip"] = Tooltip.Count == 0 ? null : Tooltip.Select(s => s.Wire()).ToArray();
    }

    /// <summary>Equal in everything a window shows (records holding lists compare those by reference).</summary>
    public string Fingerprint()
    {
        var d = new Dictionary<string, object?>();
        WriteInto(d);
        return JsonSerializer.Serialize(d);
    }

    internal sealed record Bad(string Message, string Field);

    /// <summary>
    /// The rich parts of a <c>status.set</c> request: null in <paramref name="rich"/> when it has none; a <see cref="Bad"/>
    /// naming the field when one is malformed (the whole set is refused, as a bad tone or click is).
    /// </summary>
    public static Bad? Parse(Func<string, JsonElement?> param, out StatusItemRich? rich)
    {
        rich = null;
        string? icon = null, shortText = null, longText = null;
        StatusMeter? meter = null;
        var segments = new List<StatusSegment>();
        var tooltip = new List<StatusTooltipSection>();

        if (Str(param("icon"), "icon", out var rawIcon) is { } b1) return b1;
        if (rawIcon is not null && IconOf(rawIcon, "icon", out icon) is { } b2) return b2;
        if (Str(param("short"), "short", out var rawShort) is { } b3) return b3;
        shortText = NullIfEmpty(StatusItemText.OneLine(rawShort, MaxShortChars));
        if (Str(param("long"), "long", out var rawLong) is { } b4) return b4;
        longText = NullIfEmpty(StatusItemText.OneLine(rawLong, MaxLongChars));
        if (MeterOf(param("meter"), "meter", out meter) is { } b5) return b5;

        if (param("segments") is { ValueKind: not JsonValueKind.Null } segs)
        {
            if (segs.ValueKind != JsonValueKind.Array) return new("segments must be an array", "segments");
            if (segs.GetArrayLength() > MaxSegments) return new($"At most {MaxSegments} segments", "segments");
            var i = 0;
            foreach (var el in segs.EnumerateArray())
            {
                var at = $"segments[{i++}]";
                if (el.ValueKind != JsonValueKind.Object) return new("each segment must be an object", at);
                if (Str(Prop(el, "text"), at + ".text", out var t) is { } e1) return e1;
                var text = StatusItemText.OneLine(t, MaxSegmentChars);
                if (text.Length == 0) return new("a segment needs text", at + ".text");
                if (ToneOf(Prop(el, "tone"), at + ".tone", out var tone) is { } e2) return e2;
                if (Str(Prop(el, "title"), at + ".title", out var title) is { } e3) return e3;
                if (Str(Prop(el, "click"), at + ".click", out var click) is { } e4) return e4;
                if (click is { Length: > 0 } && !IsClick(click))
                    return new($"click must be one command line of at most {StatusItemText.MaxClickChars} characters", at + ".click");
                if (Str(Prop(el, "icon"), at + ".icon", out var si) is { } e5) return e5;
                string? segIcon = null;
                if (si is not null && IconOf(si, at + ".icon", out segIcon) is { } e6) return e6;
                if (MeterOf(Prop(el, "meter"), at + ".meter", out var sm) is { } e7) return e7;
                segments.Add(new StatusSegment(text, tone, NullIfEmpty(StatusItemText.Title(title)), NullIfEmpty(click), segIcon, sm));
            }
        }

        if (param("tooltip") is { ValueKind: not JsonValueKind.Null } tip)
        {
            if (tip.ValueKind != JsonValueKind.Array) return new("tooltip must be an array of sections", "tooltip");
            if (tip.GetArrayLength() > MaxSections) return new($"At most {MaxSections} tooltip sections", "tooltip");
            var rows = 0;
            var i = 0;
            foreach (var el in tip.EnumerateArray())
            {
                var at = $"tooltip[{i++}]";
                if (el.ValueKind != JsonValueKind.Object) return new("each tooltip section must be an object", at);
                if (Str(Prop(el, "heading"), at + ".heading", out var h) is { } e1) return e1;
                if (Str(Prop(el, "note"), at + ".note", out var n) is { } e2) return e2;
                var sectionRows = new List<StatusTooltipRow>();
                if (Prop(el, "rows") is { ValueKind: not JsonValueKind.Null } rs)
                {
                    if (rs.ValueKind != JsonValueKind.Array) return new("rows must be an array", at + ".rows");
                    if (rs.GetArrayLength() > MaxRowsPerSection) return new($"At most {MaxRowsPerSection} rows in a section", at + ".rows");
                    rows += rs.GetArrayLength();
                    if (rows > MaxRows) return new($"At most {MaxRows} tooltip rows in all", at + ".rows");
                    var j = 0;
                    foreach (var r in rs.EnumerateArray())
                    {
                        var rat = $"{at}.rows[{j++}]";
                        if (r.ValueKind != JsonValueKind.Object) return new("each row must be an object", rat);
                        if (Str(Prop(r, "label"), rat + ".label", out var l) is { } f1) return f1;
                        var label = StatusItemText.OneLine(l, MaxRowLabelChars);
                        if (label.Length == 0) return new("a row needs a label", rat + ".label");
                        if (Str(Prop(r, "value"), rat + ".value", out var v) is { } f2) return f2;
                        if (ToneOf(Prop(r, "tone"), rat + ".tone", out var rt) is { } f3) return f3;
                        if (MeterOf(Prop(r, "meter"), rat + ".meter", out var rm) is { } f4) return f4;
                        sectionRows.Add(new StatusTooltipRow(label, NullIfEmpty(StatusItemText.OneLine(v, MaxRowValueChars)), rt, rm));
                    }
                }
                var heading = NullIfEmpty(StatusItemText.OneLine(h, MaxHeadingChars));
                var note = NullIfEmpty(StatusItemText.OneLine(n, MaxNoteChars));
                if (heading is null && note is null && sectionRows.Count == 0) continue;
                tooltip.Add(new StatusTooltipSection(heading, sectionRows, note));
            }
        }

        var parsed = new StatusItemRich(icon, shortText, longText, meter, segments, tooltip);
        rich = parsed.IsEmpty ? null : parsed;
        return null;
    }

    private static JsonElement? Prop(JsonElement el, string name) => el.TryGetProperty(name, out var v) ? v : null;

    private static Bad? Str(JsonElement? el, string field, out string? value)
    {
        value = null;
        if (el is not { } e || e.ValueKind == JsonValueKind.Null) return null;
        if (e.ValueKind != JsonValueKind.String) return new($"{field} must be a string", field);
        value = e.GetString();
        return null;
    }

    private static Bad? IconOf(string raw, string field, out string? icon)
    {
        icon = NullIfEmpty(StatusItemText.OneLine(raw, int.MaxValue));
        if (icon is null) return null;
        if (icon.Length > MaxIconChars || new StringInfo(icon).LengthInTextElements > MaxIconTextElements)
            return new($"{field} must be one or two characters (a symbol or an emoji)", field);
        return null;
    }

    private static Bad? ToneOf(JsonElement? el, string field, out string? tone)
    {
        if (Str(el, field, out tone) is { } bad) return bad;
        if (string.IsNullOrEmpty(tone)) { tone = null; return null; }
        return StatusItemText.Tones.Contains(tone) ? null : new("tone must be ok, warn, bad or info", field);
    }

    private static Bad? MeterOf(JsonElement? el, string field, out StatusMeter? meter)
    {
        meter = null;
        if (el is not { } e || e.ValueKind == JsonValueKind.Null) return null;
        if (e.ValueKind != JsonValueKind.Object
            || !e.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var value)
            || !double.IsFinite(value))
            return new("meter must be {value, max} with finite numbers and max > 0", field);
        var max = 1.0;
        if (e.TryGetProperty("max", out var m) && m.ValueKind != JsonValueKind.Null
            && (m.ValueKind != JsonValueKind.Number || !m.TryGetDouble(out max) || !double.IsFinite(max) || max <= 0))
            return new("meter must be {value, max} with finite numbers and max > 0", field);
        meter = new StatusMeter(Math.Clamp(value, 0, max), max);
        return null;
    }

    internal static bool IsClick(string click) =>
        click.Length <= StatusItemText.MaxClickChars && !click.Any(c => c is '\0' or '\n' or '\r');

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
