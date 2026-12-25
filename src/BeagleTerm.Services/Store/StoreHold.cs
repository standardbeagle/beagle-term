namespace BeagleTerm.Store;

/// <summary>
/// Who uses a database, held as a lock on <c>&lt;db&gt;.use</c>: every process that has it open holds it with the others, and
/// the one that moves the file aside must hold it alone. So a damaged file is never taken from under a server that is
/// still serving terminals over it (a live upgrade's donor, a second window). The system drops it when a process ends,
/// however it ends. The file itself stays: removing it would let two processes lock two different files of one name.
/// </summary>
internal static class StoreHold
{
    private static string Of(string dbPath) => dbPath + ".use";

    /// <summary>With the others. Null where the lock file cannot be made: then nobody can hold it alone either.</summary>
    /// <exception cref="IOException">Another process holds it alone, for the moment it takes to move the file.</exception>
    public static IDisposable? Share(string dbPath)
    {
        try
        {
            if (!File.Exists(Of(dbPath))) using (new FileStream(Of(dbPath), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(Of(dbPath))) return null;
        }
        // Read access and FileShare.Read on every platform: on Unix that is flock(LOCK_SH), which only LOCK_EX refuses.
        try { return new FileStream(Of(dbPath), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException) { return null; }
    }

    /// <summary>Alone, or null while someone else has it.</summary>
    /// <exception cref="UnauthorizedAccessException">The folder takes no new file: nothing can be moved in it either.</exception>
    public static IDisposable? Alone(string dbPath)
    {
        try { return new FileStream(Of(dbPath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1); }
        catch (IOException) { return null; }
    }
}
