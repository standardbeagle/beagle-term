namespace BeagleTerm.SessionServer;

/// <summary>
/// File opens and renames for the daemon's record files (transcripts, the check record) that survive
/// another handle on the same file — the Windows half of "a reader must never cost the writer a line".
///
/// <para>
/// On Windows an open is refused when an existing handle's share mode does not admit it, and a rename
/// over a file is refused unless every handle on it was opened with <see cref="FileShare.Delete"/>.
/// <c>File.OpenRead</c> shares <see cref="FileShare.Read"/> only, so a reader holding a transcript
/// open refused the writer's append (the line was logged and dropped) and its rotate (temp + rename);
/// <c>File.ReadAllText</c> did the same to the check record's rename. On Unix none of this exists,
/// which is why it only ever failed on Windows: <c>IOException: The process cannot access the file
/// '…jsonl' because it is being used by another process</c>.
/// </para>
///
/// <para>
/// Two halves. Every read here opens with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>,
/// so OUR readers never block a writer; it reads the file as it was when it opened (a rename replaces
/// the name, not the open handle's contents). And handles we do not own — a scanner or indexer opening a
/// just-closed file for a moment, another tool reading with the default share — are outlasted by a
/// short, bounded retry on the sharing/lock violation, never waited on without limit.
/// </para>
/// </summary>
internal static class SharedFile
{
    /// <summary>Waits between attempts: about a third of a second in all, then the failure stands.</summary>
    private static readonly int[] RetryDelaysMs = [10, 25, 50, 100, 200];

    /// <summary>A read that admits a concurrent writer, appender, rename-over or delete.</summary>
    public static FileStream OpenRead(string path) =>
        Retry(() => new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan));

    /// <summary>The whole file as text, opened as <see cref="OpenRead"/> does.</summary>
    public static string ReadAllText(string path)
    {
        using var stream = OpenRead(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>An append handle that lets readers in (and does not mind one already there).</summary>
    public static FileStream OpenAppend(string path) =>
        Retry(() => new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete));

    /// <summary><c>File.Move(source, dest, overwrite: true)</c>, outlasting a handle briefly open on either.</summary>
    public static void Replace(string source, string dest) => Retry(() =>
    {
        File.Move(source, dest, overwrite: true);
        return true;
    }, renameOrDelete: true);

    /// <summary><c>File.Delete</c>, outlasting a handle briefly open on it.</summary>
    public static void Delete(string path) => Retry(() =>
    {
        File.Delete(path);
        return true;
    }, renameOrDelete: true);

    /// <summary>
    /// Runs <paramref name="action"/>, retrying a sharing or lock violation a bounded number of times.
    /// Anything else — and the last violation — is thrown to the caller, whose failure handling is unchanged.
    /// </summary>
    internal static T Retry<T>(Func<T> action, bool renameOrDelete = false, Action<int>? sleep = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (attempt < RetryDelaysMs.Length && IsTransientlyInUse(ex, renameOrDelete))
            {
                (sleep ?? Thread.Sleep)(RetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>Attempts <see cref="Retry{T}"/> makes before giving up. Test seam.</summary>
    internal static int MaxAttempts => RetryDelaysMs.Length + 1;

    /// <summary>
    /// ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33); and, for a rename or delete on
    /// Windows, the access denial it meets while the target is still open or pending delete. Opens do
    /// not retry a denial: a file that really is read-only would cost every append the whole wait.
    /// </summary>
    internal static bool IsTransientlyInUse(Exception ex, bool renameOrDelete = false) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException or PathTooLongException => false,
        // The full Windows HRESULTs: on Unix an IOException's HResult is a raw errno, and 32 there is EPIPE.
        IOException io => io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021),
        UnauthorizedAccessException => renameOrDelete && OperatingSystem.IsWindows(),
        _ => false,
    };
}
