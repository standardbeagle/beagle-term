using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.Review;

/// <summary>What the reviewer asks the project itself. Every answer is the file system's or git's, never the agent's.</summary>
internal interface IProjectProbe
{
    /// <summary>Files that differ from the last commit, untracked ones included, relative to <paramref name="root"/>;
    /// null when it cannot be known (no repository, no commit, git failed, too many).</summary>
    Task<IReadOnlyList<string>?> ChangedFilesAsync(string root, CancellationToken ct);
    /// <summary>Whether git ignores every one of <paramref name="relative"/>. False when it cannot be known.</summary>
    Task<bool> AllIgnoredAsync(string root, IReadOnlyList<string> relative, CancellationToken ct);
    /// <summary>A small text file, or null.</summary>
    string? ReadSmall(string path);
    /// <summary>Whether a folder read whole would include a file with secrets: true, false, or null for "too big to
    /// tell". <paramref name="hidden"/>: whether the reader goes into dot files and folders.</summary>
    bool? HoldsSecrets(string folder, bool hidden = true);
}

internal sealed class ProjectProbe : IProjectProbe
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(5);
    private const int MaxSmall = 512 * 1024;
    private const int MaxEntries = 20_000;

    // Git reads the repository's own config, which can name programs to run. These are the ones a read-only command would
    // start; a change to .git by the agent is itself a question (ReviewPaths.IsControl).
    private static readonly string[] Safe =
        ["--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null")];

    private static async Task<ProcessRunner.BoundedResult?> GitAsync(string root, string[] args, string? stdin, CancellationToken ct)
    {
        try
        {
            return await ProcessRunner.RunCappedAsync("git", [.. Safe, "-C", root, .. args], ct, new ProcessRunner.Options
            {
                WorkingDirectory = root, Timeout = GitTimeout, MaxOutputBytes = 1024 * 1024, OutputEncoding = Encoding.UTF8,
                NullStandardInput = true, StandardInput = stdin,
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public async Task<IReadOnlyList<string>?> ChangedFilesAsync(string root, CancellationToken ct)
    {
        // No commit yet: there is nothing to compare with.
        if (await GitAsync(root, ["rev-parse", "--verify", "-q", "HEAD"], null, ct).ConfigureAwait(false) is not { ExitCode: 0, TimedOut: false }) return null;
        var r = await GitAsync(root, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames"], null, ct).ConfigureAwait(false);
        if (r is not { ExitCode: 0, TimedOut: false, Truncated: false } ok) return null;
        return ok.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Length > 3).Select(l => l[3..]).ToList();
    }

    public async Task<bool> AllIgnoredAsync(string root, IReadOnlyList<string> relative, CancellationToken ct)
    {
        if (relative.Count == 0) return false;
        var r = await GitAsync(root, ["check-ignore", "-z", "--stdin"], string.Join('\0', relative) + "\0", ct).ConfigureAwait(false);
        if (r is not { ExitCode: 0, TimedOut: false, Truncated: false } ok) return false;
        var ignored = ok.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return relative.All(ignored.Contains);
    }

    public string? ReadSmall(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info is { Exists: true, Length: <= MaxSmall } ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool? HoldsSecrets(string folder, bool hidden = true)
    {
        try
        {
            var seen = 0;
            var queue = new Stack<string>([folder]);
            while (queue.TryPop(out var dir))
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (++seen > MaxEntries) return null;
                    if (!hidden && entry.Name.StartsWith('.')) continue;
                    if (ReviewPaths.IsSecret(entry.Name)) return true;
                    // Links are not followed by a recursive read; installed packages carry test keys by the hundred.
                    if (entry is DirectoryInfo { LinkTarget: null } d && d.Name != ".git" && !ReviewPaths.IsInstalled(d.Name)) queue.Push(d.FullName);
                }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
