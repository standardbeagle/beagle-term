namespace BeagleTerm.Layout;

/// <summary>How many things a reference named.</summary>
public enum DesktopReferenceMatch { None, One, Many }

/// <summary>
/// What a desktop or process REFERENCE names — the one rule, wherever a person types one:
/// <c>beaglectl desktop</c> and the MCP tools (through the daemon's <c>desktop.resolve</c>), a
/// forwarded edit and a focus or split request in the window (through the GUI backend).
///
/// <para>
/// Exact id (and, for a process, its daemon id), then a unique name (case-insensitive), then a
/// unique id prefix of at least four characters. Two matches at one step are ambiguous — never
/// "pick the first", and never "prefer this host's": the CLI used to resolve its own host's desktops
/// first, so with a <c>buildhost2</c> on two hosts it silently picked the local one while the window
/// called the same reference ambiguous. Each caller used to keep its own copy (Go, C# and
/// TypeScript), each over a different scope.
/// </para>
/// </summary>
public static class DesktopReference
{
    /// <summary>The shortest id prefix a reference may be.</summary>
    public const int MinPrefix = 4;

    /// <summary>
    /// Resolves <paramref name="reference"/> over <paramref name="items"/>. <c>Hits</c> holds every
    /// match at the step that decided: one for <see cref="DesktopReferenceMatch.One"/>, the
    /// candidates for <see cref="DesktopReferenceMatch.Many"/>, none otherwise.
    /// </summary>
    public static (DesktopReferenceMatch Match, IReadOnlyList<T> Hits) Resolve<T>(IReadOnlyList<T> items, string reference,
        Func<T, string> id, Func<T, string?> name, Func<T, string?>? altId = null)
    {
        static (DesktopReferenceMatch, IReadOnlyList<T>) Of(List<T> hits) => (hits.Count switch
        {
            0 => DesktopReferenceMatch.None,
            1 => DesktopReferenceMatch.One,
            _ => DesktopReferenceMatch.Many,
        }, hits);

        if (string.IsNullOrEmpty(reference)) return (DesktopReferenceMatch.None, []);
        var exact = items.Where(x => id(x) == reference || (altId?.Invoke(x) is { Length: > 0 } a && a == reference)).ToList();
        if (exact.Count > 0) return Of(exact);
        var named = items.Where(x => string.Equals(name(x), reference, StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count > 0) return Of(named);
        if (reference.Length < MinPrefix) return (DesktopReferenceMatch.None, []);
        return Of(items.Where(x => id(x).StartsWith(reference, StringComparison.Ordinal)).ToList());
    }

    /// <summary>The wire word for a match: <c>one</c>, <c>none</c> or <c>ambiguous</c>.</summary>
    public static string Word(DesktopReferenceMatch m) => m switch
    {
        DesktopReferenceMatch.One => "one",
        DesktopReferenceMatch.Many => "ambiguous",
        _ => "none",
    };
}
