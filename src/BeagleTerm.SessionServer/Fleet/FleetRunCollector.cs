using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// Reads each machine's finished tman runs into the <see cref="FleetRunHistory"/> — on the aggregating daemon,
/// over the same path its polls take (local, ssh, wsl.exe). tman keeps a record about a day, so the history
/// must read them well inside that: every <see cref="Every"/> per machine, off the back of a poll that answered
/// (a machine that does not answer is not asked twice). One read per machine at a time. A read is
/// <c>tman ls --all --json</c>; the history counts each run once whatever is read again
/// (<see cref="FleetRunHistory.Ingest"/>), so a missed or repeated read loses or doubles nothing.
/// </summary>
internal sealed class FleetRunCollector : IDisposable
{
    internal static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    /// <summary>How long a listing may say nothing, and how long it may take in all (tens of megabytes over a slow line).</summary>
    internal static readonly TimeSpan Silence = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan AtMost = TimeSpan.FromMinutes(8);
    /// <summary>A machine whose runs were last read longer ago than this is missing work from the figures, and is said to be.</summary>
    internal static readonly TimeSpan BehindAfter = Every * 3;

    private sealed class MachineState
    {
        public int InFlight;
        public DateTimeOffset AttemptedAt = DateTimeOffset.MinValue;
        public DateTimeOffset? CollectedAt;
        public string? Error;
        public int Counted;
    }

    private readonly TimeProvider _time;
    private readonly FleetRunHistoryFile? _file;
    private readonly ConcurrentDictionary<string, MachineState> _machines = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _saveGate = new();

    public FleetRunHistory History { get; } = new();

    /// <summary>Test seam: how a tman command runs, its output handed to the reader as it arrives.</summary>
    internal Func<ITmanTransport, IReadOnlyList<string>, Func<Stream, CancellationToken, Task>, CancellationToken, Task<TmanResult>> Run { get; set; } =
        (t, args, read, ct) => TmanExec.StreamAsync(t, args, read, Silence, AtMost, ct);

    /// <summary>The machines whose runs belong in the figures; null counts only the ones read so far.</summary>
    internal Func<IReadOnlyList<string>>? Expected { get; set; }

    /// <summary>What the fleet's machines do now; null leaves the figures to the finished runs alone.</summary>
    internal Func<IReadOnlyList<FleetHostNow>>? HostsNow { get; set; }

    private readonly Lazy<bool> _loaded;

    /// <param name="file">Where the history is kept; null keeps it in memory only. Read on first use, not at the daemon's start.</param>
    public FleetRunCollector(FleetRunHistoryFile? file, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _file = file;
        _loaded = new Lazy<bool>(() =>
        {
            if (_file is not null) History.Load(_file.Load(), _time.GetUtcNow());
            return true;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Reads the saved history once, before anything is counted into it or read from it.</summary>
    internal void EnsureLoaded() => _ = _loaded.Value;

    /// <summary>A poll of <paramref name="spec"/> answered: reads its records when they are due.</summary>
    public void OnPolled(FleetMachineSpec spec, ITmanTransport transport, MachinePoll poll)
    {
        if (poll.State != "ok" || _cts.IsCancellationRequested) return;
        var state = _machines.GetOrAdd(spec.Name, _ => new MachineState());
        var now = _time.GetUtcNow();
        if (now - state.AttemptedAt < Every) return;
        if (Interlocked.CompareExchange(ref state.InFlight, 1, 0) != 0) return;
        state.AttemptedAt = now;
        var capacity = poll.Queue?.HostCores;
        _ = Task.Run(async () =>
        {
            try { await CollectAsync(spec.Name, spec.Host, transport, capacity, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception ex) { ServerLog.Log($"fleet: reading {spec.Name}'s tman runs failed: {ex.GetType().Name}"); }
            finally { Interlocked.Exchange(ref state.InFlight, 0); }
        });
    }

    /// <summary>One read of a machine's records: counted into the history, which is saved when it changed. Returns runs counted.</summary>
    internal async Task<int> CollectAsync(string machine, string host, ITmanTransport transport, double? capacityCores, CancellationToken ct)
    {
        EnsureLoaded();
        var state = _machines.GetOrAdd(machine, _ => new MachineState());
        state.AttemptedAt = _time.GetUtcNow();
        TmanRunListing? listing = null;
        var r = await Run(transport, ["ls", "--all", "--json"], async (stdout, c) => listing = await TmanListingReader.ReadAsync(stdout, c).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        string? error = null;
        if (r.TimedOut) error = "did not answer in time";
        else if (r.StartFailed) error = "could not be reached";
        else if (r.ExitCode != 0) error = FleetMachinePoller.ErrorText(r.Stderr) ?? $"exit {r.ExitCode}";
        else if (listing is null) error = "tman answered something that is not a run listing";
        if (error is not null)
        {
            if (state.Error != error) ServerLog.Log($"fleet: could not read {machine}'s tman runs: {error}");
            state.Error = error;
            return 0;
        }
        if (state.Error is not null) ServerLog.Log($"fleet: reading {machine}'s tman runs again");
        state.Error = null;
        var now = _time.GetUtcNow();
        var result = History.Ingest(machine, host, capacityCores, listing!.Finished, now, listing.WrappersNamedByLiveRuns);
        state.CollectedAt = now;
        // Read, but not all of it counted: said beside the figures, as a failed read is.
        if (result.Future > 0) state.Error = $"its clock is ahead: {result.Future} runs that end in the future are not counted";
        state.Counted = state.Counted + result.Added;
        if (result.Skipped > 0) ServerLog.Log($"fleet: {machine}: {result.Skipped} runs not counted (over {FleetRunHistory.MaxRunsPerHour} in one hour)");
        if (result.Changed) Save();
        return result.Added;
    }

    /// <summary>Writes the history (it is written whole; a failure is logged and the previous file kept).</summary>
    internal bool Save()
    {
        if (_file is null) return false;
        lock (_saveGate) return _file.Save(History.Rows());
    }

    /// <summary>
    /// When each machine was last read, for <c>fleet.stats</c>: every machine expected, one that never answered included.
    /// <c>behind</c> says that its latest work may be missing from the figures (<see cref="BehindAfter"/>): a machine that does not
    /// answer its polls is never asked for its runs, so nothing else would say so.
    /// </summary>
    public List<FleetRunCollectionWire> Collection()
    {
        var now = _time.GetUtcNow();
        return (Expected?.Invoke() ?? _machines.Keys.ToList())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(name =>
            {
                var s = _machines.GetValueOrDefault(name);
                var attempted = s is null || s.AttemptedAt == DateTimeOffset.MinValue ? (long?)null : s.AttemptedAt.ToUnixTimeMilliseconds();
                var collected = s?.CollectedAt;   // read once: a collection may finish between two looks
                bool? behind = collected is not { } at || now - at > BehindAfter ? true : null;
                return new FleetRunCollectionWire(name, collected?.ToUnixTimeMilliseconds(), attempted, s?.Error, s?.Counted ?? 0, behind);
            })
            .ToList();
    }

    /// <summary>The efficiency view over the last <paramref name="days"/> days, in the user's days.</summary>
    public FleetRunStatsWire Stats(int days, TimeZoneInfo? zone = null)
    {
        EnsureLoaded();
        return FleetRunStats.Build(History.Rows(), days, _time.GetUtcNow(), zone ?? ViewerFormatsBook.Here.ZoneOrUtc(), Collection(), HostsNow?.Invoke());
    }

    public void Dispose() => _cts.Cancel();
}
