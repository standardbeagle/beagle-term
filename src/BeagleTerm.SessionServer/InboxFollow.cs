using BeagleTerm.Utilities;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Applies <see cref="InboxRule"/> to the facts the daemon sees and the facts windows report, so an Inbox
/// item follows what actually happened at its terminal instead of waiting for a click on the row.
///
/// <list type="bullet">
/// <item><see cref="Acted"/> — the user typed into a terminal (<see cref="ManagedProcess.UserTyped"/>).</item>
/// <item><see cref="Answered"/> — the user answered something it asked, in place.</item>
/// <item><see cref="Look"/> — a window says which terminals it shows, focused, in the foreground of its
/// active desktop (<c>process.look</c>). A fact, not a verdict: the window does not decide what was read,
/// and the dwell is timed here, on the daemon's clock, from when the look was first heard.</item>
/// <item><see cref="ProcessGone"/> — a terminal left the index.</item>
/// </list>
///
/// <para>
/// A look is held per window client and per <c>viewer</c> (one page of a backend that serves several), and
/// is a lease: a window repeats it while it lasts (<see cref="LookLease"/>), so a page that went away
/// without saying so — a crash, a closed browser tab on the web host — stops reading anything within the
/// lease. Bounded: <see cref="MaxViewersPerClient"/> viewers per client (the oldest goes) and
/// <see cref="MaxProcessesPerLook"/> terminals per look; a client's looks go with the client.
/// </para>
/// </summary>
internal sealed class InboxFollow : IDisposable
{
    /// <summary>How long a terminal must be looked at before what it shows counts as read.</summary>
    internal static readonly TimeSpan LookDwell = TimeSpan.FromSeconds(2);

    /// <summary>A look not repeated within this is over (the window repeats it every few seconds).</summary>
    internal static readonly TimeSpan LookLease = TimeSpan.FromSeconds(15);

    /// <summary>How often held looks are evaluated, while there are any.</summary>
    internal static readonly TimeSpan EvaluateInterval = TimeSpan.FromMilliseconds(500);

    internal const int MaxViewersPerClient = 16;
    internal const int MaxProcessesPerLook = 8;
    internal const int MaxViewerChars = 64;

    private sealed class LookState
    {
        public long Seq;
        public DateTimeOffset HeardAt;
        /// <summary>processId → when this look began showing it.</summary>
        public Dictionary<string, DateTimeOffset> Since = new(StringComparer.Ordinal);
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string Client, string Viewer), LookState> _looks = new();
    private readonly PostStore _notices;
    private readonly TimeProvider _time;
    private ITimer? _timer;
    private bool _timerRunning;

    /// <summary>A terminal's unread ended turn (<see cref="ActivityPublisher.OutcomeOf"/>), once wired.</summary>
    internal Func<string, ActivityPublisher.TurnOutcome?> OutcomeOf { get; set; } = _ => null;

    /// <summary>Settles a terminal's ended turn (<see cref="ActivityPublisher.Settle"/>), once wired.</summary>
    /// <remarks>Given the outcome's <c>at</c> (unix ms) that was checked: a turn that ended between the check and the settle
    /// is not the one read, and stays (ActivityPublisher.Settle).</remarks>
    internal Func<string, long?, bool> SettleOutcome { get; set; } = (_, _) => false;

    /// <param name="startTimer">False for tests that drive <see cref="Evaluate"/> themselves.</param>
    public InboxFollow(PostStore notices, TimeProvider? time = null, bool startTimer = true)
    {
        _notices = notices;
        _time = time ?? TimeProvider.System;
        if (startTimer) _timer = _time.CreateTimer(CallbackGuard.ForTimer("inbox look evaluation", m => ServerLog.Log(m), Evaluate, _time), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    // ---- facts ------------------------------------------------------------------------------------

    /// <summary>The user acted at a terminal: typed into it.</summary>
    public void Acted(string processId) => Acted(processId, InboxRule.Fact.Acted);

    /// <summary>The user answered a question or a surface of this terminal in place. Its other questions are not answered by that.</summary>
    public void Answered(string processId) => Acted(processId, InboxRule.Fact.AnsweredAnother);

    private void Acted(string processId, InboxRule.Fact fact)
    {
        var now = Now.UtcDateTime;
        Apply(processId, fact, n => n.UpdatedAt <= now);
        if (OutcomeOf(processId) is { } outcome && outcome.At <= now
            && InboxRule.ForTurn(outcome, fact) != InboxRule.Verdict.None)
            SettleOutcome(processId, ActivityPublisher.WireMs(outcome.At));
    }

    /// <summary>
    /// Whether anything of this terminal's could be changed by an act: the input path asks before it hands
    /// <see cref="Acted"/> to the thread pool, so a keystroke in a terminal with nothing pending costs one scan.
    /// </summary>
    public bool HasOpenItems(string processId) => OutcomeOf(processId) is not null || _notices.OpenFrom(processId).Count > 0;

    /// <summary>A terminal left the index.</summary>
    public void ProcessGone(string processId)
    {
        lock (_lock)
            foreach (var look in _looks.Values) look.Since.Remove(processId);
        _notices.PosterGone(processId);
    }

    /// <summary>
    /// A window reports what it shows: <paramref name="processIds"/> (empty: nothing). An older
    /// <paramref name="seq"/> than the last heard from this viewer is ignored, so two reports that cross
    /// cannot leave a stale look behind. False when it was ignored.
    /// </summary>
    public bool Look(string clientId, string viewer, long seq, IReadOnlyCollection<string> processIds)
    {
        var now = Now;
        lock (_lock)
        {
            var key = (clientId, viewer);
            if (_looks.TryGetValue(key, out var look) && seq < look.Seq) return false;
            if (processIds.Count == 0)
            {
                _looks.Remove(key);
                return true;
            }
            if (look is null)
            {
                // A client with too many pages forgets the one heard from longest ago.
                var mine = _looks.Where(kv => kv.Key.Client == clientId).ToList();
                if (mine.Count >= MaxViewersPerClient)
                    _looks.Remove(mine.OrderBy(kv => kv.Value.HeardAt).First().Key);
                _looks[key] = look = new LookState();
            }
            look.Seq = seq;
            look.HeardAt = now;
            var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var id in processIds.Take(MaxProcessesPerLook))
                next[id] = look.Since.TryGetValue(id, out var since) ? since : now;
            look.Since = next;
            EnsureTimerLocked();
        }
        return true;
    }

    /// <summary>A client went away: its looks with it.</summary>
    public void CleanupClient(string clientId)
    {
        lock (_lock)
            foreach (var key in _looks.Keys.Where(k => k.Client == clientId).ToList()) _looks.Remove(key);
    }

    // ---- looks ------------------------------------------------------------------------------------

    /// <summary>
    /// The earliest moment a live look began showing <paramref name="processId"/>, across every window; null
    /// when no window shows it now. Several windows agree by construction: any one of them looking counts.
    /// </summary>
    private DateTimeOffset? LookedSince(string processId, DateTimeOffset now)
    {
        lock (_lock)
        {
            DateTimeOffset? earliest = null;
            foreach (var look in _looks.Values)
                if (now - look.HeardAt <= LookLease && look.Since.TryGetValue(processId, out var since)
                    && (earliest is null || since < earliest))
                    earliest = since;
            return earliest;
        }
    }

    /// <summary>
    /// Whether an ended turn the user is already looking at is read as it appears
    /// (<see cref="ActivityPublisher.ReadOnArrival"/>): it ended in front of them.
    /// </summary>
    public bool ReadsAsItAppears(string processId, ActivityPublisher.TurnOutcome outcome)
    {
        var now = Now;
        return InboxRule.ForTurn(outcome, InboxRule.Fact.Looked) != InboxRule.Verdict.None
            && LookedSince(processId, now) is { } since && now - since >= LookDwell;
    }

    /// <summary>One evaluation of the held looks: what they have now been shown long enough to read.</summary>
    internal void Evaluate()
    {
        var now = Now;
        List<string> watched;
        lock (_lock)
        {
            foreach (var key in _looks.Where(kv => now - kv.Value.HeardAt > LookLease).Select(kv => kv.Key).ToList())
                _looks.Remove(key);
            watched = _looks.Values.SelectMany(l => l.Since.Keys).Distinct(StringComparer.Ordinal).ToList();
            if (_looks.Count == 0) StopTimerLocked();
        }
        foreach (var processId in watched)
        {
            if (LookedSince(processId, now) is not { } since) continue;
            // A notice is about the terminal, not on it: up for a whole dwell of the look.
            Apply(processId, InboxRule.Fact.Looked,
                n => (n.UpdatedAt > since.UtcDateTime ? n.UpdatedAt : since.UtcDateTime) + LookDwell <= now.UtcDateTime);
            // An ended turn is on the screen being looked at: read once the look counts.
            if (now - since >= LookDwell && OutcomeOf(processId) is { } outcome
                && InboxRule.ForTurn(outcome, InboxRule.Fact.Looked) != InboxRule.Verdict.None)
                SettleOutcome(processId, ActivityPublisher.WireMs(outcome.At));
        }
    }

    /// <summary>Applies the rule's verdict on <paramref name="fact"/> to a terminal's open notices that pass <paramref name="when"/>.</summary>
    private void Apply(string processId, InboxRule.Fact fact, Func<Post, bool> when)
    {
        var open = _notices.OpenFrom(processId);
        if (open.Count == 0) return;
        List<string>? read = null, resolved = null;
        foreach (var n in open)
        {
            if (!when(n)) continue;
            switch (InboxRule.ForPost(n, fact))
            {
                case InboxRule.Verdict.Read: (read ??= []).Add(n.Id); break;
                case InboxRule.Verdict.Resolved: (resolved ??= []).Add(n.Id); break;
            }
        }
        if (resolved is not null) _notices.Resolve(resolved, InboxRule.Answered);
        if (read is not null) _notices.MarkRead(read, null);
    }

    private void EnsureTimerLocked()
    {
        if (_timer is null || _timerRunning) return;
        _timerRunning = true;
        _timer.Change(EvaluateInterval, EvaluateInterval);
    }

    private void StopTimerLocked()
    {
        if (_timer is null || !_timerRunning) return;
        _timerRunning = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Test seam: how many looks are held.</summary>
    internal int LookCount { get { lock (_lock) return _looks.Count; } }

    public void Dispose()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
