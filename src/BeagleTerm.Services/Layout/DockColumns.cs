namespace BeagleTerm.Layout;

/// <summary>
/// One column of a desktop's dock. <see cref="Type"/> says how closely its terminals are watched:
/// <c>preview</c> draws each as a live miniature of its screen, <c>compact</c> as a small icon with
/// badges. <see cref="Id"/> is what a process's <see cref="BeagleTerm.Store.ProcessPlacement.Column"/> names.
/// </summary>
public sealed record DockColumn(string Id, string Type);

/// <summary>
/// The rule for a desktop's dock columns, kept on the daemon that owns the desktop so every window
/// and every CLI sees the same columns.
///
/// <para>
/// A desktop that never set columns has <see cref="Default"/>: one preview column. That is also how
/// the dock looked before columns existed, so every docked process of an older layout (its placement
/// names no column) lands in it and nothing disappears — the migration is the default, not a write.
/// A placement that names no column, or a column that is gone, is in the FIRST column.
/// </para>
/// </summary>
public static class DockColumns
{
    public const string Preview = "preview";
    public const string Compact = "compact";

    /// <summary>The most columns a desktop's dock holds. The drawer shows them side by side.</summary>
    public const int MaxColumns = 6;

    /// <summary>Longest column id. Ids are minted by clients; they are names, not paths.</summary>
    public const int MaxIdChars = 32;

    public const string DefaultColumnId = "main";

    public static readonly IReadOnlyList<DockColumn> Default = [new DockColumn(DefaultColumnId, Preview)];

    public static bool IsKnownType(string? type) => type is Preview or Compact;

    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= MaxIdChars
        && id.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_');

    /// <summary>The columns a desktop shows: its own, or <see cref="Default"/> when it set none.</summary>
    public static IReadOnlyList<DockColumn> Resolve(IReadOnlyList<DockColumn>? columns) =>
        columns is { Count: > 0 } ? columns : Default;

    /// <summary>
    /// Why <paramref name="columns"/> cannot be a desktop's columns, or null when it can: one to
    /// <see cref="MaxColumns"/> columns, each with a valid, unique id and a known type.
    /// </summary>
    public static string? Validate(IReadOnlyList<DockColumn>? columns)
    {
        if (columns is null || columns.Count == 0) return "A dock needs at least one column";
        if (columns.Count > MaxColumns) return $"A dock holds at most {MaxColumns} columns";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in columns)
        {
            if (!IsValidId(c.Id)) return "Invalid column id";
            if (!IsKnownType(c.Type)) return "Invalid column type";
            if (!seen.Add(c.Id)) return "Duplicate column id";
        }
        return null;
    }

    /// <summary>
    /// The column a CLI or agent names, or null when none matches: a column id, else a 1-based
    /// position ("2"), else a type ("compact": the first column of that type). So
    /// <c>beaglectl desktop dock t --column compact</c> works without knowing ids.
    /// </summary>
    public static DockColumn? Find(IReadOnlyList<DockColumn>? columns, string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var all = Resolve(columns);
        if (all.FirstOrDefault(c => c.Id == reference) is { } byId) return byId;
        if (int.TryParse(reference, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n >= 1 && n <= all.Count)
            return all[n - 1];
        return all.FirstOrDefault(c => string.Equals(c.Type, reference, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The column <paramref name="columnId"/> resolves to among <paramref name="columns"/>: itself when
    /// it is one of them, else the first (no column named, or one that was removed).
    /// </summary>
    public static DockColumn ColumnOf(IReadOnlyList<DockColumn>? columns, string? columnId)
    {
        var all = Resolve(columns);
        return all.FirstOrDefault(c => c.Id == columnId) ?? all[0];
    }
}
