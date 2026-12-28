using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Policy;

namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// What the user is told when terminals can't go to the PTY host. They still open, inside the session server, and that is why it has
/// to be said: nothing looks wrong until an update or a crash of the server ends them.
/// </summary>
internal static class PtyHostTrouble
{
    /// <summary>The words for <paramref name="why"/>, or null while it is not worth a notice: one failed start may be a busy computer.</summary>
    /// <param name="failures">Starts that failed in a row, this one included.</param>
    public static string? Explain(Exception why, int failures)
    {
        const string now = "Terminals you open now work as usual, but they end if BeagleTerm's session server is updated or crashes. " +
                           "Normally they go on.";
        // They can't be closed from here, and restarting the session server leaves them and their host running.
        if (why is PtyHostIncompatibleException)
            return now + "\n\nAnother version of BeagleTerm started terminals that still run. This version can't show or close them. " +
                   "When nothing you need runs in them any more, save your work and restart this computer. That ends every terminal, " +
                   "and new ones go on through updates and crashes again.";
        const string means = now + " Terminals that were open before are not affected.\n\n";
        if (WindowsBlock.CodeOf(why) is { } code)
            return means + WindowsBlock.Say("BeagleTerm.PtyHost, which keeps terminals running,", code);
        return failures < 2 ? null
            : means + $"The program that keeps them running, BeagleTerm.PtyHost, does not start ({why.GetType().Name}). BeagleTerm tries again " +
              "when you open a terminal. The session server's log says more.";
    }
}
