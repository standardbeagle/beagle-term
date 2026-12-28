namespace BeagleTerm.PowerShell.Git;

/// <summary>One commit of the result of a draft, ready to be tested.</summary>
/// <param name="Hash">A new one's is that of the copy in the folder: Apply makes commits of its own, with other hashes.</param>
/// <param name="Tree">Its files. What a test says is true of these, whatever the commit is called.</param>
/// <param name="From">The commits of the branch it is made of.</param>
internal sealed record HistoryTestCommit(string Hash, string Tree, string Subject, IReadOnlyList<string> From);

/// <summary>
/// The folder the commits of a draft are tested in, one after the other: a repository of its own, so that neither git nor a
/// test writes into the user's. It reads the user's objects and has none of their hooks, remotes or branches.
///
/// <para>
/// The draft's own commits are beside it (<see cref="Objects"/>) and only read from there, because a <c>git gc</c> in a test
/// removes every commit of its repository that no branch has, also those still to be tested.
/// </para>
/// <para>
/// Ignored files stay from one commit to the next, as in <c>git rebase --exec</c>: packages and build output.
/// </para>
/// </summary>
internal sealed class GitHistoryTestFolder : GitServiceBase
{
    /// <summary>The settings of the user's repository that decide which bytes a file has on disk.</summary>
    private static readonly string[] KeptSettings =
        ["core.autocrlf", "core.eol", "core.symlinks", "core.filemode", "core.ignorecase", "core.longpaths", "core.precomposeunicode"];

    private readonly string _root;

    /// <param name="root">Belongs to this run alone. Everything here is below it.</param>
    public GitHistoryTestFolder(string root) => _root = root;

    /// <summary>Where the files are: the working folder of a test.</summary>
    public string Files => Path.Combine(_root, "files");
    private string NoHooks => Path.Combine(_root, "no-hooks").Replace('\\', '/');
    private string Objects => Path.Combine(_root, "objects");

    /// <summary>
    /// Makes the folder and the commits, oldest first. Null when git could not. Called while the objects of
    /// <paramref name="result"/> still exist.
    /// </summary>
    public async Task<IReadOnlyList<HistoryTestCommit>?> PrepareAsync(string cwd, HistoryResult result, CancellationToken ct)
    {
        if (await Line(cwd, ct, "rev-parse", "--show-object-format").ConfigureAwait(false) is not { } format
            || await Line(cwd, ct, "rev-parse", "--path-format=absolute", "--git-path", "objects").ConfigureAwait(false) is not { } theirs
            || await Line(cwd, ct, "rev-parse", "--path-format=absolute", "--git-path", "shallow").ConfigureAwait(false) is not { } shallow)
            return null;
        // From the run before only the files stay: its git can be in any state a test left it in.
        Delete(Path.Combine(Files, ".git"));
        Delete(Objects);
        Directory.CreateDirectory(Files);
        CopyFolder(result.Objects, Objects);

        var commits = new List<HistoryTestCommit>(result.Kept);
        var tip = result.Parent;
        foreach (var commit in result.Commits)
        {
            var made = await RunGitAsync(
                ["-c", "i18n.commitEncoding=UTF-8", "commit-tree", "--no-gpg-sign", "-p", tip, "-F", "-", commit.Tree], cwd, commit.Message + "\n",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["GIT_OBJECT_DIRECTORY"] = Objects,
                    ["GIT_AUTHOR_NAME"] = commit.Author, ["GIT_AUTHOR_EMAIL"] = commit.Email, ["GIT_AUTHOR_DATE"] = "@" + commit.Date,
                }, ct).ConfigureAwait(false);
            if (made.ExitCode != 0 || made.Stdout.Trim() is not { Length: > 0 } hash) return null;
            tip = hash;
            commits.Add(new(hash, commit.Tree, commit.Message.Split('\n')[0], commit.From));
        }

        // Without a template there are no hooks, also none the user has for new repositories.
        if (!await Did(Files, ct, "init", "-q", "--template=", "--object-format=" + format).ConfigureAwait(false)) return null;
        var git = Path.Combine(Files, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects", "info"));
        // The user's own too, which the first one names already: git-lfs finds the files of a repository beside the objects named here.
        await File.WriteAllTextAsync(Path.Combine(git, "objects", "info", "alternates"), $"{Objects}\n{theirs}\n".Replace('\\', '/'), ct).ConfigureAwait(false);
        if (File.Exists(shallow)) File.Copy(shallow, Path.Combine(git, "shallow"));
        foreach (var name in KeptSettings)
            if (await Line(cwd, ct, "config", "--get", name).ConfigureAwait(false) is { } value
                && !await Did(Files, ct, "config", name, value).ConfigureAwait(false)) return null;
        // What turns the stored form of a file into the one on disk. Without it a test would judge other files than the user has.
        var filters = await RunGitAsync(["config", "-z", "--get-regexp", @"^filter\."], cwd, ct).ConfigureAwait(false);
        foreach (var filter in filters.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Split('\n', 2)).Where(f => f.Length == 2))
            if (!await Did(Files, ct, "config", filter[0], filter[1]).ConfigureAwait(false)) return null;
        // A file that LFS does not have here stays the short text that stands for it.
        if (!await Did(Files, ct, "config", "lfs.skipdownloaderrors", "true").ConfigureAwait(false)) return null;
        if (OperatingSystem.IsWindows() && !await Did(Files, ct, "config", "core.longpaths", "true").ConfigureAwait(false)) return null;
        // The user's own hooks for all repositories are not for this one either.
        return await Did(Files, ct, "config", "core.hooksPath", NoHooks).ConfigureAwait(false) ? commits : null;
    }

    /// <summary>
    /// Puts the files of <paramref name="commit"/> there, whatever the test before it left. Ignored files stay. Null when they are there,
    /// else what git said.
    /// </summary>
    public async Task<string?> CheckOutAsync(HistoryTestCommit commit, CancellationToken ct)
    {
        // Installing packages can switch on hooks here, and those are the project's.
        var noHooks = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "core.hooksPath", ["GIT_CONFIG_VALUE_0"] = NoHooks,
        };
        // Clean with two f: also repositories that a test made in there.
        foreach (var args in new string[][] { ["checkout", "-q", "--force", "--detach", commit.Hash], ["clean", "-q", "-ffd"] })
            if (await RunGitAsync(args, Files, noHooks, ct).ConfigureAwait(false) is { ExitCode: not 0 } failed)
                return failed.Stderr.Trim() is { Length: > 0 } said ? said : $"git {args[0]} ended with {failed.ExitCode}";
        return null;
    }

    /// <summary>Removes a folder with what is read-only in it: git's files on Windows, elsewhere folders such as Go's packages.</summary>
    public static void Delete(string folder)
    {
        if (!Directory.Exists(folder)) return;
        // Not into links: what a test linked to is not ours.
        var own = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(folder, "*", own)) File.SetAttributes(file, FileAttributes.Normal);
        else
            foreach (var inner in Directory.EnumerateDirectories(folder, "*", own)) File.SetUnixFileMode(inner, File.GetUnixFileMode(inner) | UnixFileMode.UserWrite);
        Directory.Delete(folder, recursive: true);
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    private async Task<bool> Did(string cwd, CancellationToken ct, params string[] args) =>
        (await RunGitAsync(args, cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<string?> Line(string cwd, CancellationToken ct, params string[] args) =>
        await RunGitAsync(args, cwd, ct).ConfigureAwait(false) is { ExitCode: 0 } r && r.Stdout.Trim() is { Length: > 0 } line ? line : null;
}
