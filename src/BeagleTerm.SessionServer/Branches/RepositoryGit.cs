using BeagleTerm.SessionServer.Capabilities;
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

    /// <summary>
    /// A download nobody waits for, which may take as long as it gets on: it ends when it has written nothing for <paramref name="quiet"/>
    /// (ask for its progress), or after <paramref name="most"/>, and <paramref name="ending"/> is told before.
    /// </summary>
    public static Task<ProcessRunner.BoundedResult> DownloadAsync(string folder, IReadOnlyList<string> args, TimeSpan quiet, TimeSpan most, Action ending, CancellationToken ct) =>
        GitAsync(folder, args, new ProcessRunner.Options
        {
            Timeout = most, QuietTimeout = quiet, Ending = ending, MaxOutputBytes = 1 << 20, NullStandardInput = true, Environment = Unattended,
        }, ct);

    /// <summary>Told of every git that is started here, with its folder and what it is asked: for counting them.</summary>
    internal static event Action<string, IReadOnlyList<string>>? Asked;

    private static readonly AsyncLocal<GitCount?> Counting = new();

    /// <summary>Counts every git that whoever calls this starts from here on, until their method ends.</summary>
    public static GitCount Count() => Counting.Value = new();

    private static Task<ProcessRunner.BoundedResult> GitAsync(string folder, IReadOnlyList<string> args, ProcessRunner.Options options, CancellationToken ct)
    {
        Asked?.Invoke(folder, args);
        Counting.Value?.Add();
        return ProcessRunner.RunCappedAsync("git",
            ["-C", folder, "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), .. args], ct, options with { AskToStop = true });
    }

    /// <summary>The git folder that all worktrees of a repository share, there as long as the repository is; null outside git.</summary>
    public static async Task<string?> CommonAsync(string folder, CancellationToken ct) =>
        await ReadAsync(folder, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct).ConfigureAwait(false)
            is { ExitCode: 0, TimedOut: false } r ? r.Stdout.Trim() : null;

    private static readonly KeptAnswers Kept = new();

    /// <summary>The git folder all worktrees of a repository share, as the files name it, without asking git; null when they name none.</summary>
    public static string? PlaceOf(string folder)
    {
        try { return RepoIdentityResolver.Locate(folder) is { GitDir: { } own } ? RepoIdentityResolver.CommonDirOf(own) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>
    /// What git says about <paramref name="commits"/> and nothing else, asked once: a commit never changes, and neither do its files and what came
    /// before it. An answer is kept only when it is one (no failure, nothing cut off or out of time), when every commit is named in full, and
    /// where the repository has all of its history: a shallow one can learn more of it.
    /// </summary>
    /// <param name="args">The question. It names the commits, and nothing that can move: no branch, no folder, no uncommitted file.</param>
    public static async Task<ProcessRunner.BoundedResult> AboutCommitsAsync(string folder, IReadOnlyList<string> commits, IReadOnlyList<string> args, CancellationToken ct)
    {
        var question = commits.All(IsWhole) && PlaceOf(folder) is { } repository && !File.Exists(Path.Combine(repository, "shallow")) ? $"{repository}\0{string.Join('\0', args)}" : null;
        if (question is not null && Kept.Get(question) is { } known) return known;
        var r = await ReadAsync(folder, args, ct).ConfigureAwait(false);
        // 1 is git's "no"; whatever went wrong has another number, or says what it was.
        if (question is not null && r is { TimedOut: false, Truncated: false } && (r.ExitCode == 0 || r.ExitCode == 1 && r.Stderr.Length == 0)) Kept.Keep(question, r);
        return r;

        static bool IsWhole(string commit) => commit.Length is 40 or 64 && commit.All(char.IsAsciiHexDigitLower);
    }

    /// <summary>The commit a name stands for, or null when there is no such name; <c>Told</c> is false when git gave no answer to that.</summary>
    public static async Task<(string? Sha, bool Told)> CommitAsync(string folder, string reference, CancellationToken ct)
    {
        var r = await ReadAsync(folder, ["rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}"], ct).ConfigureAwait(false);
        if (!r.TimedOut && r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha) return (sha, true);
        return (null, !r.TimedOut && r.ExitCode == 1);
    }

    /// <summary>Where the work up to <paramref name="tip"/> left <paramref name="main"/>; null also when that cannot be told.</summary>
    public static async Task<string?> ForkAsync(string folder, string tip, string main, CancellationToken ct)
    {
        var r = await AboutCommitsAsync(folder, [tip, main], ["merge-base", tip, main], ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    /// <summary>Whether two commits have no history in common; null when git gave no answer to that.</summary>
    public static async Task<bool?> UnrelatedAsync(string folder, string one, string other, CancellationToken ct) =>
        await AboutCommitsAsync(folder, [one, other], ["merge-base", one, other], ct).ConfigureAwait(false) switch
        {
            { TimedOut: false, ExitCode: 0 } => false,
            { TimedOut: false, ExitCode: 1 } => true,
            _ => null,
        };

    /// <summary>Whether <paramref name="tip"/> has a commit in its history; false also when that cannot be told.</summary>
    public static async Task<bool> HoldsAsync(string folder, string tip, string commit, CancellationToken ct) =>
        await AboutCommitsAsync(folder, [commit, tip], ["merge-base", "--is-ancestor", commit, tip], ct).ConfigureAwait(false) is { ExitCode: 0, TimedOut: false };

    /// <summary>The paths that differ between two commits; null when that cannot be told, or there are too many.</summary>
    public static async Task<IReadOnlyList<string>?> ChangedAsync(string folder, string from, string to, CancellationToken ct) =>
        Paths(await AboutCommitsAsync(folder, [from, to], ["diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", "--end-of-options", from, to, "--"], ct).ConfigureAwait(false));

    /// <summary>The files two commits differ in, each as <paramref name="to"/> has it; null when that cannot be told, or there are too many.</summary>
    public static async Task<IReadOnlyList<FileVersion>?> VersionsAsync(string folder, string from, string to, CancellationToken ct) =>
        await AboutCommitsAsync(folder, [from, to], ["diff", .. Raw, "--end-of-options", from, to, "--"], ct).ConfigureAwait(false) is { ExitCode: 0, TimedOut: false, Truncated: false } r
            && ParseVersions(r.Stdout) is { Count: <= MaxPaths } versions ? versions : null;

    /// <summary>
    /// Every version of <paramref name="paths"/> that <paramref name="main"/>'s own line had after <paramref name="fork"/>, a merge with all it brought. Null when
    /// that cannot be told; <c>All</c> is false when it is too much to read.
    /// </summary>
    public static async Task<(HashSet<FileVersion> Versions, bool All)?> VersionsSinceAsync(string folder, string fork, string main, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        // More do not go on a command line: then all of main's are read.
        string[] only = paths.Count <= MaxNamedPaths && paths.Sum(p => p.Length) <= MaxNamedChars ? [.. paths.Select(p => ":(top,literal)" + p)] : [];
        var r = await AboutCommitsAsync(folder, [fork, main], ["log", "--no-follow", "--first-parent", "-m", .. Raw, "--format=", $"{fork}..{main}", "--", .. only], ct).ConfigureAwait(false);
        return r.ExitCode != 0 && !r.Truncated || r.TimedOut ? null : r.Truncated ? ([], false) : ([.. ParseVersions(r.Stdout)], true);
    }

    /// <summary>The files that commits up to <paramref name="tip"/> changed which none of <paramref name="held"/> has, those of merges left out; null when that cannot be told.</summary>
    public static async Task<IReadOnlySet<string>?> TouchedAsync(string folder, string tip, IReadOnlyList<string> held, CancellationToken ct)
    {
        var r = await AboutCommitsAsync(folder, [tip, .. held], ["log", "--no-merges", .. Raw, "--format=", tip, "--not", .. held, "--"], ct).ConfigureAwait(false);
        return r is { ExitCode: 0, TimedOut: false, Truncated: false } ? ParseVersions(r.Stdout).Select(v => v.Path).ToHashSet(StringComparer.Ordinal) : null;
    }

    /// <summary>More than these do not go on a command line, which Windows ends at 32,767 characters.</summary>
    private const int MaxNamedPaths = 500, MaxNamedChars = 16_000;
    private static readonly string[] Raw = ["--raw", "--no-abbrev", "--no-renames", "--no-ext-diff", "-z"];

    /// <summary>Reads <c>--raw -z</c>: for each file ":mode mode content content letter", and then its path.</summary>
    private static List<FileVersion> ParseVersions(string raw)
    {
        var versions = new List<FileVersion>();
        var parts = raw.Split('\0');
        for (var i = 0; i + 1 < parts.Length; i++)
            if (parts[i].TrimStart('\n') is [':', ..] about && about.Split(' ') is [_, var mode, _, var content, ..])
                versions.Add(new(parts[++i], mode + " " + content));
        return versions;
    }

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
    public static async Task<IReadOnlyList<string>?> PathsAsync(string folder, IReadOnlyList<string> args, CancellationToken ct) =>
        Paths(await ReadAsync(folder, args, ct).ConfigureAwait(false));

    private static IReadOnlyList<string>? Paths(ProcessRunner.BoundedResult r)
    {
        if (r.ExitCode != 0 || r.TimedOut || r.Truncated) return null;
        var paths = r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return paths.Length > MaxPaths ? null : paths;
    }
}

/// <summary>A file as one commit has it: <paramref name="Version"/> is its mode and content, all zeros where it was deleted.</summary>
internal readonly record struct FileVersion(string Path, string Version);

/// <summary>How many git processes one look started (<see cref="RepositoryGit.Count"/>).</summary>
internal sealed class GitCount
{
    private int _started;
    public int Started => Volatile.Read(ref _started);
    internal void Add() => Interlocked.Increment(ref _started);
}

/// <summary>One checkout of a repository; <paramref name="Branch"/> null: on none.</summary>
internal sealed record GitWorktree(string Path, string Tip, string? Branch);
