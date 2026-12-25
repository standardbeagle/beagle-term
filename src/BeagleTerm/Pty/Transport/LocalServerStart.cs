using BeagleTerm.App;
using BeagleTerm.Store;
using BeagleTerm.Utilities;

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
    /// <param name="FirstLine">The socket it serves, its first line that is not a problem it waits out. Null when it ended without one. Read once, by nobody's deadline.</param>
    /// <param name="Said">What it says keeps it from serving, meanwhile.</param>
    internal sealed record Starting(DetachedProcess Process, Task<string?> FirstLine, Heard Said)
    {
        private readonly long _since = Environment.TickCount64;
        public TimeSpan For => TimeSpan.FromMilliseconds(Environment.TickCount64 - _since);
    }

    /// <summary>The last <see cref="StoreProblemLine"/> of a server, and when it was heard: it repeats it, so that waiting is not silence.</summary>
    internal sealed class Heard
    {
        private long _at;
        private string? _problem;
        public string? Problem => Volatile.Read(ref _problem);
        public long At => Volatile.Read(ref _at);

        /// <returns>True when it says something else than before.</returns>
        public bool Note(string? problem)
        {
            Volatile.Write(ref _at, Environment.TickCount64);
            return Interlocked.Exchange(ref _problem, problem) != problem;
        }
    }

    /// <summary>
    /// What keeps this computer's server from serving, in the user's words: its database is held, or its folder or disk
    /// refuses writes. Kept after a server that gave up, until another is started or one serves.
    /// </summary>
    public string? Problem { get { lock (_lock) return _said?.Problem; } }

    private Heard? _said;

    /// <summary>A server serves, whoever started it.</summary>
    public void Served()
    {
        Heard? said;
        lock (_lock) said = _said;
        if (said?.Note(null) == true) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when <see cref="Pending"/> begins and ends and when <see cref="Problem"/> changes. Never under the lock.</summary>
    public event EventHandler? Changed;

    private readonly object _lock = new();
    private Starting? _pending;

    /// <summary>The server being waited for, if there is one.</summary>
    public Starting? Pending { get { lock (_lock) return _pending; } }

    /// <summary>The server being waited for, started now when there is none.</summary>
    public Starting GetOrStart()
    {
        Starting starting;
        lock (_lock)
        {
            if (_pending is { } already) return already;
            var process = start();
            var said = _said = new Heard();
            _pending = starting = new Starting(process, Task.Run(() => FirstLineAsync(process, said)), said);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return starting;
    }

    private async Task<string?> FirstLineAsync(DetachedProcess process, Heard said)
    {
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            var problem = StoreProblemLine.Read(line);
            if (problem is null && line is null) return null; // it ended: what it said last is why
            var news = said.Note(problem);
            if (problem is null) return line;
            if (!news) continue;
            DiagnosticLog.Log($"[LocalServerStart] pid {process.Id} waits: {problem}");
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The user's "Restart it" for one that is stuck: ends that process and nothing else, so the next attempt starts
    /// another. Never called by a timer. Null when it was done, or why not.
    /// </summary>
    public string? EndAtTheUsersRequest()
    {
        Starting starting;
        lock (_lock)
        {
            if (_pending is not { } pending) return "It has started.";
            starting = pending;
            _pending = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            // This process only: what it has taken over runs in the PTY host, which outlives it.
            if (!starting.Process.HasExited) starting.Process.Kill();
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DiagnosticLog.Log($"[LocalServerStart] Ending pid {starting.Process.Id} failed: {ex.GetType().Name}: {ex.Message}");
            return "BeagleTerm could not end it. Sign out of Windows and in again to restart it.";
        }
        // Its pipe is still being read: released once that read has seen the end.
        finally { _ = starting.FirstLine.ContinueWith(_ => starting.Process.Dispose(), TaskScheduler.Default); }
    }

    /// <summary>
    /// Waits for its first line. <c>Mine</c> for exactly one caller, who owns the process handle from then on; another
    /// that waited for it too looks for the server as for any running one.
    /// </summary>
    /// <remarks>One that keeps saying what it waits for is waited for as long: the window's own first request then loads everything.</remarks>
    /// <exception cref="LocalServerUnavailableException">Nothing heard for <paramref name="silence"/>: it is left starting.</exception>
    public async Task<(string? Line, bool Mine)> WaitAsync(Starting starting, TimeSpan silence, CancellationToken ct)
    {
        string? line;
        for (var from = Environment.TickCount64; ;)
        {
            var left = silence - TimeSpan.FromMilliseconds(Environment.TickCount64 - Math.Max(from, starting.Said.At));
            if (left <= TimeSpan.Zero) throw LocalServerUnavailableException.StillStarting();
            try { line = await starting.FirstLine.WaitAsync(left, ct).ConfigureAwait(false); break; }
            catch (TimeoutException) { }
        }
        lock (_lock)
        {
            if (!ReferenceEquals(_pending, starting))
                // Nobody has it: the user ended it. Or another caller does, and it serves.
                return line is null ? throw LocalServerUnavailableException.StillStarting() : (line, false);
            _pending = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return (line, true);
    }
}
