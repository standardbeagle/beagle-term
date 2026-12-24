using BeagleTerm.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.Start;

/// <summary>What reading one source gave. <see cref="Reason"/> says why there is nothing, where there is something to say.</summary>
internal sealed record StartReading(IReadOnlyList<StartEntry> Entries, string? Reason = null);

/// <summary>One place to look in. <see cref="Read"/> may block for as long as the disk does; it never starts a program.</summary>
internal interface IStartSource
{
    string Id { get; }
    StartReading Read();
}

/// <summary>
/// One source's reads, shared by every run: a read that hangs (a dead network folder on PATH) is waited for by whoever
/// asks next, never started a second time beside itself. So a source holds one thread at most.
/// </summary>
internal sealed class SharedStartRead(IStartSource source, Func<Func<StartReading>, Task<StartReading>>? run = null)
{
    private readonly object _gate = new();
    private readonly Func<Func<StartReading>, Task<StartReading>> _run = run ?? OnItsOwnThread;
    private Task<StartReading>? _reading;

    public string Id => source.Id;

    public Task<StartReading> Read()
    {
        lock (_gate)
        {
            if (_reading is { IsCompleted: false } still) return still;
            return _reading = _run(source.Read);
        }
    }

    /// <summary>Not a pool thread: a hung disk read would keep one from the daemon's own work.</summary>
    private static Task<StartReading> OnItsOwnThread(Func<StartReading> read) =>
        Task.Factory.StartNew(read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

/// <summary>
/// One look at what is on this computer (docs/states/start-found.md): each source is pending until it is found, has
/// nothing, fails or passes its limit, and none waits for another. Until the list settles — every source has answered, or
/// <see cref="SettleAfter"/> has passed — entries stand in the sources' order; from then on they keep their places and a
/// later answer joins at the end. A source that failed or passed its limit is read again only when asked to.
/// </summary>
internal sealed class StartRun
{
    /// <summary>The list stops moving this long after the look began.</summary>
    internal static readonly TimeSpan SettleAfter = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long one source may take, counted from when it was last asked.</summary>
    internal static readonly TimeSpan SourceLimit = TimeSpan.FromSeconds(5);

    /// <summary>The most entries taken from one source; the source then says it was cut short.</summary>
    internal const int MaxEntriesPerSource = 50;

    private sealed class Source(SharedStartRead read)
    {
        public SharedStartRead Read { get; } = read;
        public string State = StartSourceStates.Pending;
        public string? Reason;
        public bool Truncated;
        public IReadOnlyList<StartEntry> Entries = [];
        /// <summary>Which asking an answer or a limit belongs to; one of an earlier asking changes nothing.</summary>
        public int Asked;
        public ITimer? Limit;
    }

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Action<string, Exception> _failed;
    private readonly Source[] _sources;
    private readonly ITimer _settle;
    private List<StartEntry>? _settledEntries;
    private long _revision = 1;
    private TaskCompletionSource _changed = NewSignal();

    public string Id { get; } = Guid.NewGuid().ToString("N");

    public StartRun(IEnumerable<SharedStartRead> sources, TimeProvider time, Action<string, Exception> failed)
    {
        _time = time;
        _failed = failed;
        _sources = [.. sources.Select(s => new Source(s))];
        _settle = time.CreateTimer(CallbackGuard.ForTimer("start list settle", m => ServerLog.Log(m), () => { lock (_gate) if (SettleLocked()) ChangedLocked(); }, time), null, SettleAfter, Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            foreach (var s in _sources) AskLocked(s);
            if (_sources.Length == 0) SettleLocked();
        }
    }

    /// <summary>Reads a source again that failed or did not answer in time. False: there is no such source, or no need.</summary>
    public bool Retry(string sourceId)
    {
        lock (_gate)
        {
            if (_sources.FirstOrDefault(s => s.Read.Id == sourceId) is not { State: StartSourceStates.Failed or StartSourceStates.TimedOut } source)
                return false;
            AskLocked(source);
            ChangedLocked();
            return true;
        }
    }

    /// <summary>The run once its revision is past <paramref name="after"/>, or as it stands when nothing more can change or the wait is over.</summary>
    public async Task<StartFoundResponse> WaitAsync(long? after, TimeSpan wait, CancellationToken ct)
    {
        Task changed;
        lock (_gate)
        {
            if (after is not { } seen || _revision > seen || CompleteLocked()) return SnapshotLocked();
            changed = _changed.Task;
        }
        try { await changed.WaitAsync(wait, _time, ct).ConfigureAwait(false); }
        catch (TimeoutException) { /* as it stands */ }
        lock (_gate) return SnapshotLocked();
    }

    private void AskLocked(Source source)
    {
        source.State = StartSourceStates.Pending;
        source.Reason = null;
        var asked = ++source.Asked;
        source.Limit?.Dispose();
        source.Limit = _time.CreateTimer(CallbackGuard.ForTimer("start source limit", m => ServerLog.Log(m),
            () => Answer(source, asked, StartSourceStates.TimedOut, null), _time), null, SourceLimit, Timeout.InfiniteTimeSpan);
        Task<StartReading> reading;
        try { reading = source.Read.Read(); }
        catch (Exception ex) { reading = Task.FromException<StartReading>(ex); }
        reading.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
            {
                Answer(source, asked, t.Result.Entries.Count > 0 ? StartSourceStates.Found : StartSourceStates.Nothing, t.Result);
                return;
            }
            _failed(source.Read.Id, t.Exception?.GetBaseException() ?? new OperationCanceledException());
            Answer(source, asked, StartSourceStates.Failed, null);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Answer(Source source, int asked, string state, StartReading? reading)
    {
        lock (_gate)
        {
            if (source.Asked != asked || source.State != StartSourceStates.Pending) return;
            source.Limit?.Dispose();
            source.Limit = null;
            source.State = state;
            source.Reason = reading?.Reason;
            source.Truncated = reading?.Entries.Count > MaxEntriesPerSource;
            source.Entries = reading is null ? [] : [.. reading.Entries.Take(MaxEntriesPerSource)];
            if (_settledEntries is { } settled) settled.AddRange(source.Entries);
            else if (CompleteLocked()) SettleLocked();
            ChangedLocked();
        }
    }

    private bool SettleLocked()
    {
        if (_settledEntries is not null) return false;
        _settledEntries = [.. _sources.SelectMany(s => s.Entries)];
        _settle?.Dispose();
        return true;
    }

    private bool CompleteLocked() => _sources.All(s => s.State != StartSourceStates.Pending);

    private void ChangedLocked()
    {
        _revision++;
        var signal = _changed;
        _changed = NewSignal();
        signal.TrySetResult();
    }

    private StartFoundResponse SnapshotLocked() => new(Id, _revision, _settledEntries is not null, CompleteLocked(),
        [.. _sources.Select(s => new StartSource(s.Read.Id, s.State, s.Reason, s.Truncated))],
        _settledEntries is { } settled ? [.. settled] : [.. _sources.SelectMany(s => s.Entries)]);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
