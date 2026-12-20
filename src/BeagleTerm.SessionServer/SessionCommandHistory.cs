using BeagleTerm.PowerShell;
using PsBash.Core;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One session manager's command history, as a shell keeps it: the host's PSReadLine history file read once when the
/// session first needs it, then every line this session runs, in the order it was sent. Not a second store — the file
/// stays the only thing written to disk (<see cref="PowerShellHost.AppendToHistoryFile"/>); this is the in-memory view of
/// it a shell holds, the same view the window builds for ↑ (the file at bind, then its own submissions).
///
/// <para>
/// Everything bash-shaped reads THIS list, through ps-bash's own code, so the command bar and the ps-bash shell
/// answer the same keys the same way: <c>!!</c> / <c>!$</c> / <c>!n</c> / <c>!prefix</c> (<see cref="HistoryExpander"/>),
/// Up with text typed and Ctrl+R (<see cref="HistorySearch"/>), and the <c>history</c> builtin, which lists the list it
/// finds in the runspace variable <see cref="BashHistoryList.VariableName"/> — this one, bound there
/// (<see cref="SessionManagerInstance.BindHistoryList"/>).
/// </para>
/// <para>
/// Writes happen on the manager's <c>sm.exec</c> chain (one at a time, in request order) and under the lock. The
/// runspace's <c>history -c</c> / <c>-d</c> mutate the same list without it; a search copies under the lock and
/// retries a copy that raced one.
/// </para>
/// </summary>
internal sealed class SessionCommandHistory
{
    /// <summary>The entries read from the history file: the same tail <c>ps.getHistory</c> gives the window.</summary>
    internal const int SeedEntries = 500;

    /// <summary>The longest the in-memory list grows before its oldest entries go (bash's HISTSIZE plays this part).</summary>
    internal const int MaxEntries = 5000;

    private readonly object _lock = new();
    private readonly Func<IReadOnlyList<string>> _seed;
    private List<string>? _list;

    /// <param name="seed">The entries to start from; the host's history file by default.</param>
    public SessionCommandHistory(Func<IReadOnlyList<string>>? seed = null)
    {
        _seed = seed ?? (() => PowerShellHost.ReadHistoryFile(maxEntries: SeedEntries));
    }

    /// <summary>The live list (seeded on first use): what the runspace's <c>history</c> builtin is given.</summary>
    public List<string> List
    {
        get
        {
            lock (_lock) return EnsureLocked();
        }
    }

    /// <summary>Appends a line the session is about to run. Blank lines are not history.</summary>
    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_lock)
        {
            var list = EnsureLocked();
            list.Add(line);
            if (list.Count > MaxEntries) list.RemoveRange(0, list.Count - MaxEntries);
        }
    }

    /// <summary>A copy of the entries, oldest first.</summary>
    public string[] Snapshot()
    {
        lock (_lock)
        {
            var list = EnsureLocked();
            // The runspace may be inside `history -d` on this list; a copy that raced it is taken again.
            for (var attempt = 0; ; attempt++)
            {
                try { return list.ToArray(); }
                catch (ArgumentException) when (attempt < 3) { }
            }
        }
    }

    /// <summary>
    /// The line to run for <paramref name="typed"/> in bash mode: its history references expanded against this list
    /// (<see cref="HistoryExpander"/>). <paramref name="error"/> is bash's message for a reference that names nothing
    /// (<c>!foo: event not found</c>); the line must then not run.
    /// </summary>
    public string? Expand(string typed, out string? error)
    {
        error = null;
        if (!HistoryExpander.ContainsExpansion(typed)) return typed;
        return HistoryExpander.Expand(typed, Snapshot(), out error);
    }

    private List<string> EnsureLocked()
    {
        if (_list is not null) return _list;
        IReadOnlyList<string> seed;
        try { seed = _seed(); }
        catch (Exception ex)
        {
            // An unreadable history file costs the recall, never the session.
            ServerLog.Log($"history seed failed: {ex.GetType().Name}");
            seed = [];
        }
        _list = new List<string>(seed);
        return _list;
    }
}
