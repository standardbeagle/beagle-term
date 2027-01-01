using System.IO.Enumeration;
using BeagleTerm.Lifetimes;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>A step of a handler that did not work, in words for a person.</summary>
internal sealed class JobOutputException(string problem, Exception? why = null) : IOException(problem, why);

/// <summary>
/// What a job has written: what its handler wants kept goes to its result, all else is removed. Done again after any break, each step
/// finds what the one before it left: a file that was to be kept is removed nowhere before it is in the result.
/// </summary>
internal sealed class JobOutput(JobRecord job, string kept, string temporary)
{
    internal const long MostKept = 10 * 1024 * 1024;
    /// <summary>A log that is too large keeps its end, which says what went wrong.</summary>
    internal const int LogEnd = 1024 * 1024;
    internal const string ScreenName = "screen.txt";

    /// <summary>In the order in which they are kept while there is room.</summary>
    private static readonly string[][] ForRepair = [["core", "core.*", "coredump*", "*.dmp", "*.mdmp", "hs_err*", "*.stackdump"], ["*.trx", "junit*.xml"], ["*.log"]];

    private static readonly EnumerationOptions Below = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
    private static readonly EnumerationOptions Here = new() { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    private sealed record Wanted(FileInfo File, string Name, int Rank, bool Moves);

    /// <summary>What is left of the paths it said are to go. One that is gone is not its any more: somebody else may make it anew.</summary>
    public IReadOnlyList<string> ToRemove { get; private set; } = job.Output.Remove;

    /// <summary>Copies get their name once they are whole, so what has one is never half a file.</summary>
    private readonly string _part = Path.Combine(Path.GetDirectoryName(kept)!, "part");

    /// <summary>Test seam: the copy itself.</summary>
    internal Action<string, string> Copy { get; init; } = static (from, to) => File.Copy(from, to);

    private static bool IsFull(Exception ex) => (ex.HResult & 0xFFFF) is var code && (OperatingSystem.IsWindows() ? code is 0x70 or 0x27 : code is 28 or 69 or 122);

    public void KeepScreen(EndingHandler handler, string? screen)
    {
        if (!handler.ForRepair || screen is not { Length: > 0 }) return;
        JobStore.MakeFolder(kept);
        BeagleTerm.Utilities.OwnerOnlyFile.ReplaceAllText(Path.Combine(kept, ScreenName), screen);
    }

    /// <param name="screen">The end of its screen, when it is still in memory.</param>
    /// <returns>What is kept, and how many files were too large for it.</returns>
    /// <exception cref="JobOutputException"/>
    public (IReadOnlyList<KeptFile> Kept, int LeftOut) Settle(EndingHandler handler, string? screen)
    {
        var wanted = Find(handler);
        // Room first: on a full disk nothing could be kept otherwise.
        var moves = wanted.Where(w => w.Moves).Select(w => w.File.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var file in FilesInItsFolder())
            if (!moves.Contains(file.FullName)) TryDelete(file);

        var leftOut = 0;
        try { KeepScreen(handler, screen); }
        catch (IOException ex) when (IsFull(ex)) { leftOut++; }

        var room = MostKept - KeptNow().Sum(k => k.Bytes);
        foreach (var file in wanted.OrderBy(w => w.Rank).ThenByDescending(w => w.File.LastWriteTimeUtc))
        {
            if (File.Exists(Path.Combine(kept, file.Name))) continue; // by an earlier try, and it is in the sum above
            var taken = Keep(file, room);
            if (taken is { } bytes) room -= bytes;
            else leftOut++;
        }

        TryDelete(new FileInfo(_part));
        RemoveRest();
        return (KeptNow(), leftOut);
    }

    /// <summary>Removes its folder, and what it wrote elsewhere and said is to go.</summary>
    /// <exception cref="JobOutputException"/>
    public void RemoveRest()
    {
        ToRemove = [.. ToRemove.Where(p => !Remove(p))];
        var left = ToRemove.Append(TempFolder.Delete(job.Folder) ? null : job.Folder).OfType<string>().ToList();
        if (left.Count > 0) throw new JobOutputException($"{string.Join(", ", left.Select(p => $"'{p}'"))} could not be removed: a program still uses it, or it may not be removed");
    }

    private bool Remove(string path)
    {
        if (!JobDeclaration.MayRemove(path, job.Cwd, temporary)) return !Path.Exists(path);
        if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null) return TempFolder.Delete(path);
        return TryDelete(new FileInfo(path));
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            if (OperatingSystem.IsWindows() && file is { Exists: true, LinkTarget: null, IsReadOnly: true }) file.IsReadOnly = false;
            File.Delete(file.FullName); // a link goes, not what it leads to
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private List<Wanted> Find(EndingHandler handler)
    {
        var found = new Dictionary<string, Wanted>(StringComparer.Ordinal);
        void Add(FileInfo file, string root, string under, int rank, bool moves)
        {
            // An empty one says nothing, and a pipe or a socket, which has no length either, would hold up its reader for good.
            if (file.Length > 0) found.TryAdd(file.FullName, new(file, Path.Combine(under, Path.GetRelativePath(root, file.FullName)), rank, moves));
        }

        if (handler.Declared)
            foreach (var pattern in job.Output.Keep)
            {
                if (!IsLink(job.Folder)) foreach (var file in Matching(job.Folder, pattern)) Add(file, job.Folder, "tmp", 0, moves: true);
                // What was there before it started is not its output.
                foreach (var file in Matching(job.Cwd, pattern))
                    if (file.LastWriteTimeUtc >= job.StartedAt.UtcDateTime.AddSeconds(-2)) Add(file, job.Cwd, "cwd", 0, moves: false);
            }
        if (handler.ForRepair)
            foreach (var file in FilesInItsFolder())
                if (Array.FindIndex(ForRepair, kind => kind.Any(k => FileSystemName.MatchesSimpleExpression(k, file.Name, ignoreCase: true))) is var rank and >= 0)
                    Add(file, job.Folder, "tmp", rank + 1, moves: true);
        return [.. found.Values];
    }

    /// <summary>It may have put a link in the place of its folder, to a disk with more room. What that leads to is not ours: only the link goes.</summary>
    private List<FileInfo> FilesInItsFolder() => IsLink(job.Folder) ? [] : FilesIn(job.Folder);

    private static bool IsLink(string folder) => new DirectoryInfo(folder) is { Exists: true } at && at.Attributes.HasFlag(FileAttributes.ReparsePoint) || new FileInfo(folder).LinkTarget is not null;

    private static List<FileInfo> FilesIn(string folder) => List(folder, "*", Below);

    private static List<FileInfo> Matching(string root, string pattern)
    {
        var folder = Path.GetDirectoryName(pattern) ?? "";
        for (var (at, parts) = (root, folder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).AsEnumerable()); parts.Any(); parts = parts.Skip(1))
        {
            at = Path.Combine(at, parts.First());
            if (new DirectoryInfo(at).LinkTarget is not null) return []; // it would lead out of the root
        }
        return List(Path.Combine(root, folder), Path.GetFileName(pattern), Here);
    }

    private static List<FileInfo> List(string folder, string pattern, EnumerationOptions options)
    {
        try { return [.. new DirectoryInfo(folder).EnumerateFiles(pattern, options)]; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new JobOutputException($"'{folder}' could not be read", ex); }
    }

    /// <summary>The bytes it took, or null when it is too large for the room there is.</summary>
    private long? Keep(Wanted wanted, long room)
    {
        var target = Path.Combine(kept, wanted.Name);
        try
        {
            var bytes = wanted.File.Length;
            var end = bytes > room && room > 0 && wanted.File.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase);
            if (bytes > room && !end) return null;
            JobStore.MakeFolder(kept);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            TryDelete(new FileInfo(_part));
            if (end) bytes = CopyEnd(wanted.File, _part, Math.Min(room, LogEnd));
            else Copy(wanted.File.FullName, _part);
            File.Move(_part, target, overwrite: true);
            if (wanted.Moves) TryDelete(wanted.File);
            return bytes;
        }
        catch (FileNotFoundException) { return 0; } // gone since it was listed
        catch (IOException ex) when (IsFull(ex))
        {
            // Its folder has to go above all, so what the disk does not take is left out. In place of a copy, a new name needs no room.
            TryDelete(new FileInfo(_part));
            if (!wanted.Moves || wanted.File.Length > room) return null;
            try { File.Move(wanted.File.FullName, target, overwrite: true); return new FileInfo(target).Length; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { TryDelete(new FileInfo(target)); return null; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new JobOutputException($"'{wanted.Name}' could not be kept", ex); }
    }

    private static long CopyEnd(FileInfo file, string target, long length)
    {
        using var from = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        from.Seek(-Math.Min(length, from.Length), SeekOrigin.End);
        using var to = new FileStream(target, FileMode.Create, FileAccess.Write);
        var (buffer, left) = (new byte[64 * 1024], length);
        // No more than was asked for, also while it still grows.
        for (int read; left > 0 && (read = from.Read(buffer, 0, (int)Math.Min(left, buffer.Length))) > 0; left -= read) to.Write(buffer, 0, read);
        return length - left;
    }

    private List<KeptFile> KeptNow() =>
        [.. FilesIn(kept).Select(f => new KeptFile(Path.GetRelativePath(kept, f.FullName).Replace('\\', '/'), f.Length)).OrderBy(f => f.Name, StringComparer.Ordinal)];
}
