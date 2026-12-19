namespace BeagleTerm.SessionServer;

/// <summary>
/// Where a terminal's work is, and where a terminal that continues it starts: the daemon's rule, over facts only it
/// holds. A window or <c>beaglectl</c> names what it wants continued (<c>continueOf</c>, <c>cwdOf</c>) and the
/// directory it knows of (<c>cwd</c>); it never decides between them.
/// <para>
/// Why it matters: an agent CLI files its conversations by directory. <c>claude --continue</c> and
/// <c>agy --continue</c> pick the newest conversation OF THE DIRECTORY they start in, and <c>claude --resume
/// &lt;id&gt;</c> looks the id up under it. A terminal restarted after a daemon upgrade in the directory it was
/// STARTED in — not the one it was working in — resumed another project's conversation, or none.
/// </para>
/// </summary>
internal static class WorkCwd
{
    /// <summary>
    /// Where a terminal's work is:
    /// <list type="bullet">
    /// <item>spawned AS the agent (a <c>claude -c</c> tile): where it was started — the directory its conversation is
    /// filed under, whatever a tool it runs is doing — else where it is now;</item>
    /// <item>a shell with an agent inside: where that agent runs (<paramref name="agentCwd"/>), so its resume finds its
    /// conversation;</item>
    /// <item>anything else: where it is now (<paramref name="live"/>: what its shell reported, else its foreground
    /// program's, else its own), else where it was started, else its pane's.</item>
    /// </list>
    /// </summary>
    internal static string? Of(bool spawnedAsAgent, string? agentCwd, string? live, string? launch, string? pane)
    {
        if (spawnedAsAgent) return Some(launch) ?? Some(live) ?? Some(pane);
        return Some(agentCwd) ?? Some(live) ?? Some(launch) ?? Some(pane);
    }

    /// <summary>
    /// Where a spawn starts, when it continues something the daemon knows better than its caller:
    /// <list type="number">
    /// <item><paramref name="recorded"/> — the directory the daemon recorded for the terminal a restart continues
    /// (<c>continueOf</c>, <see cref="Shutdown.ShutdownLedger"/>): where the cut-off work was, which the window's record
    /// of where the terminal STARTED is not;</item>
    /// <item><paramref name="beside"/> — where the terminal a split or a new pane was opened from is now
    /// (<c>cwdOf</c>);</item>
    /// </list>
    /// each only when it is still a directory here. Null: the caller's own <c>cwd</c> (validated as always), else the
    /// session's.
    /// </summary>
    internal static string? ForSpawn(string? recorded, string? beside, Func<string, bool>? directoryExists = null)
    {
        var exists = directoryExists ?? Directory.Exists;
        foreach (var candidate in new[] { recorded, beside })
        {
            if (candidate is not { Length: > 0 } dir || !Path.IsPathRooted(dir)) continue;
            try { if (exists(dir)) return dir; }
            catch (Exception) { /* unreadable: not a place to start */ }
        }
        return null;
    }

    private static string? Some(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
