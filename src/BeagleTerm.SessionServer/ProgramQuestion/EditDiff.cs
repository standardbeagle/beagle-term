using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>
/// The other side of a <c>view: diff</c> offer (docs/protocols/program-edit.md, <c>edit.open</c>): a second path on
/// this host, read through the same checked open as the file itself (<see cref="EditFiles.Open"/>), or a Git revision
/// of the file, read with <c>git show &lt;rev&gt;:./&lt;name&gt;</c> in the repository that contains it — no hooks, no
/// optional locks, no fsmonitor, no prompt, so reading it changes nothing in the repository.
///
/// <para>Nothing here is read when the offer is made (the spec: nothing is read until the user acts); the window asks
/// for both sides when the user opens the offer (<c>post.roundDiff</c>).</para>
/// </summary>
internal static class EditDiff
{
    internal const int MaxRevisionChars = 200;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);

    private static readonly Lazy<bool> s_gitAvailable = new(() => FindGit() is not null);

    /// <summary>Whether this host can read Git revisions (<c>hello</c>'s <c>diffAgainst</c> lists <c>git</c> only then).</summary>
    internal static bool GitAvailable => s_gitAvailable.Value;

    /// <summary>
    /// A revision the window may hand to <c>git show</c> as <c>&lt;rev&gt;:./&lt;name&gt;</c>: one revision name
    /// (<c>HEAD</c>, <c>HEAD~2</c>, <c>main</c>, <c>v1.0^</c>, <c>@{u}</c>, a hash) — never an option (a leading
    /// <c>-</c>), a range (<c>..</c>), or a path of its own (<c>:</c>, which would name another file than the offer's).
    /// </summary>
    internal static bool IsRevision(string? rev)
    {
        if (rev is not { Length: > 0 and <= MaxRevisionChars } || rev[0] == '-' || rev.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var c in rev)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '~' or '^' or '@' or '{' or '}' or '-'))
                return false;
        return true;
    }

    /// <summary>One side of the diff: its label, and its text — null when it does not exist there (added at that revision).</summary>
    internal sealed record Side(string Label, string? Content);

    /// <summary>Reads the revision's copy of <paramref name="resolvedPath"/>. Null with <paramref name="error"/> when it cannot.</summary>
    internal static async Task<(Side? Side, PqError? Error)> AtRevisionAsync(string resolvedPath, string rev, CancellationToken ct)
    {
        if (!IsRevision(rev)) return (null, PqError.Bad("against.git is one revision name"));
        if (FindGit() is not { } git) return (null, new PqError(PqError.Unavailable, "Git is not available on this host"));
        var dir = Path.GetDirectoryName(resolvedPath)!;
        var name = Path.GetFileName(resolvedPath);
        var env = new Dictionary<string, string>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_OPTIONAL_LOCKS"] = "0",
            ["GIT_PAGER"] = "cat",
            ["LC_ALL"] = "C",
        };
        // Does the revision exist at all? A bad name is the program's mistake; a file absent at a good one is "added".
        var verify = await RunAsync(git, dir, ["rev-parse", "--verify", "--quiet", "--end-of-options", rev + "^{commit}"], env, ct);
        if (verify.TimedOut) return (null, new PqError(PqError.Unavailable, "Git did not answer in time"));
        if (verify.ExitCode != 0) return (null, new PqError(PqError.NotFound, "No such revision in the file's repository"));
        var show = await RunAsync(git, dir, ["show", "--no-textconv", "--end-of-options", $"{rev}:./{name}"], env, ct);
        if (show.TimedOut) return (null, new PqError(PqError.Unavailable, "Git did not answer in time"));
        if (show.ExitCode != 0) return (new Side($"{name} @ {rev}", null), null);
        if (show.Truncated) return (null, PqError.Large($"That revision of the file is larger than {EditFiles.MaxEditBytes} bytes"));
        var bytes = Encoding.Latin1.GetBytes(show.Stdout);
        if (!EditFiles.IsText(bytes)) return (null, new PqError(PqError.Binary, "That revision of the file is not UTF-8 text"));
        return (new Side($"{name} @ {rev}", Encoding.UTF8.GetString(bytes)), null);
    }

    /// <summary>Reads a file side through the checked open: the offer's file, or an <c>against.path</c>.</summary>
    internal static Side? File(string path, out PqError? error)
    {
        var opened = EditFiles.Open(path, read: true, out error);
        return opened is null ? null : new Side(opened.ResolvedPath, Encoding.UTF8.GetString(opened.Bytes!));
    }

    private static Task<ProcessRunner.BoundedResult> RunAsync(
        string git, string dir, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        // Config that could run something or touch the repository on a read is switched off on the command line,
        // which outranks every config file the repository could carry.
        var all = new List<string>
        {
            "-C", dir, "--no-optional-locks",
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=/dev/null", "-c", "core.untrackedCache=false",
        };
        all.AddRange(args);
        return ProcessRunner.RunCappedAsync(git, all, ct, new ProcessRunner.Options
        {
            Timeout = GitTimeout,
            // Latin-1 keeps every byte as one char, so the text check sees the real bytes.
            OutputEncoding = Encoding.Latin1,
            MaxOutputBytes = EditFiles.MaxEditBytes + 1,
            Environment = env,
            NullStandardInput = true,
        });
    }

    private static string? FindGit()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "git.exe" } : new[] { "git" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, n);
                    if (System.IO.File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        return null;
    }
}
