using BeagleTerm.Lifetimes;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Lifetimes;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Worktree and branch operations for isolated parallel tasks. The cleanup rules live HERE, in the
/// daemon, because a client that is asked to "remove task A" cannot be trusted to have checked that
/// A held nothing unsaved: a refusal names what would be lost, and only an acknowledgement naming
/// exactly those kinds lets the removal proceed.
///
/// <para>
/// Refusals are results, not errors (<c>refused: true</c>, with <c>wouldLose</c>), so a UI can show the
/// list. Malformed input is a validation error as everywhere else in the git handler.
/// </para>
/// </summary>
internal sealed class GitWorktreeOps
{
    private const string PublicGitError = "Git command failed";
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // Loss kinds a removal can be acknowledged for. Stashes are repo-wide (a worktree's removal does
    // not touch them) and unpushed commits stay on the branch, so neither is a worktree-removal loss.
    internal static readonly string[] RemovalLossKinds = ["dirty", "untracked", "inProgress"];

    private readonly GitService _git;

    internal GitWorktreeOps(GitService git) => _git = git;

    /// <summary>Where it is put down whose each worktree and branch is, and read what still needs one; null: nowhere.</summary>
    internal LifetimeKeeper? Lifetimes { get; set; }

    /// <summary>Whether an agent is at work in a terminal (<see cref="LifetimeEnd.AsAskedBy"/>).</summary>
    internal Func<string, bool> RunsAgent { get; set; } = static _ => false;

    private LifetimeEnd EndFor(LifetimeOwner owner) => LifetimeEnd.AsAskedBy(owner is { Kind: OwnerKind.Terminal, Id: { } id } && RunsAgent(id));

    internal sealed record Worktree(string Path, string? Head, string? Branch, bool IsMain, bool Locked, bool Prunable);

    internal async Task<IReadOnlyList<Worktree>> ListAsync(string cwd, CancellationToken ct)
    {
        var r = await _git.RunGitAsync(["worktree", "list", "--porcelain"], cwd, ct).ConfigureAwait(false);
        if (r.ExitCode != 0) throw new InvalidOperationException(PublicGitError);

        var result = new List<Worktree>();
        string? path = null, head = null, branch = null;
        bool locked = false, prunable = false;
        void Flush()
        {
            if (path is not null) result.Add(new Worktree(Normalize(path), head, branch, result.Count == 0, locked, prunable));
            path = head = branch = null; locked = prunable = false;
        }
        foreach (var raw in r.Stdout.Replace("\r", "").Split('\n'))
        {
            if (raw.Length == 0) { Flush(); continue; }
            if (raw.StartsWith("worktree ", StringComparison.Ordinal)) { Flush(); path = raw[9..]; }
            else if (raw.StartsWith("HEAD ", StringComparison.Ordinal)) head = raw[5..];
            else if (raw.StartsWith("branch ", StringComparison.Ordinal))
                branch = raw[7..].StartsWith("refs/heads/", StringComparison.Ordinal) ? raw[18..] : raw[7..];
            else if (raw == "locked" || raw.StartsWith("locked ", StringComparison.Ordinal)) locked = true;
            else if (raw == "prunable" || raw.StartsWith("prunable ", StringComparison.Ordinal)) prunable = true;
        }
        Flush();
        return result;
    }

    internal async Task<object> ListResponseAsync(string cwd, CancellationToken ct)
    {
        var list = await ListAsync(cwd, ct).ConfigureAwait(false);
        return new
        {
            worktrees = list.Select(w => new
            {
                path = w.Path, head = w.Head, branch = w.Branch, isMain = w.IsMain,
                locked = w.Locked, prunable = w.Prunable,
                // A registered worktree whose directory is gone: the task is MISSING, not deleted.
                missing = !Directory.Exists(w.Path),
            }).ToArray(),
        };
    }

    /// <summary>Everything that would be lost, or at risk, if this worktree were removed or abandoned.</summary>
    internal async Task<object> StatusAsync(string cwd, string path, CancellationToken ct)
    {
        // Git forgets a worktree only when its folder is gone (RemoveAsync), or when somebody removed it by hand.
        if (await FindAsync(cwd, path, ct).ConfigureAwait(false) is null && !System.IO.Path.Exists(Normalize(path)))
            return new { path = Normalize(path), branch = (string?)null, missing = true };
        var wt = await RequireRegisteredAsync(cwd, path, ct).ConfigureAwait(false);
        if (!Directory.Exists(wt.Path))
            return new { path = wt.Path, branch = wt.Branch, missing = true };

        var s = await Inspect(wt.Path, ct).ConfigureAwait(false);
        return new
        {
            path = wt.Path, branch = wt.Branch, isMain = wt.IsMain, missing = false,
            dirty = s.Dirty, untracked = s.Untracked, stashed = s.Stashed,
            inProgress = s.InProgress, unpushed = s.Unpushed, ahead = s.Ahead, behind = s.Behind,
            clean = s.Dirty == 0 && s.Untracked == 0 && s.InProgress is null,
        };
    }

    private sealed record Inspection(int Dirty, int Untracked, int Stashed, string? InProgress, int Unpushed, int Ahead, int Behind);

    private async Task<Inspection> Inspect(string dir, CancellationToken ct)
    {
        if (IsCleared(dir)) return new Inspection(0, 0, 0, null, 0, 0, 0);
        var gd = await _git.RunGitAsync(["rev-parse", "--absolute-git-dir"], dir, ct).ConfigureAwait(false);
        var gitDir = gd.ExitCode == 0 ? gd.Stdout.Trim() : null;
        var st = await _git.RunGitAsync(["status", "--porcelain=v2", "--branch"], dir, ct).ConfigureAwait(false);
        if (st.ExitCode != 0) throw new InvalidOperationException(PublicGitError);
        var counts = ParseStatusCounts(st.Stdout);
        if (gitDir is not null && File.Exists(System.IO.Path.Combine(gitDir, RemovingMarker)))
            counts.Dirty -= DeletedOnly(st.Stdout);
        // Cut off, and untracked files come last: what was not read is not "nothing".
        if (st.StdoutTruncated) (counts.Dirty, counts.Untracked) = (Math.Max(counts.Dirty, 1), Math.Max(counts.Untracked, 1));
        int dirty = counts.Dirty, untracked = counts.Untracked, ahead = counts.Ahead ?? 0, behind = counts.Behind ?? 0;

        var stash = await _git.RunGitAsync(["stash", "list"], dir, ct).ConfigureAwait(false);
        var stashed = stash.ExitCode == 0
            ? stash.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;

        var unpushedResult = await _git.RunGitAsync(["rev-list", "--count", "HEAD", "--not", "--remotes"], dir, ct)
            .ConfigureAwait(false);
        var unpushed = unpushedResult.ExitCode == 0 && int.TryParse(unpushedResult.Stdout.Trim(), out var n) ? n : 0;

        return new Inspection(dirty, untracked, stashed, InProgress(gitDir), unpushed, ahead, behind);
    }

    /// <summary>
    /// What <c>git status --porcelain=v2 --branch</c> says about a working tree, counted: changed entries (tracked,
    /// staged or not, and unmerged), untracked files, and the commits ahead of and behind the upstream. Ahead and
    /// behind are null when the output has no <c>branch.ab</c> line — no upstream, or a detached HEAD — which is
    /// "not known", never zero. The one parse of that output: the worktree status and a chat's place both read it.
    /// </summary>
    internal static (int Dirty, int Untracked, int? Ahead, int? Behind) ParseStatusCounts(string porcelainV2)
    {
        int dirty = 0, untracked = 0;
        int? ahead = null, behind = null;
        foreach (var line in porcelainV2.Replace("\r", "").Split('\n'))
        {
            if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = line[12..].Split(' ');
                if (parts.Length == 2
                    && int.TryParse(parts[0].TrimStart('+'), out var a)
                    && int.TryParse(parts[1].TrimStart('-'), out var b))
                {
                    ahead = a;
                    behind = b;
                }
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal)) untracked++;
            else if (line.Length > 1 && line[0] is '1' or '2' or 'u' && line[1] == ' ') dirty++;
        }
        return (dirty, untracked, ahead, behind);
    }

    /// <summary>The changed entries of <c>status --porcelain=v2</c> whose one change is that the file is missing: <c>1 .D</c>.</summary>
    private static int DeletedOnly(string porcelainV2) =>
        porcelainV2.Split('\n').Count(l => l.StartsWith("1 .D ", StringComparison.Ordinal));

    private static string? InProgress(string? gitDir)
    {
        if (gitDir is null) return null;
        foreach (var (marker, name) in new[]
        {
            ("MERGE_HEAD", "merge"), ("CHERRY_PICK_HEAD", "cherry-pick"), ("REVERT_HEAD", "revert"),
            ("rebase-merge", "rebase"), ("rebase-apply", "rebase"), ("BISECT_LOG", "bisect"),
        })
        {
            var p = System.IO.Path.Combine(gitDir, marker);
            if (File.Exists(p) || Directory.Exists(p)) return name;
        }
        return null;
    }

    /// <summary>Makes it with the user's own git, hooks and all. False also when nobody can tell which repository it would be in.</summary>
    private async Task<bool> MakeAsync(WorktreeCreation creation, CancellationToken ct)
    {
        try { return (await creation.MakeAsync(Lifetimes?.Store, (folder, args, token) => _git.RunGitAsync(args, folder, token), r => r.ExitCode == 0, ct).ConfigureAwait(false)).ExitCode == 0; }
        catch (InvalidOperationException) { return false; }
    }

    internal async Task<object> AddAsync(string cwd, string path, string branch, string? baseRef, LifetimeOwner owner, CancellationToken ct)
    {
        var full = ValidateNewWorktreePath(path);
        ValidateBranch(branch);
        if (baseRef is not null) ValidateRevision(baseRef);

        var existing = await ListAsync(cwd, ct).ConfigureAwait(false);
        if (existing.Any(w => string.Equals(w.Path, full, PathComparison)))
            throw new ArgumentException("A worktree already exists at that path");

        var made = await MakeAsync(new(cwd, branch, owner, EndFor(owner)) { Path = full, From = baseRef }, ct).ConfigureAwait(false);
        return new { success = made, path = full, branch, error = made ? null : PublicGitError };
    }

    /// <summary>
    /// Written into git's own entry for a worktree (<c>.git/worktrees/&lt;name&gt;</c>) when the deletion of its folder begins,
    /// and gone with that entry. A folder with it is half deleted: the files that are missing there are no unsaved work.
    /// </summary>
    internal const string RemovingMarker = "beagleterm-removing";

    /// <summary>What a program that is still closing may take to let go of the folder: about 5 s.</summary>
    internal int DeleteRetries { get; init; } = 10;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Removes a worktree: ends its worker (<paramref name="endWorker"/>, false when that still runs), deletes the folder,
    /// and only then lets git forget it. <c>git worktree remove</c> forgets it even when it could not delete the folder,
    /// and what git does not list can never be removed here. In this order a removal that fails can be asked for again.
    /// States: docs/states/task-finish.md.
    /// </summary>
    internal async Task<object> RemoveAsync(string cwd, string cwdRoot, string path, IReadOnlyList<string>? acknowledge,
        Func<Task<bool>>? endWorker, CancellationToken ct)
    {
        // Done already, and the answer did not arrive: nothing is left to delete, and git has nothing to forget.
        if (await FindAsync(cwd, path, ct).ConfigureAwait(false) is null && !System.IO.Path.Exists(Normalize(path)))
            return endWorker is null || await endWorker().ConfigureAwait(false) ? new { success = true } : InUse();

        var wt = await RequireRegisteredAsync(cwd, path, ct).ConfigureAwait(false);
        if (wt.IsMain) return Refused("main-worktree", []);
        if (string.Equals(wt.Path, cwdRoot, PathComparison)) return Refused("current-worktree", []);
        if (wt.Locked) return Failed();

        if (await RefusedAsync(cwd, wt.Path, acknowledge, ct).ConfigureAwait(false) is { } refused) return refused;
        if (endWorker is not null)
        {
            if (!await endWorker().ConfigureAwait(false)) return InUse();
            // It may have written until it ended.
            if (await RefusedAsync(cwd, wt.Path, acknowledge, ct).ConfigureAwait(false) is { } late) return late;
        }
        // Also when nothing would be lost: a program that works there would have its folder taken away.
        if (Directory.Exists(wt.Path) && Lifetimes?.WhyKept(Thing.Worktree(wt.Path)) is not null) return InUse();

        if (Directory.Exists(wt.Path) && !IsCleared(wt.Path))
        {
            if (await EntryOfAsync(cwd, wt.Path, ct).ConfigureAwait(false) is not { } entry) return Failed();
            await File.WriteAllTextAsync(System.IO.Path.Combine(entry, RemovingMarker), "", ct).ConfigureAwait(false);
        }
        for (var attempt = 0; Directory.Exists(wt.Path) && !TryDeleteFolder(wt.Path); attempt++)
        {
            if (attempt >= DeleteRetries) return InUse();
            await Task.Delay(DeleteRetryDelay, ct).ConfigureAwait(false);
            // The program that holds the folder may have saved something in it.
            if (await RefusedAsync(cwd, wt.Path, acknowledge, ct).ConfigureAwait(false) is { } since) return since;
        }
        var r = await _git.RunGitAsync(["worktree", "remove", "--", wt.Path], cwd, ct).ConfigureAwait(false);
        if (r.ExitCode != 0) return Failed();
        Lifetimes?.Store.Forget(Thing.Worktree(wt.Path));
        return new { success = true };
    }

    /// <summary>Why the folder may not be deleted as it is now, or null.</summary>
    private async Task<object?> RefusedAsync(string cwd, string dir, IReadOnlyList<string>? acknowledge, CancellationToken ct)
    {
        var lose = new List<string>();
        var begun = false;
        if (Directory.Exists(dir) && !IsCleared(dir))
        {
            if (await EntryOfAsync(cwd, dir, ct).ConfigureAwait(false) is not { } entry) return Failed();
            begun = File.Exists(System.IO.Path.Combine(entry, RemovingMarker));
            var s = await Inspect(dir, ct).ConfigureAwait(false);
            if (s.Dirty > 0) lose.Add("dirty");
            if (s.Untracked > 0) lose.Add("untracked");
            if (s.InProgress is not null) lose.Add("inProgress");
            // Here git would stop too: a submodule's own commits may be nowhere else. A removal that has begun was past this.
            if (acknowledge is not { Count: > 0 } && lose.Count == 0 && !begun
                && (Directory.Exists(System.IO.Path.Combine(entry, "modules")) || await HoldsSubmoduleAsync(dir, ct).ConfigureAwait(false)))
                return Failed();
        }
        var acked = new HashSet<string>(acknowledge ?? [], StringComparer.Ordinal);
        // "Exactly what will be lost": an acknowledgement that names more or fewer kinds is a different
        // statement from the one the user was shown. Once the deletion has begun, some of what was named is gone.
        if (begun ? acked.IsSupersetOf(lose) : acked.SetEquals(lose)) return null;
        return lose.Count > 0 ? Refused("unsaved", lose) : Refused("acknowledgement-mismatch", []);
    }

    private async Task<bool> HoldsSubmoduleAsync(string dir, CancellationToken ct)
    {
        if (IsCleared(dir)) return false;
        var files = await _git.RunGitAsync(["ls-files", "--stage"], dir, ct).ConfigureAwait(false);
        // A list that is not whole does not say that there is none.
        if (files.ExitCode != 0) throw new InvalidOperationException(PublicGitError);
        if (!files.StdoutTruncated) return files.Stdout.Split('\n').Any(l => l.StartsWith("160000 ", StringComparison.Ordinal));
        return File.Exists(System.IO.Path.Combine(dir, ".gitmodules"));
    }

    /// <summary>
    /// Git's entry for the worktree at <paramref name="dir"/>, or null when the folder there is not that worktree: another
    /// repository, a link, or a plain folder put in its place. Asked of both sides, the folder's <c>.git</c> and the entry.
    /// </summary>
    private async Task<string?> EntryOfAsync(string cwd, string dir, CancellationToken ct)
    {
        if (IsReparsePoint(dir)) return null;
        var own = await _git.RunGitAsync(["rev-parse", "--absolute-git-dir"], dir, ct).ConfigureAwait(false);
        var common = await _git.RunGitAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], cwd, ct).ConfigureAwait(false);
        if (own.ExitCode != 0 || common.ExitCode != 0) return null;
        var entry = Normalize(own.Stdout.Trim());
        var entries = System.IO.Path.Combine(Normalize(System.IO.Path.Combine(cwd, common.Stdout.Trim().Split('\n')[^1])), "worktrees");
        if (!string.Equals(System.IO.Path.GetDirectoryName(entry), entries, PathComparison)) return null;
        var link = System.IO.Path.Combine(entry, "gitdir");
        if (!File.Exists(link)) return null;
        // Relative to the entry with worktree.useRelativePaths.
        var named = Normalize(System.IO.Path.Combine(entry, (await File.ReadAllTextAsync(link, ct).ConfigureAwait(false)).Trim()));
        return string.Equals(System.IO.Path.GetDirectoryName(named), dir, PathComparison) ? entry : null;
    }

    /// <summary>An empty folder, without even its <c>.git</c>: all that is left when a program had the folder itself open.</summary>
    private static bool IsCleared(string dir) => !IsReparsePoint(dir) && !Directory.EnumerateFileSystemEntries(dir).Any();

    /// <summary>
    /// Deletes the folder. The <c>.gitignore</c> files go after everything else and <c>.git</c> last: while anything is left,
    /// git can still say what it is, and does not take an ignored file for the user's work.
    /// </summary>
    private static bool TryDeleteFolder(string dir)
    {
        try
        {
            if (IsReparsePoint(dir)) return false;
            foreach (var keepIgnores in new[] { true, false })
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                    if (entry.Name != ".git") Delete(entry, keepIgnores);
            File.Delete(System.IO.Path.Combine(dir, ".git"));
            Directory.Delete(dir);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return !Directory.Exists(dir); }
    }

    /// <summary>False when it stays because of a <c>.gitignore</c> that is kept.</summary>
    private static bool Delete(FileSystemInfo entry, bool keepIgnores)
    {
        var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        if (entry is DirectoryInfo folder && !isLink)
        {
            var emptied = true;
            foreach (var child in folder.EnumerateFileSystemInfos()) emptied &= Delete(child, keepIgnores);
            if (!emptied) return false;
        }
        else if (keepIgnores && entry.Name == ".gitignore") return false;
        // Windows deletes nothing that is read-only. Of a link, only the link goes.
        if (OperatingSystem.IsWindows() && !isLink && (entry.Attributes & FileAttributes.ReadOnly) != 0)
            entry.Attributes &= ~FileAttributes.ReadOnly;
        entry.Delete();
        return true;
    }

    private static object Failed() => new { success = false, error = PublicGitError };

    /// <summary>Not an error of git: a program holds the folder, and the removal can be asked for again.</summary>
    private static object InUse() => new { success = false, reason = "in-use" };

    internal async Task<object> BranchCreateAsync(string cwd, string name, string? baseRef, LifetimeOwner owner, CancellationToken ct)
    {
        ValidateBranch(name);
        if (baseRef is not null) ValidateRevision(baseRef);
        var made = await MakeAsync(new(cwd, name, owner, EndFor(owner)) { From = baseRef }, ct).ConfigureAwait(false);
        return new { success = made, error = made ? null : PublicGitError };
    }

    internal async Task<object> BranchDeleteAsync(string cwd, string name, IReadOnlyList<string>? acknowledge, CancellationToken ct)
    {
        ValidateBranch(name);
        // Never a branch any worktree has checked out (git refuses too; this names it first, and covers
        // the current branch of the requesting worktree).
        var worktrees = await ListAsync(cwd, ct).ConfigureAwait(false);
        if (worktrees.Any(w => w.Branch == name)) return Refused("checked-out", []);

        if (Lifetimes is { } lifetimes && await RepositoryGit.CommonAsync(cwd, ct).ConfigureAwait(false) is { } repository
            && lifetimes.WhyKept(Thing.Branch(repository, name)) is not null) return Refused("needed", []);

        var del = await _git.RunGitAsync(["branch", "-d", "--", name], cwd, ct).ConfigureAwait(false);
        if (del.ExitCode == 0) return new { success = true, error = (string?)null };

        var exists = await _git.RunGitAsync(["rev-parse", "--verify", "--quiet", "refs/heads/" + name], cwd, ct)
            .ConfigureAwait(false);
        if (exists.ExitCode != 0) return new { success = false, error = "Branch not found" };

        // It exists and -d refused: not fully merged. Only an acknowledgement naming that deletes it.
        if (acknowledge is not { Count: 1 } || acknowledge[0] != "unmerged") return Refused("unmerged", ["unmerged"]);
        var force = await _git.RunGitAsync(["branch", "-D", "--", name], cwd, ct).ConfigureAwait(false);
        return new { success = force.ExitCode == 0, error = force.ExitCode == 0 ? null : PublicGitError };
    }

    private static object Refused(string reason, IReadOnlyList<string> wouldLose)
        => new { success = false, refused = true, reason, wouldLose };

    private async Task<Worktree> RequireRegisteredAsync(string cwd, string path, CancellationToken ct) =>
        // Only a path git itself lists is a worktree: this is what stops "remove" being an arbitrary
        // directory delete with a git-shaped name.
        await FindAsync(cwd, path, ct).ConfigureAwait(false)
        ?? throw new ArgumentException("'path' is not a worktree of this repository");

    private async Task<Worktree?> FindAsync(string cwd, string path, CancellationToken ct)
    {
        string full;
        try { full = Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new ArgumentException("'path' is not a valid path", ex); }

        return (await ListAsync(cwd, ct).ConfigureAwait(false))
            .FirstOrDefault(w => string.Equals(w.Path, full, PathComparison));
    }

    internal static string Normalize(string path)
        => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));

    internal static string ValidateNewWorktreePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathRooted(path))
            throw new ArgumentException("'path' must be an absolute path");
        string full;
        try { full = Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new ArgumentException("'path' is not a valid path", ex); }

        if (full.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
            .Any(s => string.Equals(s, ".git", PathComparison)))
            throw new ArgumentException("'path' must not be inside git metadata");

        var parent = System.IO.Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent))
            throw new ArgumentException("The parent directory of 'path' must exist");
        // A link as the parent or the target would let the worktree's files land somewhere the path
        // does not say.
        if (IsReparsePoint(parent) || (Directory.Exists(full) && IsReparsePoint(full)))
            throw new ArgumentException("'path' must not go through a link");
        if (File.Exists(full) || (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any()))
            throw new ArgumentException("'path' must not already contain files");
        return full;
    }

    private static bool IsReparsePoint(string p)
        => (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0;

    internal static void ValidateBranch(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name[0] == '-' || !GitRpcHandler.IsValidBranchName(name))
            throw new ArgumentException("'branch' is not a valid branch name");
    }

    internal static void ValidateRevision(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value[0] == '-' || value.Any(char.IsControl))
            throw new ArgumentException("'base' is not a valid revision");
    }
}
