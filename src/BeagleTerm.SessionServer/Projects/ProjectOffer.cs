namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// One reason a project stays: something the user keeps there, or something that runs there. Each answer is a snapshot, and
/// null means "can't say now" (a store that could not be read), which offers nothing but stops every removal.
/// </summary>
/// <param name="Name">For the log.</param>
/// <param name="Keys">The projects it holds, by key.</param>
/// <param name="Folders">The folders it is in; the project with the deepest checkout around one is held.</param>
internal sealed record OfferReason(string Name, Func<IEnumerable<string>?>? Keys = null, Func<IEnumerable<string>?>? Folders = null);

/// <summary>What the rule says of one project.</summary>
/// <param name="Offered">Whether lists show it.</param>
/// <param name="RetireAfter">How long after its last use it leaves the registry; null for never.</param>
/// <param name="Why">In words, for the log.</param>
internal readonly record struct ProjectStanding(bool Offered, TimeSpan? RetireAfter, string Why);

/// <summary>
/// Which projects are worth offering in a list, a picker or on the phone. The daemon decides it once and says so on every
/// project it sends (<c>offered</c>); no window, phone or tool judges a path itself.
///
/// <list type="bullet">
/// <item>Offered: a pinned project; one a <see cref="Reasons">reason</see> holds (unread notices, backlog items and sources,
/// a running terminal, chat, operation or check); one with at least one folder that is a real place, or that can't be seen
/// now (<see cref="FolderPlace.Unknown"/>: an unmounted or network drive).</item>
/// <item>Not offered: one whose every folder is temporary, gone, or an agent's own work folder.</item>
/// <item>Removed from the registry, and logged: the temporary ones after <see cref="TemporaryKeep"/> without use, the ones
/// whose folders are gone after <see cref="MissingKeep"/>. An agent's work folder stays for as long as it is there. Nothing
/// pinned or held is ever removed.</item>
/// </list>
/// </summary>
internal sealed class ProjectOffer(FolderPlaces places)
{
    internal static readonly TimeSpan TemporaryKeep = TimeSpan.FromDays(1);
    internal static readonly TimeSpan MissingKeep = TimeSpan.FromDays(7);

    public FolderPlaces Places { get; } = places;

    /// <summary>What holds a project here. A feature that keeps something of the user's in a project adds its own.</summary>
    public List<OfferReason> Reasons { get; } = [];

    /// <summary>What the reasons hold at one moment. <see cref="Complete"/> is false when one of them could not say.</summary>
    internal sealed record Held(IReadOnlySet<string> Keys, bool Complete);

    /// <summary>Asks every reason. Reads other owners' stores, so never under the registry's lock.</summary>
    public Held HeldNow(IReadOnlyList<ProjectEntry> entries)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        foreach (var reason in Reasons)
        {
            try
            {
                if (reason.Keys is { } byKey)
                {
                    if (byKey() is { } held) keys.UnionWith(held);
                    else complete = false;
                }
                if (reason.Folders is { } byFolder)
                {
                    if (byFolder() is not { } folders) complete = false;
                    else foreach (var folder in folders.Distinct(StringComparer.Ordinal))
                        if (ProjectAround(entries, folder) is { } key) keys.Add(key);
                }
            }
            catch (Exception ex)
            {
                complete = false;
                ServerLog.Log($"project offer: {reason.Name} can't be read ({ex.GetType().Name}); no project is removed this time");
            }
        }
        return new Held(keys, complete);
    }

    internal string? ProjectAround(IReadOnlyList<ProjectEntry> entries, string folder)
    {
        if (ProjectRegistry.NormalizeFolder(folder) is not { } path) return null;
        string? best = null;
        var length = -1;
        foreach (var e in entries)
        foreach (var c in e.Checkouts)
            if (c.Root.Length > length && FolderPlaces.Within(path, c.Root) && !Places.IsTempRoot(c.Root)) (best, length) = (e.Key, c.Root.Length);
        return best;
    }

    /// <summary>The rule for one project, given what each of its folders is.</summary>
    public static ProjectStanding Judge(ProjectEntry e, bool held, Func<string, FolderPlace> placeOf)
    {
        if (e.Pinned) return new(true, null, "pinned");
        if (held) return new(true, null, "in use");
        var found = RootsOf(e).Select(placeOf).ToHashSet();
        if (found.Count == 0 || found.Contains(FolderPlace.Real) || found.Contains(FolderPlace.Unknown)) return new(true, null, "a real folder");
        if (found.Contains(FolderPlace.AgentWork)) return new(false, null, "an agent's work folder");
        return found.Contains(FolderPlace.Missing)
            ? new(false, MissingKeep, "its folder is gone")
            : new(false, TemporaryKeep, "a temporary folder");
    }

    /// <summary>Every folder an entry names.</summary>
    internal static IEnumerable<string> RootsOf(ProjectEntry e) =>
        e.Checkouts.SelectMany(c => new[] { c.Root, c.MainRoot }).Append(e.MainRoot).Append(e.Folder)
            .Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).Distinct(StringComparer.Ordinal);
}
