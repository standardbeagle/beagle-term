using Porta.Pty;

namespace BeagleTerm.PtyHost;

/// <summary>
/// The end of a program that nobody was told of. A connection watches its program from the moment it exists and says
/// once, to whoever listens then, that it ended; a short command is over before anyone can listen. So everything that
/// needs to know of the end subscribes to <see cref="IPtyConnection.ProcessExited"/> FIRST and then asks here, once: an
/// end before the question is the answer, and one after it raises the event. Both can happen for the same end, so what
/// is done for it must be harmless, or guarded, the second time.
///
/// <para>
/// Waiting for the end of the output instead is not enough: a Windows pseudoconsole keeps its output open after its
/// program has ended, until it is closed.
/// </para>
///
/// <para>
/// The one place this is decided. Compiled into the PTY host, the session server and the window (the host references
/// neither of the others). Model: tests/Statewalk/models/checked/program-end.kdl.
/// </para>
/// </summary>
internal static class UnheardExit
{
    /// <summary>The exit code of a program that has ended, or null while it runs (or when the connection is closed and cannot say).</summary>
    public static int? Of(IPtyConnection connection)
    {
        try { return connection.WaitForExit(0) ? CodeOf(connection.ExitCode, connection.ExitSignal) : null; }
        catch (Exception) { return null; } // Already disposed: "not known" is the only safe reading.
    }

    /// <summary>The same for an end the event tells of.</summary>
    public static int Of(PtyExitedEventArgs e) => CodeOf(e.ExitCode, e.ExitSignal);

    /// <summary>
    /// One code for how it ended. The library gives a program a signal ended the code 0 and the signal apart, so the code
    /// alone reads as success: it is what a shell says instead, 128 and the signal (the table is <c>RunOutcome</c>'s).
    /// </summary>
    private static int CodeOf(int code, int signal) => signal > 0 ? 128 + signal : code;
}
