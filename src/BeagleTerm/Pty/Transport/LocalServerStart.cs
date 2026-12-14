using BeagleTerm.App;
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
    /// <param name="FirstLine">Its first line: the socket it serves. Null when it ended without one. Read once, by nobody's deadline.</param>
    internal sealed record Starting(DetachedProcess Process, Task<string?> FirstLine)
    {
        private readonly long _since = Environment.TickCount64;
        public TimeSpan For => TimeSpan.FromMilliseconds(Environment.TickCount64 - _since);
    }

    /// <summary>Raised when <see cref="Pending"/> begins and ends. Never under the lock.</summary>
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
            _pending = starting = new Starting(process, Task.Run(async () => await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)));
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return starting;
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
    /// <exception cref="LocalServerUnavailableException">Nothing heard for <paramref name="silence"/>: it is left starting.</exception>
    public async Task<(string? Line, bool Mine)> WaitAsync(Starting starting, TimeSpan silence, CancellationToken ct)
    {
        string? line;
        try { line = await starting.FirstLine.WaitAsync(silence, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw LocalServerUnavailableException.StillStarting(); }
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
