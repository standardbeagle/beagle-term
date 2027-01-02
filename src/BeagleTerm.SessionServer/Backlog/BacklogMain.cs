using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// What an item's agent left in its folder: the newest commit, the paths of its own that are not on main, and whether any of it is not
/// committed. Of a branch (<see cref="BacklogMain.BranchAsync"/>) without a <paramref name="Tip"/>: it could not be read now.
/// <paramref name="OffMain"/>: that commit is not one of main's.
/// </summary>
internal sealed record WorkDone(string? Tip, IReadOnlyList<string> Paths, bool Uncommitted, bool OffMain = false);

/// <summary>
/// Reads a repository for the backlog's plans, over the host's <c>git</c>: what main is now, what changed there since a
/// commit, what an agent changed, and whether that is on main. It changes nothing but the repository's own copy of
/// <c>origin</c>'s main branch, which it brings up to date at most once in <see cref="FetchEvery"/>.
/// <para>Main is the repository's own default, or the base branch a caller names (<see cref="BacklogItem.BaseBranch"/>).</para>
/// <para>Work whose pull request was merged is finished, whatever branch it was merged into (<see cref="MergedBranches"/>).</para>
/// <para>What cannot be told is never reported as "nothing changed": it is an error, or the whole repository
/// (<see cref="Everything"/>).</para>
/// </summary>
internal sealed class BacklogMain
{
    /// <summary>All of the repository, as a path (<see cref="WorkArea.Normalize"/>).</summary>
    internal static readonly IReadOnlyList<string> Everything = [""];
    /// <summary>
    /// Stands for the commit in a folder without git: there is no main to compare with and no copy to work on, so the
    /// whole folder is one area and its items run one after the other (<c>BacklogService.SetPlan</c>).
    /// </summary>
    internal static readonly string NoGit = "files:" + new string('0', 40);
    internal static readonly TimeSpan FetchEvery = BacklogFetch.Every;

    private const string Origin = "refs/remotes/origin/", Heads = "refs/heads/";

    private readonly TimeProvider _time;
    public MergedBranches Merged { get; }
    /// <summary>What brings main here from its remote.</summary>
    public BacklogFetch Fetching { get; }
    /// <summary>What is not committed in the worktrees.</summary>
    public WorktreeFiles Files { get; }
    /// <summary>What git calls the shared folder of a repository, which is what its merges are on record under, by <see cref="RepositoryGit.PlaceOf"/>.</summary>
    private readonly ConcurrentDictionary<string, string> _names = new(StringComparer.Ordinal);
    /// <summary>When a repository was last seen to have a merged commit. Git throws away what no branch has, so it is asked again after <see cref="HadFor"/>.</summary>
    private readonly ConcurrentDictionary<(string Repository, string Commit), long> _had = new();
    private static readonly TimeSpan HadFor = TimeSpan.FromDays(1);

    public BacklogMain(TimeProvider? time = null, MergedBranches? merged = null, BacklogFetch? fetching = null)
    {
        _time = time ?? TimeProvider.System;
        Merged = merged ?? new(null, time);
        Files = new(_time);
        Fetching = fetching ?? new(_time, place => Merged.LastIn(_names.GetValueOrDefault(place) ?? place));
    }

    /// <summary>Main now, and what changed since <paramref name="since"/> (null: nothing is compared).</summary>
    public async Task<MainNow> ReadAsync(string folder, string? since, CancellationToken ct, string? baseBranch = null)
    {
        if (RepoIdentityResolver.Locate(folder) is null)
            return Directory.Exists(folder) && baseBranch is not null ? new MainNow(null, [], $"The project's folder is not in git, so it has no branch {baseBranch}")
                : Directory.Exists(folder) ? new MainNow(NoGit, since is null || since == NoGit ? [] : Everything) : new MainNow(null, [], "The project's folder is gone");
        var name = baseBranch is null ? "The project's main branch" : $"The branch {baseBranch}";
        // One that is named may never have been fetched, so the remote is asked before it is looked for here.
        var fetched = baseBranch is null ? FetchResult.Done : await HasOriginAsync(folder, ct).ConfigureAwait(false) switch
        {
            true => await Fetching.FetchAsync(folder, baseBranch, ct).ConfigureAwait(false),
            false => FetchResult.Done,
            null => FetchResult.Failed,
        };
        if (Unfetched(fetched) is { } unfetched) return unfetched;
        var refs = new GitRefs();
        var (reference, remote, head) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        // Not on the remote: one that was never pushed is here all the same, and what is left of one that was removed there is not the branch.
        if (baseBranch is not null && (reference is null || fetched == FetchResult.NoBranch && remote))
            return (await refs.TipAsync(folder, Heads + baseBranch, ct).ConfigureAwait(false)).Told
                ? new MainNow(null, [], $"The repository has no branch {baseBranch}") { NoBranch = true } : new MainNow(null, [], $"{name} can't be read");
        if (reference is null) return new MainNow(null, [], "The repository has no main branch");
        if (baseBranch is null && remote)
        {
            var result = await Fetching.FetchAsync(folder, reference[Origin.Length..], ct).ConfigureAwait(false);
            if (result != FetchResult.Done) return Unfetched(result) ?? new MainNow(null, [], $"{name} can't be fetched from its remote");
            head = (await new GitRefs().TipAsync(folder, reference, ct).ConfigureAwait(false)).Sha;
        }
        if (head is null)
            return new MainNow(null, [], $"{name} can't be read");
        return new MainNow(head, since is null || since == head ? [] : await ChangedAsync(folder, since, head, ct).ConfigureAwait(false))
            { Branch = reference.StartsWith(Origin, StringComparison.Ordinal) ? reference[Origin.Length..] : reference.StartsWith(Heads, StringComparison.Ordinal) ? reference[Heads.Length..] : null };

        MainNow? Unfetched(FetchResult result) => result switch
        {
            FetchResult.Failed => new MainNow(null, [], $"{name} can't be fetched from its remote"),
            FetchResult.Late => new MainNow(null, [], $"{name} is still being fetched from its remote"),
            _ => null,
        };
    }

    /// <summary>The paths that differ between two commits; <see cref="Everything"/> when one is gone or there are too many to read.</summary>
    public async Task<IReadOnlyList<string>> ChangedAsync(string folder, string from, string to, CancellationToken ct) =>
        await RepositoryGit.ChangedAsync(folder, from, to, ct).ConfigureAwait(false) ?? Everything;

    /// <summary>
    /// The paths each commit of main's own line changed within <paramref name="within"/>, a merge with all it brought. From the copy of main that
    /// is here: nothing is fetched. Null when it cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<string>>?> RecentCommitsAsync(string folder, TimeSpan within, CancellationToken ct, string? baseBranch = null)
    {
        if (RepoIdentityResolver.Locate(folder) is null) return null;
        if ((await new GitRefs().MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } head) return null;
        var since = (_time.GetUtcNow() - within).UtcDateTime.ToString("s") + "Z";
        // Each commit begins with \x01; its paths end with \0, the first after a line break.
        var log = await RepositoryGit.ReadAsync(folder, ["log", "--first-parent", "-m", "--name-only", "--no-renames", "--no-ext-diff", "-z", "--format=%x01",
            "--since=" + since, "--end-of-options", head, "--"], ct).ConfigureAwait(false);
        if (log.ExitCode != 0 || log.TimedOut || log.Truncated) return null;
        return [.. log.Stdout.Split('\x01', StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Split('\0').Select(p => p.TrimStart('\n')).Where(p => p.Length > 0).ToArray())];
    }

    /// <summary>What was changed in an item's folder and is not on main. Null when it cannot be read.</summary>
    /// <param name="of">The branches it is the work of (<see cref="MergedBranches.HeadsOf"/>).</param>
    /// <param name="refs">What this look has read of main; null: it is read now.</param>
    /// <param name="files">The files there that are not committed, as they were read before; null: they are read now.</param>
    public async Task<WorkDone?> WorkAsync(string folder, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null, Func<string, bool>? of = null, FolderFiles? files = null)
    {
        if (!Directory.Exists(folder)) return null;
        files ??= await Files.ReadAsync(folder, ct).ConfigureAwait(false);
        var open = files?.Open;
        if ((files?.Head ?? await ShaAsync(folder, "HEAD", ct).ConfigureAwait(false)) is not { } tip) return null;
        if ((await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main) return null;
        if (await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return null;
        var changed = (await OpenAsync(folder, tip, main, of, ct).ConfigureAwait(false))?.Paths;
        if (changed is null || open is null) return new WorkDone(tip, Everything, Uncommitted: true, OffMain: fork != tip);
        var held = (await NeverOnMainAsync(folder, fork, main, open, ct).ConfigureAwait(false) ?? open).Select(f => f.Path);
        // An open merge that holds no file is uncommitted work all the same.
        return new WorkDone(tip, [.. changed.Concat(held).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], open.Count > 0, OffMain: fork != tip);
    }

    /// <summary>
    /// What a branch changed that is not on main, wherever it is checked out. Null when it is main itself, the default one too, or is neither here
    /// nor on the remote (any more); without a tip when that cannot be told now.
    /// </summary>
    /// <param name="refs">What this look has read of the branches; null: they are read now.</param>
    public async Task<WorkDone?> BranchAsync(string folder, string branch, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null)
    {
        refs ??= new();
        var unknown = new WorkDone(null, Everything, false);
        var (reference, _, _) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        if (reference is null) return unknown;
        if (IsBranch(reference) || baseBranch is not null && IsBranch((await refs.MainAsync(folder, ct).ConfigureAwait(false)).Reference)) return null;
        var (tip, told) = await refs.TipAsync(folder, Heads + branch, ct).ConfigureAwait(false);
        if (told && tip is null) (tip, told) = await refs.TipAsync(folder, Origin + branch, ct).ConfigureAwait(false);
        return !told ? unknown : tip is null ? null : await ChangedByAsync(folder, tip, ct, baseBranch, refs, b => b == branch).ConfigureAwait(false);

        bool IsBranch(string? main) => main == Heads + branch || main == Origin + branch;
    }

    /// <summary>What the work up to <paramref name="tip"/> changed that is not on main; <see cref="Everything"/> when that cannot be read.</summary>
    /// <param name="of">The branches it is the work of (<see cref="MergedBranches.HeadsOf"/>).</param>
    public async Task<WorkDone> ChangedByAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null, Func<string, bool>? of = null)
    {
        if ((await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main) return new WorkDone(tip, Everything, false);
        var open = await OpenAsync(folder, tip, main, of, ct).ConfigureAwait(false);
        return new WorkDone(tip, open?.Paths ?? Everything, false, OffMain: open is { OffMain: true });
    }

    /// <summary>
    /// Whether the work up to <paramref name="tip"/> is on main: the commit itself is, or main has had every file it changed exactly as it
    /// left them (squash merges). So is work whose pull request was merged, into whatever branch. False also when it cannot be told.
    /// </summary>
    /// <param name="of">The branches it is the work of (<see cref="MergedBranches.HeadsOf"/>).</param>
    /// <param name="refs">What was read for this very decision; null: main is read now.</param>
    /// <param name="filesOnly">It decides which files are free, and deletes nothing: what git put together in a merge, of commits that have all landed, is nobody's open work.</param>
    public async Task<bool> HasLandedAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null, Func<string, bool>? of = null, GitRefs? refs = null, bool filesOnly = false)
    {
        var (_, _, main) = await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        if (await MergedHeadsAsync(folder, tip, of, ct).ConfigureAwait(false) is { Count: > 0 } merged
            && await CountAsync(folder, [tip], main is null ? merged : [main, .. merged], ct).ConfigureAwait(false) == 0) return true;
        return main is not null && await OpenAsync(folder, tip, main, of, ct).ConfigureAwait(false) is { Paths.Count: 0 } open && (filesOnly || open.Merged.Count == 0);
    }

    /// <summary>What of some work is not on main.</summary>
    /// <param name="Paths">The files that its own commits changed.</param>
    /// <param name="Merged">Those that git alone put together as they are, in a merge, out of commits that have all landed.</param>
    private sealed record OpenWork(IReadOnlyList<string> Paths, IReadOnlyList<string> Merged, bool OffMain);

    /// <summary>
    /// The one judge of what the work up to <paramref name="tip"/> still holds: of the files it changed since it left main, those that main never had as they
    /// are there. So a squash merge lets go of its files, several of them each of its own, also when main has changed them again. Null when it cannot be told.
    /// </summary>
    /// <param name="of">The branches it is the work of; their merged pull requests hold nothing.</param>
    private async Task<OpenWork?> OpenAsync(string folder, string tip, string main, Func<string, bool>? of, CancellationToken ct)
    {
        if (await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return null;
        if (fork == tip) return new([], [], false);
        if (await RepositoryGit.VersionsAsync(folder, fork, tip, ct).ConfigureAwait(false) is not { } left) return null;
        if (await NeverOnMainAsync(folder, fork, main, left, ct).ConfigureAwait(false) is not { } changed) return null;
        if (changed.Count == 0) return new([], [], true);
        // Work that took over main and other branches leaves main at several commits, and git names one of them: what came from the others is none of its own.
        var merged = await MergedHeadsAsync(folder, tip, of, ct).ConfigureAwait(false);
        if (await RepositoryGit.ChangedByCommitsAsync(folder, tip, [main, .. merged], [.. changed.Select(c => c.Path)], ct).ConfigureAwait(false) is not { } own) return null;
        var paths = changed.Select(c => c.Path).ToLookup(own.Contains);
        return new([.. paths[true]], [.. paths[false]], true);
    }

    /// <summary>
    /// The one rule for what is open, of files that were committed and of those that were not: main has never had them as they are, since
    /// <paramref name="fork"/>. What a merge, a cherry-pick or a checkout brought from main is main's own. Null when it cannot be told.
    /// </summary>
    private static async Task<IReadOnlyList<FileVersion>?> NeverOnMainAsync(string folder, string fork, string main, IReadOnlyList<FileVersion> files, CancellationToken ct)
    {
        if (fork == main || files.Count == 0) return files;
        if (await RepositoryGit.VersionsSinceAsync(folder, fork, main, [.. files.Select(f => f.Path)], ct).ConfigureAwait(false) is not { } had) return null;
        // Only a file that main changed can be as main had it, so no other is read.
        var there = had.Select(v => v.Path).ToHashSet(StringComparer.Ordinal);
        var read = await RepositoryGit.InFolderAsync(folder, [.. files.Where(f => f.Version == FileVersion.InFolder && there.Contains(f.Path)).Select(f => f.Path)], ct).ConfigureAwait(false);
        return [.. files.Where(f => !had.Contains(read.GetValueOrDefault(f.Path, f)))];
    }

    /// <summary>
    /// How many commits up to any of <paramref name="tips"/>, made on <paramref name="branch"/> after <paramref name="since"/>, are neither merged
    /// nor on the branch they end on, and which that is, null for the default. No count when that cannot be told.
    /// </summary>
    public async Task<(int? Commits, string? Target)> NotHeldAsync(string folder, string branch, IReadOnlyList<string> tips, string since, CancellationToken ct, string? baseBranch = null)
    {
        var refs = new GitRefs();
        var (reference, _, main) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        List<string> held = [since];
        // One that can't be read is named all the same: git then counts nothing.
        if (reference is not (null or "HEAD")) held.Add(main ?? reference);
        var target = baseBranch;
        if (await refs.Of(folder).RepositoryAsync(folder, ct).ConfigureAwait(false) is { } repository && Merged.IntoOf(repository, branch) is { Told: true } request)
        {
            target = request.Into;
            // Read anew: what is left here of a branch that is gone from the remote holds nothing for sure.
            if (target != baseBranch && await ReadAsync(folder, null, ct, target).ConfigureAwait(false) is { Head: { } head, Branch: not null }) held.Add(head);
        }
        held.AddRange(await MergedHeadsAsync(folder, tips[^1], b => b == branch, ct).ConfigureAwait(false));
        return (await CountAsync(folder, tips, held, ct).ConfigureAwait(false), target);
    }

    private static async Task<int?> CountAsync(string folder, IReadOnlyList<string> tips, IReadOnlyList<string> held, CancellationToken ct)
    {
        var own = await RepositoryGit.AboutCommitsAsync(folder, [.. tips, .. held], ["rev-list", "--count", .. tips, "--not", .. held, "--"], ct).ConfigureAwait(false);
        return own is { ExitCode: 0, TimedOut: false } && int.TryParse(own.Stdout.Trim(), out var count) ? count : null;
    }

    /// <summary>
    /// Everything that the references of a repository say of some work, as one text: main, the default too, where each of its branches is, and what was merged of it.
    /// While it is the same, and so are its files, what the work changed is the same. Null: git did not say.
    /// </summary>
    /// <param name="branches">The branches that were seen to hold work of its own.</param>
    /// <param name="of">The branches it is the work of (<see cref="MergedBranches.HeadsOf"/>).</param>
    public async Task<string?> RefsOfAsync(string folder, string? baseBranch, IEnumerable<string> branches, Func<string, bool> of, GitRefs refs, CancellationToken ct)
    {
        var said = new System.Text.StringBuilder();
        foreach (var name in new[] { baseBranch, null }.Distinct())
        {
            var (reference, _, sha) = await refs.MainAsync(folder, ct, name).ConfigureAwait(false);
            if (reference is null && name == baseBranch) return null;
            said.Append(reference).Append(' ').Append(sha).Append('\n');
        }
        foreach (var branch in branches.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            foreach (var where in new[] { Heads, Origin })
            {
                var (tip, told) = await refs.TipAsync(folder, where + branch, ct).ConfigureAwait(false);
                if (!told) return null;
                said.Append(where).Append(branch).Append(' ').Append(tip).Append('\n');
            }
        return said.AppendJoin('\n', (await MergedHeadsAsync(folder, "", of, ct).ConfigureAwait(false)).Order(StringComparer.Ordinal)).ToString();
    }

    /// <summary>The branch and the commit a folder stands on, without asking git; null: that can't be told so.</summary>
    public static async Task<(string? Branch, string Head)?> StandsAtAsync(string folder, GitRefs refs, CancellationToken ct) =>
        RepoIdentityResolver.HeadOf(folder) is not { } head ? null
        : !head.StartsWith(Heads, StringComparison.Ordinal) ? (null, head)
        : (await refs.TipAsync(folder, head, ct).ConfigureAwait(false)).Sha is { } tip ? (head[Heads.Length..], tip) : null;

    /// <summary>The merged commits of these branches that the repository has; one it lacks (others pushed to the request too) is fetched, and left out when it can't be had.</summary>
    public async Task<IReadOnlyList<string>> MergedHeadsAsync(string folder, string tip, Func<string, bool>? of, CancellationToken ct)
    {
        if (Merged.IsEmpty) return [];
        var place = RepositoryGit.PlaceOf(folder);
        if (place is null || !_names.TryGetValue(place, out var repository))
        {
            if (await RepositoryGit.CommonAsync(folder, ct).ConfigureAwait(false) is not { } named) return [];
            repository = named;
            if (place is not null) _names[place] = named;
        }
        List<string> there = [];
        foreach (var head in Merged.HeadsOf(repository, tip, of))
            if (_had.TryGetValue((repository, head), out var at) && _time.GetElapsedTime(at) < HadFor) there.Add(head);
            else if (await ShaAsync(folder, head, ct).ConfigureAwait(false) is not null
                || await Fetching.FetchAsync(folder, head, ct, commit: true).ConfigureAwait(false) == FetchResult.Done && await ShaAsync(folder, head, ct).ConfigureAwait(false) is not null)
            {
                _had[(repository, head)] = _time.GetTimestamp();
                there.Add(head);
            }
        return there;
    }

    /// <summary>
    /// Whether a commit that has landed was made beside main: it came in by a merge, or as another commit (a squash). One of main's
    /// own line, which a folder also stands on that only took main over, was not. False when it cannot be told.
    /// </summary>
    public async Task<bool> WasOffMainAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null)
    {
        if ((await new GitRefs().MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main || await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return false;
        if (fork != tip) return true;
        var since = await RepositoryGit.AboutCommitsAsync(folder, [tip, main], ["rev-list", "--first-parent", $"{tip}..{main}"], ct).ConfigureAwait(false);
        if (since.ExitCode != 0 || since.TimedOut || since.Truncated) return false;
        // The oldest of main's commits that does not hold it follows it directly, when it is one of main's own.
        return since.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [.., var next]
            && await ShaAsync(folder, next.Trim() + "^1", ct).ConfigureAwait(false) is { } before && before != tip;
    }

    /// <summary>Whether the repository has a remote to ask; null: git did not say.</summary>
    private static async Task<bool?> HasOriginAsync(string folder, CancellationToken ct) =>
        await RepositoryGit.ReadAsync(folder, ["config", "--get", "remote.origin.url"], ct).ConfigureAwait(false) switch
        {
            { ExitCode: 0, TimedOut: false } => true,
            { ExitCode: 1, TimedOut: false } => false,
            _ => null,
        };

    private static async Task<string?> ShaAsync(string folder, string reference, CancellationToken ct) =>
        (await RepositoryGit.CommitAsync(folder, reference, ct).ConfigureAwait(false)).Sha;
}
