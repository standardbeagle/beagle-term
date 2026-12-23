namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Finds the files a rebase would destroy without a word. Git refuses to replace an untracked file,
/// but it takes an IGNORED one as worthless: when the new base, or any commit replayed on the way,
/// has something at that path, the file on disk is gone and git still says "Successfully rebased".
/// </summary>
internal sealed class GitOverwriteGuard(
    Func<IReadOnlyList<string>, string, CancellationToken, Task<GitCommandResult>> runGit)
{
    /// <summary>Paths per git call: Windows allows about 32,000 characters on a command line.</summary>
    private const int MaxArgumentChars = 16_000;
    private const int NamedInMessage = 3;

    /// <summary>
    /// Null when a rebase of HEAD onto <paramref name="onto"/> touches no file git does not track;
    /// otherwise the refusal to return in place of running it. What cannot be checked is refused.
    /// </summary>
    public async Task<GitCommandResult?> CheckRebaseAsync(string dir, string onto, CancellationToken ct)
    {
        // "-" is git's name for the branch checked out before; anything else like an option is not a commit.
        var name = onto == "-" ? "@{-1}" : onto;
        if (string.IsNullOrWhiteSpace(name) || name[0] == '-')
            return Refuse("The branch or commit to rebase onto was not found.");
        var resolved = await runGit(["rev-parse", "--verify", "--quiet", name + "^{commit}"], dir, ct).ConfigureAwait(false);
        var target = resolved.Stdout.Trim();
        if (resolved.ExitCode != 0 || target.Length == 0)
            return Refuse("The branch or commit to rebase onto was not found.");

        var top = await runGit(["rev-parse", "--show-toplevel"], dir, ct).ConfigureAwait(false);
        var root = top.Stdout.TrimEnd('\r', '\n');
        if (top.ExitCode != 0 || root.Length == 0) return CouldNotCheck();

        // Everything the new base has and HEAD does not, plus every path any replayed commit adds:
        // one that a later commit removes again is written to disk all the same.
        var added = await runGit(
            ["diff", "--name-only", "--no-renames", "--no-relative", "--diff-filter=A", "-z", "HEAD", target, "--"],
            root, ct).ConfigureAwait(false);
        var replayed = await runGit(
            ["log", "--format=", "--no-show-signature", "--name-only", "--no-renames", "--no-relative",
             "--diff-filter=A", "-z", target + "..HEAD", "--"],
            root, ct).ConfigureAwait(false);
        if (!Complete(added) || !Complete(replayed)) return CouldNotCheck();

        var (files, folders) = OnDisk(root, SplitNames(added.Stdout).Concat(SplitNames(replayed.Stdout)), ct);
        if (files.Count == 0 && folders.Count == 0) return null;

        var config = await runGit(["config", "--type=bool", "--get", "core.ignorecase"], root, ct).ConfigureAwait(false);
        var ignoreCase = config.Stdout.Trim() == "true";
        var inTheWay = new SortedSet<string>(StringComparer.Ordinal);

        var tracked = new HashSet<string>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var batch in Batches(files, ignoreCase))
        {
            var listed = await runGit(["ls-files", "-z", "--", .. batch], root, ct).ConfigureAwait(false);
            if (!Complete(listed)) return CouldNotCheck();
            tracked.UnionWith(SplitNames(listed.Stdout));
        }
        inTheWay.UnionWith(files.Where(file => !tracked.Contains(file)));

        // A file is about to take a folder's place, and git removes what the folder holds.
        foreach (var batch in Batches(folders, ignoreCase))
        {
            var listed = await runGit(["ls-files", "--others", "-z", "--", .. batch], root, ct).ConfigureAwait(false);
            if (!Complete(listed)) return CouldNotCheck();
            // A trailing slash is a repository of its own, such as a submodule's left-over folder. Git keeps it.
            inTheWay.UnionWith(SplitNames(listed.Stdout).Where(file => !file.EndsWith('/')));
        }

        return inTheWay.Count == 0 ? null : Refuse(Describe(inTheWay));
    }

    private static bool Complete(GitCommandResult result) => result is { ExitCode: 0, StdoutTruncated: false };

    private static IEnumerable<string> SplitNames(string output)
        => output.Split('\0').Select(name => name.TrimStart('\n')).Where(name => name.Length > 0);

    /// <summary>
    /// What is on disk where these paths will be written: a file or link at the path, or at one of
    /// the folders above it, or a folder where a file will go. Links are never followed.
    /// </summary>
    private static (SortedSet<string> Files, SortedSet<string> Folders) OnDisk(
        string root, IEnumerable<string> paths, CancellationToken ct)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, FileAttributes?>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            for (var end = path.IndexOf('/'); ; end = path.IndexOf('/', end + 1))
            {
                var part = end < 0 ? path : path[..end];
                if (!seen.TryGetValue(part, out var attributes))
                    seen[part] = attributes = AttributesOf(Path.Combine(root, part));
                if (attributes is null) break;
                if (!attributes.Value.HasFlag(FileAttributes.Directory) || attributes.Value.HasFlag(FileAttributes.ReparsePoint))
                {
                    files.Add(part);
                    break;
                }
                if (end >= 0) continue;
                folders.Add(part);
                break;
            }
        }
        return (files, folders);
    }

    private static FileAttributes? AttributesOf(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static IEnumerable<IReadOnlyList<string>> Batches(IEnumerable<string> paths, bool ignoreCase)
    {
        var magic = ignoreCase ? ":(literal,icase)" : ":(literal)";
        var batch = new List<string>();
        var length = 0;
        foreach (var path in paths)
        {
            if (batch.Count > 0 && length + path.Length > MaxArgumentChars)
            {
                yield return batch;
                batch = [];
                length = 0;
            }
            batch.Add(magic + path);
            length += magic.Length + path.Length + 3;
        }
        if (batch.Count > 0) yield return batch;
    }

    private static string Describe(SortedSet<string> files)
    {
        var names = string.Join(", ", files.Take(NamedInMessage).Select(Printable));
        var more = files.Count > NamedInMessage ? $" and {files.Count - NamedInMessage} more" : "";
        return files.Count == 1
            ? $"{names} is a file of yours that git does not track, and the rebase would overwrite it. "
              + "No file was changed. Move or rename it, then try again."
            : $"{files.Count} files of yours that git does not track would be overwritten by the rebase: {names}{more}. "
              + "No file was changed. Move or rename them, then try again.";
    }

    private static string Printable(string path) => string.Concat(path.Select(c => char.IsControl(c) ? '?' : c));

    private static GitCommandResult CouldNotCheck() => Refuse(
        "BeagleTerm could not check whether the rebase would overwrite files of yours that git does not track, so it did not start. "
        + "No file was changed.");

    private static GitCommandResult Refuse(string message)
        => new() { ExitCode = 1, Stdout = string.Empty, Stderr = message, PublicError = message };
}
