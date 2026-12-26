namespace BeagleTerm.SessionServer;

/// <summary>
/// One small file with choices the user made (which projects are trusted, an agent's permission level): written whole, staged, flushed
/// and renamed over the old one, so a crash leaves the old choices or the new ones. Its store holds the choices and they apply at once;
/// a write that fails is made again in the background by <see cref="UnsavedChoices"/>, with the choices as they are then.
/// </summary>
internal sealed class ChoiceFile
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Func<byte[]> _content;
    private readonly UnsavedChoices _all;
    private readonly DiskSpaceGuard? _space;
    private volatile string? _problem;

    /// <param name="path">Null keeps the choices in memory only (tests).</param>
    /// <param name="what">What is in it, as the user is told: "which projects you trust".</param>
    /// <param name="content">The choices as they are now. Called while the file is being written, so never save while holding a lock it takes.</param>
    public ChoiceFile(string? path, string what, Func<byte[]> content, UnsavedChoices? all)
    {
        _path = path;
        What = what;
        _content = content;
        _all = all ?? new UnsavedChoices();
        if (path is null) return;
        _space = new DiskSpaceGuard(path, DiskSpaceGuard.FloorFromEnvironment(), $"writes of {Path.GetFileName(path)}");
        _all.Add(this);
    }

    public string What { get; }

    /// <summary>Why the file is not what the store holds, in words for the user; null when it is.</summary>
    public string? Problem => _problem;

    /// <summary>Writes the choices. False when that failed: it is tried again until it is done.</summary>
    public bool Save()
    {
        if (_path is null) return true;
        var saved = Write();
        _all.Wrote(saved);
        return saved;
    }

    /// <summary>One try, of one caller at a time: whoever comes last writes what the store holds then.</summary>
    internal bool Write()
    {
        lock (_gate)
        {
            // Inside the lock: once the next daemon may read the file, no write is under way (IsIdleWithin) and none begins.
            if (_all.FilesAreAnothers()) return Failed("another session server has taken this one's place", null);
            if (_all.IsHeld) return Failed("BeagleTerm is being updated", null);
            // Its own name: a server that has not noticed yet that another took its place must not cut that one's file short.
            var tmp = $"{_path}.{Environment.ProcessId}.tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                if (!_space!.HasRoom(out _)) return Failed("the disk is almost full", null);
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(_content());
                    fs.Flush(flushToDisk: true);
                }
                SharedFile.Replace(tmp, _path!);
                if (_problem is not null) ServerLog.Log($"choices: {_path} is saved again");
                _problem = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
                return Failed(ChatQueueService.ProblemOf(ex), ex);
            }
        }
    }

    private bool Failed(string problem, Exception? ex)
    {
        if (_problem != problem) ServerLog.Log($"choices: {_path} could not be written ({ex?.GetType().Name ?? problem}); not saved");
        _problem = problem;
        return false;
    }

    /// <summary>Whether no write is under way, or the one that was has ended within <paramref name="wait"/>.</summary>
    internal bool IsIdleWithin(TimeSpan wait)
    {
        if (!Monitor.TryEnter(_gate, wait)) return false;
        Monitor.Exit(_gate);
        return true;
    }
}
