using System.Collections.Concurrent;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// At most one background diagnostics run per connection key at a time, and none again until a
/// cooldown has passed since the last one ended.
///
/// <para>
/// One failing SSH host logged ~346 "Running background diagnostics" lines in ~30s. The trigger
/// fed itself: a failed initial bootstrap raises <c>BootstrapFailed</c>, which runs the doctor —
/// and the doctor's own bridge check used to call <c>GetOrCreateBridgeAsync</c> on the same host,
/// whose bootstrap failed the same way and raised <c>BootstrapFailed</c> again. That probe is now
/// read-only (<c>ConnectionDoctor.CheckBridgeAsync</c> asks for the bridge already open and never
/// opens one), but every routed request to the host (a restore's rebind, a panel's refresh) is
/// still its own failed bootstrap. A run in flight therefore absorbs every trigger for its key, and
/// the cooldown keeps a host that keeps failing from being re-diagnosed more than once a minute. A
/// user-initiated <c>workspace:doctor</c> is not gated: asking is the user's decision.
/// </para>
/// </summary>
internal sealed class BackgroundDoctorGate
{
    internal static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _cooldown;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    private sealed class Entry
    {
        public bool Running;
        public DateTime EndedAt;
    }

    public BackgroundDoctorGate(TimeSpan? cooldown = null, Func<DateTime>? now = null)
    {
        _cooldown = cooldown ?? DefaultCooldown;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>True when the caller may start a run for <paramref name="key"/>; it must then call <see cref="End"/>.</summary>
    public bool TryBegin(string key)
    {
        lock (_gate)
        {
            var entry = _entries.GetOrAdd(key, _ => new Entry { EndedAt = DateTime.MinValue });
            if (entry.Running) return false;
            if (entry.EndedAt != DateTime.MinValue && _now() - entry.EndedAt < _cooldown) return false;
            entry.Running = true;
            return true;
        }
    }

    public void End(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            entry.Running = false;
            entry.EndedAt = _now();
        }
    }
}
