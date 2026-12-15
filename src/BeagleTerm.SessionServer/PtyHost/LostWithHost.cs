namespace BeagleTerm.SessionServer.PtyHost;

/// <summary>
/// The terminals and chats that went because the PTY host did: not one of their programs ended by itself. They are not
/// exits, so a client is told so when it happens (<c>process.exited {lostWith}</c>) and again whenever it asks what
/// became of one (<c>sm.listProcesses</c> and <c>sm.reconcile</c>, <c>lostWithHost</c>): read as an exit, the window
/// forgets the record and the terminal vanishes from its desktop with nothing said. One set for the process: process ids
/// are GUIDs. Bounded, oldest out; a forgotten one reads as an exit, as all of them used to.
/// </summary>
internal static class LostWithHost
{
    /// <summary>What <c>lostWith</c> says.</summary>
    internal const string TerminalHost = "terminal-host";
    internal const int Max = 512;

    private static readonly object Gate = new();
    private static readonly HashSet<string> Ids = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    public static void Note(string processId)
    {
        lock (Gate)
        {
            if (!Ids.Add(processId)) return;
            Order.Enqueue(processId);
            while (Order.Count > Max) Ids.Remove(Order.Dequeue());
        }
    }

    public static bool Contains(string processId) { lock (Gate) return Ids.Contains(processId); }

    /// <summary>Every one known, or null when there is none (the field is then absent from a reply).</summary>
    public static string[]? Wire() { lock (Gate) return Ids.Count == 0 ? null : [.. Ids]; }
}
