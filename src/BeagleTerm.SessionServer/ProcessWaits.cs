using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer;

/// <summary>
/// What each terminal waits on, as the parts that know it report it (<see cref="ActivityWhy.Wait"/>): a run queued on a
/// shared machine, a lease, a flag. Core reads it into the why-line (<see cref="ActivityWhy"/>) and names no reporter.
///
/// <para>
/// A WINDOW reports them (<c>process.reportWaits</c>): the facts often live in another daemon (the one that watches the
/// shared machines' queues is the one beside the window, while the agents run on a hub), and the window is what reaches
/// both and can join a run to the terminal that started it. It passes facts; the decision stays here. A report is a
/// lease: it lapses after its TTL, so a window that went away leaves no stale queue position behind, and a report
/// replaces that source's previous one for the terminal whole.
/// </para>
/// </summary>
internal sealed class ProcessWaits
{
    internal const int MaxWaitsPerTerminal = 16;
    internal const int MaxTerminalsPerReport = 256;
    internal const int MaxSourceChars = 32;
    internal const int MaxTextChars = 64;
    internal static readonly TimeSpan MaxTtl = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);

    // processId → source → (waits, expires)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, (IReadOnlyList<ActivityWhy.Wait> Waits, DateTime Expires)>> _reported = new(StringComparer.Ordinal);

    /// <summary>
    /// A window's report for one terminal, replacing what <paramref name="source"/> said of it before; an empty list
    /// takes it back. Bounded: at most <see cref="MaxWaitsPerTerminal"/> waits, every text field cut to one line.
    /// </summary>
    public void Report(string source, string processId, IReadOnlyList<ActivityWhy.Wait> waits, TimeSpan ttl, DateTime now)
    {
        if (waits.Count == 0)
        {
            if (_reported.TryGetValue(processId, out var had)) had.TryRemove(source, out _);
            return;
        }
        var kept = waits.Take(MaxWaitsPerTerminal).ToList();
        var bySource = _reported.GetOrAdd(processId, _ => new(StringComparer.Ordinal));
        bySource[source] = (kept, now + (ttl <= TimeSpan.Zero || ttl > MaxTtl ? DefaultTtl : ttl));
    }

    /// <summary>Everything the terminal waits on now: every unexpired report.</summary>
    public IReadOnlyList<ActivityWhy.Wait> Of(string processId, DateTime now)
    {
        List<ActivityWhy.Wait>? all = null;
        if (_reported.TryGetValue(processId, out var bySource))
            foreach (var (source, entry) in bySource)
            {
                if (entry.Expires <= now) { bySource.TryRemove(source, out _); continue; }
                (all ??= []).AddRange(entry.Waits);
            }
        return all is null ? [] : all.Take(MaxWaitsPerTerminal).ToList();
    }

    /// <summary>The terminal is gone: nothing reported of it is kept.</summary>
    public void Forget(string processId) => _reported.TryRemove(processId, out _);

    /// <summary>Drops the reports of terminals that are no longer live (called from the activity tick).</summary>
    public void Retain(IReadOnlySet<string> live)
    {
        foreach (var id in _reported.Keys)
            if (!live.Contains(id)) _reported.TryRemove(id, out _);
    }

    /// <summary>One wait as a report carries it; null when it is not a wait (no noun, an unknown state).</summary>
    internal static ActivityWhy.Wait? Parse(System.Text.Json.JsonElement el)
    {
        if (el.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        string? Str(string name) => el.TryGetProperty(name, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String
            ? ActivityWhy.Bound(p.GetString(), MaxTextChars) : null;
        var noun = Str("noun");
        var state = Str("state");
        if (noun is null || state is not (ActivityWhy.Queued or ActivityWhy.Running or ActivityWhy.Held)) return null;
        int? position = el.TryGetProperty("position", out var pos) && pos.ValueKind == System.Text.Json.JsonValueKind.Number
            && pos.TryGetInt32(out var n) && n is > 0 and < 100_000 ? n : null;
        DateTime? At(string name) => el.TryGetProperty(name, out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number
            && t.TryGetInt64(out var ms) && ms is > 0 and < 32503680000000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;
        return new ActivityWhy.Wait(noun, state, Str("where"), position, Str("reason"), Str("flag"), At("endsAt"), At("startsAt"), Str("basis"));
    }
}
