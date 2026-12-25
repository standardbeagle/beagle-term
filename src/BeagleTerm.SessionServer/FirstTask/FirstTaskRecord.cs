using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.FirstTask;

/// <summary>
/// Whether the first task has happened on this host: a command the person started has finished without an error, or
/// a terminal they started has ended (any exit code). The one owner of that fact, and of what waits for it (the usage-statistics question). It happens once and stays: kept in a
/// file, so a restart does not make someone new again. A file that cannot be read or written is no reason to hold the
/// person up: the fact is then this daemon's until the next task says it again.
/// </summary>
internal sealed class FirstTaskRecord
{
    private readonly string? _path;
    private readonly object _writing = new();
    private int _happened;

    /// <summary>Called once, when it happens; its owner sets it. Never under a lock, and off the thread that told it.</summary>
    public Action? JustHappened { get; set; }

    /// <param name="path">Where it is kept; null keeps it in memory.</param>
    public FirstTaskRecord(string? path)
    {
        _path = path;
        try { if (path is not null && File.Exists(path)) _happened = 1; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"first task: the record could not be read: {ex.GetType().Name}");
        }
    }

    public bool Happened => Volatile.Read(ref _happened) == 1;

    /// <summary>
    /// Whether the question may be shown: it has not been answered (the asker's fact), and the first task has happened. The
    /// one place that decides it.
    /// </summary>
    public bool MayAsk(bool unanswered) => unanswered && Happened;

    /// <summary>A task of the person's is done. Cheap when it is not the first: called under the report lock of a command.</summary>
    public void Note()
    {
        if (Volatile.Read(ref _happened) == 1 || Interlocked.Exchange(ref _happened, 1) == 1) return;
        _ = Task.Run(() =>
        {
            Save();
            JustHappened?.Invoke();
        });
    }

    /// <summary>E2E only (<see cref="FirstTaskRpcHandler"/>): as on a new computer.</summary>
    internal void Forget()
    {
        lock (_writing)
        {
            Volatile.Write(ref _happened, 0);
            if (_path is not null) File.Delete(_path);
        }
    }

    private void Save()
    {
        if (_path is null) return;
        lock (_writing)
        {
            if (!Happened) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                // That it is there is all it says; an empty file cannot be half written.
                using (File.Create(_path)) { }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"first task: the record could not be saved: {ex.GetType().Name}");
            }
        }
    }
}
