using System.Globalization;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Lifetimes;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>Which merged branches go by themselves, how each goes, and how one comes back (statewalk model <c>merged-cleanup</c>).</summary>
internal sealed partial class BranchLedger
{
    /// <summary>Who said that a merged branch goes.</summary>
    private const string ByItself = "BeagleTerm";

    /// <summary>
    /// Whether <see cref="TidyAsync"/> has anything to do for a project, going by the last look. It reads the repositories once more, which
    /// every look would double for a branch that only waits for somebody to end.
    /// </summary>
    public bool HasToTidy(ProjectBranches seen, Func<BranchFacts, string?, BranchClaim?> claim)
    {
        if (seen.Dropped.Count > 0 || drops.Merged().Concat(drops.List()).Any(d => d.GoneAt is null && d.Project == seen.Project)) return true;
        var merged = seen.Branches.Where(b => b.Standing == BranchStanding.Merged).Select(b => b.Facts).ToList();
        if (merged.Count == 0 && Merged.Found.All(f => f.Project != seen.Project)) return false;
        var now = string.Join('\n', merged.Select(f => $"{f.Name} {f.Tip} {f.Worktree} {WorkersOf(seen.Project, f).InUse} {claim(f, null)}"));
        if (!Merged.IsDue(seen.Project, now)) return false;
        Merged.WentThrough(seen.Project, now);
        return true;
    }

    /// <summary>
    /// What is known of whoever a merged branch was made for: put down when it was made, else by the backlog. Null: nothing, or it is the user's.
    /// What was made to stay stays, whoever's name it has.
    /// </summary>
    private BranchClaim? ClaimOn(string repository, BranchFacts facts, Func<BranchFacts, string?, BranchClaim?> claim)
    {
        LifetimeRecord? branch, tree;
        try
        {
            branch = facts.Local ? Lifetimes?.Store.Get(Thing.Branch(repository, facts.Name)) : null;
            tree = facts.Worktree is { } at ? Lifetimes?.Store.Get(Thing.Worktree(at)) : null;
        }
        catch (IOException) { return new(MergedVerdict.Unproven, "whose it is could not be read"); }
        var record = branch ?? tree;
        var ends = record?.End.Kind == EndKind.Merged;
        var known = claim(facts, ends && record!.Owner is { Kind: OwnerKind.BacklogItem, Id: { } item } ? item : null);
        if (known is { Verdict: MergedVerdict.Stays }) return known;
        if (new[] { branch, tree }.FirstOrDefault(r => r?.End.Kind == EndKind.Outlives) is { } stays)
            return known is null ? null : new(MergedVerdict.Stays, $"it was made to stay: {stays.End.Why}");
        var folder = tree?.End.Kind == EndKind.Merged ? tree.Made : (DateTimeOffset?)null;
        if (known is { Verdict: MergedVerdict.Due }) return known with { FolderPutDown = folder };
        // Made to end some other way.
        if (!ends) return record is null ? known : null;
        // An item the backlog has forgotten is over.
        return (record!.Owner.Kind == OwnerKind.BacklogItem ? BranchClaim.Ended
            : new(MergedVerdict.Due, "its work is merged, and it was made to end then") { MustHoldWork = Lifetimes!.OwnerIsOver(record) != true })
            with { Hold = known?.Hold, Folders = known?.Folders ?? [], PutDown = record.Made, FolderPutDown = folder };
    }

    /// <summary>Whether a merged branch goes, and why not. Null: it is none that the clean-up has to do with.</summary>
    private async Task<MergedFinding?> JudgeAsync(string project, string folder, string repository, BranchFacts facts, GitHubWork? requests,
        Func<BranchFacts, string?, BranchClaim?> claim, string stashes, CancellationToken ct)
    {
        MergedFinding Says(MergedVerdict verdict, string why) => new(project, repository, facts.Name, facts.Tip, facts.Worktree, verdict, why);
        MergedFinding Stays(string why) => Says(MergedVerdict.Stays, why);
        MergedFinding Unproven(string why) => Says(MergedVerdict.Unproven, why);

        var its = ClaimOn(repository, facts, claim);
        if (IsBase(project, facts)) return its is null ? null : Stays("other work starts from it");
        // The folder the repository itself is in is the user's, whatever it has checked out; so is a branch that only the remote has.
        var isThere = facts.Worktree is { } at && Directory.Exists(at);
        if (isThere && !await IsLinkedAsync(facts.Worktree!, ct).ConfigureAwait(false)) return its is null ? null : Stays("it is checked out in the project's own folder");
        if (its is null)
        {
            if (!facts.Local && !facts.Detached || IsOnRecord(repository, facts)) return null;
            return Unproven("nobody put down whose it is");
        }
        if (its.Verdict != MergedVerdict.Due) return Says(its.Verdict, its.Why);
        if (facts.Detached) return Stays("its folder is on no branch");
        if (facts.Uncommitted is not 0) return Stays(facts.Uncommitted is null ? "its files could not be read" : "files in its folder are not committed");
        var name = NameThere(facts);
        if (requests?.PullRequests?.FirstOrDefault(p => !p.FromFork && p.Branch == name || p.Base == name) is { } open) return Stays($"pull request {open.Number} needs it");
        if (WorkersOf(project, facts).InUse) return Stays("somebody works in its folder");
        if (facts.Local && Lifetimes?.WhyKept(Thing.Branch(repository, facts.Name)) is { } wanted) return Stays(wanted);
        if (isThere && Lifetimes?.WhyKept(Thing.Worktree(facts.Worktree!)) is { } needed) return Stays(needed);
        var past = drops.Merged().Where(d => d.Repository == repository && d.Branch == name).ToList();
        if (past.Any(d => d.Tip == facts.Tip && d.BroughtBackAt is not null)) return Stays("somebody had it brought back");
        // Its remote answered, and kept it: asked again it would say the same.
        if (!facts.Local && past.Any(d => d.GoneAt is not null && (d.Tip == facts.Tip || d.Pushed == facts.Tip))) return Stays("its copy on the remote did not go");
        if (stashes.Split('\n').Any(s => s.StartsWith($"WIP on {name}: ", StringComparison.Ordinal) || s.StartsWith($"On {name}: ", StringComparison.Ordinal)))
            return Stays("changes of it are put away with git stash");
        var began = facts.Local ? await BeginningAsync(folder, facts.Name, ct).ConfigureAwait(false) : null;
        if (its.PutDown is not null || its.MustHoldWork)
        {
            if (began is null) return Unproven("git does not say when it was made");
            if (IsAnother(began.Value.At, its.PutDown)) return Unproven("nobody put down whose it is: what is known is of an earlier branch of that name");
            if (its.MustHoldWork && !began.Value.HoldsWork) return Stays("nothing was committed on it yet");
        }
        if (isThere && !its.Folders.Any(f => WorktreeRemoval.IsSame(f, facts.Worktree)))
        {
            // Without a record it is theirs only if it was made together with the branch.
            if (await BeginningOfAsync(facts.Worktree!, ct).ConfigureAwait(false) is not { } made
                || (its.FolderPutDown is { } put ? IsAnother(made, put) : began is null || (made - began.Value.At).Duration() > TimeSpan.FromSeconds(2)))
                return Unproven("nobody put down whose its folder is");
        }
        if (!isThere) return Says(MergedVerdict.Due, its.Why) with { Hold = its.Hold };
        var (_, loose, _, problem) = await LeftBehindAsync(facts.Worktree!, DateTime.UnixEpoch, ct).ConfigureAwait(false);
        if (problem is not null) return Unproven(problem);
        if (loose is not null) return Unproven($"commit {loose} was made in its folder on no branch");
        return await Merged.WhyFolderStaysAsync(facts.Worktree!, ct).ConfigureAwait(false) is var (verdict, why) ? Says(verdict, why) : Says(MergedVerdict.Due, its.Why) with { Hold = its.Hold };
    }

    /// <summary>It was made so long after that was put down that it is another one of the same name.</summary>
    internal static bool IsAnother(DateTime made, DateTimeOffset? putDown) => putDown is { } at && made > at.UtcDateTime + LifetimeKeeper.Making;

    /// <summary>Somebody put down whose it is, and it is not for the clean-up.</summary>
    private bool IsOnRecord(string repository, BranchFacts facts)
    {
        try
        {
            return Lifetimes?.Store is { } store && (facts.Local && store.Get(Thing.Branch(repository, facts.Name)) is not null || facts.Worktree is { } tree && store.Get(Thing.Worktree(tree)) is not null);
        }
        catch (IOException) { return false; }
    }

    private static async Task<string> StashesAsync(string folder, CancellationToken ct) =>
        (await RepositoryGit.ReadAsync(folder, ["stash", "list", "--format=%gs"], ct).ConfigureAwait(false)).Stdout;

    /// <summary>When a branch was made here, from what, and whether anything was committed on it, by git's own record of it (the reflog). Null: it does not go back that far.</summary>
    internal static async Task<(DateTime At, bool HoldsWork, string From)?> BeginningAsync(string folder, string branch, CancellationToken ct)
    {
        if (await HistoryAsync(folder, "refs/heads/" + branch, ct).ConfigureAwait(false) is not { } lines) return null;
        if (lines is not [.., var first] || !first.What.StartsWith("branch: Created", StringComparison.Ordinal)) return null;
        const string From = "branch: Created from ";
        return (first.At, lines.Any(l => l.What.StartsWith("commit", StringComparison.Ordinal) || l.What.StartsWith("cherry-pick", StringComparison.Ordinal)),
            first.What.StartsWith(From, StringComparison.Ordinal) ? first.What[From.Length..] : "");
    }

    /// <summary>When a worktree was made, by git's record of what was checked out in it. Null: not known.</summary>
    private static async Task<DateTime?> BeginningOfAsync(string worktree, CancellationToken ct) =>
        await HistoryAsync(worktree, "HEAD", ct).ConfigureAwait(false) is [.., var first] ? first.At : null;

    /// <summary>Git's own record of a name (the reflog), the newest first. Null: git did not say.</summary>
    internal static async Task<IReadOnlyList<(DateTime At, string What)>?> HistoryAsync(string folder, string name, CancellationToken ct)
    {
        var log = await RepositoryGit.ReadAsync(folder, ["log", "--walk-reflogs", "--date=unix", "--format=%gd%x00%gs", name, "--"], ct).ConfigureAwait(false);
        if (log is not { ExitCode: 0, TimedOut: false, Truncated: false }) return null;
        var lines = new List<(DateTime, string)>();
        foreach (var line in log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Split('\0', 2) is not [var at, var what] || !long.TryParse(at.AsSpan(at.LastIndexOf('{') + 1).TrimEnd('}'), NumberStyles.None, CultureInfo.InvariantCulture, out var second)) return null;
            lines.Add((DateTimeOffset.FromUnixTimeSeconds(second).UtcDateTime, what));
        }
        return lines;
    }

    /// <summary>
    /// Takes a merged branch away: on record first, with a copy of the commits that main does not have as they are (after a squash or a
    /// rebase). Else why it stayed, and then nothing of it is gone, or the record goes on and the next run ends it.
    /// </summary>
    private async Task<string?> TakeMergedAsync(string project, string folder, string repository, BranchFacts facts, string mainNow, string why, CancellationToken ct)
    {
        var name = NameThere(facts);
        var id = BranchDrops.IdOf(repository, name, facts.Tip, merged: true);
        string? bundle = null;
        if (!await RepositoryGit.HoldsAsync(folder, mainNow, facts.Tip, ct).ConfigureAwait(false))
        {
            bundle = drops.BundleFor(id);
            if (!await BundleAsync(folder, facts, mainNow, bundle, ct).ConfigureAwait(false)) return "no copy of its commits can be kept";
        }
        var copy = PushedOf(folder, facts);
        // Cut off after its folder went, this is the second time: the folder is on the record of the first.
        var before = drops.Merged().FirstOrDefault(d => d.Id == id && d.GoneAt is null);
        var record = new BranchDrop(id, project, repository, name, facts.Tip, why, ByItself, Now, bundle is null ? null : Path.GetFileName(bundle), copy is null ? null : await copy.SeenAsync(ct).ConfigureAwait(false) ?? before?.Pushed)
            { Worktree = facts.Worktree ?? before?.Worktree, Remote = facts.Remote ?? before?.Remote };
        try { drops.Write(record); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"branches: that {name} goes could not be put on record ({ex.GetType().Name}); nothing was removed");
            return "that it goes could not be put on record";
        }
        var copyStays = false;
        if (await RemoveAsync(project, folder, repository, facts, ct, async at => (await Merged.WhyFolderStaysAsync(at, CancellationToken.None).ConfigureAwait(false))?.Why, () => copyStays = true).ConfigureAwait(false) is not { } left)
        {
            drops.Gone(copyStays ? record with { Pushed = null } : record);
            ServerLog.Log($"branches: {name} at {facts.Tip[..12]} is merged and gone{(facts.Worktree is { } was ? ", with " + was : "")}");
            return null;
        }
        ServerLog.Log($"branches: {name} is merged and stays: {left}");
        if (before is null && (facts.Worktree is null || Directory.Exists(facts.Worktree)) && await IsAtAsync(repository, facts).ConfigureAwait(false)) drops.Withdraw(record);
        return left;
    }

    private static async Task<bool> IsAtAsync(string repository, BranchFacts facts) =>
        !facts.Local || (await RepositoryGit.CommitAsync(repository, "refs/heads/" + facts.Name, CancellationToken.None).ConfigureAwait(false)).Sha == facts.Tip;

    /// <summary>
    /// Ends the removals an earlier run was cut off in. A folder that was set aside is put back, or the rest of it deleted. A merged
    /// branch that is still there is judged anew like any other; of one that is gone its copy on the remote goes too. Returns how many are done.
    /// </summary>
    private async Task<int> FinishAsync(string folder, string repository, CancellationToken ct)
    {
        var done = 0;
        foreach (var begun in drops.Merged().Concat(drops.List()).Where(d => d.GoneAt is null && d.Repository == repository).ToList())
        {
            ct.ThrowIfCancellationRequested();
            var record = begun;
            if (await new WorktreeRemoval(repository) { Path = record.Worktree }.SettleAsync().ConfigureAwait(false) is { } left)
            {
                ServerLog.Log($"branches: {record.Branch} is not gone yet: {left.Step} {left.Printed}");
                continue;
            }
            // One that was given up is looked for among the branches, as ever.
            if (!BranchDrops.IsMerged(record)) continue;
            var (tip, told) = await RepositoryGit.CommitAsync(folder, "refs/heads/" + record.Branch, ct).ConfigureAwait(false);
            if (!told) continue;
            var isThere = record.Worktree is { } tree && Directory.Exists(tree);
            if (tip == record.Tip)
            {
                // All of it is there: nothing has happened.
                if (isThere || record.Worktree is null) drops.Withdraw(record);
                // Its folder went, and somebody has the branch in another one: that is as far as it goes.
                else if (await new WorktreeRemoval(repository) { Branch = record.Branch }.IsCheckedOutAsync(null).ConfigureAwait(false)) drops.Gone(record);
                continue;
            }
            if (tip is null && !isThere)
            {
                var copy = record is { Remote: { } remote, Pushed: not null } ? new PushedCopy(folder, remote, record.Branch) : null;
                if (copy is not null && IsAway(repository, copy.Remote)) continue;
                if (await new WorktreeRemoval(repository) { Path = record.Worktree, Tip = record.Tip, Pushed = copy }.RemoveAsync(Lifetimes?.Store, ct).ConfigureAwait(false) is { } rest)
                {
                    if (rest.Step == RemovalStep.Pushed) NotAnswered(repository, copy?.Remote);
                    if (rest.Step != RemovalStep.Copy) continue;
                    record = record with { Pushed = null };
                }
                done++;
            }
            // Somebody went on with it, or made another of that name: that one is judged by what it is.
            drops.Gone(record);
        }
        return done;
    }

    internal enum UndoOutcome { Done, NotFound, StillGoing, Moved, FolderTaken, Failed }

    /// <summary>
    /// Brings back what the clean-up removed: the branch at its commit, its worktree, and its copy on the remote where that answers. From
    /// then on it is the user's, and stays. What git ignored in the folder is not in it.
    /// </summary>
    public async Task<UndoOutcome> UndoAsync(string id, CancellationToken ct)
    {
        await _removing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (drops.Merged().FirstOrDefault(d => d.Id == id) is not { } record || !Directory.Exists(record.Repository)) return UndoOutcome.NotFound;
            var (repository, reference) = (record.Repository, "refs/heads/" + record.Branch);
            var (tip, told) = await GitHereAsync(["rev-parse", "--verify", "--quiet", reference]).ConfigureAwait(false) is var at && at.ExitCode == 0 ? (at.Stdout.Trim(), true) : ((string?)null, at is { TimedOut: false, ExitCode: 1 });
            if (!told) return UndoOutcome.Failed;
            // Of one whose branch and folder are gone, only the remote or some files are waited for.
            if (record.GoneAt is null && (tip is not null || record.Worktree is { } going && (Directory.Exists(going) || File.Exists(Path.Combine(going + WorktreeRemoval.Aside, ".git"))))) return UndoOutcome.StillGoing;
            if (tip is not null && tip != record.Tip) return UndoOutcome.Moved;
            // There, and a worktree: it was brought back before.
            var isBack = record.Worktree is { } own && Directory.Exists(own) && (await RepositoryGit.CommitAsync(own, "HEAD", ct).ConfigureAwait(false)).Sha == record.Tip && tip is not null;
            if (record.Worktree is { } path && !isBack && Path.Exists(path)) return UndoOutcome.FolderTaken;
            // Whose it is now comes first: a run that comes upon the branch leaves it alone, also if this is cut off.
            var end = LifetimeEnd.Outlives("somebody had it brought back");
            try { Lifetimes?.Store.Write(Thing.Branch(repository, record.Branch), LifetimeOwner.User, end); }
            catch (IOException) { return UndoOutcome.Failed; }
            // And what was still waited for is not any more: with the branch there again, a later run could not tell that from a removal cut off.
            if (record.GoneAt is null)
                try { drops.Write(record = record with { GoneAt = Now }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return UndoOutcome.Failed; }
            if (tip is null)
            {
                if (record.Bundle is not null) await GitHereAsync(["bundle", "unbundle", drops.BundleFor(record.Id)]).ConfigureAwait(false);
                // Only where there is none: the zeros say so.
                if ((await GitHereAsync(["update-ref", reference, record.Tip, new string('0', record.Tip.Length)]).ConfigureAwait(false)).ExitCode != 0) return UndoOutcome.Failed;
            }
            var folder = Path.GetFileName(repository) == ".git" ? Path.GetDirectoryName(repository)! : repository;
            if (record.Worktree is { } tree && !isBack)
            {
                var creation = new WorktreeCreation(folder, record.Branch, LifetimeOwner.User, end) { Path = tree, BranchExists = true, MayBeListed = true };
                if ((await creation.MakeAsync(Lifetimes?.Store, CancellationToken.None).ConfigureAwait(false)).ExitCode != 0) return UndoOutcome.Failed;
            }
            var lacks = record is { Remote: { } remote, Pushed: { } pushed } && !await PushAgainAsync(folder, remote, pushed, reference, ct).ConfigureAwait(false);
            try { drops.Write(record with { BroughtBackAt = Now, GoneAt = record.GoneAt ?? Now, NotPushedBack = lacks }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return UndoOutcome.Failed; }
            ServerLog.Log($"branches: {record.Branch} was brought back at {record.Tip[..12]}{(lacks ? ", and could not be pushed again" : "")}");
            return UndoOutcome.Done;

            Task<BeagleTerm.Utilities.ProcessRunner.BoundedResult> GitHereAsync(IReadOnlyList<string> args) =>
                RepositoryGit.RunAsync(repository, ["--git-dir=" + repository, .. args], CancellationToken.None);
        }
        finally { _removing.Release(); }
    }

    /// <summary>Puts the copy on the remote again, where there is none: somebody may have made another of that name.</summary>
    private static async Task<bool> PushAgainAsync(string folder, string remote, string commit, string reference, CancellationToken ct)
    {
        if ((await RepositoryGit.RunUnattendedAsync(folder, ["push", "--quiet", "--no-verify", $"--force-with-lease={reference}:", remote, $"{commit}:{reference}"], ct).ConfigureAwait(false)).ExitCode == 0) return true;
        var there = await RepositoryGit.RunUnattendedAsync(folder, ["ls-remote", remote, reference], ct).ConfigureAwait(false);
        // Another one that somebody pushed there is the one that counts.
        return there is { ExitCode: 0, TimedOut: false } && there.Stdout.Trim().Length > 0;
    }
}
