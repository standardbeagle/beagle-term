using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What git said of the files in a worktree that are not committed, and what the worktree was at then.</summary>
/// <param name="Branch">The branch it stood on; null: none.</param>
/// <param name="Head">The commit it stood on; null before the first one.</param>
/// <param name="Open">The files, new ones too, without what only a submodule has (<paramref name="Count"/> counts that). Null: they are too many, or could not be told apart.</param>
/// <param name="Count">How many entries git listed.</param>
/// <param name="Changed">When the last of them was written; null: nobody knows.</param>
/// <param name="At">When git was asked.</param>
internal sealed record FolderFiles(string? Branch, string? Head, IReadOnlyList<FileVersion>? Open, int Count, DateTime? Changed, DateTime At);

/// <summary>
/// The one reader of the files in worktrees that are not committed, for the backlog's watch and the list of branches alike, and what it last read of each
/// folder. Who may go by that is for the caller to say: a file a person changed by hand moves nothing that is looked at here.
/// </summary>
internal sealed class WorktreeFiles(TimeProvider time)
{
    private const int MaxKept = 20_000;
    private readonly ConcurrentDictionary<string, (FolderFiles Files, (DateTime WrittenAt, long Length)? Index)> _last = new(StringComparer.Ordinal);

    /// <summary>What was last read of a folder; null: nothing, or its commit, its branch or its index moved since.</summary>
    /// <param name="branch">The branch it stands on now; null: none.</param>
    /// <param name="head">The commit it stands on now.</param>
    public FolderFiles? Last(string folder, string? branch, string head) =>
        _last.TryGetValue(folder, out var last) && last.Files.Branch == branch && last.Files.Head == head && IndexOf(folder) == last.Index ? last.Files : null;

    /// <summary>What was last read of a folder, whatever became of it since.</summary>
    public FolderFiles? Newest(string folder) => _last.TryGetValue(folder, out var last) ? last.Files : null;

    /// <summary>The files as they are now; null when git can't tell.</summary>
    public async Task<FolderFiles?> ReadAsync(string folder, CancellationToken ct)
    {
        // Before git is asked: what is staged from here on is another index.
        var (at, index) = (time.GetUtcNow().UtcDateTime, IndexOf(folder));
        // Said outright, whatever the user's settings leave out: whoever removes a folder asks here too.
        var r = await RepositoryGit.ReadAsync(folder, ["-c", "diff.ignoreSubmodules=none", "status", "--porcelain=v2", "--branch", "-z", "--no-renames", "--untracked-files=all"], ct).ConfigureAwait(false);
        var files = r is { ExitCode: 0, TimedOut: false, Truncated: false } ? Parse(folder, r.Stdout, at) : null;
        if (_last.Count > MaxKept) _last.Clear();
        if (files is null) _last.TryRemove(folder, out _);
        // Of two that read at once, the one that began later knows more.
        else _last.AddOrUpdate(folder, (files, index), (_, had) => had.Files.At > at ? had : (files, index));
        return files;
    }

    private static FolderFiles Parse(string folder, string status, DateTime at)
    {
        const string Oid = "# branch.oid ", Name = "# branch.head ";
        string? head = null, branch = null;
        var (count, told) = (0, true);
        DateTime? changed = null;
        Dictionary<string, FileVersion> files = new(StringComparer.Ordinal);
        foreach (var line in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(Oid, StringComparison.Ordinal)) head = line[Oid.Length..] is var oid && oid != "(initial)" ? oid : null;
            if (line.StartsWith(Name, StringComparison.Ordinal)) branch = line[Name.Length..] is var name && name != "(detached)" ? name : null;
            if (line[0] == '#') continue;
            count++;
            // The path is the last of a fixed number of fields, and may hold blanks itself.
            var fields = line[0] switch { '?' => 2, '1' => 9, 'u' => 11, _ => 0 };
            if (fields == 0 || line.Split(' ', fields) is not { } parts || parts.Length != fields)
            {
                told = false;
                continue;
            }
            if (count <= RepositoryGit.MaxPaths && WrittenAt(Path.Combine(folder, parts[^1])) is { } written && !(written <= changed)) changed = written;
            // Files a submodule does not know are its own matter, as for git diff.
            if (parts is ["1", ".M", "S..U", ..]) continue;
            // One that was only taken out of the index is named twice, last as the new file that it is in the folder.
            files[parts[^1]] = new(parts[^1], line[0] switch { '?' => FileVersion.InFolder, '1' => VersionOf(parts), _ => FileVersion.Untold });
        }
        return new(branch, head, !told || files.Count > RepositoryGit.MaxPaths ? null : [.. files.Values], count, changed, at);

        // "1 XY submodule mode-in-HEAD mode-in-index mode-in-folder content-in-HEAD content-in-index path"; Y is a dot where the folder has what the index has.
        static string VersionOf(string[] parts) => parts switch
        {
            [_, _, not "N...", ..] => FileVersion.Untold,
            [_, _, _, _, _, "000000", _, var content, _] => "000000 " + new string('0', content.Length),
            [_, [_, '.'], _, _, var mode, _, _, var content, _] => mode + " " + content,
            [_, _, _, _, _, "100644" or "100755", ..] => FileVersion.InFolder,
            _ => FileVersion.Untold,
        };
    }

    private static DateTime? WrittenAt(string file)
    {
        try { return new FileInfo(file) is { Exists: true } info ? info.LastWriteTimeUtc : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>When a worktree's index was last written, and its size; null: it has none, or that can't be read.</summary>
    private static (DateTime WrittenAt, long Length)? IndexOf(string folder)
    {
        try
        {
            return RepoIdentityResolver.Locate(folder) is { GitDir: { } own } && new FileInfo(Path.Combine(own, "index")) is { Exists: true } index ? (index.LastWriteTimeUtc, index.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
