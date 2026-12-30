using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// The host's <c>git</c> on one repository, and what is asked of it about main and commits by everyone who follows work there: the
/// backlog, its worktrees and the chats' threads. Every call ends by itself and has a limit on what it reads, and nothing the
/// repository's config names can run on it (hooks, fsmonitor).
/// <para>Whatever git gave no answer to is told apart from "there is none": nobody may take it for merged, or for nothing to lose.</para>
/// </summary>
internal static class RepositoryGit
{
    internal static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(60), ReadTimeout = TimeSpan.FromSeconds(15);
    /// <summary>More changed paths than this are not kept one by one: the change then counts as one of the whole repository.</summary>
    internal const int MaxPaths = 5000;

    /// <summary>Nobody is there to answer: a remote that asks for a password fails instead, and opens no window.</summary>
    private static readonly Dictionary<string, string> Unattended = new()
    {
        ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["SSH_ASKPASS_REQUIRE"] = "never",
        ["GIT_OPTIONAL_LOCKS"] = "0", ["LC_ALL"] = "C",
    };

    /// <summary>A command on the user's behalf: it may change the repository, and uses the environment they have.</summary>
    public static Task<ProcessRunner.BoundedResult> RunAsync(string folder, IReadOnlyList<string> args, CancellationToken ct) =>
        GitAsync(folder, args, new ProcessRunner.Options { Timeout = RunTimeout, MaxOutputBytes = 1 << 20, NullStandardInput = true }, ct);

    /// <summary>A change nobody waits for: as <see cref="RunAsync"/>, and it asks nobody anything.</summary>
    public static Task<ProcessRunner.BoundedResult> RunUnattendedAsync(string folder, IReadOnlyList<string> args, CancellationToken ct) =>
        GitAsync(folder, args, new ProcessRunner.Options { Timeout = RunTimeout, MaxOutputBytes = 1 << 20, NullStandardInput = true, Environment = Unattended }, ct);

    /// <summary>A look nobody waits for: it takes no lock the user's own git could meet, and asks nobody anything.</summary>
    public static Task<ProcessRunner.BoundedResult> ReadAsync(string folder, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null) =>
        GitAsync(folder, args, new ProcessRunner.Options
        {
            Timeout = timeout ?? ReadTimeout, MaxOutputBytes = 4 << 20, NullStandardInput = true,
            OutputEncoding = System.Text.Encoding.UTF8, Environment = Unattended,
        }, ct);

    private static Task<ProcessRunner.BoundedResult> GitAsync(string folder, IReadOnlyList<string> args, ProcessRunner.Options options, CancellationToken ct) =>
        ProcessRunner.RunCappedAsync("git",
            ["-C", folder, "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), .. args], ct, options);

    /// <summary>The git folder that all worktrees of a repository share, there as long as the repository is; null outside git.</summary>
    public static async Task<string?> CommonAsync(string folder, CancellationToken ct) =>
        await ReadAsync(folder, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct).ConfigureAwait(false)
            is { ExitCode: 0, TimedOut: false } r ? r.Stdout.Trim() : null;

    /// <summary>
    /// The branch work ends up on: <c>origin</c>'s own default, else its main or master; without a remote the local one, else what is checked out.
    /// With a <paramref name="baseBranch"/> it is that one, on <c>origin</c> or else here, and no other when there is none of that name.
    /// </summary>
    public static async Task<(string? Reference, bool Remote)> MainOfAsync(string folder, CancellationToken ct, string? baseBranch = null)
    {
        if (baseBranch is not null) return await FirstOfAsync(folder, ["refs/remotes/origin/" + baseBranch, "refs/heads/" + baseBranch], ct).ConfigureAwait(false);
        var named = await ReadAsync(folder, ["symbolic-ref", "--quiet", "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false);
        if (named.TimedOut) return (null, false);
        var target = named.Stdout.Trim();
        if (named.ExitCode == 0 && target.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)) return (target, true);
        return await FirstOfAsync(folder, ["refs/remotes/origin/main", "refs/remotes/origin/master", "refs/heads/main", "refs/heads/master", "HEAD"], ct).ConfigureAwait(false);
    }

    private static async Task<(string? Reference, bool Remote)> FirstOfAsync(string folder, string[] candidates, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            var (sha, told) = await CommitAsync(folder, candidate, ct).ConfigureAwait(false);
            // The next one would be another branch, and work could count as merged into it.
            if (!told) return (null, false);
            if (sha is not null) return (candidate, candidate.StartsWith("refs/remotes/", StringComparison.Ordinal));
        }
        return (null, false);
    }

    /// <summary>The commit a name stands for, or null when there is no such name; <c>Told</c> is false when git gave no answer to that.</summary>
    public static async Task<(string? Sha, bool Told)> CommitAsync(string folder, string reference, CancellationToken ct)
    {
        var r = await ReadAsync(folder, ["rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}"], ct).ConfigureAwait(false);
        if (!r.TimedOut && r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha) return (sha, true);
        return (null, !r.TimedOut && r.ExitCode == 1);
    }

    /// <summary>Where the work up to <paramref name="tip"/> left <paramref name="reference"/>; null also when that cannot be told.</summary>
    public static async Task<string?> ForkAsync(string folder, string tip, string reference, CancellationToken ct)
    {
        var r = await ReadAsync(folder, ["merge-base", tip, reference], ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    /// <summary>Whether two commits have no history in common; null when git gave no answer to that.</summary>
    public static async Task<bool?> UnrelatedAsync(string folder, string one, string other, CancellationToken ct) =>
        await ReadAsync(folder, ["merge-base", one, other], ct).ConfigureAwait(false) switch
        {
            { TimedOut: false, ExitCode: 0 } => false,
            { TimedOut: false, ExitCode: 1 } => true,
            _ => null,
        };

    /// <summary>
    /// The checkouts of the repository, the main one first, without those that have no commit. One whose folder was removed is
    /// still named until git prunes it. Null when git gave no answer.
    /// </summary>
    public static async Task<List<GitWorktree>?> WorktreesAsync(string folder, CancellationToken ct)
    {
        var end = '\0';
        var r = await ReadAsync(folder, ["worktree", "list", "--porcelain", "-z"], ct).ConfigureAwait(false);
        if (r is { ExitCode: UsageError, TimedOut: false })
        {
            // Before git 2.36 (Ubuntu 22.04 has 2.34) the list knows no -z, and ends each line with a newline.
            end = '\n';
            r = await ReadAsync(folder, ["worktree", "list", "--porcelain"], ct).ConfigureAwait(false);
        }
        return r is { ExitCode: 0, TimedOut: false, Truncated: false } ? ParseWorktrees(r.Stdout, end) : null;
    }

    /// <summary>What git exits with when it does not know an option.</summary>
    private const int UsageError = 129;

    internal static List<GitWorktree> ParseWorktrees(string porcelain, char end)
    {
        const string heads = "refs/heads/";
        var trees = new List<GitWorktree>();
        foreach (var one in porcelain.Split($"{end}{end}", StringSplitOptions.RemoveEmptyEntries).Select(t => t.Split(end)))
        {
            string? Of(string key) => one.FirstOrDefault(l => l.StartsWith(key + " ", StringComparison.Ordinal))?[(key.Length + 1)..];
            if (Of("worktree") is { } path && Of("HEAD") is { } tip && tip.Any(c => c != '0'))
                // git writes "/" on Windows too; every other folder here is spelled the system's way, and they are compared as text.
                trees.Add(new(Path.GetFullPath(path), tip, Of("branch") is { } b ? b.StartsWith(heads, StringComparison.Ordinal) ? b[heads.Length..] : b : null));
        }
        return trees;
    }

    /// <summary>The paths a command names, separated by <c>-z</c>; null when it failed, or there are too many.</summary>
    public static async Task<IReadOnlyList<string>?> PathsAsync(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await ReadAsync(folder, args, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.TimedOut || r.Truncated) return null;
        var paths = r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return paths.Length > MaxPaths ? null : paths;
    }
}

/// <summary>One checkout of a repository; <paramref name="Branch"/> null: on none.</summary>
internal sealed record GitWorktree(string Path, string Tip, string? Branch);
