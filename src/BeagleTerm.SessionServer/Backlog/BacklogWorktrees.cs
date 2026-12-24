using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>A git worktree a backlog item runs in: made from <see cref="Checkout"/> at <see cref="BaseSha"/>, on <see cref="Branch"/>.</summary>
internal sealed record BacklogWorktree(string Path, string Branch, string BaseSha, string Checkout);

/// <summary>
/// Where concurrent items of one project work (docs/design/backlog/DESIGN.md §5.1). The first running item of a
/// project runs in the project's own checkout; an item that starts while another item still holds that checkout gets a
/// fresh worktree, so two agents never edit one working tree.
/// </summary>
internal interface IBacklogWorktrees
{
    /// <summary>A new worktree of the repository <paramref name="checkout"/> is in, for the item. Null: not a git repository.</summary>
    Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct);

    /// <summary>
    /// After the item ends: removes the worktree and its branch when nothing in it would be lost, else keeps it.
    /// Returns the worktree's state: <c>removed</c>, or <c>kept: …</c> naming why.
    /// </summary>
    Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct);
}

/// <summary>
/// The real one, over the host's <c>git</c>.
///
/// <list type="bullet">
/// <item><b>Where.</b> Beside the checkout: <c>&lt;parent&gt;/&lt;repo&gt;-bl-&lt;id&gt;</c>, on a new branch
/// <c>bl/&lt;id&gt;</c> from the checkout's <c>HEAD</c>. Beside, not inside, so the checkout's own tooling never sees it.</item>
/// <item><b>Cleanup</b> (the user's rule: keep work, never keep clutter): a worktree with uncommitted changes
/// (<c>status --porcelain</c>, untracked files included) or commits reachable from nothing else — not its base, not any
/// remote-tracking ref — is KEPT and says why. Otherwise it is removed with <c>git worktree remove</c> and its branch
/// deleted. A check that fails keeps it: "could not tell" is never "nothing to lose".</item>
/// </list>
/// A chat's thread (<c>ProcessRpcHandler.ChatThreads</c>) uses the same rules under the prefix <c>thread</c>.
/// Repository config that could run something on these calls (hooks, fsmonitor) is switched off on the command line.
/// </summary>
internal sealed class GitBacklogWorktrees(string prefix = "bl") : IBacklogWorktrees
{
    internal static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(60);

    /// <summary>What the copies of a chat's threads are named with.</summary>
    internal const string ThreadPrefix = "thread";

    internal static bool IsThreadBranch(string? branch) => branch?.StartsWith(ThreadPrefix + "/", StringComparison.Ordinal) == true;

    public async Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct)
    {
        var top = await GitAsync(checkout, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        if (top.ExitCode != 0)
        {
            // Only a folder outside git is shared. One that git refuses (broken, someone else's) is a failure: another
            // agent is at work in it, and starting beside that one could overwrite its edits.
            if (RepoIdentityResolver.Locate(checkout) is null) return null;
            throw new InvalidOperationException("git cannot read the repository: " + FirstLine(top.Stderr));
        }
        var root = top.Stdout.Trim();
        var head = await GitAsync(root, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false);
        if (head.ExitCode != 0) throw new InvalidOperationException("the repository has no commit to branch from");
        var baseSha = head.Stdout.Trim();
        var shortId = itemId.StartsWith("bl_", StringComparison.Ordinal) ? itemId[3..] : itemId;
        var branch = prefix + "/" + shortId;
        var parent = System.IO.Path.GetDirectoryName(root.TrimEnd('/', '\\')) ?? root;
        var path = System.IO.Path.Combine(parent, System.IO.Path.GetFileName(root.TrimEnd('/', '\\')) + "-" + prefix + "-" + shortId);
        if (Directory.Exists(path)) throw new InvalidOperationException("the worktree folder already exists");
        var add = await GitAsync(root, ["worktree", "add", "-b", branch, "--", path, baseSha], ct).ConfigureAwait(false);
        if (add.ExitCode != 0) throw new InvalidOperationException("git worktree add failed: " + FirstLine(add.Stderr));
        return new BacklogWorktree(path, branch, baseSha, root);
    }

    public async Task<string> CleanupAsync(BacklogWorktree wt, CancellationToken ct)
    {
        if (!Directory.Exists(wt.Path)) return "removed";
        var status = await GitAsync(wt.Path, ["status", "--porcelain", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (status.ExitCode != 0 || status.TimedOut) return "kept: its state could not be read";
        if (status.Stdout.Trim().Length > 0) return "kept: uncommitted changes";
        var unpushed = await GitAsync(wt.Path, ["rev-list", "--count", "HEAD", "--not", wt.BaseSha, "--remotes"], ct).ConfigureAwait(false);
        if (unpushed.ExitCode != 0 || !int.TryParse(unpushed.Stdout.Trim(), out var count)) return "kept: its commits could not be read";
        if (count > 0) return $"kept: {count} unpushed commit{(count == 1 ? "" : "s")}";
        var remove = await GitAsync(wt.Checkout, ["worktree", "remove", "--", wt.Path], ct).ConfigureAwait(false);
        if (remove.ExitCode != 0) return "kept: git worktree remove failed (" + FirstLine(remove.Stderr) + ")";
        // Its branch holds nothing the checks above did not find elsewhere: -D, since "merged" is judged against HEAD.
        await GitAsync(wt.Checkout, ["branch", "-D", "--", wt.Branch], ct).ConfigureAwait(false);
        return "removed";
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return line.Length <= 160 ? line : line[..160];
    }

    internal static Task<ProcessRunner.BoundedResult> GitAsync(string dir, IReadOnlyList<string> args, CancellationToken ct)
    {
        var all = new List<string>
        {
            "-C", dir, "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
        };
        all.AddRange(args);
        return ProcessRunner.RunCappedAsync("git", all, ct, new ProcessRunner.Options
        {
            Timeout = GitTimeout,
            MaxOutputBytes = 1 << 20,
            NullStandardInput = true,
        });
    }
}
