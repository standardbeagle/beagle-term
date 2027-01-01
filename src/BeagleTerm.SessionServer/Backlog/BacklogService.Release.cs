using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Files of its plan that a started item lets go of (docs/design/backlog/READY.md; statewalk model <c>backlog-ready</c>). The plan stays as it was
/// written; the release is kept beside it, and what the item really changed holds all the same (<see cref="BacklogReadiness.CommonFiles"/>).
/// </summary>
internal sealed partial class BacklogService
{
    private const string UntoldWorkText = "Git can't say now which files its work changes, so nothing was released. Try again in a moment";

    /// <summary>
    /// Lets go of planned files the item will not change (any more): all of <paramref name="paths"/>, or none. What it changed is read anew first, and a
    /// file with changes that are not on main is refused. Waiting items are weighed again at once. <c>Refused</c>: <c>Problem</c> says why.
    /// </summary>
    /// <param name="by">The terminal that proved to be the caller.</param>
    /// <param name="byUser">Asked in a window.</param>
    public async Task<(Outcome Outcome, BacklogItem? Item, string? Problem)> ReleaseFilesAsync(string id, IReadOnlyList<string> paths, string? by, bool byUser, CancellationToken ct)
    {
        if (_store.Get(id) is not { } item) return (Outcome.NotFound, null, null);
        if (paths.FirstOrDefault(p => WorkArea.Normalize(p) is null) is { } wrong) return (Outcome.Refused, item, $"Not a path in the repository: {Shortened(wrong)}");
        string[] named = [.. paths.Select(p => WorkArea.Normalize(p)!).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (WhyNotRelease(item, named, by, byUser) is { } why) return (Outcome.Refused, item, why);

        if (await LookAtWorkAsync(id, null, ct).ConfigureAwait(false) is not { } work || await OpenElsewhereAsync(item, ct).ConfigureAwait(false) is not { } elsewhere || IsFrozen)
            return (Outcome.Refused, item, UntoldWorkText);

        BacklogItem updated;
        lock (_gate)
        {
            if (_store.Get(id) is not { } now) return (Outcome.NotFound, null, null);
            // It may have ended, or started anew, while git was read.
            if (now.ProcessId != item.ProcessId || now.PlanRevision != item.PlanRevision) return (Outcome.Changed, now, null);
            if (WhyNotRelease(now, named, by, byUser) is { } since) return (Outcome.Refused, now, since);
            string[] open = [.. (now.ChangedPaths ?? []).Concat(work.Paths).Concat(elsewhere)];
            if (open.Contains(BacklogMain.Everything[0])) return (Outcome.Refused, now, UntoldWorkText);
            if (named.Where(n => open.Any(o => WorkArea.Meets(n, o))).ToList() is { Count: > 0 } changed)
                return (Outcome.Refused, now, $"Its work changes {string.Join(", ", changed.Take(10).Select(Shortened))}{(changed.Count > 10 ? $" and {changed.Count - 10} more" : "")}, and that is not on main yet. Nothing was released");
            ReleasedFile[] released = [.. (now.ReleasedFiles ?? []).Where(r => !named.Contains(r.Path, StringComparer.OrdinalIgnoreCase)), .. named.Select(n => new ReleasedFile(n, Now))];
            if (released.Length > MaxPlanPaths || released.Sum(r => (long)r.Path.Length) > MaxPlanPathText) return (Outcome.Refused, now, "It has released too many files one by one; release a folder that its plan names");
            updated = now with { ReleasedFiles = released };
            if (!_store.Commit(put: [updated])) return (Outcome.NotSaved, null, null);
        }
        Changed?.Invoke(updated);
        Settle();
        return (Outcome.Done, _store.Get(id) ?? updated, null);
    }

    private string? WhyNotRelease(BacklogItem item, IReadOnlyList<string> named, string? by, bool byUser) =>
        !byUser && (by is null || by != item.ProcessId) ? "Only its own agent, or the user in the window, lets go of its files"
        : !PlansFirst || !item.MayReleaseFiles ? "Only an item that has started by a plan, and whose work is not on main yet, has files to let go of. One that waits can get another plan"
        : named.FirstOrDefault(n => !item.Plan!.Touches.Any(t => WorkArea.Covers(t, n))) is { } other ? $"Its plan does not name {Shortened(other)}"
        : null;

    /// <summary>
    /// What is open beside what a look at its work reads (<see cref="LookAtWorkAsync"/>), which knows the branches its agent was seen on at a prompt or the
    /// end of a turn: a release comes within a turn. So also the branches it committed on and left again, those named for the item, and its other
    /// folders, with the files nobody committed there. A folder that is nobody's and was made since the item started may be its own. Null: that can't be
    /// told. Not what an earlier start left: that was given up.
    /// </summary>
    private async Task<IReadOnlyList<string>?> OpenElsewhereAsync(BacklogItem item, CancellationToken ct)
    {
        if (Main is not { } main || Branches is not { } ledger || item.Worktree is not { } wt) return null;
        try
        {
            var began = BeganAt(item);
            var open = new List<string>();
            var made = new HashSet<string>(StringComparer.Ordinal);
            var there = Directory.Exists(wt.Path);
            if ((there ? wt.Path : FolderOf(item)) is not { } folder) return null;
            if (there)
            {
                var behind = await ledger.LeftBehindAsync(folder, began, ct, wt.BaseBranch).ConfigureAwait(false);
                if (behind.Problem is not null || !behind.Any) return null;
                made.UnionWith(behind.Names);
                if (behind.Loose is { } loose) open.AddRange((await main.ChangedByAsync(folder, loose, ct, wt.BaseBranch).ConfigureAwait(false)).Paths);
            }
            if (await BranchReader.NamesAsync(folder, ct).ConfigureAwait(false) is not { } names || await RepositoryGit.WorktreesAsync(folder, ct).ConfigureAwait(false) is not { } trees) return null;
            var owns = Owns(item, made);
            bool IsOwn(string branch) => owns(branch) && item.KeptWorktrees?.Any(k => k.Worktree.Branch == branch) != true;
            var refs = new GitRefs();
            foreach (var branch in names.Where(IsOwn))
            {
                if (await main.BranchAsync(folder, branch, ct, wt.BaseBranch, refs).ConfigureAwait(false) is not { } work) continue;
                if (work.Tip is null) return null;
                open.AddRange(work.Paths);
            }
            var items = _store.List();
            var known = items.SelectMany(i => (i.KeptWorktrees ?? []).Select(k => k.Worktree).Append(i.Worktree).Append(i.PlanWorktree)).OfType<BacklogWorktree>().Select(w => w.Path).ToHashSet(StringComparer.Ordinal);
            // The first is the repository's own checkout, where the user works too.
            foreach (var tree in trees.Skip(1).Where(t => !known.Contains(t.Path) && Directory.Exists(t.Path)))
            {
                var isOwn = tree.Branch is { } on && IsOwn(on);
                var mayBeOwn = (tree.Branch is not { } named || OwnerOf(named, items, []) is null) && File.GetLastWriteTimeUtc(Path.Combine(tree.Path, ".git")) >= began;
                if (!isOwn && !mayBeOwn) continue;
                if (await main.WorkAsync(tree.Path, ct, wt.BaseBranch, of: owns).ConfigureAwait(false) is { } work) open.AddRange(work.Paths);
                else if (Directory.Exists(tree.Path)) return null;
            }
            return open;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ServerLog.Log($"backlog: what {item.Id} changed in other folders could not be read ({ex.GetType().Name}: {ex.Message})");
            return null;
        }
    }

    private static string Shortened(string path) => path.Length == 0 ? "the whole repository" : path.Length > 200 ? path[..200] + "…" : path;
}
