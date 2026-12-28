namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// One reason a project stays: something the user keeps there (<see cref="Keys"/>, filed under its key), or something that
/// runs there (<see cref="Folders"/>). Each answer is a snapshot, and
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
/// <item>Offered: a pinned project; one with something the user keeps filed under it (unread notices, backlog items and
/// sources, goal links); one with at least one folder that is a real place, or that can't be seen now
/// (<see cref="FolderPlace.Unknown"/>: an unmounted or network drive); a temporary or missing one something runs in
/// (a terminal, chat, operation or check).</item>
/// <item>Not offered: one whose every folder is temporary, gone, or an agent's own work folder. Something running in an
/// agent's work folder does not offer it.</item>
/// <item>Not offered either: a <see cref="Superseded">superseded</see> entry, so that one repository is listed once. Running
/// things do not offer it: they are listed under the entry that took its place.</item>
/// <item>Removed from the registry, and logged: the temporary ones after <see cref="TemporaryKeep"/> without use, the ones
/// whose folders are gone after <see cref="MissingKeep"/>. An agent's work folder stays for as long as it is there. Nothing
/// pinned or held is ever removed. Not being offered removes nothing.</item>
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
    /// <param name="Filed">Projects with something the user keeps under their key.</param>
    /// <param name="Running">Projects something runs in.</param>
    internal sealed record Held(IReadOnlySet<string> Filed, IReadOnlySet<string> Running, bool Complete)
    {
        public bool Holds(string key) => Filed.Contains(key) || Running.Contains(key);
    }

    /// <summary>Asks every reason. Reads other owners' stores, so never under the registry's lock.</summary>
    public Held HeldNow(IReadOnlyList<ProjectEntry> entries)
    {
        var filed = new HashSet<string>(StringComparer.Ordinal);
        var running = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        foreach (var reason in Reasons)
        {
            try
            {
                if (reason.Keys is { } byKey)
                {
                    if (byKey() is { } held) filed.UnionWith(held);
                    else complete = false;
                }
                if (reason.Folders is { } byFolder)
                {
                    if (byFolder() is not { } folders) complete = false;
                    else foreach (var folder in folders.Distinct(StringComparer.Ordinal))
                        if (ProjectAround(entries, folder) is { } key) running.Add(key);
                }
            }
            catch (Exception ex)
            {
                complete = false;
                ServerLog.Log($"project offer: {reason.Name} can't be read ({ex.GetType().Name}); no project is removed this time");
            }
        }
        return new Held(filed, running, complete);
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

    /// <summary>
    /// The entries filed under a key their folder has since outgrown: a <c>folder:</c> or <c>repo:</c> entry whose folder a
    /// repository entry under another key has used since, as it happens when the folder becomes a repository or the
    /// repository gains an origin. What was filed under the old key stays there.
    /// </summary>
    public static IReadOnlySet<string> Superseded(IReadOnlyList<ProjectEntry> entries)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // For each working tree: the two entries that used it last, under different keys.
        var used = new Dictionary<string, List<(string Key, DateTime At)>>(comparer);
        foreach (var e in entries.Where(e => e.Kind == ProjectRegistry.KindGit))
        foreach (var c in e.Checkouts)
        foreach (var tree in new[] { c.Root, c.MainRoot }.OfType<string>().Distinct(comparer))
        {
            if (!used.TryGetValue(tree, out var by)) used[tree] = by = [];
            by.Add((e.Key, c.LastActive));
        }
        var old = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var folder = e.Key.StartsWith("folder:", StringComparison.Ordinal) ? e.Key["folder:".Length..]
                : e.Key.StartsWith("repo:", StringComparison.Ordinal) ? e.Key["repo:".Length..] : null;
            if (folder is not null && used.TryGetValue(folder, out var by) && by.Any(u => u.Key != e.Key && u.At > e.LastActive))
                old.Add(e.Key);
        }
        return old;
    }

    /// <summary>The rule for one project, given what each of its folders is.</summary>
    /// <param name="filed">Something the user keeps is filed under it.</param>
    /// <param name="running">Something runs in it.</param>
    /// <param name="superseded">Another entry has taken its place (<see cref="Superseded"/>).</param>
    public static ProjectStanding Judge(ProjectEntry e, Func<string, FolderPlace> placeOf,
        bool filed = false, bool running = false, bool superseded = false)
    {
        if (e.Pinned) return new(true, null, "pinned");
        if (filed) return new(true, null, "in use");
        var found = RootsOf(e).Select(placeOf).ToHashSet();
        var there = found.Count == 0 || found.Contains(FolderPlace.Real) || found.Contains(FolderPlace.Unknown);
        var standing = there ? new ProjectStanding(true, null, "a real folder")
            : found.Contains(FolderPlace.AgentWork) ? new(false, null, "an agent's work folder")
            : found.Contains(FolderPlace.Missing) ? new(false, MissingKeep, "its folder is gone")
            : new(false, TemporaryKeep, "a temporary folder");
        if (running) standing = standing with { RetireAfter = null };
        if (superseded) return standing with { Offered = false, Why = "listed under another key" };
        // Running there offers a temporary or missing folder, never an agent's own work folder.
        if (running && (there || !found.Contains(FolderPlace.AgentWork))) return new(true, null, "in use");
        return standing;
    }

    /// <summary>Every folder an entry names.</summary>
    internal static IEnumerable<string> RootsOf(ProjectEntry e) =>
        e.Checkouts.SelectMany(c => new[] { c.Root, c.MainRoot }).Append(e.MainRoot).Append(e.Folder)
            .Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).Distinct(StringComparer.Ordinal);
}
