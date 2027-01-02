namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Room for the threads a chat starts (docs/design/chat-threads.md §3.8). They share one count with the backlog's items,
/// because what the count protects, this computer's memory, does not care who started an agent.
/// </summary>
internal interface IThreadSlots
{
    /// <summary>
    /// Takes a slot for <paramref name="key"/> (a message on its way to a thread, or the chat of one starting again). Null
    /// when it has one now; else why not, in words for the user. Asked again, it keeps its turn before later askers and
    /// before the backlog's next start.
    /// </summary>
    string? TryTake(string key);

    /// <summary>
    /// Why no agent may be started any more, or null: this server is ending, and would take it down at its start. Asked again
    /// just before a start, which can have waited since it took its slot.
    /// </summary>
    string? NothingStarts => null;

    /// <summary>The thread's agent runs as <paramref name="processId"/>: it counts, whatever the limit says.</summary>
    void Hold(string processId);

    /// <summary>The slot taken as <paramref name="key"/> is that of <paramref name="processId"/>, which runs now.</summary>
    void HandOver(string key, string processId);

    /// <summary>Gives back a slot, or a turn in the wait for one. Nothing when there is neither.</summary>
    void Free(string key);

    /// <summary>Frees the slots of running threads whose process <paramref name="lives"/> says is gone.</summary>
    void KeepLive(Func<string, bool> lives);

    /// <summary>
    /// The slot of a running thread whose agent rests, kept over a restart and a live upgrade as the backlog's are; null: it works, or
    /// nothing is known of its rest.
    /// </summary>
    BacklogSlot? RestOf(string processId);

    /// <summary>Keeps what a look at a thread saw. Null when it does not rest: it works, has ended, or can't be told.</summary>
    void KeepRest(string processId, BacklogSlot? slot);

    /// <summary>
    /// Whether the next server finds in the file what this one last saw of the thread. When it does not, an older look there says
    /// nothing any more: the thread may have worked since.
    /// </summary>
    bool KeepsRest(string processId);

    /// <summary>Completes once <see cref="RestOf"/> can answer: a server that takes over has yet to read what the one before it kept.</summary>
    Task ServingAsync(CancellationToken ct);

    /// <summary>Books room with the capacity provider for an agent the daemon starts itself. Throws when there is none.</summary>
    Task<IBacklogGrant?> BookAsync(CancellationToken ct);
}

internal sealed partial class BacklogService : IThreadSlots
{
    private sealed class ThreadWait(string key)
    {
        public string Key { get; } = key;
        public DateTime AskedAt { get; set; }
    }

    /// <summary>A waiter asks again every few seconds: one that stopped asking no longer holds the backlog back.</summary>
    internal static readonly TimeSpan ThreadWaitExpiry = TimeSpan.FromMinutes(1);

    // Both under _gate. The value: whether its process runs already (else it is still starting).
    private readonly Dictionary<string, bool> _threads = new(StringComparer.Ordinal);
    private readonly List<ThreadWait> _threadWaits = [];

    /// <summary>A slot may be free: whoever waits for one asks again. Called outside <c>_gate</c>.</summary>
    public Action? RoomChanged { get; set; }

    /// <summary>Has every thread that needs its slot counted (<see cref="Hold"/>). Called outside <c>_gate</c>, before the slots are read.</summary>
    public Action? RecountThreads { get; set; }

    /// <summary>The threads among <see cref="RunningCount"/>.</summary>
    public int ThreadCount
    {
        get { lock (_gate) return _threads.Count; }
    }

    /// <summary>Every agent that holds a slot. Under <c>_gate</c>.</summary>
    private int SlotsHeld(IReadOnlyList<BacklogItem> items) => items.Count(HoldsSlot) + _threads.Count;

    /// <summary>Threads that asked before the backlog's next start. Under <c>_gate</c>.</summary>
    private int ThreadsWaiting(DateTime now)
    {
        _threadWaits.RemoveAll(w => now - w.AskedAt > ThreadWaitExpiry);
        return _threadWaits.Count;
    }

    public string? NothingStarts => ServerEnds() ? ServerEndsText : null;

    public string? TryTake(string key)
    {
        lock (_gate)
        {
            if (_threads.ContainsKey(key)) return null;
            if (NothingStarts is { } ends) return ends;
            var now = Now;
            ThreadsWaiting(now);
            var turn = _threadWaits.FindIndex(w => w.Key == key);
            if (turn < 0)
            {
                turn = _threadWaits.Count;
                _threadWaits.Add(new ThreadWait(key));
            }
            _threadWaits[turn].AskedAt = now;
            var heldBack = new Admission(this, _store.List(), ahead: turn).HeldBack(ThreadRequest, ThreadRequest.Agent, isNext: true);
            // It keeps its turn while it waits for a place. What the provider holds back, it holds back in the backlog just the same.
            if (heldBack is not { Wait: BacklogWaits.RunningCap }) _threadWaits.RemoveAt(turn);
            if (heldBack is { } why) return why.Text;
            _threads[key] = false;
            _threadsSince[key] = now;
        }
        Nudge();
        return null;
    }

    public void Hold(string processId)
    {
        lock (_gate)
        {
            _threadWaits.RemoveAll(w => w.Key == processId);
            if (_threads.TryGetValue(processId, out var runs) && runs) return;
            _threads[processId] = true;
        }
        Nudge();
    }

    public void HandOver(string key, string processId)
    {
        lock (_gate)
        {
            _threads.Remove(key);
            _threads[processId] = true;
            if (_threadsSince.Remove(key, out var since)) _threadsSince[processId] = since;
        }
    }

    public void Free(string key)
    {
        lock (_gate)
        {
            var waited = _threadWaits.RemoveAll(w => w.Key == key) > 0;
            _threadsSince.Remove(key);
            if (!_threads.Remove(key) && !waited) return;
        }
        // Whoever waits asks first: the backlog's next start would else take the slot every time.
        RoomChanged?.Invoke();
        Nudge();
    }

    public void KeepLive(Func<string, bool> lives)
    {
        string[] running;
        lock (_gate) running = _threads.Where(t => t.Value).Select(t => t.Key).ToArray();
        foreach (var id in running)
            if (!lives(id)) Free(id);
    }

    /// <summary>
    /// What was seen of threads before the file could be read (<see cref="Hold"/>): what this server read at its start is old. It is
    /// newer than what the file says of them, and goes into it then. Under <c>_gate</c>.
    /// </summary>
    private readonly Dictionary<string, BacklogSlot?> _restsMeanwhile = new(StringComparer.Ordinal);

    public BacklogSlot? RestOf(string processId)
    {
        lock (_gate) return _queueIsOld ? _restsMeanwhile.GetValueOrDefault(processId) : _store.ThreadSlotOf(processId);
    }

    public void KeepRest(string processId, BacklogSlot? slot)
    {
        lock (_gate)
        {
            if (_queueIsOld) _restsMeanwhile[processId] = slot;
            else _store.SetThreadSlot(processId, slot);
        }
    }

    public bool KeepsRest(string processId) => !_unread && _store.KeepsThreadSlot(processId);

    /// <summary>The file was read. Under <c>_gate</c>.</summary>
    private void SaveRestsMeanwhile()
    {
        foreach (var (id, slot) in _restsMeanwhile) _store.SetThreadSlot(id, slot);
        _restsMeanwhile.Clear();
    }

    public async Task<IBacklogGrant?> BookAsync(CancellationToken ct)
    {
        if (Capacity is not { } capacity) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(AcquireTimeout);
        return await capacity.AcquireAsync(ThreadRequest, cts.Token).ConfigureAwait(false);
    }

    /// <summary>What a thread asks the provider for: one more session of the chat's own agent.</summary>
    private static readonly BacklogItem ThreadRequest = new()
    {
        Id = "chat-thread", Project = "", ProjectName = "", Agent = "claude", Prompt = "", Title = "Chat thread",
    };
}
