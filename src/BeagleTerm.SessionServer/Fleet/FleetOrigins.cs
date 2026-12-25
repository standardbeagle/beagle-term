using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// "Started by" for every run and hold in the snapshot (docs/features/provenance.md). A hold BeagleTerm supervises
/// already names its owner; a tman run is traced once, in the background, through core's <c>provenance.of</c>
/// (<see cref="ProvenanceRpcHandler.OfAsync"/>), and the answer is kept for as long as the run is listed. A run that
/// could not be traced is tried again after <see cref="RetryAfter"/>, at most <see cref="MaxTries"/> times — a
/// terminal that was not reachable a minute ago may be now. At most <see cref="MaxConcurrent"/> traces run at once.
/// </summary>
internal sealed class FleetOrigins
{
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);
    internal const int MaxTries = 3;
    internal const int MaxConcurrent = 3;
    internal static readonly TimeSpan TraceTimeout = TimeSpan.FromSeconds(60);
    internal const int MaxEntries = 2048;

    private sealed class Entry
    {
        public FleetOriginWire? Origin;
        public DateTimeOffset At;
        public int Tries;
        public bool Pending => Running is { IsCompleted: false };
        public Task? Running;
        public DateTimeOffset SeenAt;
    }

    private readonly Func<string, string, CancellationToken, Task<ProvenanceAnswer?>> _trace;
    private readonly Action _changed;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _slots = new(MaxConcurrent, MaxConcurrent);

    /// <param name="trace">Traces a run: (machine, tman id) → the answer, or null.</param>
    /// <param name="changed">Called when an answer arrives (the snapshot should be rebuilt).</param>
    public FleetOrigins(Func<string, string, CancellationToken, Task<ProvenanceAnswer?>> trace, Action changed, TimeProvider? time = null)
    {
        _trace = trace;
        _changed = changed;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Test seam: every trace started so far has finished.</summary>
    internal Task Idle => Task.Run(async () =>
    {
        while (_cache.Values.Any(e => e.Pending)) await Task.Delay(10).ConfigureAwait(false);
    });

    public FleetSnapshotWire Annotate(FleetSnapshotWire snap)
    {
        var now = _time.GetUtcNow();
        var changed = false;
        var list = snap.Allocations.Select(a =>
        {
            if (a.Origin is not null) return a;
            if (a.Source != "tman")
            {
                // A hold BeagleTerm supervises: its holder is known.
                return a.Owner is { ProcessId: { } op } o
                    ? a with { Origin = new FleetOriginWire(ProvenanceAnswer.Label, o.Host, op, Name: o.Name) }
                    : a;
            }
            if (a.State == "exited") return a;
            var key = a.Machine + "/" + a.Id;
            var e = _cache.GetOrAdd(key, _ => new Entry { At = DateTimeOffset.MinValue });
            e.SeenAt = now;
            if (!e.Pending && e.Origin is not { Method: not ProvenanceAnswer.Unknown } && e.Tries < MaxTries
                && (e.Tries == 0 || now - e.At >= RetryAfter))
            {
                e.Tries++;
                _ = Start(key, a.Machine, a.Id, e);
            }
            changed = true;
            return e.Origin is { } origin ? a with { Origin = origin } : a;
        }).ToList();
        Prune(now);
        return changed ? snap with { Allocations = list } : snap;
    }

    /// <summary>Traces a run now, or joins the trace under way, and answers what is known of it then.</summary>
    internal async Task<FleetOriginWire?> TraceNowAsync(string machine, string runId)
    {
        var key = machine + "/" + runId;
        var e = _cache.GetOrAdd(key, _ => new Entry { At = DateTimeOffset.MinValue, SeenAt = _time.GetUtcNow() });
        await Start(key, machine, runId, e).ConfigureAwait(false);
        return e.Origin;
    }

    private Task Start(string key, string machine, string runId, Entry e)
    {
        lock (e) return e.Pending ? e.Running! : e.Running = Task.Run(() => TraceAsync(key, machine, runId, e));
    }

    private async Task TraceAsync(string key, string machine, string runId, Entry e)
    {
        FleetOriginWire? origin = null;
        try
        {
            await _slots.WaitAsync().ConfigureAwait(false);
            try
            {
                using var cts = new CancellationTokenSource(TraceTimeout);
                var a = await _trace(machine, runId, cts.Token).ConfigureAwait(false);
                if (a is not null) origin = Of(a);
            }
            finally { _slots.Release(); }
        }
        catch (Exception ex) { ServerLog.Log($"fleet.origin: trace of {key} failed: {ex.GetType().Name}"); }
        // A later trace that finds nothing (the process has gone meanwhile) does not take back what an earlier one found.
        if (origin is not { Method: not ProvenanceAnswer.Unknown } && e.Origin is not null) origin = e.Origin;
        e.Origin = origin ?? new FleetOriginWire(ProvenanceAnswer.Unknown);
        e.At = _time.GetUtcNow();
        _changed();
    }

    internal static FleetOriginWire Of(ProvenanceAnswer a) => a.Terminal is { } t
        ? new FleetOriginWire(a.Method, t.Host, t.ProcessId, t.PaneAddress, t.Agent, t.ProjectName ?? t.ProjectKey, t.Name, t.HostKey,
            t.DesktopName, t.HostId, t.StartedBy, t.AgentOver)
        : new FleetOriginWire(a.Method, a.OriginHost, a.ProcessId);

    /// <summary>Forgets runs no longer listed (an hour unseen), and bounds the cache.</summary>
    private void Prune(DateTimeOffset now)
    {
        foreach (var (k, e) in _cache)
            if (!e.Pending && now - e.SeenAt > TimeSpan.FromHours(1)) _cache.TryRemove(k, out _);
        if (_cache.Count > MaxEntries)
            foreach (var (k, _) in _cache.Where(kv => !kv.Value.Pending).OrderBy(kv => kv.Value.SeenAt).Take(_cache.Count - MaxEntries).ToList())
                _cache.TryRemove(k, out _);
    }
}
