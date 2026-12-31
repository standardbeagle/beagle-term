namespace BeagleTerm.SessionServer.Leftovers;

/// <summary>Which tman runs are over, read from tman's store: a run owns its processes only while it runs.</summary>
internal static class TmanRunStore
{
    private const int MaxIdChars = 64;

    /// <summary>
    /// Whether the run or hold <paramref name="id"/> has ended. tman keeps <c>runs/&lt;id&gt;.json</c> from before a run starts until it ends,
    /// and forgets ended ones after a while, so only a missing live record shows it. False when the store is not there.
    /// </summary>
    /// <param name="store">The <c>TMAN_HOME</c> the run's processes have, or null: tman's default.</param>
    public static bool IsOver(string id, string? store)
    {
        if (id.Length is 0 or > MaxIdChars || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        store ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tman");
        if (!Path.IsPathRooted(store)) return false;
        var runs = Path.Combine(store, "runs");
        return Directory.Exists(runs) && !File.Exists(Path.Combine(runs, id + ".json"));
    }
}
