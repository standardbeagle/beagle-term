using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// Redaction for the command bar's streams (SPEC §7.1/§7.2): the same values and replacements as a
/// PTY's <see cref="SecretRedactor"/>, applied to whole strings. A runspace reports output a line or
/// an object at a time, so nothing is split across calls and nothing needs holding back.
/// Applied where a command's output enters the console transcript and its notifications at once,
/// so the live block, <c>sm.getHistory</c> and the persisted console transcript all see the same
/// redacted text.
/// </summary>
internal static class SecretText
{
    private sealed record Compiled(RedactionSet Set, (string Needle, string Replacement)[] Patterns);

    private static Compiled _compiled = new(RedactionSet.Empty, []);

    private static (string Needle, string Replacement)[] PatternsFor(RedactionSet set)
    {
        var current = _compiled;
        if (ReferenceEquals(current.Set, set)) return current.Patterns;
        // The byte patterns are UTF-8 of strings, already longest first; decode once per set.
        var patterns = set.Patterns
            .Select(p => (System.Text.Encoding.UTF8.GetString(p.Needle), System.Text.Encoding.UTF8.GetString(p.Replacement)))
            .ToArray();
        _compiled = new Compiled(set, patterns);
        return patterns;
    }

    private static RedactionSet Held => SecretLeaseCache.Process.Redaction;

    public static string Redact(string text) => Redact(Held, text);

    public static string? RedactOrNull(string? text) => text is null ? null : Redact(Held, text);

    internal static string Redact(RedactionSet set, string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!set.IsEmpty)
        {
            foreach (var (needle, replacement) in PatternsFor(set))
            {
                if (text.Contains(needle, StringComparison.Ordinal))
                    text = text.Replace(needle, replacement, StringComparison.Ordinal);
            }
        }
        // Live process tokens too (ProcessTokens.Redaction.cs): the one redaction, at the point a
        // runspace's output enters the daemon.
        return ProcessTokens.Redact(text);
    }

    /// <summary>
    /// <see cref="Redact(string)"/> for HTML rendered where the secrets are not held (a runspace host's
    /// Strata render, docs/design/live-upgrade.md §11.4): each value is replaced both as written and as
    /// <see cref="System.Net.WebUtility.HtmlEncode(string)"/> wrote it into the markup.
    /// </summary>
    public static string RedactHtml(string html) => RedactHtml(Held, html);

    internal static string RedactHtml(RedactionSet set, string html)
    {
        if (string.IsNullOrEmpty(html)) return html;
        if (!set.IsEmpty)
        {
            foreach (var (needle, replacement) in PatternsFor(set))
            {
                var encoded = System.Net.WebUtility.HtmlEncode(needle);
                if (html.Contains(encoded, StringComparison.Ordinal))
                    html = html.Replace(encoded, System.Net.WebUtility.HtmlEncode(replacement), StringComparison.Ordinal);
                if (!ReferenceEquals(encoded, needle) && encoded != needle && html.Contains(needle, StringComparison.Ordinal))
                    html = html.Replace(needle, System.Net.WebUtility.HtmlEncode(replacement), StringComparison.Ordinal);
            }
        }
        return ProcessTokens.Redact(html);
    }

    /// <summary>Whether <paramref name="text"/> carries a held value (a history line that must not be kept).</summary>
    public static bool ContainsHeldValue(string text) => ContainsHeldValue(Held, text);

    internal static bool ContainsHeldValue(RedactionSet set, string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!set.IsEmpty)
            foreach (var (needle, _) in PatternsFor(set))
                if (text.Contains(needle, StringComparison.Ordinal)) return true;
        return ProcessTokens.ContainsLive(text);
    }

    public static OutputBlock Redact(OutputBlock block)
    {
        var content = Redact(Held, block.Content);
        return ReferenceEquals(content, block.Content) ? block : block with { Content = content };
    }

    public static ObjectData Redact(ObjectData data) => Redact(Held, data);

    /// <summary>Each line redacted (a job's errors and warnings).</summary>
    public static List<string> Redact(IEnumerable<string> lines) => lines.Select(l => Redact(Held, l)).ToList();

    /// <summary>
    /// A value a reply relays from the runspace — a variable, a job's output item, a widget: strings
    /// and objects redacted, anything else (a number, a bool) passed through.
    /// </summary>
    public static object? RedactValue(object? value) => RedactValue(Held, value);

    internal static object? RedactValue(RedactionSet set, object? value) => value switch
    {
        string s => Redact(set, s),
        ObjectData d => Redact(set, d),
        ObjectData[] all => all.Select(d => Redact(set, d)).ToArray(),
        _ => value,
    };

    /// <summary>
    /// The object with every string in it redacted — display name, column cells, property values at
    /// any depth, children. Returns <paramref name="data"/> itself when nothing changed, and at once
    /// when nothing is held: this runs for every row of a listing.
    /// </summary>
    internal static ObjectData Redact(RedactionSet set, ObjectData data)
    {
        if (set.IsEmpty && !ProcessTokens.AnyLive) return data;
        // Looked for before anything is copied: with a terminal open a token is almost always live, and
        // copying every row of every listing to find nothing would be the whole cost of this method.
        if (!Carries(set, data)) return data;
        var changed = false;

        string R(string s)
        {
            var r = Redact(set, s);
            if (!ReferenceEquals(r, s) && r != s) changed = true;
            return r;
        }

        object? Value(object? v) => v switch
        {
            string s => R(s),
            IDictionary<string, object?> map => Map(map),
            System.Collections.IList list when v is not byte[] => List(list),
            _ => v,
        };

        Dictionary<string, object?> Map(IDictionary<string, object?> map)
        {
            var copy = new Dictionary<string, object?>(map.Count, StringComparer.Ordinal);
            foreach (var (k, v) in map) copy[k] = Value(v);
            return copy;
        }

        List<object?> List(System.Collections.IList list)
        {
            var copy = new List<object?>(list.Count);
            foreach (var v in list) copy.Add(Value(v));
            return copy;
        }

        var displayName = R(data.DisplayName);
        var cells = data.ColumnValues.Select(R).ToList();
        var properties = Map(data.Properties);
        var children = data.Children?.Select(c =>
        {
            var r = Redact(set, c);
            if (!ReferenceEquals(r, c)) changed = true;
            return r;
        }).ToList();

        return changed
            ? data with { DisplayName = displayName, ColumnValues = cells, Properties = properties, Children = children }
            : data;
    }

    /// <summary>Whether any string in <paramref name="data"/>, at any depth, carries a held value or a live token.</summary>
    private static bool Carries(RedactionSet set, ObjectData data)
    {
        bool Value(object? v) => v switch
        {
            string s => ContainsHeldValue(set, s),
            IDictionary<string, object?> map => map.Values.Any(Value),
            System.Collections.IList list when v is not byte[] => list.Cast<object?>().Any(Value),
            _ => false,
        };

        return ContainsHeldValue(set, data.DisplayName)
            || data.ColumnValues.Any(c => ContainsHeldValue(set, c))
            || Value(data.Properties)
            || (data.Children?.Any(c => Carries(set, c)) ?? false);
    }
}
