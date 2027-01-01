using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// One reason a project stays: something the user keeps there (<see cref="Keys"/>, filed under its key), or something that
/// runs there (<see cref="Folders"/>). Each answer is a snapshot, and
/// null means "can't say now" (a store that could not be read), which offers nothing but stops every removal.
/// </summary>
/// <param name="Name">For the log.</param>
/// <param name="Keys">The projects it holds, by key.</param>
/// <param name="Folders">The folders it is in; the project with the deepest checkout around one is held.</param>
/// <param name="Move">
/// Files what is under one key under another, when a project's key changed. Asked at every review, so it is cheap and does nothing
/// where nothing is left; one that throws is asked again, and what it holds stays listed under the old key until then.
/// </param>
internal sealed record OfferReason(string Name, Func<IEnumerable<string>?>? Keys = null, Func<IEnumerable<string>?>? Folders = null,
    Action<ProjectMove>? Move = null);

/// <summary>A project that has another key now (<see cref="ProjectOffer.Superseded"/>).</summary>
/// <param name="ToName">The name of the project under its new key.</param>
internal readonly record struct ProjectMove(string From, string To, string ToName);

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
/// things do not offer it: they are listed under the entry that took its place, and what is filed under it moves there
/// (<see cref="OfferReason.Move"/>) once <see cref="MayMove"/> says so. Until then that keeps it listed.</item>
/// <item>Removed from the registry, and logged: the temporary ones after <see cref="TemporaryKeep"/> without use, the ones
/// whose folders are gone after <see cref="MissingKeep"/>. An agent's work folder stays for as long as it is there. Nothing
/// pinned or held is ever removed. Not being offered removes nothing.</item>
/// </list>
/// </summary>
/// <param name="repositoryMade">When the repository in a working tree was made at the latest, null when that can't be said; the default reads the disk.</param>
internal sealed class ProjectOffer(FolderPlaces places, Func<string, DateTime?>? repositoryMade = null)
{
    /// <summary>How long an old key is out of use before what is filed under it moves: a remote may be switched for a moment only.</summary>
    internal static readonly TimeSpan MoveAfter = TimeSpan.FromHours(1);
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
    public Held HeldNow(IReadOnlyList<ProjectEntry> entries, Func<string, FolderPlace>? placeOf = null)
    {
        var filed = new HashSet<string>(StringComparer.Ordinal);
        var running = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        var successors = Superseded(entries, placeOf);
        var look = Places.Now();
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
                        if (ProjectAround(entries, folder, successors, look) is { } key) running.Add(key);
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

    /// <summary>Has every reason file what it keeps under an old key under the new one.</summary>
    public void Move(ProjectMove move)
    {
        foreach (var reason in Reasons)
        {
            try { reason.Move?.Invoke(move); }
            catch (Exception ex)
            {
                ServerLog.Log($"project offer: {reason.Name} of {move.From} not moved to {move.To} ({ex.GetType().Name}: {ex.Message}); tried again at the next review");
            }
        }
    }

    /// <summary>The project with the deepest checkout around a folder.</summary>
    internal string? ProjectAround(IReadOnlyList<ProjectEntry> entries, string folder) => ProjectAround(entries, folder, Superseded(entries), Places.Now());

    private string? ProjectAround(IReadOnlyList<ProjectEntry> entries, string folder, IReadOnlyDictionary<string, string> successors, FolderPlaces.Look look)
    {
        if (ProjectRegistry.NormalizeFolder(folder) is not { } path) return null;
        // A terminal says where it is as it was told; a checkout is where it really is.
        var real = look.RealOf(path);
        return Deepest(entries, path, (p, root) => FolderPlaces.Within(p, root) || FolderPlaces.Within(real, Places.RealOf(root)), root => !Places.IsTempRoot(root)) is { } e
            ? successors.GetValueOrDefault(e.Key, e.Key) : null;
    }

    /// <summary>The entry with the deepest checkout around a path; of several with the same one, that which used it last.</summary>
    internal static ProjectEntry? Deepest(IEnumerable<ProjectEntry> entries, string path, Func<string, string, bool> within, Func<string, bool>? counts = null) =>
        entries.SelectMany(e => e.Checkouts, (e, c) => (Entry: e, Checkout: c))
            .Where(x => within(path, x.Checkout.Root) && counts?.Invoke(x.Checkout.Root) != false)
            .OrderByDescending(x => x.Checkout.Root.Length).ThenByDescending(x => x.Checkout.LastActive)
            .Select(x => x.Entry).FirstOrDefault();

    /// <summary>
    /// The entries whose folders have another key now, each with the key of the entry that took its place. A folder means the
    /// project its remote says now: a repository entry under another key has used every working tree of the old one since. It happens when
    /// a folder becomes a repository, when a repository gains an origin or gets another one, and where the old key names the folder
    /// through a link (<see cref="FolderPlaces.RealOf"/>; keys did before links were followed). Clones in temp directories and
    /// agents' work folders do not count: they are thrown away and say nothing about where the project is. Nor do folders that are gone.
    /// </summary>
    /// <param name="placeOf">What each folder is; the default goes by the path alone, and reads no disk.</param>
    public IReadOnlyDictionary<string, string> Superseded(IReadOnlyList<ProjectEntry> entries, Func<string, FolderPlace>? placeOf = null)
    {
        placeOf ??= Places.ByPath;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // Asked once for each folder: a look at the disk may learn another answer meanwhile, and both halves below must use the same.
        var real = new Dictionary<string, string>(StringComparer.Ordinal);
        string RealOf(string folder) => real.TryGetValue(folder, out var known) ? known : real[folder] = Places.RealOf(folder);
        // For each working tree, or main one of a linked worktree: when each repository entry used it last.
        var used = new Dictionary<string, Dictionary<string, DateTime>>(comparer);
        foreach (var e in entries.Where(e => e.Kind == ProjectRegistry.KindGit))
        foreach (var c in e.Checkouts)
        foreach (var tree in new[] { c.Root, c.MainRoot }.OfType<string>().Select(RealOf))
        {
            if (!used.TryGetValue(tree, out var by)) used[tree] = by = new(StringComparer.Ordinal);
            if (!by.TryGetValue(e.Key, out var at) || at < c.LastActive) by[e.Key] = c.LastActive;
        }
        string? LaterUser(string tree, string key, DateTime than) =>
            used.TryGetValue(tree, out var by) && by.Where(u => u.Key != key).OrderByDescending(u => u.Value).FirstOrDefault() is { Key: { } other } last
                && last.Value > than ? other : null;

        var successors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var folder = e.Key.StartsWith("folder:", StringComparison.Ordinal) ? e.Key["folder:".Length..]
                : e.Key.StartsWith("repo:", StringComparison.Ordinal) ? e.Key["repo:".Length..] : null;
            string?[] now = folder is not null ? [LaterUser(RealOf(folder), e.Key, e.LastActive)]
                : [.. TreesOf(e).Distinct(comparer).Where(t => placeOf(t) is FolderPlace.Real or FolderPlace.Unknown && Places.ByPath(t) == FolderPlace.Real)
                    .Select(RealOf).Distinct(comparer).Select(t => LaterUser(t, e.Key, used[t][e.Key])).Distinct(StringComparer.Ordinal)];
            if (now is [{ } successor]) successors[e.Key] = successor;
        }
        // A key that changed twice leads to the last one.
        foreach (var key in successors.Keys.ToList())
            for (var steps = 0; steps < successors.Count && successors.TryGetValue(successors[key], out var next) && next != key; steps++) successors[key] = next;
        return successors;
    }

    private static IEnumerable<string> TreesOf(ProjectEntry e) => e.Checkouts.Select(c => c.MainRoot ?? c.Root);

    /// <summary>
    /// Whether what is filed under a superseded entry may go to its successor: the old key has been out of use for <see cref="MoveAfter"/>,
    /// and each folder holds the repository it held then. One made since, cloned where the old one was, is another project.
    /// </summary>
    public bool MayMove(ProjectEntry old, Func<string, FolderPlace> placeOf, DateTime now)
    {
        if (now - old.LastActive < MoveAfter) return false;
        if (old.Kind != ProjectRegistry.KindGit) return true;
        return old.Checkouts.GroupBy(c => c.MainRoot ?? c.Root).Where(t => placeOf(t.Key) == FolderPlace.Real)
            .All(t => (repositoryMade ?? RepositoryMade)(t.Key) is { } made && made <= t.Max(c => c.LastActive));
    }

    /// <summary>
    /// The latest a repository can have been made: the time of the oldest thing git wrote at the top of its directory, some of which it writes
    /// once (<c>description</c>, <c>info</c>). The directory's own times say nothing: a changed remote is a write to it, and Linux keeps no
    /// time of making that .NET reads. <paramref name="tree"/> is a working tree, or a bare repository that has some.
    /// </summary>
    internal static DateTime? RepositoryMade(string tree)
    {
        try
        {
            var git = new DirectoryInfo(Path.Combine(tree, ".git"));
            if (!git.Exists) git = new DirectoryInfo(tree);
            if (!File.Exists(Path.Combine(git.FullName, "HEAD")) || !Directory.Exists(Path.Combine(git.FullName, "objects"))) return null;
            return git.EnumerateFileSystemInfos().Min(f => f.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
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

    /// <summary>
    /// Whether a run is enough to list its project where running things are listed (<c>project.summary</c>): it is pinned, or has a
    /// folder that is a real place, by the path alone. A build or test in a throwaway copy makes no project of the copy.
    /// </summary>
    /// <param name="entry">The project, or null when the registry has not recorded it: then the repository's own folders count.</param>
    public bool ListedByRuns(ProjectEntry? entry, RepoIdentity repo, string dir) => entry is not null
        ? Judge(entry, Places.ByPath).Offered
        : new[] { repo.Root, repo.MainRoot }.OfType<string>().DefaultIfEmpty(ProjectRegistry.NormalizeFolder(dir) ?? dir)
            .Any(f => Places.ByPath(f) == FolderPlace.Real);

    /// <summary>Every folder an entry names.</summary>
    internal static IEnumerable<string> RootsOf(ProjectEntry e) =>
        e.Checkouts.SelectMany(c => new[] { c.Root, c.MainRoot }).Append(e.MainRoot).Append(e.Folder)
            .Where(r => !string.IsNullOrEmpty(r)).Select(r => r!).Distinct(StringComparer.Ordinal);
}
