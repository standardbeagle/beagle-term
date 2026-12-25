namespace BeagleTerm.Utilities;

/// <summary>
/// The body of a callback nothing awaits: a timer tick, a thread-pool work item, a process or wait-handle event. An
/// exception that leaves one of those is unhandled and ends the process, in the session server with every terminal in
/// it. Here it is logged under the callback's name instead, and the next tick runs.
/// <para>
/// A callback that keeps failing is logged the first time, then at most once every <see cref="SayEvery"/> with the
/// number left out, so a timer that ticks every second cannot fill the log. Cancellation is the process shutting down
/// and is not logged. <see cref="OutOfMemoryException"/> is let through: the process cannot be trusted after it.
/// </para>
/// <para>
/// <c>CallbackGuardInvariantTests</c> fails on a timer or work item in <c>src/</c> that does not come through here.
/// Compiled into the PTY host too (linked, as that project references nothing of BeagleTerm), so this file may use
/// only the base library.
/// </para>
/// </summary>
internal sealed class CallbackGuard(string name, Action<string> log, TimeProvider? clock = null)
{
    internal static readonly TimeSpan SayEvery = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _lock = new();
    private long? _saidAt;
    private long _unsaid;

    /// <summary>A timer's callback, with its own record of what it has logged.</summary>
    public static TimerCallback ForTimer(string name, Action<string> log, Action body, TimeProvider? clock = null)
    {
        var guard = new CallbackGuard(name, log, clock);
        return _ => guard.Invoke(body);
    }

    /// <summary>A callback that runs once. One that recurs keeps a guard, so its failures are bounded.</summary>
    public static void Run(string name, Action<string> log, Action body) => new CallbackGuard(name, log).Invoke(body);

    public void Invoke(Action body)
    {
        try { body(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Failed(ex); }
    }

    private void Failed(Exception ex)
    {
        try
        {
            long unsaid;
            lock (_lock)
            {
                if (_saidAt is { } at && _clock.GetElapsedTime(at) < SayEvery)
                {
                    _unsaid++;
                    return;
                }
                _saidAt = _clock.GetTimestamp();
                unsaid = _unsaid;
                _unsaid = 0;
            }
            var before = unsaid == 0 ? "" : $" ({unsaid} more failures since the last one logged)";
            log($"{name} failed and the process carries on{before}: {ex}");
        }
        catch (Exception) { /* a log that throws must not end the process either */ }
    }
}
