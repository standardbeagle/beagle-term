namespace BeagleTerm.Utilities;

/// <summary>
/// The files a git that downloads writes to before they have their name (<c>objects/pack/tmp_pack_*</c>). Git leaves them there
/// however it ends before the download does: killed, asked to stop, or cut off by the remote. Nothing goes on with them, and only
/// <c>git gc</c> takes them away, after two weeks. So whoever ends a download removes what it left, and nobody else's.
/// <para>That nobody has a file open does not say that nobody wants it: a git that packs (<c>gc</c>, <c>repack</c>) closes its pack before it writes
/// the index, and both before they have their names. So nothing is removed beside a new index or while a clean-up runs, and the small index files
/// never are. What is left then goes once it is old (<see cref="RemoveOld"/>).</para>
/// </summary>
public sealed class GitTempPacks
{
    private const string Pack = "tmp_pack_*";
    /// <summary>How long after git's end its file may still be open (a killed process lets go of it a moment later), and how long another git takes at most from
    /// closing a pack it downloaded to naming it, or from closing one it made to beginning the index.</summary>
    private static readonly TimeSpan LetGo = TimeSpan.FromSeconds(3), Naming = TimeSpan.FromMilliseconds(500);
    /// <summary>Git itself takes a lock of its clean-up for a dead one's after this long.</summary>
    private static readonly TimeSpan LockAge = TimeSpan.FromHours(12);

    private readonly string _gitDir, _folder;
    private readonly HashSet<string> _before;

    private GitTempPacks(string gitDir) => (_gitDir, _folder, _before) = (gitDir, FolderOf(gitDir), [.. Files(FolderOf(gitDir), "tmp_*")]);

    /// <summary>Notes what is there, before a download begins.</summary>
    /// <param name="gitDir">The git folder all worktrees of the repository share.</param>
    public static GitTempPacks Before(string gitDir) => new(gitDir);

    private List<string> New(string names) => Files(_folder, names).Where(f => !_before.Contains(f)).ToList();

    private bool AnotherPacks() => New("tmp_idx_*").Count > 0 || New("tmp_rev_*").Count > 0
        || new[] { Path.Combine(_gitDir, "gc.pid"), Path.Combine(_gitDir, "objects", "maintenance.lock") }.Any(f => File.GetLastWriteTimeUtc(f) > DateTime.UtcNow - LockAge);

    /// <summary>Removes the packs that came since and nobody has open, once the download has ended without its pack. Returns what that freed.</summary>
    public async Task<(int Files, long Bytes)> RemoveNewAsync()
    {
        // What comes from here on is another git's.
        var left = New(Pack);
        var (files, bytes) = (0, 0L);
        for (var until = Environment.TickCount64 + (long)LetGo.TotalMilliseconds; left.Count > 0 && Environment.TickCount64 < until;)
        {
            await Task.Delay(Naming).ConfigureAwait(false);
            if (AnotherPacks()) break;
            var (gone, freed) = RemoveUnheld(left);
            (files, bytes) = (files + gone, bytes + freed);
            left.RemoveAll(f => !File.Exists(f));
        }
        return (files, bytes);
    }

    /// <summary>Removes the packs nobody has written to for <paramref name="age"/> and nobody has open. Returns what that freed.</summary>
    public static (int Files, long Bytes) RemoveOld(string gitDir, TimeSpan age)
    {
        var before = DateTime.UtcNow - age;
        return RemoveUnheld([.. Files(FolderOf(gitDir), Pack).Where(f => File.GetLastWriteTimeUtc(f) is var at && at < before && at.Year > 1601)]);
    }

    private static string FolderOf(string gitDir) => Path.Combine(gitDir, "objects", "pack");

    private static List<string> Files(string folder, string names)
    {
        try { return Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, names)] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static (int Files, long Bytes) RemoveUnheld(IReadOnlyList<string> files)
    {
        var (count, bytes) = (0, 0L);
        if (files.Count == 0) return (count, bytes);
        var open = OperatingSystem.IsLinux() ? OpenTempFiles() : null;
        foreach (var file in files)
        {
            try
            {
                var size = new FileInfo(file).Length;
                if (open?.Contains(Path.GetFileName(file)) ?? IsOpen(file)) continue;
                // Git makes them read-only, which on Windows can't be deleted. Elsewhere only its owner may set a file's mode, and what
                // another user has open can't be seen here.
                if (OperatingSystem.IsWindows()) File.SetAttributes(file, FileAttributes.Normal);
                else File.SetUnixFileMode(file, File.GetUnixFileMode(file));
                File.Delete(file);
                (count, bytes) = (count + 1, bytes + size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* gone, in use or somebody else's: it stays */ }
        }
        return (count, bytes);
    }

    /// <summary>The names of git's temporary files that a process of this user has open. Each is made up at random, so the name alone tells which.</summary>
    private static HashSet<string> OpenTempFiles()
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in Directory.EnumerateDirectories("/proc").Where(d => char.IsAsciiDigit(d[^1])))
        {
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(process + "/fd"))
                    if (new FileInfo(fd).LinkTarget is { } target && Path.GetFileName(target) is var name && name.StartsWith("tmp_", StringComparison.Ordinal)) open.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* it ended, or is another user's */ }
        }
        return open;
    }

    private static bool IsOpen(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            // Refused while anybody has it open.
            try { using var alone = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        // macOS. It says nothing, and ends with 1, when nobody has.
        try
        {
            var r = ProcessRunner.RunAsync("/usr/sbin/lsof", ["-w", "-t", "--", file], CancellationToken.None, timeout: TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            return r.ExitCode != 1 || r.Stdout.Length > 0 || r.Stderr.Length > 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException) { return true; }
    }
}
