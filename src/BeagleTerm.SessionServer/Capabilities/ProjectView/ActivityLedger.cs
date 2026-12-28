namespace BeagleTerm.SessionServer.Capabilities.ProjectView;

/// <summary>
/// How each live terminal's time went, by activity state (<see cref="ActivityClassifier"/>'s vocabulary), as the
/// daemon's once-a-second activity tick saw it (<see cref="ActivityPublisher"/> feeds it). The tick is the only
/// observer, so this measures exactly what the dock rings showed: a state is charged the time from one
/// observation to the next.
///
/// <para>
/// A gap longer than <see cref="MaxGap"/> between two observations (the host slept, the tick stalled) is charged
/// only <see cref="MaxGap"/>: time nobody observed is not attributed to a state. In memory, one entry per live
/// terminal, dropped when the terminal is (<see cref="Retain"/>) and capped at <see cref="MaxEntries"/>; it does
/// not survive a daemon restart, and the summary says "since this daemon" for that reason.
/// </para>
/// </summary>
internal sealed class ActivityLedger
{
    internal static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    internal const int MaxEntries = 2048;

    /// <summary>
    /// One terminal's totals. Durations in milliseconds; times UTC. <c>StateSince</c> is null when nobody knows: the state
    /// was already so when a live upgrade brought the terminal here from a daemon that did not say since when. <c>Start</c>
    /// is another, higher number whenever the totals begin at zero again: a resting thread wakes under the id it had.
    /// </summary>
    internal sealed record Totals(
        string State,
        DateTime? StateSince,
        long WorkingMs,
        long NeedsInputMs,
        long IdleMs,
        long UnknownMs,
        DateTime? LastNeedsInputAt,
        string? Agent,
        long Start = 0);

    private sealed class Entry
    {
        /// <summary>Null until the first observation, for a terminal adopted from a daemon that did not say.</summary>
        public required string? State;
        public required long Start;
        public DateTime? StateSince;
        public DateTime LastAt;
        public long WorkingMs, NeedsInputMs, IdleMs, UnknownMs;
        public DateTime? LastNeedsInputAt;
        public string? Agent;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _starts;

    /// <summary>The tick saw <paramref name="processId"/> in <paramref name="state"/> at <paramref name="now"/>.</summary>
    public void Observe(string processId, string state, string? agent, DateTime now)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(processId, out var e))
            {
                if (_entries.Count >= MaxEntries) return;
                _entries[processId] = new Entry
                {
                    State = state, Start = ++_starts, StateSince = now, LastAt = now, Agent = agent,
                    LastNeedsInputAt = state == ActivityClassifier.NeedsInput ? now : null,
                };
                return;
            }
            Charge(e, now);
            if (agent is not null) e.Agent = agent;
            if (e.State is null) e.State = state; // the first reading: since when is not known
            else if (e.State != state)
            {
                e.State = state;
                e.StateSince = now;
            }
            if (state == ActivityClassifier.NeedsInput) e.LastNeedsInputAt = now;
        }
    }

    /// <summary>
    /// A terminal adopted in a live upgrade: the state it had, since when, and its last question. The totals stay this
    /// daemon's. A null <paramref name="state"/> is a donor that did not say: the first state seen has no known start.
    /// </summary>
    public void Restore(string processId, string? state, DateTime? since, DateTime? lastNeedsInputAt, DateTime now)
    {
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries && !_entries.ContainsKey(processId)) return;
            _entries[processId] = new Entry
            {
                State = state, Start = ++_starts, StateSince = state is null ? null : since, LastAt = now, LastNeedsInputAt = lastNeedsInputAt,
            };
        }
    }

    private static void Charge(Entry e, DateTime now)
    {
        var gap = now - e.LastAt;
        if (gap <= TimeSpan.Zero) return;
        var ms = (long)(gap > MaxGap ? MaxGap : gap).TotalMilliseconds;
        // Counters, not events: written as plain addition so the event-subscription lint does not read them as subscriptions.
        switch (e.State)
        {
            case ActivityClassifier.Working: e.WorkingMs = checked(e.WorkingMs + ms); break;
            case ActivityClassifier.NeedsInput: e.NeedsInputMs = checked(e.NeedsInputMs + ms); break;
            case ActivityClassifier.Idle: e.IdleMs = checked(e.IdleMs + ms); break;
            default: e.UnknownMs = checked(e.UnknownMs + ms); break;
        }
        e.LastAt = now;
    }

    /// <summary>Forgets every terminal the tick no longer lists.</summary>
    public void Retain(IReadOnlySet<string> live)
    {
        lock (_gate)
            foreach (var id in _entries.Keys.Where(k => !live.Contains(k)).ToList())
                _entries.Remove(id);
    }

    /// <summary>One terminal's totals up to its last observation, or null when it was never observed.</summary>
    public Totals? Get(string processId)
    {
        lock (_gate)
            return _entries.TryGetValue(processId, out var e) && e.State is { } state
                ? new Totals(state, e.StateSince, e.WorkingMs, e.NeedsInputMs, e.IdleMs, e.UnknownMs, e.LastNeedsInputAt, e.Agent, e.Start)
                : null;
    }

    internal int Count { get { lock (_gate) return _entries.Count; } }
}
