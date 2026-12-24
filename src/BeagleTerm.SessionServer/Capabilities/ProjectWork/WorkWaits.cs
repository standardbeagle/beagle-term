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
    private readonly record struct Stay(Place At, long Total, long Here);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Stay> _stays = new(StringComparer.Ordinal);

    /// <summary>The terminal stands here now, and has waited <paramref name="total"/> ms in all.</summary>
    /// <param name="project">Null outside a project, or where that is not known.</param>
    /// <param name="branch">Null on none.</param>
    /// <returns>How long it waited here, at least; null when it waited and none of it is known to have been here.</returns>
    public long? Look(string processId, string? project, string? branch, string? agent, long? total)
    {
        lock (_gate)
        {
            if (project is null || string.IsNullOrEmpty(branch) || total is not { } all)
            {
                _stays.Remove(processId);
                return null;
            }
            var at = new Place(project, branch, agent);
            var known = _stays.TryGetValue(processId, out var last);
            // A total only grows, so a lower one was read before the last look and comes after it: it says nothing new.
            if (known && all < last.Total) return last.At == at ? HereOf(last) : null;
            var stay = new Stay(at, all, known && last.At == at ? last.Here + (all - last.Total) : 0);
            _stays[processId] = stay;
            return HereOf(stay);
        }
    }

    private static long? HereOf(Stay stay) => stay.Here == 0 && stay.Total > 0 ? null : stay.Here;

    /// <summary>Forgets every terminal that is gone.</summary>
    public void Retain(IReadOnlySet<string> live)
    {
        lock (_gate)
            foreach (var id in _stays.Keys.Where(k => !live.Contains(k)).ToList()) _stays.Remove(id);
    }
}
