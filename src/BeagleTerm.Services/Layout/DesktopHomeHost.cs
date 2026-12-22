using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>
/// A desktop's home machine (core-state UI, Decision 3) — the one rule. It is the host of the
/// desktop's FIRST terminal, fixed when that terminal is added, and changed only by the user. Every
/// tile names its machine: muted plain text on the home machine, a chip anywhere else; the rail's
/// desktop row names it once. It used to be derived in the window from whichever terminal was first
/// at the moment, so closing that terminal moved the home and flipped the chips on every other tile.
///
/// <para>
/// The key is the host as the terminal's own row names it — <c>local</c>, else the row's source URI
/// (<c>wsl://Ubuntu</c>, <c>workspace://user@buildhost3</c>) — so the daemon never has to know how a window
/// keys connections. The window maps a URI to its connection key exactly as it maps an unconnected
/// process's source (<c>connectionKeyFromUri</c>).
/// </para>
/// </summary>
public static class DesktopHomeHost
{
    /// <summary>The key a host is recorded under when it is this daemon's own computer.</summary>
    public const string Local = "local";

    /// <summary>
    /// Whether a row is a terminal that can name a home: anything that runs on a host. A page or a
    /// file view or a peeled-out panel is the view of something else and runs nowhere of its own.
    /// </summary>
    public static bool CountsFor(DesktopProcess p) =>
        p.Type is not ("browser" or "viewer" or "panel");

    /// <summary>The host a row runs on, as a home key; null for a row that is not a terminal.</summary>
    public static string? KeyOf(DesktopProcess p)
    {
        if (!CountsFor(p)) return null;
        if (string.IsNullOrEmpty(p.SourceUri) || string.Equals(p.SourceKind, "local", StringComparison.OrdinalIgnoreCase))
            return Local;
        return p.SourceUri;
    }

    /// <summary>
    /// The backfill for a desktop recorded before the home was stored: its oldest surviving
    /// terminal's host (the old derivation, read once and then kept). Null when it has none.
    /// </summary>
    public static string? Backfill(IEnumerable<DesktopProcess> processes) =>
        processes
            .Where(CountsFor)
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.SortOrder)
            .Select(KeyOf)
            .FirstOrDefault(k => k is not null);

    /// <summary>Whether a user-chosen key is acceptable: non-empty and bounded (it is stored and sent to every window).</summary>
    public static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 512 && !key.Any(char.IsControl);
}
