namespace BeagleTerm.Pty.Transport;

/// <summary>
/// The session server this process has started and not heard from yet. It is never ended for being slow: killing it
/// only makes the machine start another from nothing, and after a crash it may already hold the user's running terminals
/// (SessionServer.RecoverFromCrashAsync). Whoever stops waiting (a request with a short deadline, a window that has heard
/// nothing for a while) leaves it starting, and the next attempt waits for the SAME one.
///
/// <para>Both used to kill it. On a busy machine that took down three servers in a row, each having taken over the
/// terminals of the last, and the fourth gave those terminals up.</para>
/// </summary>
internal sealed class LocalServerStart(Func<DetachedProcess> start)
{
    /// <param name="FirstLine">Its first line: the socket it serves. Null when it ended without one. Read once, by nobody's deadline.</param>
    internal sealed record Starting(DetachedProcess Process, Task<string?> FirstLine);

    private readonly object _lock = new();
    private Starting? _pending;

    /// <summary>The server being waited for, if there is one.</summary>
    public Starting? Pending { get { lock (_lock) return _pending; } }

    /// <summary>The server being waited for, started now when there is none.</summary>
    public Starting GetOrStart()
    {
        lock (_lock)
        {
            if (_pending is null)
            {
                var process = start();
                _pending = new Starting(process, Task.Run(async () => await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)));
            }
            return _pending;
        }
    }

    /// <summary>
    /// Waits for its first line. <c>Mine</c> for exactly one caller, who owns the process handle from then on; another
    /// that waited for it too looks for the server as for any running one.
    /// </summary>
    /// <exception cref="LocalServerUnavailableException">Nothing heard for <paramref name="silence"/>: it is left starting.</exception>
    public async Task<(string? Line, bool Mine)> WaitAsync(Starting starting, TimeSpan silence, CancellationToken ct)
    {
        string? line;
        try { line = await starting.FirstLine.WaitAsync(silence, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw LocalServerUnavailableException.StillStarting(); }
        lock (_lock)
        {
            if (!ReferenceEquals(_pending, starting)) return (line, false);
            _pending = null;
            return (line, true);
        }
    }
}
