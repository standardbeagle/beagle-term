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
        const string means = "Terminals you open now work as usual, but they end if BeagleTerm's session server is updated or crashes. " +
                             "Normally they go on. Terminals that were open before are not affected.\n\n";
        if (why is PtyHostIncompatibleException)
            return means + "Another version of BeagleTerm keeps the earlier terminals in a program this version can't use. " +
                   "Once you have closed those terminals, restart BeagleTerm's session server or sign out and in again.";
        if (WindowsBlock.CodeOf(why) is { } code)
            return means + WindowsBlock.Say("BeagleTerm.PtyHost, which keeps terminals running,", code);
        return failures < 2 ? null
            : means + $"The program that keeps them running, BeagleTerm.PtyHost, does not start ({why.GetType().Name}). BeagleTerm tries again " +
              "when you open a terminal. The session server's log says more.";
    }
}
