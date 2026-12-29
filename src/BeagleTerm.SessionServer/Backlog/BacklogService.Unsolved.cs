namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// "Ended, not solved": its agent or the user says that an item ends without solving its task (<see cref="BacklogItem.Unsolved"/>), at any time
/// until its tracker is told that it was solved; statewalk model <c>backlog-tracker-lease</c>. The word wins over an exit code of 0. It stops
/// nothing: the terminal goes on, and its files are held until its turn is over, as with any other word of it (<see cref="SetLanding"/>).
/// </summary>
internal sealed partial class BacklogService
{
    internal const string EndedUnsolved = "it ended without solving its task, as its agent or the user said";

    /// <summary>Those whose tracker is being told that they were solved: too late to say otherwise. Under <c>_gate</c>.</summary>
    private readonly HashSet<string> _completing = new(StringComparer.Ordinal);

    private bool MaySayUnsolved(BacklogItem i)
    {
        lock (_gate)
            return i.State is BacklogStates.Running or BacklogStates.Finished or BacklogStates.Failed
                && i.Lease?.State != BacklogLease.Completed && !_completing.Contains(i.Id);
    }

    /// <summary>
    /// Whether the tracker may be told that this work was solved. In one step with what was said of it: a word that comes later is refused until
    /// <see cref="CompletingOver"/>, so nobody is told that it counted while the task is closed.
    /// </summary>
    internal bool BeginCompleting(string id)
    {
        lock (_gate)
        {
            // Tried again meanwhile: its task goes back, to be claimed anew.
            if (_store.Get(id) is { Succeeded: false }) return false;
            _completing.Add(id);
            return true;
        }
    }

    internal void CompletingOver(string id)
    {
        lock (_gate) _completing.Remove(id);
    }

    private BacklogItem WithOutcome(BacklogItem before, BacklogItem after, string landing) =>
        landing == BacklogLanding.GivenUp ? after.Unsolved || !MaySayUnsolved(before) ? after : after with { Unsolved = true }
        // It was solved after all.
        : after.Unsolved && (after.Landing == landing || after.LandingSaid == landing) ? after with { Unsolved = false } : after;
}
