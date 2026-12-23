namespace BeagleTerm.SessionServer;

/// <summary>
/// The rule behind <c>process.waitActivity</c>: when a wait for a terminal's activity state is over,
/// and how. It used to live in bctl (<c>termWait</c>, shared by <c>term wait</c> and the MCP
/// <c>terminal_wait</c>), which polled <c>process.listActivity</c> and decided for itself that a
/// terminal missing from the list had exited - a decision about the daemon's own records that only
/// the daemon can make. Pure: the handler feeds it one observation per tick.
/// </summary>
internal sealed class ActivityWait(string until, bool afterChange, ManagedProcess.ActivityChanges? registered = null)
{
    public const string Exited = "exited";

    /// <summary>How a wait stands after an observation.</summary>
    public enum Step
    {
        /// <summary>Keep waiting.</summary>
        Pending,
        /// <summary>The state asked for was reached (for <c>exited</c>: the terminal is gone).</summary>
        Reached,
        /// <summary>No live terminal by that id was ever seen: nothing to wait on.</summary>
        NotFound,
        /// <summary>Seen, then gone, before reaching the state asked for.</summary>
        ExitedWhileWaiting,
    }

    /// <summary>
    /// Words other agent terminals use, mapped to the daemon's vocabulary; null for anything that is
    /// not a state one can wait for.
    /// </summary>
    public static string? Canonical(string? until) => until switch
    {
        "blocked" or "waiting" => ActivityClassifier.NeedsInput,
        "done" or "ready" => ActivityClassifier.Idle,
        ActivityClassifier.NeedsInput or ActivityClassifier.Working or ActivityClassifier.Idle or Exited => until,
        _ => null,
    };

    public string Until { get; } = until;

    // afterChange: a match counts only once the terminal's state has CHANGED since the first observation - the way to
    // wait for "idle" right after typing a prompt, which is still idle for the instant before it works. The change is
    // counted by the terminal, not by what this wait happens to see: work that is over before it looks again was missed,
    // and the wait ran to its time limit.
    private long? _changesAtStart;

    /// <summary>One observation: is the terminal live, and if so in what state, and how often that has changed
    /// (<see cref="ManagedProcess.CurrentActivity(DateTime, out ManagedProcess.ActivityChanges)"/>).</summary>
    public Step Observe(bool live, string? state, ManagedProcess.ActivityChanges changes)
    {
        if (!live)
        {
            if (Until == Exited) return Step.Reached;
            return _changesAtStart is not null || registered is not null ? Step.ExitedWhileWaiting : Step.NotFound;
        }
        // The first look takes time too (it reads the screen): what was said during it is a change since the wait was
        // registered. What the look itself found is not: that is the state the wait started in.
        _changesAtStart ??= changes.All - (registered is { } r ? changes.Stated - r.Stated : 0);
        return state == Until && Until != Exited && (!afterChange || changes.All != _changesAtStart) ? Step.Reached : Step.Pending;
    }
}
