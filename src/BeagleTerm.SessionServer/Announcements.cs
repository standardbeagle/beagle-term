namespace BeagleTerm.SessionServer;

/// <summary>
/// Says a feed's changes one at a time, in the order they were added, so that what a window is told last is how the thing
/// stands. Two threads that each change a store and then announce it can announce in the other order: a window keeps the
/// last it heard, and showed a finished build as running, or a closed surface again, until it was reloaded.
///
/// <para>
/// No lock is held while something is said, so an announcement may read anything. A caller that finds another thread saying
/// leaves its own to that one and returns. Either add the announcement under the store's own lock (<see cref="Add"/>, then
/// <see cref="Say()"/> once outside it), or have it read the store as it is said.
/// </para>
/// </summary>
internal sealed class Announcements(string feed)
{
    private readonly Lock _gate = new();
    private readonly Queue<Action> _waiting = new();
    private bool _saying;

    /// <summary>Puts one announcement in line. Whoever adds one calls <see cref="Say()"/> next.</summary>
    public void Add(Action announcement)
    {
        lock (_gate) _waiting.Enqueue(announcement);
    }

    /// <summary>Puts one announcement in line and says what is there.</summary>
    public void Say(Action announcement)
    {
        Add(announcement);
        Say();
    }

    /// <summary>Says what is in line, unless another thread is already doing so. Never under a lock: it sends.</summary>
    public void Say()
    {
        lock (_gate)
        {
            if (_saying) return;
            _saying = true;
        }
        while (true)
        {
            Action? next;
            lock (_gate)
            {
                if (!_waiting.TryDequeue(out next))
                {
                    _saying = false;
                    return;
                }
            }
            try { next(); }
            catch (Exception ex) { ServerLog.Log($"{feed}: announcing a change failed ({ex.GetType().Name})"); }
        }
    }
}
