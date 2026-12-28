using BeagleTerm.PtyHost;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// How a PTY's exit becomes known and is reported exactly once — the one copy both PTY id-spaces
/// (<see cref="ManagedSession"/>, <see cref="ManagedProcess"/>) use.
///
/// <para>
/// Two things race to learn an exit: the connection's <c>ProcessExited</c> event and the read loop
/// reaching EOF. Either may come first, and either may come alone:
/// </para>
/// <list type="bullet">
/// <item>The connection starts watching its child in its own constructor, so a command that exits
/// at once raises the event BEFORE its holder subscribes, and it is gone for good. The connection
/// still holds the real code, so once output has ended it is taken from there
/// (<see cref="OnReadEndedAsync"/>) instead of waiting out the poll and inventing 0 — which made
/// <c>sh -c 'exit 4'</c> report success about one run in six.</item>
/// <item>Output can reach EOF while the child lives on (a shell that closed its stdout, a
/// daemonising child), so the read loop ends with nothing to report. The exit event then reports
/// when it arrives second (<see cref="OnExitEvent"/> returns true).</item>
/// </list>
/// <para>
/// The two copies this replaces had drifted: <see cref="ManagedProcess"/> had both fixes,
/// <see cref="ManagedSession"/> neither — so a <c>session.*</c> terminal reported 0 for a quick
/// non-zero exit (and 5s late), and one whose output ended before its child never reported its
/// exit at all, never stamped <c>ExitedAt</c>, and so was never reaped.
/// </para>
/// <para>
/// On Windows a missed event is worse: a pseudoconsole keeps its output open after the program has
/// ended, until it is closed, so the read loop never ends either and nothing would ever report —
/// <c>cmd /c echo ready</c> showed its output and then ran forever. So a holder that starts to read
/// asks once whether it missed the exit (<see cref="MissedExit"/>, by the rule of <see cref="UnheardExit"/>).
/// The states are modelled in tests/Statewalk/models/checked/program-end.kdl.
/// </para>
/// </summary>
internal sealed class PtyExitTracker
{
    private readonly object _lock = new();
    private int? _code;
    private int _readEnded;
    private int _claimed;

    /// <summary>The exit code once known. Every access is under the lock (a full fence).</summary>
    public int? Code
    {
        get { lock (_lock) return _code; }
    }

    /// <summary>Whether the read loop has ended (whatever it learnt).</summary>
    public bool ReadEnded => Volatile.Read(ref _readEnded) == 1;

    /// <summary>
    /// The connection's exit event. Records the code, then answers whether the read loop has
    /// ALREADY ended without it — in which case nothing else will report and the caller must.
    /// The code is written (under the lock) before the flag is read; <see cref="OnReadEndedAsync"/>
    /// writes the flag before reading the code, so whichever runs second sees the other.
    /// </summary>
    public bool OnExitEvent(int code)
    {
        lock (_lock) _code = code;
        return Volatile.Read(ref _readEnded) == 1;
    }

    /// <summary>
    /// The exit nobody heard of: the child's code when it has ended and no event has said so, else null.
    /// The caller has subscribed to the event already, and does for this code what it does for the event's.
    /// </summary>
    public int? MissedExit(IPtyConnection connection) => Code is null ? UnheardExit.Of(connection) : null;

    /// <summary>
    /// The code that goes with the terminal at a live upgrade, null when it still runs or nobody knows the code. With no
    /// pidfd to hand on (<paramref name="nobodyToAsk"/>) the adopter cannot find out, so a program collected this moment,
    /// whose end this daemon has not heard yet, is waited for. A placeholder is not handed on as a code.
    /// Model: tests/Statewalk/models/checked/exit-after-upgrade.kdl.
    /// </summary>
    public int? CodeToHand(IPtyConnection connection, bool nobodyToAsk)
    {
        var code = Code;
        if (code is null && nobodyToAsk && connection.WaitForExit(1000)) code = UnheardExit.Of(connection);
        return connection is IExitStatusKnowledge { ExitCodeKnown: false } ? null : code;
    }

    /// <summary>
    /// Called once the read loop has ended. Unless <paramref name="waitForEvent"/> is false (the
    /// holder is being disposed), waits up to <paramref name="polls"/> x 100ms for the exit,
    /// consulting the connection itself each time; then takes the connection's code if the child
    /// has exited; then publishes "the read has ended". Returns the code to report now, or null
    /// when the exit is not known yet (the exit event reports it later).
    /// <para>
    /// <paramref name="beforeReport"/> runs once the exit is known and BEFORE "the read has ended" is published: until
    /// then an exit event leaves the report to the caller, so what the report needs is ready whoever makes it. Done
    /// after this returned, an event arriving in between reported an exit that was not yet wound up.
    /// </para>
    /// </summary>
    public async Task<int?> OnReadEndedAsync(IPtyConnection connection, int polls, bool waitForEvent, Action? beforeReport = null)
    {
        if (Code is null && waitForEvent)
        {
            for (var i = 0; i < polls && Code is null; i++)
            {
                if (TryTakeFromConnection(connection)) break;
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        if (Code is null) TryTakeFromConnection(connection);
        if (Code is not null) beforeReport?.Invoke();

        Interlocked.Exchange(ref _readEnded, 1);
        return Code;
    }

    /// <summary>True exactly once: the caller that wins it reports the exit.</summary>
    public bool TryClaimReport() => Interlocked.Exchange(ref _claimed, 1) == 0;

    /// <summary>
    /// The connection's own code once its child has exited (set before the exit is signalled).
    /// Never overwrites a code the event already delivered.
    /// </summary>
    private bool TryTakeFromConnection(IPtyConnection connection)
    {
        if (UnheardExit.Of(connection) is not { } code) return false;
        lock (_lock) _code ??= code;
        return true;
    }
}
