using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Capabilities.ProjectView;

namespace BeagleTerm.SessionServer.Backlog;

using static AgentProcessDetector;
using ProcInfo = AgentProcessDetector.ProcInfo;

/// <summary>
/// Which agents only wait now (<see cref="BacklogWaitRule"/>), looked at again and again: what one look at the process tree does not say.
/// <list type="bullet">
/// <item>What runs beside their commands must be idle: their own helpers, and jobs they let go of (<c>nohup … &amp;</c>), which left the
/// tree and are known by their terminal's variable. That takes two looks, so they are looked at while the agent works too, and the first look
/// at a wait can answer.</item>
/// <item>A wait that polls (<c>until gh …; do sleep 30; done</c>) runs something else for a moment, which does not end it. A loop that
/// works between its waits is told by the CPU it uses.</item>
/// </list>
/// </summary>
internal sealed class BacklogWaitWatch
{
    /// <summary>How long a command that was seen waiting may do something else: more than the time between two looks of any count.</summary>
    internal static readonly TimeSpan PollGrace = TimeSpan.FromSeconds(20);
    /// <summary>What a command may use beside <see cref="HostUse.QuietShare"/>: starting it, and one question.</summary>
    internal static readonly TimeSpan PollUse = TimeSpan.FromSeconds(1);

    private readonly HostUse _beside = new();
    private readonly ConcurrentDictionary<string, (string? What, IReadOnlyList<int> Commands, DateTime At)> _waited = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (IReadOnlyList<int> Commands, long Used, DateTime At, bool Works)> _uses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<int>> _letGo = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<KnownWait> _known = BacklogWaitRule.Everywhere;

    /// <summary>Adds waits a component of this server knows. Called as the server starts.</summary>
    internal void Add(params IEnumerable<KnownWait> waits) => _known = [.. _known, .. waits];

    /// <summary>Test seam: the terminal a process was started in, from its environment; null: none, or it cannot be read.</summary>
    internal Func<int, string?> TerminalOf { get; init; } = pid => ClaudeTerminalToChat.EnvironmentOf(pid).GetValueOrDefault(SessionManagerInstance.ProcessIdEnvVar);

    /// <summary>What the agent only waits for, or null: it works, or that is not known.</summary>
    /// <param name="terminals">Its terminal, then each terminal it started, with the process in it.</param>
    /// <param name="mayWait">Whether what the agent says of itself allows it. What runs beside its commands is looked at either way.</param>
    /// <param name="timer">What it waits for when no command of its runs: a wake-up it scheduled.</param>
    internal string? WaitsFor(IReadOnlyList<(string Id, int Pid)> terminals, IReadOnlyList<ProcInfo> table, bool mayWait, string? timer, DateTime now)
    {
        var id = terminals[0].Id;
        var read = new List<BacklogWaitRule.Reading>();
        foreach (var (_, pid) in terminals)
        {
            if (BacklogWaitRule.Read(pid, table, _known) is not { } one)
            {
                Forget(id);
                return null;
            }
            read.Add(one);
        }
        var letGo = LetGoBy(terminals, table);
        // A job just let go of was never looked at, so what was quiet before says nothing of it.
        if (letGo.Except(_letGo.GetValueOrDefault(id, [])).Any()) _beside.Forget(id);
        _letGo[id] = letGo;
        List<int> beside = [.. read.SelectMany(r => r.Helpers), .. letGo];
        var idle = _beside.QuietSince(id, () => BacklogWaitRule.CpuOf(beside, table) is { } t ? Time(t) : null, now) is not null || beside.Count == 0;
        if (!mayWait)
        {
            _waited.TryRemove(id, out _);
            _uses.TryRemove(id, out _);
            return null;
        }
        var unknown = read.SelectMany(r => r.Unknown).ToList();
        List<int> commands = [.. read.SelectMany(r => r.Waiting).Concat(unknown).Order()];
        if (WorksBetweenWaits(id, commands, read.Sum(r => r.Used), now) || !idle) return null;
        // Each terminal it started has to wait too: one that only sits there is the older rule's to judge.
        var restless = read.Skip(1).Any(r => r.Waiting.Count + r.Unknown.Count == 0);
        if (unknown.Count == 0 && !restless && (read.Select(r => r.What).FirstOrDefault(w => w is not null) ?? timer) is { } what)
        {
            _waited[id] = (what, commands, now);
            return what;
        }
        return unknown.Count > 0 && _waited.TryGetValue(id, out var was) && now - was.At <= PollGrace && unknown.All(was.Commands.Contains) ? was.What : null;
    }

    internal void Forget(string id)
    {
        _beside.Forget(id);
        _waited.TryRemove(id, out _);
        _uses.TryRemove(id, out _);
        _letGo.TryRemove(id, out _);
    }

    /// <summary>Whether the same commands used more of this host than asking does; once they did, until a look later they no longer do.</summary>
    private bool WorksBetweenWaits(string id, IReadOnlyList<int> commands, long used, DateTime now)
    {
        if (!_uses.TryGetValue(id, out var was) || !was.Commands.SequenceEqual(commands) || used < was.Used || now < was.At)
        {
            _uses[id] = (commands, used, now, false);
            return false;
        }
        var gap = now - was.At;
        var works = Time(used - was.Used) > PollUse + (gap < HostUse.LongestGap ? gap : HostUse.LongestGap) * HostUse.QuietShare;
        if (!works && gap < HostUse.LookEvery) return was.Works;
        _uses[id] = (commands, used, now, works);
        return works;
    }

    private readonly Lock _gate = new();
    /// <summary>The processes no program waits for any more, and the terminal each was started in, for the last table asked about.</summary>
    private (IReadOnlyList<ProcInfo> Of, Dictionary<int, (ProcInfo Process, string? Terminal)> Terminals)? _orphans;

    private List<int> LetGoBy(IReadOnlyList<(string Id, int Pid)> terminals, IReadOnlyList<ProcInfo> table)
    {
        Dictionary<int, (ProcInfo Process, string? Terminal)> orphans;
        lock (_gate)
        {
            if (_orphans is not { } last || !ReferenceEquals(last.Of, table))
            {
                var before = _orphans?.Terminals;
                var (byPid, _) = Tree(table);
                orphans = [];
                foreach (var p in table)
                    if (IsOrphan(p, byPid))
                        // An environment is fixed when a program starts, so it is read once.
                        orphans[p.Pid] = (p, before?.TryGetValue(p.Pid, out var was) == true && IsSame(was.Process, p) ? was.Terminal : TerminalOf(p.Pid));
                _orphans = (table, orphans);
            }
            else orphans = last.Terminals;
        }
        return [.. orphans.Values.Where(o => terminals.Any(t => t.Id == o.Terminal) && !terminals.Any(t => t.Pid == o.Process.Pid || t.Pid == o.Process.ParentPid))
            .Select(o => o.Process.Pid).Order()];
    }

    /// <summary>What the system took over when its parent ended.</summary>
    private static bool IsOrphan(ProcInfo p, IReadOnlyDictionary<int, ProcInfo> byPid) =>
        p.ParentPid == 1 || byPid.TryGetValue(p.ParentPid, out var over) && BacklogWaitRule.Program([over.Name]) is "systemd" or "init";

    private static bool IsSame(ProcInfo a, ProcInfo b) => a.Name == b.Name && a.CpuTicks <= b.CpuTicks && a.Args.SequenceEqual(b.Args);

    private static TimeSpan Time(long ticks) => TimeSpan.FromSeconds(ticks / ProcessTreeProbe.ClockTicks);
}
