using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.PowerShell.Git;

/// <summary>What the next BeagleTerm did with an Apply that died halfway.</summary>
public enum HistoryRecovery
{
    /// <summary>There was none.</summary>
    Nothing,
    /// <summary>An Apply or another recovery is at work, so nothing has died.</summary>
    Running,
    /// <summary>It still runs, git is busy here, or something needed for the answer cannot be reached now. Ask again later.</summary>
    Busy,
    /// <summary>The branch had not moved: the files are as they were.</summary>
    WentBack,
    /// <summary>The branch had moved: the index followed.</summary>
    Finished,
    /// <summary>The branch had moved, and somebody changed the index since. Theirs was left, so it is still based on the old history.</summary>
    FinishedIndexLeft,
    /// <summary>Somebody moved the branch since, or checked out another one. The branch stays, a file
    /// that is missing is put back, and every other copy is kept.</summary>
    Asks,
    /// <summary>The plan is damaged, so nobody can tell what was done. Nothing was changed.</summary>
    Unreadable,
    /// <summary>
    /// git refuses to change a ref: another git holds its lock, or one that was killed together with BeagleTerm left it, or
    /// a hook says no. Nothing is undone meanwhile, and only the user can tell which it is.
    /// </summary>
    RefsRefused,
    /// <summary>The folder of the worktree is there, but git does not know it, as after its repository was moved. <c>git worktree repair</c> helps.</summary>
    WorktreeBroken,
    /// <summary>The repository is on a kind of disk where no file is moved, as after it was copied to one. Nothing was changed.</summary>
    UntestedDisk,
}

/// <param name="Detail">
/// For <see cref="HistoryRecovery.Busy"/> the file that could not be put back, for <see cref="HistoryRecovery.RefsRefused"/> git's
/// own words, for <see cref="HistoryRecovery.WorktreeBroken"/> its folder, and for <see cref="HistoryRecovery.Asks"/> the folder of
/// a worktree that is gone.
/// </param>
/// <param name="Kept">The folder with the copies, when something that is not on disk now is among them. The restore point stays then too.</param>
/// <param name="Branch">The branch that was being moved, when the plan could be read.</param>
/// <param name="Saved">
/// For <see cref="HistoryRecovery.WentBack"/> the files that are not as they were: what is there now is neither the old file nor
/// the new one Apply had put there. Mostly the user saved it since, on top of the new one, so it can hold text of the new commits.
/// </param>
public sealed record HistoryRecovered(
    HistoryRecovery Outcome, string? Detail = null, string? Kept = null, string? Branch = null, IReadOnlyList<string>? Saved = null);

/// <summary>How a move of files and branch ended. <see cref="Refusal"/> is null when it was done.</summary>
/// <param name="File">The file in the way, when it is one.</param>
/// <param name="CopiesKept">Something of the user's is among the copies, so the restore point stays.</param>
/// <param name="PlanLeft">It could neither finish nor go back. Recovery needs the plan and both refs.</param>
/// <param name="IndexLeft">It is done, but somebody changed the index meanwhile. Theirs was left.</param>
internal sealed record HistoryFileResult(
    string? Refusal = null, string? File = null, bool CopiesKept = false, bool PlanLeft = false, bool IndexLeft = false);

/// <summary>
/// Moves the branch that is checked out together with its files and index, for a rebase draft whose final files are not the
/// ones on disk.
/// <para>
/// No file is ever written over. The old one is moved aside whole and only then compared, so what an editor saved a moment
/// ago is in the copy, and the new one is put only where nothing is. git's own <c>index.lock</c> is held meanwhile, so
/// <c>git add</c>, <c>commit</c> and <c>checkout</c> wait. Whatever stops it before the branch moves sends the files back.
/// </para>
/// <para>
/// The plan is in the repository, so any BeagleTerm can finish it after a crash (<see cref="RecoverAsync"/>). A lock on a file
/// in the common git folder, which the system lets go when its holder dies, tells a running Apply from a dead one.
/// Its steps and what can come between them: tests/Statewalk/models/history-apply-files-race.kdl.
/// </para>
/// </summary>
public sealed class GitHistoryFileMove : GitServiceBase
{
    internal const string WorkFolder = "beagle-apply";
    internal const string KeptFolder = "beagle-kept";
    internal const string LockFile = "beagle-apply.lock";
    private const string PlanFile = "plan.json";
    private const string Mark = "BeagleTerm is applying a rebase here: ";
    private const string Executable = "100755", Link = "120000", Submodule = "160000";

    private readonly GitHistoryPreviewService _preview;

    public GitHistoryFileMove(GitHistoryPreviewService preview) => _preview = preview;

    /// <summary>Test seam: called after each step with the name the model gives it.</summary>
    internal Func<string, Task>? After { get; init; }

    /// <summary>Test seam: called after each single change on disk, forward, back and in recovery.</summary>
    internal Action<string>? Changed { get; init; }

    internal sealed record Entry(string Mode, string Id);
    /// <summary><paramref name="Print"/> is what git wrote for <paramref name="New"/> (<see cref="PrintOf"/>).</summary>
    internal sealed record Change(string Path, Entry? Old, Entry? New, string? Print = null);
    /// <summary>
    /// <paramref name="Worktree"/> is its git folder, seen from the common one, so a copied or moved repository finds its own.
    /// <paramref name="Index"/> is the SHA-256 of the index the prepared one may replace. <paramref name="Made"/> are the
    /// folders that were not there, so an empty one of the user's is not taken for ours.
    /// </summary>
    internal sealed record Plan(
        string Id, string Root, string Worktree, string Branch, string From, string To, string Index, List<Change> Changes, List<string> Made);

    /// <summary>The worktree, its own git folder, and the one all worktrees share.</summary>
    private sealed record Place(string Root, string GitDir, string Common)
    {
        public string Work => Path.Combine(Common, WorkFolder);
        public string PlanPath => Path.Combine(Work, PlanFile);
        public string Prepared => Path.Combine(Work, "index");
        public string Index => Path.Combine(GitDir, "index");
        public string IndexLock => Path.Combine(GitDir, "index.lock");
        public string New(string path) => Path.Combine(Work, "new", path);
        public string Old(string path) => Path.Combine(Work, "old", path);
        /// <summary>New files taken away again, one folder for each try.</summary>
        public string Undone => Path.Combine(Work, "undone");
    }

    private enum Position { Old, New, Other }

    /// <summary>Stops the move before the branch has moved. <see cref="File"/> is the one in the way, when it is one.</summary>
    private sealed class Stopped(string reason, string? file = null) : Exception
    {
        public string Reason { get; } = reason;
        public string? File { get; } = file;
    }

    /// <summary>git or the disk gave no answer. It is never taken for one: the plan and the lock stay for the next try.</summary>
    private sealed class Unsure(string? file = null) : Exception
    {
        public string? File { get; } = file;
    }

    /// <summary>The Apply that did not finish, or null. Its refs are still needed.</summary>
    internal static string? Unfinished(string commonGitDir)
    {
        var plan = Path.Combine(commonGitDir, WorkFolder, PlanFile);
        try
        {
            return File.Exists(plan) ? Read(plan)?.Id : null;
        }
        catch (Unsure)
        {
            return null;
        }
    }

    /// <summary>
    /// Why no branch may be moved here now, or null. It holds for a draft that changes no files too: moved past a dead
    /// Apply, the branch would no longer tell what that one had done.
    /// </summary>
    internal async Task<string?> InTheWayAsync(string cwd, CancellationToken ct)
    {
        Place at;
        try
        {
            if (await PlaceOf(cwd, ct).ConfigureAwait(false) is not { } found || !File.Exists(found.PlanPath)) return null;
            at = found;
        }
        catch (Unsure)
        {
            return HistoryPreviewRefusal.Failed;
        }
        try
        {
            using var alone = TakeLock(at);
            return alone is null ? HistoryApplyRefusal.ApplyRunning : File.Exists(at.PlanPath) ? HistoryApplyRefusal.Unfinished : null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return HistoryPreviewRefusal.Failed;
        }
    }

    /// <summary>
    /// The moves that cannot lose a file (<see cref="Native"/>) are Linux's. Elsewhere this refuses before it changes
    /// anything, whatever its callers have switched on.
    /// </summary>
    private static bool CanMoveHere => OperatingSystem.IsLinux();

    /// <summary>Test seam: the kind of disk a folder is on, as statfs(2) numbers it. Null when the system does not say.</summary>
    internal Func<string, uint?> DiskOf { get; init; } = Native.DiskOf;

    /// <summary>
    /// The disks of a Linux host itself. Any other is refused: a Windows folder in WSL (9p) and a network disk have their own
    /// rules for open files, name case and locks, and the layered disk of a container can give a file another number.
    /// </summary>
    private static bool IsOwnDisk(uint? kind) => kind is
        0xEF53 // ext2, ext3, ext4
        or 0x58465342 // xfs
        or 0x9123683E // btrfs
        or 0xF2F52010 // f2fs
        or 0x2FC12FC1 // zfs
        or 0x01021994; // tmpfs

    private bool IsOnOwnDisk(Place at) => IsOwnDisk(DiskOf(at.Root)) && IsOwnDisk(DiskOf(at.GitDir)) && IsOwnDisk(DiskOf(at.Common));

    /// <summary>A file cannot be moved whole from one mount to another, not even when both show the same disk.</summary>
    private static bool IsOnOneMount(Place at) =>
        Native.MountOf(at.Root) is { } root && root == Native.MountOf(at.GitDir) && root == Native.MountOf(at.Common);

    private string? DiskRefusal(Place at) =>
        !IsOnOwnDisk(at) ? HistoryApplyRefusal.UntestedDisk : !IsOnOneMount(at) ? HistoryApplyRefusal.TwoDisks : null;

    /// <summary>Why no file can be changed in this worktree, or null. <see cref="MoveAsync"/> asks again.</summary>
    internal async Task<string?> FilesRefusalAsync(string cwd, CancellationToken ct)
    {
        if (!CanMoveHere) return HistoryApplyRefusal.ChangesFiles;
        try
        {
            return await PlaceOf(cwd, ct).ConfigureAwait(false) is { } at ? DiskRefusal(at) : HistoryApplyRefusal.ChangesFiles;
        }
        catch (Unsure)
        {
            return HistoryApplyRefusal.ChangesFiles;
        }
    }

    /// <summary>
    /// The copies kept with a restore point that were written to after they were put away: a program still had the file open.
    /// That text is nowhere else. Every copy was compared with the history once the plan was written, so only a later date
    /// needs a look. Empty also when the plan cannot be read.
    /// </summary>
    internal static IReadOnlyList<string> WrittenSince(string commonGitDir, string id)
    {
        var kept = KeptIn(commonGitDir, id);
        try
        {
            var path = Path.Combine(kept, PlanFile);
            if (!File.Exists(path) || Read(path) is not { } plan) return [];
            var planned = File.GetLastWriteTimeUtc(path);
            return [.. plan.Changes.Where(c => c.Old is not null).Where(c =>
            {
                var copy = new FileInfo(Path.Combine(kept, "old", c.Path));
                if (!copy.Exists || copy.LinkTarget is not null || copy.LastWriteTimeUtc < planned) return false;
                using var bytes = new FileStream(copy.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return !IsBlob(c.Old!.Id, bytes);
            }).Select(c => c.Path)];
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return [];
        }
    }

    /// <summary>Copies that belong to this Apply's restore point were put away.</summary>
    internal static bool HasKept(string commonGitDir, string id) => Directory.Exists(KeptIn(commonGitDir, id));

    internal static string KeptIn(string commonGitDir, string id) => Path.Combine(commonGitDir, KeptFolder, id);

    /// <summary>
    /// The branch <paramref name="branch"/>, checked out here, from <paramref name="from"/> to <paramref name="to"/>. The caller
    /// holds <paramref name="to"/> with a ref. <paramref name="save"/> writes the restore point once the plan is on disk, and
    /// <paramref name="move"/> is the ref transaction with the old value checked, which also deletes the ref that holds
    /// <paramref name="to"/>. Both get the worktree's top folder and say whether they did it.
    /// </summary>
    internal async Task<HistoryFileResult> MoveAsync(
        string cwd, string id, string branch, string from, string to, Func<string, Task<bool>> save, Func<string, Task<bool>> move)
    {
        if (!CanMoveHere) return new(HistoryApplyRefusal.CannotDoFiles);
        Place? at;
        try
        {
            at = await PlaceOf(cwd).ConfigureAwait(false);
        }
        catch (Unsure)
        {
            at = null;
        }
        if (at is null) return new(HistoryPreviewRefusal.Failed);
        if (DiskRefusal(at) is { } disk) return new(disk);
        FileStream? held;
        try
        {
            held = TakeLock(at);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return new(HistoryPreviewRefusal.Failed);
        }
        using var alone = held;
        if (alone is null) return new(HistoryApplyRefusal.ApplyRunning);
        if (File.Exists(at.PlanPath)) return new(HistoryApplyRefusal.Unfinished);

        Plan plan;
        try
        {
            ClearUnplanned(at);
            if (!TakeIndexLock(at, id)) return new(HistoryApplyRefusal.GitBusy);
            plan = await Prepare(at, id, branch, from, to).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            TryClearUnplanned(at);
            return Why(ex);
        }

        HistoryFileResult stop;
        try
        {
            if (!await save(at.Root).ConfigureAwait(false)) throw new Stopped(HistoryPreviewRefusal.Failed);
            await Reached("planned").ConfigureAwait(false);
            await StepAll(at, plan).ConfigureAwait(false);
            await Reached("stepped").ConfigureAwait(false);
            // The prepared index learns the dates of the files that are there now, or git would read each of them again.
            await Git(at, "update-index", "-q", "--refresh").ConfigureAwait(false);
            if (!IndexLockIsOurs(at) || !IndexIsPlanned(at, plan)) throw new Stopped(HistoryApplyRefusal.LockTaken);
            await Reached("checked").ConfigureAwait(false);
            // git can be killed after it moved the branch, so its word alone does not send the files back.
            if (!await move(at.Root).ConfigureAwait(false) && await WhereIs(at, plan).ConfigureAwait(false) is var now and not Position.New)
                throw new Stopped(now == Position.Old ? HistoryPreviewRefusal.Failed : HistoryApplyRefusal.BranchMoved);
            await Reached("moved").ConfigureAwait(false);
            var swapped = SwapIndex(at, plan);
            PutAway(at, plan.Id);
            return new(IndexLeft: !swapped);
        }
        catch (Stopped ex)
        {
            stop = Why(ex);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // After the branch has moved, only recovery may touch the files.
            if (!await IsStillOld(at, plan).ConfigureAwait(false)) return new(HistoryApplyRefusal.Unfinished, PlanLeft: true);
            stop = Why(ex);
        }
        await Reached("returning").ConfigureAwait(false);
        try
        {
            if (await OldFilesFit(at, plan).ConfigureAwait(false))
            {
                var (needed, saved) = ReturnFiles(at, plan);
                if (saved.Count > 0) stop = new(HistoryApplyRefusal.SavedMeanwhile, saved[0]);
                return stop with { CopiesKept = await PutBack(at, plan, needed).ConfigureAwait(false) };
            }
            if (!AnyStepped(at, plan)) return stop with { CopiesKept = await PutBack(at, plan, own: false).ConfigureAwait(false) };
            // They checked out or reset to something else. Those are their files now.
            await FillHoles(at, plan).ConfigureAwait(false);
            PutAway(at, plan.Id);
            return new(HistoryApplyRefusal.FilesLeft, stop.File, CopiesKept: true);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return new(HistoryApplyRefusal.Unfinished, (ex as Unsure)?.File, PlanLeft: true);
        }
    }

    private static bool IsExpected(Exception ex) => ex is Stopped or Unsure or IOException or UnauthorizedAccessException;

    private static HistoryFileResult Why(Exception ex) => ex is Stopped s ? new(s.Reason, s.File) : new(HistoryPreviewRefusal.Failed);

    private async Task<bool> IsStillOld(Place at, Plan plan)
    {
        try
        {
            return await WhereIs(at, plan).ConfigureAwait(false) == Position.Old;
        }
        catch (Unsure)
        {
            return false;
        }
    }

    /// <summary>
    /// Finishes what a dead Apply left in this repository, or takes it back, whichever instance and worktree it was. It can
    /// be stopped anywhere and run again.
    /// </summary>
    public async Task<HistoryRecovered> RecoverAsync(string cwd, CancellationToken ct = default)
    {
        try
        {
            if (await PlaceOf(cwd, ct).ConfigureAwait(false) is not { } here) return new(HistoryRecovery.Nothing);
            if (!HasLeft(here.Common)) return new(HistoryRecovery.Nothing);
            // Left by a Linux host that shares this folder, and only that one can finish it.
            if (!CanMoveHere) return new(HistoryRecovery.Busy);
            if (!IsOnOwnDisk(here)) return new(HistoryRecovery.UntestedDisk, Path.Combine(here.Common, WorkFolder));
            using var alone = TakeLock(here);
            if (alone is null) return new(HistoryRecovery.Running);
            // Not stopped halfway from here on.
            return await Recover(here).ConfigureAwait(false);
        }
        catch (RefsRefused ex)
        {
            return new(HistoryRecovery.RefsRefused, ex.Message);
        }
        catch (WorktreeBroken ex)
        {
            return new(HistoryRecovery.WorktreeBroken, ex.Message);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return new(HistoryRecovery.Busy, (ex as Unsure)?.File);
        }
    }

    private sealed class RefsRefused(string words) : Exception(words);

    private sealed class WorktreeBroken(string folder) : Exception(folder);

    /// <summary>
    /// The dead Apply's git can still be running, or not even have started, and move the branch in a moment. It needs its
    /// ref as it was, so changing the ref shuts it out; while it holds the ref, we wait.
    /// </summary>
    /// <param name="goesBack">The branch has to be at the old history still.</param>
    /// <param name="where">What <see cref="WhereIs"/> said. That git can have ended since, and then it is not so any more.</param>
    private async Task ShutOut(Place at, Plan plan, bool goesBack = false, Position? where = null)
    {
        var applying = GitHistoryApplyService.ApplyingRefs + plan.Id;
        Did("shutting-out");
        var deleted = false;
        if (await RefAt(at, applying).ConfigureAwait(false) == plan.To)
        {
            // Changed and not removed: its absence would say that our move is done (WhereIs).
            string[] change = goesBack ? [$"verify {plan.Branch} {plan.From}", $"update {applying} {plan.From} {plan.To}"]
                : await IsThere(at, plan.From).ConfigureAwait(false) ? [$"update {applying} {plan.From} {plan.To}"] : [$"delete {applying} {plan.To}"];
            var r = await Refs(at, change).ConfigureAwait(false);
            if (r.ExitCode != 0)
            {
                // The branch moved in this moment, and the next try sees that.
                if (goesBack && await RefAt(at, plan.Branch).ConfigureAwait(false) != plan.From) throw new Unsure();
                throw new RefsRefused(r.Stderr.Trim());
            }
            deleted = change[0].StartsWith("delete", StringComparison.Ordinal);
        }
        // From here on it cannot move the branch. That it has not done so before is known only now. (The ref we deleted
        // ourselves would read as its move.)
        if (where is not null && !deleted && await WhereIs(at, plan).ConfigureAwait(false) != where) throw new Unsure();
        Did("shut-out");
    }

    private async Task Forget(Place at, Plan plan)
    {
        var applying = GitHistoryApplyService.ApplyingRefs + plan.Id;
        if (await RefAt(at, applying).ConfigureAwait(false) is { } held) await Refs(at, $"delete {applying} {held}").ConfigureAwait(false);
    }

    private async Task<HistoryRecovered> Recover(Place here)
    {
        if (!File.Exists(here.PlanPath))
        {
            ClearUnplanned(here);
            return new(HistoryRecovery.Nothing);
        }
        var plan = Read(here.PlanPath);
        var gitDir = plan is null ? null : Path.GetFullPath(Path.Combine(here.Common, plan.Worktree));
        if (plan is null || !Directory.Exists(gitDir))
        {
            // Not readable, or its worktree was removed: nobody can go on with it, and it must not stop every other Apply.
            if (plan is not null) await ShutOut(here, plan).ConfigureAwait(false);
            var kept = PutAwayWhatIsLeft(here, plan?.Id ?? "unread-" + Guid.NewGuid().ToString("N"));
            if (plan is null) return new(HistoryRecovery.Unreadable, Kept: kept);
            await Forget(here, plan).ConfigureAwait(false);
            return new(HistoryRecovery.Asks, plan.Root, kept, NameOf(plan));
        }
        if (await WorktreeOf(here, plan, gitDir).ConfigureAwait(false) is not { } at)
        {
            await ShutOut(here, plan).ConfigureAwait(false);
            var kept = PutAwayWhatIsLeft(here, plan.Id);
            await Forget(here, plan).ConfigureAwait(false);
            return new(HistoryRecovery.Asks, RootOf(here, plan, gitDir), kept, NameOf(plan));
        }
        // Somebody may have deleted our lock since. A lock that is not ours belongs to a git that is working.
        if (!IndexLockIsOurs(at) && !TakeIndexLock(at, plan.Id)) return new(HistoryRecovery.Busy);

        var where = await WhereIs(at, plan).ConfigureAwait(false);
        Did("where");
        if (where == Position.New)
        {
            // With something older or other checked out, the index is not ours to change.
            var head = await RefAt(at, "HEAD").ConfigureAwait(false);
            var swapped = head is null || !await Contains(at, head, plan.To).ConfigureAwait(false) || SwapIndex(at, plan);
            PutAway(at, plan.Id);
            await Forget(at, plan).ConfigureAwait(false);
            return new(swapped ? HistoryRecovery.Finished : HistoryRecovery.FinishedIndexLeft, Branch: NameOf(plan));
        }
        if (where == Position.Old && await OldFilesFit(at, plan).ConfigureAwait(false))
        {
            await ShutOut(at, plan, goesBack: true, where).ConfigureAwait(false);
            var (needed, saved) = ReturnFiles(at, plan);
            var kept = await PutBack(at, plan, needed).ConfigureAwait(false);
            await Forget(at, plan).ConfigureAwait(false);
            if (!kept) await Refs(at, $"delete {GitHistoryApplyService.RestoreRef(plan.Id, plan.Branch)} {plan.From}").ConfigureAwait(false);
            return new(HistoryRecovery.WentBack, Kept: kept ? KeptIn(at.Common, plan.Id) : null, Branch: NameOf(plan), Saved: saved.Count > 0 ? saved : null);
        }
        await ShutOut(at, plan, where: where).ConfigureAwait(false);
        await FillHoles(at, plan).ConfigureAwait(false);
        var copies = PutAwayWhatIsLeft(at, plan.Id);
        await Forget(at, plan).ConfigureAwait(false);
        return new(HistoryRecovery.Asks, Kept: copies, Branch: NameOf(plan));
    }

    private const string Heads = "refs/heads/";

    private static string NameOf(Plan plan) => plan.Branch[Heads.Length..];

    /// <summary>
    /// Whether what is checked out now, whatever its branch is called, still has the old history's version of every file in
    /// the plan. Somebody can have taken our lock away and committed, or gone somewhere else.
    /// </summary>
    private async Task<bool> OldFilesFit(Place at, Plan plan)
    {
        if (await RefAt(at, "HEAD").ConfigureAwait(false) is not { } now) return false;
        if (now == plan.From) return true;
        if (!await Contains(at, now, plan.From).ConfigureAwait(false)) return false;
        var diff = await RunGitAsync(["diff-tree", "-r", "-z", "--name-only", "--no-renames", plan.From, now], at.Root).ConfigureAwait(false);
        if (diff.ExitCode != 0) throw new Unsure();
        return !diff.StdoutTruncated && !diff.Stdout.Split('\0').Intersect(plan.Changes.Select(c => c.Path), StringComparer.Ordinal).Any();
    }

    // ---- before anything of the user's is touched -------------------------------------------------------------------

    private async Task<Plan> Prepare(Place at, string id, string branch, string from, string to)
    {
        if (await _preview.OperationInProgress(at.Root, CancellationToken.None).ConfigureAwait(false))
            throw new Stopped(HistoryPreviewRefusal.InProgress);
        // No checkout can come in between any more: it needs the lock we hold.
        if ("refs/heads/" + await _preview.BranchHere(at.Root, CancellationToken.None).ConfigureAwait(false) != branch
            || await RefAt(at, branch).ConfigureAwait(false) != from)
            throw new Stopped(HistoryApplyRefusal.BranchMoved);
        // Files that are not on disk on purpose cannot be told from files the user deleted.
        if (await IsTrue(at, "core.sparseCheckout", false).ConfigureAwait(false)) throw new Stopped(HistoryApplyRefusal.CannotDoFiles);
        if (!File.Exists(at.Index)) throw new Stopped(HistoryApplyRefusal.CannotDoFiles);

        var changes = await Changes(at, from, to).ConfigureAwait(false);
        await Look(at, changes).ConfigureAwait(false);
        var made = changes.Where(c => c.Old is null).SelectMany(c => Parents(c.Path)).Distinct(StringComparer.Ordinal)
            .Where(p => !IsFolder(Path.Combine(at.Root, p))).ToList();

        CreatePrivate(at.Work);
        if (!CanMoveToEmpty(at)) throw new Stopped(HistoryApplyRefusal.CannotDoFiles);
        CreatePrivate(Path.Combine(at.Work, "new"));
        File.Copy(at.Index, at.Prepared);
        var index = Hash(at.Prepared);
        var staged = await Git(at, "diff-index", "--cached", "--name-only", "--no-renames", "-z", from).ConfigureAwait(false);
        if (staged.ExitCode != 0 || staged.StdoutTruncated) throw new Stopped(HistoryPreviewRefusal.Failed);
        if (staged.Stdout.Split('\0').Intersect(changes.Select(c => c.Path), StringComparer.Ordinal).FirstOrDefault() is { } both)
            throw new Stopped(HistoryApplyRefusal.StagedInTheWay, both);
        // It refuses what the user staged as well: a file in a folder that becomes a file, for one.
        if ((await Git(at, "-c", "core.splitIndex=false", "read-tree", "-i", "-m", from, to).ConfigureAwait(false)).ExitCode != 0)
            throw new Stopped(HistoryApplyRefusal.StagedInTheWay);
        // Written by git, so line endings, encodings and filters are what a checkout gives.
        var write = await RunGitAsync(["checkout-index", "-z", "--stdin", $"--prefix={at.Work}/new/"], at.Root,
            string.Concat(changes.Where(c => c.New is not null).Select(c => c.Path + "\0")), Prepared(at), CancellationToken.None).ConfigureAwait(false);
        if (write.ExitCode != 0) throw new Stopped(HistoryApplyRefusal.CannotDoFiles);
        changes = [.. changes.Select(c => c.New is null ? c
            : c with { Print = PrintOf(at.New(c.Path)) ?? throw new Stopped(HistoryApplyRefusal.CannotDoFiles, c.Path) })];

        var plan = new Plan(id, at.Root, Path.GetRelativePath(at.Common, at.GitDir), branch, from, to, index, changes, made);
        await using (var file = new FileStream(at.PlanPath + ".tmp", FileMode.Create, FileAccess.Write))
        {
            await JsonSerializer.SerializeAsync(file, plan).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        File.Move(at.PlanPath + ".tmp", at.PlanPath);
        return plan;
    }

    /// <summary>Removed files first, then changed ones, then new ones: a file can stand where a folder was, and the other way round.</summary>
    private async Task<List<Change>> Changes(Place at, string from, string to)
    {
        var diff = await RunGitAsync(["diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", "--ignore-submodules=none", from, to], at.Root).ConfigureAwait(false);
        if (diff.ExitCode != 0 || diff.StdoutTruncated) throw new Stopped(HistoryPreviewRefusal.Failed);
        var parts = diff.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<Change>();
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var (f, path) = (parts[i].TrimStart(':').Split(' '), parts[i + 1]);
            if (f.Length < 5) throw new Stopped(HistoryPreviewRefusal.Failed);
            // git would write the files by the attributes on disk, which are the old ones until we are done.
            var attributes = path.Split('/')[^1] == ".gitattributes";
            // A name that is not UTF-8 would come back as another name.
            if (f[0] == Submodule || f[1] == Submodule || path.Contains('\uFFFD') || !IsInside(path) || attributes)
                throw new Stopped(HistoryApplyRefusal.CannotDoFiles, path);
            changes.Add(new Change(path, f[4] == "A" ? null : new Entry(f[0], f[2]), f[4] == "D" ? null : new Entry(f[1], f[3])));
        }
        return [.. changes.OrderBy(c => c.New is null ? 0 : c.Old is null ? 2 : 1).ThenBy(c => c.Path, StringComparer.Ordinal)];
    }

    private static bool IsInside(string path) => path.Length > 0 && !path.Split('/').Any(p => p is "" or "." or "..");

    private async Task Look(Place at, List<Change> changes)
    {
        var gone = changes.Where(c => c.New is null).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var emptied = gone.SelectMany(Parents).ToHashSet(StringComparer.Ordinal);
        foreach (var c in changes)
        {
            var file = Path.Combine(at.Root, c.Path);
            if (Parents(c.Path).Any(p => !gone.Contains(p) && Exists(Path.Combine(at.Root, p)) && !IsFolder(Path.Combine(at.Root, p))))
                throw new Stopped(HistoryApplyRefusal.FileInTheWay, c.Path);
            if (c.Old is not null ? !await HoldsOld(at, c, file).ConfigureAwait(false)
                : Exists(file) && !(IsFolder(file) && emptied.Contains(c.Path)))
                throw new Stopped(HistoryApplyRefusal.FileInTheWay, c.Path);
        }
    }

    /// <summary>Whether a file of the user's or a new one of ours was moved at all.</summary>
    private static bool AnyStepped(Place at, Plan plan) =>
        HasCopies(at) || plan.Changes.Any(c => c.New is not null && !Exists(at.New(c.Path)));

    /// <summary>When something else is checked out now: only what we took away, and only where the index still has that very version.</summary>
    private async Task FillHoles(Place at, Plan plan)
    {
        foreach (var c in plan.Changes)
        {
            if (c.Old is null || !Exists(at.Old(c.Path)) || Exists(Path.Combine(at.Root, c.Path)) || !ParentsAreFolders(at, c.Path)) continue;
            var listed = await RunGitAsync(["--literal-pathspecs", "ls-files", "--stage", "-z", "--", c.Path], at.Root).ConfigureAwait(false);
            if (listed.ExitCode != 0) throw new Unsure(c.Path);
            if (listed.Stdout.Split('\0').Contains($"{c.Old.Mode} {c.Old.Id} 0\t{c.Path}", StringComparer.Ordinal)) TryReturn(at, at.Old(c.Path), c.Path);
        }
    }

    // ---- the files --------------------------------------------------------------------------------------------------

    private async Task StepAll(Place at, Plan plan)
    {
        foreach (var c in plan.Changes)
        {
            var file = Path.Combine(at.Root, c.Path);
            // Without it, somebody can have checked out another branch.
            if (!IndexLockIsOurs(at)) throw new Stopped(HistoryApplyRefusal.LockTaken);
            if (!ParentsAreFolders(at, c.Path)) throw new Stopped(HistoryApplyRefusal.FileInTheWay, c.Path);
            if (c.Old is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(at.Old(c.Path))!);
                if (!Native.Rename(file, at.Old(c.Path)))
                    // Still there: another disk is mounted here, or the folder may not be written.
                    throw new Stopped(Exists(file) ? HistoryApplyRefusal.CannotDoFiles : HistoryApplyRefusal.FileInTheWay, c.Path);
                Did("aside");
                if (!await HoldsOld(at, c, at.Old(c.Path)).ConfigureAwait(false))
                {
                    // The user's text goes back at once, whatever happens to the rest.
                    TryReturn(at, at.Old(c.Path), c.Path);
                    throw new Stopped(HistoryApplyRefusal.FileInTheWay, c.Path);
                }
                if (c.New is null) RemoveEmptyParents(at, c.Path);
            }
            if (c.New is not null)
            {
                foreach (var folder in Parents(c.Path).Reverse().Select(p => Path.Combine(at.Root, p)).Where(f => !Directory.Exists(f)))
                {
                    Directory.CreateDirectory(folder);
                    Did("folder");
                }
                if (!Native.MoveToEmpty(at.New(c.Path), file))
                    throw new Stopped(Exists(file) ? HistoryApplyRefusal.FileInTheWay : HistoryApplyRefusal.CannotDoFiles, c.Path);
                Did("placed");
            }
            if (ReferenceEquals(c, plan.Changes[0])) await Reached("stepping").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The files as they were, from wherever a stop, a crash or an earlier try left them. A text saved since stays where it
    /// was saved, and the old one stays among the copies.
    /// </summary>
    /// <returns>
    /// Whether a file could not go back because something else is there, so that its copy is needed; and the files that were
    /// saved on top of a new one of ours (<see cref="HistoryRecovered.Saved"/>).
    /// </returns>
    /// <exception cref="Unsure">A file could not be put back. All the others were, and the next try goes on.</exception>
    private (bool Needed, List<string> Saved) ReturnFiles(Place at, Plan plan)
    {
        var tries = Tries(at);
        var taken = Path.Combine(at.Undone, (tries.Count == 0 ? 0 : tries[0] + 1).ToString(CultureInfo.InvariantCulture));
        string? missing = null;
        var needed = false;
        var saved = new List<string>();
        foreach (var c in Enumerable.Reverse(plan.Changes))
        {
            try
            {
                needed |= ReturnFile(at, plan, c, tries, taken, saved);
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                missing ??= c.Path;
            }
        }
        if (missing is not null) throw new Unsure(missing);
        saved.Sort(StringComparer.Ordinal);
        return (needed, saved);
    }

    /// <returns>Whether something else stands at its place or on the way, so that its copy is needed.</returns>
    private bool ReturnFile(Place at, Plan plan, Change c, List<int> tries, string taken, List<string> saved)
    {
        var file = Path.Combine(at.Root, c.Path);
        if (!ParentsAreFolders(at, c.Path)) return c.Old is not null && Exists(at.Old(c.Path));
        // Taken away by an earlier try that died before it could look. The latest text is the one that was on disk.
        foreach (var theirs in tries.Select(t => Path.Combine(at.Undone, t.ToString(CultureInfo.InvariantCulture), c.Path)))
            if (Exists(theirs) && !HasPrint(theirs, c) && !Exists(file)) TryReturn(at, theirs, c.Path);
        // Ours goes only when what stood there before can take its place.
        if (c.New is not null && (c.Old is null || Exists(at.Old(c.Path))) && Exists(file) && IsOurNew(at, c, file))
        {
            var away = Path.Combine(taken, c.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(away)!);
            Did("looked");
            if (Native.Rename(file, away))
            {
                Did("taken");
                // Saved in the moment between.
                if (!HasPrint(away, c)) TryReturn(at, away, c.Path);
            }
            else if (Exists(file)) throw new Unsure(c.Path);
        }
        // Also after a try that died before this, or before the file was put into the folder it had made.
        if (c.Old is null && !Exists(file)) RemoveEmptyParents(at, c.Path, plan.Made);
        if (c.Old is not null && (!Exists(at.Old(c.Path)) || TryReturn(at, at.Old(c.Path), c.Path))) return false;
        // Ours had been put there, and this is not it.
        if (c.New is not null && !Exists(at.New(c.Path)) && Exists(file) && !IsFolder(file)) saved.Add(c.Path);
        if (c.Old is null) return false;
        if (!Exists(file)) throw new Unsure(c.Path);
        // A file here was saved since, and the history has the old one. A folder is something else.
        return IsFolder(file);
    }

    /// <summary>The numbers of the folders of earlier tries, the latest first.</summary>
    private static List<int> Tries(Place at) => !Directory.Exists(at.Undone) ? []
        : [.. Directory.EnumerateDirectories(at.Undone).Select(d => int.Parse(Path.GetFileName(d), CultureInfo.InvariantCulture)).OrderDescending()];

    /// <summary>Puts a copy back where nothing is. If something is, the copy stays.</summary>
    private bool TryReturn(Place at, string copy, string path)
    {
        var file = Path.Combine(at.Root, path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        if (!Native.MoveToEmpty(copy, file)) return false;
        Did("returned");
        return true;
    }

    /// <summary>
    /// Whether <paramref name="file"/> is what the old history has there. Seen through git's filters, or byte for byte: git
    /// itself leaves a file alone whose line endings went into the history as they are.
    /// </summary>
    private async Task<bool> HoldsOld(Place at, Change c, string file)
    {
        var info = new FileInfo(file);
        if (info.LinkTarget is { } target)
            return c.Old!.Mode == Link && IsBlob(c.Old.Id, new MemoryStream(Encoding.UTF8.GetBytes(target)));
        // Opening a pipe would wait for somebody to write into it.
        if (!info.Exists || c.Old!.Mode == Link || !Native.IsRegular(file)) return false;
        if (!OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0 != (c.Old.Mode == Executable)
            && await IsTrue(at, "core.fileMode", true).ConfigureAwait(false)) return false;
        // Nearly every file, so git is started only for one that a filter changed, or the user did.
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (IsBlob(c.Old.Id, stream)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not known to be the old one, so it is treated as the user's.
            return false;
        }
        return await RunGitAsync(["hash-object", "--path=" + c.Path, "--", file], at.Root).ConfigureAwait(false) is { ExitCode: 0 } r && r.Stdout.Trim() == c.Old.Id;
    }

    /// <summary>
    /// Whether git calls these bytes <paramref name="id"/>: the hash of "blob", their number and the bytes. A file that grows
    /// meanwhile only gives another hash.
    /// </summary>
    private static bool IsBlob(string id, Stream bytes)
    {
        using var hash = IncrementalHash.CreateHash(id.Length == 64 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"blob {bytes.Length}\0")));
        var buffer = new byte[64 * 1024];
        for (int n; (n = bytes.Read(buffer)) > 0;) hash.AppendData(buffer, 0, n);
        return Convert.ToHexStringLower(hash.GetHashAndReset()) == id;
    }

    /// <summary>What a file is, byte for byte, without asking git; null for a folder or nothing.</summary>
    private static string? PrintOf(string file)
    {
        var info = new FileInfo(file);
        if (info.LinkTarget is { } target) return "link " + target;
        if (!info.Exists || !Native.IsRegular(file)) return null;
        var runs = !OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0;
        return (runs ? "x " : "- ") + Hash(file);
    }

    /// <summary>One we may not read was not written by us.</summary>
    /// <exception cref="IOException">It could not be read now.</exception>
    private static bool HasPrint(string file, Change c)
    {
        try
        {
            return PrintOf(file) == c.Print;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The new file we put there. While ours still waits to be put down, one with the same bytes is somebody's, unless it is
    /// the very same file: without the rename that keeps others, a kill can leave it under both names.
    /// </summary>
    private static bool IsOurNew(Place at, Change c, string file)
    {
        if (!HasPrint(file, c)) return false;
        return !Exists(at.New(c.Path)) || (Native.AreSame(file, at.New(c.Path)) ?? throw new Unsure(c.Path));
    }

    private static IEnumerable<string> Parents(string path)
    {
        for (var i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1)) yield return path[..i];
    }

    /// <summary>A link to a folder would lead the file somewhere else.</summary>
    private static bool ParentsAreFolders(Place at, string path) =>
        Parents(path).Select(p => Path.Combine(at.Root, p)).All(p => !Exists(p) || IsFolder(p));

    /// <summary>As git does. One with anything in it stays.</summary>
    private void RemoveEmptyParents(Place at, string path, List<string>? only = null)
    {
        foreach (var folder in Parents(path).Where(p => only?.Contains(p) != false).Select(p => Path.Combine(at.Root, p)))
        {
            try
            {
                Directory.Delete(folder, recursive: false);
                Did("emptied");
            }
            catch (DirectoryNotFoundException)
            {
                // By an earlier try, or by the user. The one above it can still be there.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>Also a link that leads nowhere.</summary>
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool IsFolder(string path) => Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null;

    // ---- the locks, the index, the plan ----------------------------------------------------------------------------

    /// <summary>One per repository, for all its worktrees. The system lets it go when we die, and no program we start inherits it.</summary>
    /// <returns>Null when an Apply or a recovery has it.</returns>
    /// <exception cref="IOException">It cannot be taken here at all, as on a disk that is read-only.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    private static FileStream? TakeLock(Place at)
    {
        try
        {
            return new FileStream(Path.Combine(at.Common, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex.HResult is 11 or 35 or unchecked((int)0x80070020))
        {
            // EWOULDBLOCK on Linux and on macOS, and Windows' sharing violation.
            return null;
        }
    }

    /// <summary>It appears with our mark already in it, so a lock without one is never ours.</summary>
    private static bool TakeIndexLock(Place at, string id)
    {
        var written = Path.Combine(at.GitDir, "beagle-index.lock");
        try
        {
            // On the disk before it has the name: after a power cut an empty one would not be known as ours.
            using (var file = new FileStream(written, FileMode.Create, FileAccess.Write))
            {
                file.Write(Encoding.UTF8.GetBytes(Mark + id + "\n"));
                file.Flush(flushToDisk: true);
            }
            return Native.MoveToEmpty(written, at.IndexLock);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            TryDelete(written);
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IndexLockIsOurs(Place at) => IsMarked(at.IndexLock);

    private static bool IsMarked(string indexLock)
    {
        try
        {
            using var file = new StreamReader(indexLock);
            var start = new char[Mark.Length];
            return file.ReadBlock(start) == start.Length && start.AsSpan().SequenceEqual(Mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether an Apply, running or dead, has left anything here. Reads folder entries only, and runs no git.</summary>
    public static bool HasLeft(string commonGitDir)
    {
        try
        {
            return Directory.Exists(Path.Combine(commonGitDir, WorkFolder)) || OurIndexLocks(commonGitDir).Any();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return true;
        }
    }

    /// <summary>In every worktree of the repository.</summary>
    private static IEnumerable<string> OurIndexLocks(string common)
    {
        var worktrees = Path.Combine(common, "worktrees");
        return (Directory.Exists(worktrees) ? Directory.EnumerateDirectories(worktrees) : []).Prepend(common)
            .Select(d => Path.Combine(d, "index.lock")).Where(IsMarked);
    }

    private static bool IndexIsPlanned(Place at, Plan plan) => File.Exists(at.Index) && Hash(at.Index) == plan.Index;

    /// <summary>Only over the index the plan names. Somebody's newer one stays, and ours stays among the copies.</summary>
    /// <returns>Whether the index is ours now.</returns>
    private bool SwapIndex(Place at, Plan plan)
    {
        if (!File.Exists(at.Prepared)) return true;
        // Somebody can have taken our lock away. While a git of theirs has its own, it is about to change the index.
        if (!IndexLockIsOurs(at) && !TakeIndexLock(at, plan.Id)) return false;
        if (!IndexIsPlanned(at, plan)) return false;
        File.Move(at.Prepared, at.Index, overwrite: true);
        Did("swapped");
        return true;
    }

    /// <summary>
    /// For the holder of the repository's lock, when there is no plan. What is there then is ours alone; should there be
    /// a copy all the same, it is put away and not deleted.
    /// </summary>
    private static void ClearUnplanned(Place at)
    {
        if (Directory.Exists(at.Work) && !File.Exists(at.PlanPath))
        {
            if (HasCopies(at)) KeepWork(at, "left-" + Guid.NewGuid().ToString("N"));
            else Directory.Delete(at.Work, recursive: true);
        }
        foreach (var ours in OurIndexLocks(at.Common).ToList()) File.Delete(ours);
    }

    private static void TryClearUnplanned(Place at)
    {
        try
        {
            ClearUnplanned(at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next Apply or recovery does it.
        }
    }

    private static bool HasCopies(Place at) => new[] { Path.Combine(at.Work, "old"), at.Undone }.Any(f =>
        Directory.Exists(f) && Directory.EnumerateFileSystemEntries(f, "*", SearchOption.AllDirectories).Any(e => !IsFolder(e)));

    private static void KeepWork(Place at, string name)
    {
        CreatePrivate(Path.Combine(at.Common, KeptFolder));
        Directory.Move(at.Work, Path.Combine(at.Common, KeptFolder, name));
    }

    /// <summary>The copies stay with the restore point; a program can still have one of them open. The plan goes with them.</summary>
    private void PutAway(Place at, string name)
    {
        KeepWork(at, name);
        Did("away");
        ClearUnplanned(at);
    }

    /// <summary>For recovery that cannot say what is whose.</summary>
    /// <returns>The folder, when a file of the user's is in it. Without one no restore point has to say so (<see cref="HasKept"/>).</returns>
    private string? PutAwayWhatIsLeft(Place at, string id)
    {
        var copies = HasCopies(at);
        PutAway(at, copies ? id : "spare-" + id);
        return copies ? KeptIn(at.Common, id) : null;
    }

    /// <summary>
    /// After <see cref="ReturnFiles"/>. Copies of what the history has anyway are put away under a name that asks for no
    /// restore point (<see cref="HasKept"/>).
    /// </summary>
    /// <param name="own">Known already to hold something that is needed.</param>
    /// <returns>Whether something of the user's is among the copies.</returns>
    private async Task<bool> PutBack(Place at, Plan plan, bool own)
    {
        if (!HasCopies(at))
        {
            // The plan first: without it what is left is only ours.
            File.Delete(at.PlanPath);
            Did("plan-gone");
            ClearUnplanned(at);
            return false;
        }
        foreach (var c in plan.Changes)
        {
            own |= c.Old is not null && Exists(at.Old(c.Path)) && !await HoldsOld(at, c, at.Old(c.Path)).ConfigureAwait(false);
            own |= Tries(at).Select(t => Path.Combine(at.Undone, t.ToString(CultureInfo.InvariantCulture), c.Path)).Any(f => Exists(f) && !HasPrint(f, c));
        }
        PutAway(at, own ? plan.Id : "spare-" + plan.Id);
        return own;
    }

    /// <returns>Null when it is no plan of ours.</returns>
    /// <exception cref="Unsure">It could not be read now.</exception>
    private static Plan? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Plan>(File.ReadAllText(path)) is { Changes: not null, Made: not null, Root: not null, Branch: not null } plan
                && plan.Branch.StartsWith(Heads, StringComparison.Ordinal)
                && GitHistoryApplyService.MadeAt(plan.Id ?? "") is not null && IsInside(plan.Id!) && !plan.Id!.Contains('/')
                && (plan.Worktree == "." || plan.Worktree is not null && IsInside(plan.Worktree)) && plan.Changes.All(c => IsInside(c.Path)) ? plan : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new Unsure();
        }
    }

    /// <summary>The copies can hold what only the user may read.</summary>
    private static void CreatePrivate(string folder)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    // ---- git -------------------------------------------------------------------------------------------------------

    /// <returns>Null when this is no worktree.</returns>
    private async Task<Place?> PlaceOf(string cwd, CancellationToken ct = default)
    {
        if (!Directory.Exists(cwd)) throw new Unsure();
        var r = await RunGitAsync(["rev-parse", "--path-format=absolute", "--show-toplevel", "--absolute-git-dir", "--git-common-dir"], cwd, ct).ConfigureAwait(false);
        if (r.ExitCode is not (0 or 128)) throw new Unsure();
        return r.ExitCode == 0 && r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var root, var gitDir, var common]
            ? new Place(root, gitDir, common) : null;
    }

    /// <summary>The worktree of the plan where it is now, or null when it is not there or is one of another repository.</summary>
    private async Task<Place?> WorktreeOf(Place here, Plan plan, string gitDir)
    {
        if (here.GitDir == gitDir) return here;
        var root = RootOf(here, plan, gitDir);
        if (!Path.Exists(Path.Combine(root, ".git"))) return null;
        if (await PlaceOf(root).ConfigureAwait(false) is not { } at) throw new WorktreeBroken(root);
        return at.Common == here.Common && at.GitDir == gitDir ? at : null;
    }

    /// <summary>git writes down where a linked worktree is, and corrects it when the worktree is moved.</summary>
    private static string RootOf(Place here, Plan plan, string gitDir)
    {
        var link = Path.Combine(gitDir, "gitdir");
        return File.Exists(link) ? Path.GetDirectoryName(Path.GetFullPath(File.ReadAllText(link).Trim(), gitDir))!
            : gitDir == here.Common && Path.GetFileName(here.Common) == ".git" ? Path.GetDirectoryName(here.Common)! : plan.Root;
    }

    private static Dictionary<string, string> Prepared(Place at) => new(StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = at.Prepared };

    /// <summary>git on the prepared index.</summary>
    private Task<GitCommandResult> Git(Place at, params string[] args) => RunGitAsync(args, at.Root, Prepared(at), CancellationToken.None);

    /// <summary>All of <paramref name="changes"/> or none.</summary>
    private Task<GitCommandResult> Refs(Place at, params string[] changes) =>
        RunGitAsync(["update-ref", "--stdin"], at.Root,
            string.Concat(changes.Prepend("start").Append("commit").Select(c => c + "\n")), CancellationToken.None);

    /// <summary>Null when there is no such ref.</summary>
    private async Task<string?> RefAt(Place at, string name)
    {
        var r = await RunGitAsync(["rev-parse", "--verify", "--quiet", name], at.Root).ConfigureAwait(false);
        return r.ExitCode switch { 0 => r.Stdout.Trim(), 1 => null, _ => throw new Unsure() };
    }

    /// <summary>
    /// Where the branch is, seen from the plan. New: our own move brought it to the new history, whatever was committed on it
    /// since. Somebody can have moved it to the same commit, and then the files are not ours to finish.
    /// </summary>
    private async Task<Position> WhereIs(Place at, Plan plan)
    {
        var now = await RefAt(at, plan.Branch).ConfigureAwait(false);
        if (now == plan.From) return Position.Old;
        if (now is null || !await Contains(at, now, plan.To).ConfigureAwait(false)) return Position.Other;
        // The new tip can be part of the old history, when a draft only drops the last commits. A branch that has both is not at it.
        if (now != plan.To && await Contains(at, now, plan.From).ConfigureAwait(false) && !await Contains(at, plan.To, plan.From).ConfigureAwait(false))
            return Position.Other;
        // Our move takes this ref away with it. git, killed halfway, can have left it, and then the branch's log knows.
        if (await RefAt(at, GitHistoryApplyService.ApplyingRefs + plan.Id).ConfigureAwait(false) is null) return Position.New;
        var log = await RunGitAsync(["log", "-g", "--format=%H %gs", plan.Branch, "--"], at.Root).ConfigureAwait(false);
        if (log.ExitCode != 0) throw new Unsure();
        return log.Stdout.Split('\n').Contains($"{plan.To} {GitHistoryApplyService.MoveMessage(plan.Id)}", StringComparer.Ordinal) ? Position.New : Position.Other;
    }

    private async Task<bool> Contains(Place at, string tip, string commit)
    {
        var r = await RunGitAsync(["merge-base", "--is-ancestor", commit, tip], at.Root).ConfigureAwait(false);
        if (r.ExitCode is 0 or 1) return r.ExitCode == 0;
        // A commit that git has cleaned up is in nobody's history.
        return !await IsThere(at, commit).ConfigureAwait(false) ? false : throw new Unsure();
    }

    private async Task<bool> IsThere(Place at, string commit) =>
        (await RunGitAsync(["cat-file", "-e", commit], at.Root).ConfigureAwait(false)).ExitCode switch { 0 => true, 1 => false, _ => throw new Unsure() };

    private async Task<bool> IsTrue(Place at, string key, bool unset) =>
        await RunGitAsync(["config", "--type=bool", "--get", key], at.Root).ConfigureAwait(false) is { ExitCode: 0 } r ? r.Stdout.Trim() == "true" : unset;

    private Task Reached(string step) => After?.Invoke(step) ?? Task.CompletedTask;

    private void Did(string what) => Changed?.Invoke(what);

    /// <summary>Asked before the user's first file is moved aside, because it is also the way back.</summary>
    private static bool CanMoveToEmpty(Place at)
    {
        var (a, b) = (Path.Combine(at.Work, "try-a"), Path.Combine(at.Work, "try-b"));
        File.WriteAllText(a, "");
        var can = Native.MoveToEmpty(a, b);
        File.WriteAllText(a, "");
        can = can && !Native.MoveToEmpty(a, b);
        File.Delete(a);
        File.Delete(b);
        return can;
    }

    /// <summary>
    /// The two moves that cannot lose a file. <see cref="File.Move(string, string)"/> is neither: across disks it copies and
    /// deletes, and what is written in between is gone.
    /// </summary>
    internal static class Native
    {
        private const int CurrentFolder = -100, NoFollow = 0x100, NoReplace = 1, FileExists = 17, NoSuchFile = 2;

        /// <summary>For a target nobody else knows of. False when there is nothing to move or it is on another disk.</summary>
        public static bool Rename(string from, string to) => rename(from, to) == 0;

        /// <summary>False when anything is at <paramref name="to"/>, or this disk can do it neither way.</summary>
        public static bool MoveToEmpty(string from, string to)
        {
            try
            {
                if (renameat2(CurrentFolder, from, CurrentFolder, to, NoReplace) == 0) return true;
                if (Marshal.GetLastPInvokeError() is FileExists or NoSuchFile) return false;
            }
            catch (EntryPointNotFoundException)
            {
                // A C library without it.
            }
            // For disks that have no such rename. A folder has no second name, so it is refused.
            if (link(from, to) != 0) return false;
            File.Delete(from);
            return true;
        }

        /// <summary>
        /// Whether two names, both there, are one file or one link. Null when the system does not say. The number is enough:
        /// a file system gives it to another file only once this one is gone.
        /// </summary>
        public static bool? AreSame(string one, string other) => Number(one) is { } a && Number(other) is { } b ? a == b : null;

        /// <summary>A file with bytes in it: no folder, link, pipe or device. True also when the system does not say.</summary>
        public static bool IsRegular(string path) => Stat(path, NoFollow, 1 /* STATX_TYPE */) is not { } s || (BitConverter.ToUInt16(s, 28) & 0xF000) == 0x8000;

        /// <summary>f_type, the first field on every 64-bit Linux.</summary>
        public static uint? DiskOf(string path)
        {
            var buf = new byte[256];
            return statfs(path, buf) == 0 ? BitConverter.ToUInt32(buf, 0) : null;
        }

        // stx_ino, stx_dev_major and stx_dev_minor.
        private static string? Number(string path) => Stat(path, NoFollow, 0x100 /* STATX_INO */) is { } s ? Convert.ToHexString([.. s[32..40], .. s[136..144]]) : null;

        /// <summary>The device, and where the kernel says it (5.8) the mount: one disk can be mounted twice, and a btrfs has a device for each subvolume.</summary>
        public static string? MountOf(string path) => Stat(path, 0, 0x1100 /* STATX_INO | STATX_MNT_ID */) is { } s ? Convert.ToHexString(s[136..152]) : null;

        private static byte[]? Stat(string path, int flags, uint wanted)
        {
            var buf = new byte[256];
            try
            {
                return statx(CurrentFolder, path, flags, wanted, buf) == 0 && (BitConverter.ToUInt32(buf, 0) & wanted) != 0 ? buf : null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }

        [DllImport("libc", SetLastError = true)] private static extern int statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buf);
        [DllImport("libc", SetLastError = true)] private static extern int statfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buf);
        [DllImport("libc", SetLastError = true)] private static extern int rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
        [DllImport("libc", SetLastError = true)] private static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);
        [DllImport("libc", SetLastError = true)] private static extern int renameat2(int fromFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string from, int toFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
    }
}
