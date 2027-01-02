namespace BeagleTerm.SessionServer.Cleanup;

/// <summary>A process of Claude Code.</summary>
/// <param name="Ids">The threads its command line names, or its session file.</param>
/// <param name="Named">It says which thread it has now. Else each thread of its folder may be it.</param>
internal sealed record ClaudeProcess(int Pid, DateTimeOffset? StartedAt, IReadOnlyCollection<string> Ids, string? Cwd, bool Named);

/// <summary>A process, by when it began: in clock ticks since the computer started, and as the time of day.</summary>
internal sealed record ProcessBirth(long Ticks, long? UtcTicks);

/// <summary>
/// What the processes of this host have open: every file, folder, program and listening socket by its path, every locked file by its inode.
/// A file can be open by another path than the one asked for (a bind mount), so files and folders are known by what they are too.
/// </summary>
/// <param name="opened">The files and folders that are open.</param>
/// <param name="identify">What a path is; null when nothing is there. A test names another.</param>
internal sealed class OpenFiles(IEnumerable<string> paths, IReadOnlySet<ulong> locked, IReadOnlySet<FileIdentity>? opened = null, Func<string, FileIdentity?>? identify = null)
{
    private readonly Func<string, FileIdentity?> _identify = identify ?? (static path => FileFacts.Of(path)?.Identity);
    private readonly string[] _paths = [.. paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public bool IsLocked(ulong inode) => locked.Contains(inode);

    /// <summary>The file or folder itself, by whatever path, or something under this path.</summary>
    public bool Holds(string path) => HoldsPath(path) || IsOpen(path);

    private bool IsOpen(string path)
    {
        if (opened is not { Count: > 0 }) return false;
        try { return _identify(path) is { } it && opened.Contains(it); }
        catch (IOException) { return true; } // it can't be told
    }

    private bool HoldsPath(string path)
    {
        if (Array.BinarySearch(_paths, path, StringComparer.Ordinal) >= 0) return true;
        var at = ~Array.BinarySearch(_paths, path + "/", StringComparer.Ordinal);
        return at < 0 || (at < _paths.Length && _paths[at].StartsWith(path + "/", StringComparison.Ordinal));
    }
}

/// <summary>What the clean-up asks of the host beside its files, so that every decision is tested without one's processes.</summary>
internal interface ICleanupHost
{
    /// <exception cref="IOException">The process table can't be read.</exception>
    OpenFiles Open();
    /// <exception cref="IOException">The process table can't be read.</exception>
    IReadOnlyList<ClaudeProcess> Claudes();
    /// <summary>Null when no such process runs.</summary>
    ProcessBirth? Process(int pid);
    /// <summary>How full the disk of a path is, in percent: by size or by number of files, whichever is more. Null when it does not say.</summary>
    int? FullPercent(string path);
}
