using BeagleTerm.PowerShell.Git;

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
        var st = await _git.RunGitAsync(["status", "--porcelain=v2", "--branch"], dir, ct).ConfigureAwait(false);
        if (st.ExitCode != 0) throw new InvalidOperationException(PublicGitError);
        var counts = ParseStatusCounts(st.Stdout);
        int dirty = counts.Dirty, untracked = counts.Untracked, ahead = counts.Ahead ?? 0, behind = counts.Behind ?? 0;

        var stash = await _git.RunGitAsync(["stash", "list"], dir, ct).ConfigureAwait(false);
        var stashed = stash.ExitCode == 0
            ? stash.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length : 0;

        var unpushedResult = await _git.RunGitAsync(["rev-list", "--count", "HEAD", "--not", "--remotes"], dir, ct)
            .ConfigureAwait(false);
        var unpushed = unpushedResult.ExitCode == 0 && int.TryParse(unpushedResult.Stdout.Trim(), out var n) ? n : 0;

        return new Inspection(dirty, untracked, stashed, await InProgressAsync(dir, ct).ConfigureAwait(false), unpushed, ahead, behind);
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

    private async Task<string?> InProgressAsync(string dir, CancellationToken ct)
    {
        var gd = await _git.RunGitAsync(["rev-parse", "--absolute-git-dir"], dir, ct).ConfigureAwait(false);
        if (gd.ExitCode != 0) return null;
        var gitDir = gd.Stdout.Trim();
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

    internal async Task<object> AddAsync(string cwd, string path, string branch, string? baseRef, CancellationToken ct)
    {
        var full = ValidateNewWorktreePath(path);
        ValidateBranch(branch);
        if (baseRef is not null) ValidateRevision(baseRef);

        var existing = await ListAsync(cwd, ct).ConfigureAwait(false);
        if (existing.Any(w => string.Equals(w.Path, full, PathComparison)))
            throw new ArgumentException("A worktree already exists at that path");

        var args = new List<string> { "worktree", "add", "-b", branch, "--", full };
        if (baseRef is not null) args.Add(baseRef);
        var r = await _git.RunGitAsync(args, cwd, ct).ConfigureAwait(false);
        return new { success = r.ExitCode == 0, path = full, branch, error = r.ExitCode == 0 ? null : PublicGitError };
    }

    internal async Task<object> RemoveAsync(string cwd, string cwdRoot, string path, IReadOnlyList<string>? acknowledge, CancellationToken ct)
    {
        var wt = await RequireRegisteredAsync(cwd, path, ct).ConfigureAwait(false);
        if (wt.IsMain) return Refused("main-worktree", []);
        if (string.Equals(wt.Path, cwdRoot, PathComparison)) return Refused("current-worktree", []);

        var lose = new List<string>();
        if (Directory.Exists(wt.Path))
        {
            var s = await Inspect(wt.Path, ct).ConfigureAwait(false);
            if (s.Dirty > 0) lose.Add("dirty");
            if (s.Untracked > 0) lose.Add("untracked");
            if (s.InProgress is not null) lose.Add("inProgress");
        }
        var acked = new HashSet<string>(acknowledge ?? [], StringComparer.Ordinal);
        // "Exactly what will be lost": an acknowledgement that names more or fewer kinds is a different
        // statement from the one the user was shown.
        if (lose.Count > 0 && !acked.SetEquals(lose)) return Refused("unsaved", lose);
        if (lose.Count == 0 && acked.Count > 0) return Refused("acknowledgement-mismatch", []);

        var args = new List<string> { "worktree", "remove" };
        if (lose.Count > 0) args.Add("--force");
        args.Add("--");
        args.Add(wt.Path);
        var r = await _git.RunGitAsync(args, cwd, ct).ConfigureAwait(false);
        return new { success = r.ExitCode == 0, error = r.ExitCode == 0 ? null : PublicGitError };
    }

    internal async Task<object> BranchCreateAsync(string cwd, string name, string? baseRef, CancellationToken ct)
    {
        ValidateBranch(name);
        if (baseRef is not null) ValidateRevision(baseRef);
        var args = new List<string> { "branch", name };
        if (baseRef is not null) args.Add(baseRef);
        var r = await _git.RunGitAsync(args, cwd, ct).ConfigureAwait(false);
        return new { success = r.ExitCode == 0, error = r.ExitCode == 0 ? null : PublicGitError };
    }

    internal async Task<object> BranchDeleteAsync(string cwd, string name, IReadOnlyList<string>? acknowledge, CancellationToken ct)
    {
        ValidateBranch(name);
        // Never a branch any worktree has checked out (git refuses too; this names it first, and covers
        // the current branch of the requesting worktree).
        var worktrees = await ListAsync(cwd, ct).ConfigureAwait(false);
        if (worktrees.Any(w => w.Branch == name)) return Refused("checked-out", []);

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

    private async Task<Worktree> RequireRegisteredAsync(string cwd, string path, CancellationToken ct)
    {
        string full;
        try { full = Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new ArgumentException("'path' is not a valid path", ex); }

        // Only a path git itself lists is a worktree: this is what stops "remove" being an arbitrary
        // directory delete with a git-shaped name.
        var found = (await ListAsync(cwd, ct).ConfigureAwait(false))
            .FirstOrDefault(w => string.Equals(w.Path, full, PathComparison));
        return found ?? throw new ArgumentException("'path' is not a worktree of this repository");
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
