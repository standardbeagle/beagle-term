namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// How much of a terminal's waiting for the user was on the branch it stands on now. The ledger only knows the terminal's
/// total, so what was added between two looks counts only when both found the same agent on the same branch: the rest is
/// left out, which says too little and never too much. A terminal is looked at when its agent takes a prompt, when a turn
/// ends and when an answer about projects places it. In memory, as the ledger is.
/// </summary>
internal sealed class WorkWaits
{
    private readonly record struct Place(string Project, string Branch, string? Agent);
    /// <summary>What the last look found. <c>At</c> is null where it stood nowhere that counts, <c>Elsewhere</c> says that it waited where nobody knows, or on another branch.</summary>
    private readonly record struct Stay(Place? At, long Start, long Total, long Here, bool Elsewhere);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Stay> _stays = new(StringComparer.Ordinal);

    /// <summary>The terminal stands here now, and has waited this long in all.</summary>
    /// <param name="project">Null outside a project, or where that is not known.</param>
    /// <param name="branch">Null on none.</param>
    /// <param name="waited">The ledger's total, and the number of the watch it belongs to: a new watch begins at zero. Null where the
    /// ledger has not seen it yet, as just after a resting thread woke.</param>
    /// <returns>How long it waited here, at least; null when it waited and none of it is known to have been here.</returns>
    public long? Look(string processId, string? project, string? branch, string? agent, (long Start, long Ms)? waited)
    {
        lock (_gate)
        {
            var known = _stays.TryGetValue(processId, out var last);
            Place? at = project is null || string.IsNullOrEmpty(branch) ? null : new Place(project, branch, agent);
            if (waited is not { } now)
            {
                if (known && at is not null && last.At == at) return HereOf(last);
                if (known) _stays[processId] = last with { At = null };
                return null;
            }
            // In one watch a total only grows, so a lower one, or one of an earlier watch, was read before the last look and comes after it: it says nothing new.
            if (known && (now.Start < last.Start || (now.Start == last.Start && now.Ms < last.Total)))
            {
                if (at is null) _stays[processId] = last with { At = null };
                return at is not null && last.At == at ? HereOf(last) : null;
            }
            var stay = known && at is not null && last.At == at
                ? last with { Start = now.Start, Total = now.Ms, Here = last.Here + now.Ms - (now.Start == last.Start ? last.Total : 0) }
                : new Stay(at, now.Start, now.Ms, 0, now.Ms > 0 || (known && (last.Elsewhere || last.Total > 0)));
            _stays[processId] = stay;
            return at is null ? null : HereOf(stay);
        }
    }

    private static long? HereOf(Stay stay) => stay.Here == 0 && stay.Elsewhere ? null : stay.Here;

    /// <summary>Forgets every terminal that is gone.</summary>
    /// <param name="resting">Threads that do not run now and come back under the id they had. Of one that was never looked at, only
    /// that much is known: it may have waited anywhere.</param>
    public void Retain(IReadOnlySet<string> live, IReadOnlyCollection<string> resting)
    {
        lock (_gate)
        {
            foreach (var id in _stays.Keys.Where(k => !live.Contains(k) && !resting.Contains(k)).ToList()) _stays.Remove(id);
            foreach (var id in resting) _stays.TryAdd(id, new Stay(null, 0, 0, 0, Elsewhere: true));
        }
    }
}
