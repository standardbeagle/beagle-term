using BeagleTerm.SessionServer.Capabilities.ProjectView;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Since when what an agent has running uses next to nothing of this host (DESIGN.md §5.2): a job that builds here is
/// told from one that waits for a run on another machine by what its processes use, never by what its command says. A look
/// is taken at most every <see cref="LookEvery"/>, and only while somebody asks. Whatever cannot be told is null: no
/// process table (<see cref="CanTell"/>), or a process that left the tree with the CPU it had used.
/// </summary>
internal sealed class HostUse
{
    internal static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(30);
    /// <summary>
    /// A longer gap between two looks (a start in between, a laptop that slept) allows no more CPU than this one: a burst in it shows.
    /// </summary>
    internal static readonly TimeSpan LongestGap = TimeSpan.FromMinutes(2);
    /// <summary>Of one core. Waiting agents were measured at 0.1 to 0.4 per cent, a build is at 100 and more.</summary>
    internal const double QuietShare = 0.10;
    /// <summary>
    /// How far the total may fall between two quiet looks. On Windows only living processes count: a polling job's last child
    /// takes the little it had used with it, a build's compilers take seconds.
    /// </summary>
    internal static readonly TimeSpan MostLost = TimeSpan.FromSeconds(0.5);

    private readonly Lock _gate = new();
    /// <summary>What was used by the last look, and since when it is quiet. The next daemon's first look is measured from it (<see cref="Hand"/>).</summary>
    internal sealed record Look(TimeSpan Cpu, DateTime At, DateTime? QuietSince);

    private readonly Dictionary<string, Look> _looks = new(StringComparer.Ordinal);
    private (ProcessTreeProbe.HostSnapshot? Host, DateTime At)? _snapshot;

    /// <summary>Test seam: the CPU the trees under these processes have used so far.</summary>
    internal Func<IReadOnlyList<int>, TimeSpan?>? CpuOverride { get; set; }

    /// <summary>Whether this host says at all what processes use.</summary>
    internal bool CanTell => CpuOverride is not null || ProcessTreeProbe.HasTable;

    /// <summary>
    /// Since when the trees under <paramref name="roots"/> are quiet, or null when they are not or it cannot be told.
    /// </summary>
    internal DateTime? QuietSince(string id, IReadOnlyList<int> roots, DateTime now) => QuietSince(id, () => Cpu(roots, now), now);

    /// <summary>The same for what <paramref name="usedSoFar"/> says was used so far; it is asked under the lock, and only when a look is due.</summary>
    internal DateTime? QuietSince(string id, Func<TimeSpan?> usedSoFar, DateTime now)
    {
        lock (_gate)
        {
            var last = _looks.GetValueOrDefault(id);
            // Two askers read the clock before they come here: the later one may have looked first.
            if (last is not null && now < last.At && last.At - now < LookEvery) return last.QuietSince;
            // From here on: the look this one is measured from.
            if (last is not null && now < last.At) last = null;
            if (last is not null && now - last.At < LookEvery) return last.QuietSince;
            if (usedSoFar() is not { } cpu)
            {
                _looks.Remove(id);
                return null;
            }
            DateTime? since = last is not null && IsQuiet(cpu - last.Cpu, now - last.At) ? last.QuietSince ?? last.At : null;
            _looks[id] = new Look(cpu, now, since);
            return since;
        }

        static bool IsQuiet(TimeSpan used, TimeSpan gap) => used >= -MostLost && used < (gap < LongestGap ? gap : LongestGap) * QuietShare;
    }

    /// <summary>The last look at this agent, for the daemon that takes its terminal over; null when there was none.</summary>
    internal Look? Hand(string id)
    {
        lock (_gate) return _looks.GetValueOrDefault(id);
    }

    /// <summary>The other side of <see cref="Hand"/>: the processes are the same ones, so what they had used still counts.</summary>
    internal void TakeOver(string id, Look? look)
    {
        if (look is null) return;
        lock (_gate) _looks[id] = look;
    }

    /// <summary>The agent works, or has nothing running: its next rest is measured from its own beginning.</summary>
    internal void Forget(string id)
    {
        lock (_gate) _looks.Remove(id);
    }

    private TimeSpan? Cpu(IReadOnlyList<int> roots, DateTime now)
    {
        if (CpuOverride is { } fake) return fake(roots);
        // Several agents are looked at in one round: they share one reading of the process table.
        if (_snapshot is not { } s || now < s.At || now - s.At > TimeSpan.FromSeconds(2))
            _snapshot = s = (ProcessTreeProbe.CpuSnapshot(), now);
        return ProcessTreeProbe.CpuOf(roots, s.Host);
    }
}
