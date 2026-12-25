namespace BeagleTerm.Utilities;

/// <summary>
/// A rename that Windows refuses for a moment is not a rename that cannot happen. A virus scanner or an indexer opens
/// a file the instant it is closed, and until it lets go a rename of that file, or of a folder holding it, answers
/// "access denied" or a sharing violation. This says which failures to wait out, and for how long.
/// </summary>
public static class HeldRename
{
    /// <summary>The waits between attempts: five seconds in all, then the failure stands.</summary>
    public static IReadOnlyList<TimeSpan> Waits { get; } =
        [.. new[] { 20, 50, 100, 200, 400, 800, 1500, 1930 }.Select(ms => TimeSpan.FromMilliseconds(ms))];

    /// <summary>
    /// Whether another try could go differently. Windows gives a held file and a folder that may not be written the
    /// same answer, so a real denial costs the whole wait; a source that is gone does not.
    /// </summary>
    public static bool MayPass(Exception ex) => ex is UnauthorizedAccessException
        || ex is IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException);

    /// <summary>
    /// Runs <paramref name="rename"/> until it succeeds or <see cref="Waits"/>, or the first <paramref name="retries"/> of them, are
    /// used up; the last failure is thrown.
    /// </summary>
    public static void Run(Action rename, Action<TimeSpan>? sleep = null, int retries = int.MaxValue)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                rename();
                return;
            }
            catch (Exception ex) when (attempt < Math.Min(retries, Waits.Count) && MayPass(ex))
            {
                (sleep ?? Thread.Sleep)(Waits[attempt]);
            }
        }
    }
}
