using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.FirstTask;

/// <summary>
/// Whether the first task has happened on this host: a command the person started has finished without an error, or
/// a terminal they started has ended (any exit code). The one owner of that fact, and of what waits for it (the
/// usage-statistics question). It is written down only when that question is due (<see cref="MayAsk"/>), so that a restart
/// does not make someone new again: where nobody may be asked — on another computer's host, in a build without statistics,
/// after an answer — it is this daemon's memory and no more. A file that cannot be read or written holds nobody up.
/// </summary>
internal sealed class FirstTaskRecord
{
    private readonly string? _path;
    private readonly object _writing = new();
    private int _happened;
    private bool _kept;

    /// <param name="path">Where it is kept; null keeps it in memory.</param>
    public FirstTaskRecord(string? path)
    {
        _path = path;
        try { if (path is not null && File.Exists(path)) (_happened, _kept) = (1, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"first task: the record could not be read: {ex.GetType().Name}");
        }
    }

    public bool Happened => Volatile.Read(ref _happened) == 1;

    /// <summary>
    /// Whether the question may be shown: it is open, neither answered nor closed (the asker's fact), and the first task has
    /// happened. The one place that decides it. From the first yes on, the fact is kept in the file.
    /// </summary>
    public bool MayAsk(bool open)
    {
        if (!open || !Happened) return false;
        Keep();
        return true;
    }

    /// <summary>A task of the person's is done. Cheap: called under the report lock of a command.</summary>
    public void Note() => Volatile.Write(ref _happened, 1);

    /// <summary>E2E only (<see cref="FirstTaskRpcHandler"/>): as on a new computer.</summary>
    internal void Forget()
    {
        lock (_writing)
        {
            Volatile.Write(ref _happened, 0);
            _kept = false;
            if (_path is not null) File.Delete(_path);
        }
    }

    private void Keep()
    {
        if (_path is null) return;
        lock (_writing)
        {
            if (_kept || !Happened) return;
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
            _kept = true; // or could not be: said once, not at every question
        }
    }
}
