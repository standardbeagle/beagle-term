using System.Collections.Concurrent;

namespace BeagleTerm.Telemetry;

/// <summary>One error signature and how many times it was seen.</summary>
public sealed record ErrorCount(ErrorSignature Signature, int Count);

/// <summary>A tally's contents at one moment: plain data, safe to serialize (the daemon sends one to the GUI).</summary>
public sealed record TallySnapshot(
    IReadOnlyDictionary<string, int> Features,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Perf,
    IReadOnlyList<ErrorCount> Errors)
{
    public static TallySnapshot Empty { get; } = new(
        new Dictionary<string, int>(), new Dictionary<string, IReadOnlyDictionary<string, int>>(), []);

    public bool IsEmpty => Features.Count == 0 && Perf.Count == 0 && Errors.Count == 0;
}

/// <summary>
/// Counters for one period, in memory. Every input is checked against a closed vocabulary on the
/// way in, so the tally can only ever hold what the schema allows: a feature name not on the list,
/// a metric not on the list, is dropped, not stored. Bounded: the vocabulary bounds the features
/// and perf ranges, and at most <see cref="MaxErrorSignatures"/> distinct error signatures are kept
/// (later new ones are counted into nothing — the first ones of a day are the informative ones).
///
/// <para>Thread-safe: recording takes one short lock, so a caller on any thread pays a dictionary update, never I/O.</para>
/// </summary>
public sealed class TelemetryTally
{
    public const int MaxErrorSignatures = 32;

    private readonly HashSet<string> _features;
    private readonly HashSet<string> _metrics;
    private ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _perf = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, (ErrorSignature Sig, int Count)> _errors = new(StringComparer.Ordinal);
    private readonly object _swap = new();

    public TelemetryTally(TelemetrySchema? schema = null)
    {
        schema ??= TelemetrySchema.Current;
        _features = new HashSet<string>(schema.EnumValues("feature"), StringComparer.Ordinal);
        _metrics = new HashSet<string>(schema.EnumValues("perfMetric"), StringComparer.Ordinal);
    }

    /// <summary>Whether a feature name is on the schema's list.</summary>
    public bool IsKnownFeature(string? feature) => feature is not null && _features.Contains(feature);

    /// <summary>Counts one use of <paramref name="feature"/>; false (and nothing stored) when it is not on the list.</summary>
    public bool Count(string? feature, int times = 1)
    {
        if (!IsKnownFeature(feature) || times <= 0) return false;
        lock (_swap) _counts.AddOrUpdate(feature!, Math.Min(times, 1_000_000), (_, n) => Saturate(n, times));
        return true;
    }

    /// <summary>Records one timing of <paramref name="metric"/> as its range.</summary>
    public bool Time(string? metric, TimeSpan elapsed)
    {
        if (metric is null || !_metrics.Contains(metric)) return false;
        var bucket = Buckets.Duration(elapsed);
        lock (_swap)
            _perf.GetOrAdd(metric, _ => new ConcurrentDictionary<string, int>(StringComparer.Ordinal))
                .AddOrUpdate(bucket, 1, (_, n) => Saturate(n, 1));
        return true;
    }

    /// <summary>Counts one occurrence of an error signature.</summary>
    public void Error(ErrorSignature signature, int times = 1)
    {
        if (times <= 0) return;
        lock (_swap)
        {
            if (_errors.TryGetValue(signature.Key, out var seen))
                _errors[signature.Key] = (seen.Sig, Saturate(seen.Count, times));
            else if (_errors.Count < MaxErrorSignatures)
                _errors[signature.Key] = (signature, Math.Min(times, 1_000_000));
        }
    }

    /// <summary>Adds another tally's snapshot (a daemon's) into this one, through the same checks.</summary>
    public void Merge(TallySnapshot other)
    {
        foreach (var (k, n) in other.Features) Count(k, n);
        foreach (var (metric, buckets) in other.Perf)
        {
            if (!_metrics.Contains(metric)) continue;
            foreach (var (bucket, n) in buckets)
            {
                if (n <= 0 || !IsDurationBucket(bucket)) continue;
                lock (_swap)
                    _perf.GetOrAdd(metric, _ => new ConcurrentDictionary<string, int>(StringComparer.Ordinal))
                        .AddOrUpdate(bucket, Math.Min(n, 1_000_000), (_, c) => Saturate(c, n));
            }
        }
        foreach (var e in other.Errors) Error(e.Signature, e.Count);
    }

    private static bool IsDurationBucket(string b) =>
        b is "<250ms" or "250ms-1s" or "1-2s" or "2-5s" or "5-10s" or "10-30s" or "30s+";

    public TallySnapshot Snapshot()
    {
        lock (_swap) return SnapshotOf(_counts, _perf, _errors);
    }

    /// <summary>Returns the contents and starts again from nothing, atomically.</summary>
    public TallySnapshot Drain()
    {
        lock (_swap)
        {
            var snapshot = SnapshotOf(_counts, _perf, _errors);
            _counts = new(StringComparer.Ordinal);
            _perf = new(StringComparer.Ordinal);
            _errors = new(StringComparer.Ordinal);
            return snapshot;
        }
    }

    private static TallySnapshot SnapshotOf(
        ConcurrentDictionary<string, int> counts,
        ConcurrentDictionary<string, ConcurrentDictionary<string, int>> perf,
        ConcurrentDictionary<string, (ErrorSignature Sig, int Count)> errors) =>
        new(
            new SortedDictionary<string, int>(counts, StringComparer.Ordinal),
            perf.ToDictionary(p => p.Key, p => (IReadOnlyDictionary<string, int>)new SortedDictionary<string, int>(p.Value, StringComparer.Ordinal), StringComparer.Ordinal),
            errors.Values.OrderByDescending(e => e.Count).ThenBy(e => e.Sig.Key, StringComparer.Ordinal)
                .Select(e => new ErrorCount(e.Sig, e.Count)).ToList());

    private static int Saturate(int a, int b) => (int)Math.Min((long)a + b, 1_000_000);
}
