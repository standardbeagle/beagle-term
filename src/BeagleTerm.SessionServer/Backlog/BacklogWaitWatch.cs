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
    private readonly ConcurrentDictionary<string, Wait> _waited = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, CommandUse>> _uses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<int>> _letGo = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<KnownWait> _known = BacklogWaitRule.Everywhere;

    /// <summary>Adds waits a component of this server knows. Called as the server starts.</summary>
    internal void Add(params IEnumerable<KnownWait> waits) => _known = [.. _known, .. waits];

    /// <summary>What a command had used at a look, and whether it was more than asking takes.</summary>
    internal sealed record CommandUse(long Used, DateTime At, bool Works, IReadOnlyList<AwaitedUse> Awaited);

    /// <summary>A run a command waited for, and what it had used.</summary>
    internal readonly record struct AwaitedUse(int Pid, long Used);

    /// <summary>What the agent was last seen to wait for, and in which commands.</summary>
    internal sealed record Wait(string? What, IReadOnlyList<int> Commands, DateTime At);

    /// <summary>All that is known of one agent, for the daemon that takes its terminal over.</summary>
    internal sealed record Seen(HostUse.Look? Beside, IReadOnlyList<int>? LetGo, IReadOnlyDictionary<int, CommandUse>? Uses, Wait? Waited);

    /// <summary>What was seen of this agent so far; null when it was not looked at.</summary>
    internal Seen? Hand(string id)
    {
        Dictionary<int, CommandUse>? uses;
        lock (_gate) uses = _uses.GetValueOrDefault(id);
        var seen = new Seen(_beside.Hand(id), _letGo.GetValueOrDefault(id), uses, _waited.GetValueOrDefault(id));
        return seen is { Beside: null, LetGo: null, Uses: null, Waited: null } ? null : seen;
    }

    /// <summary>The other side of <see cref="Hand"/>: the first look here goes on from the last one there.</summary>
    internal void TakeOver(string id, Seen? seen)
    {
        if (seen is null) return;
        _beside.TakeOver(id, seen.Beside);
        if (seen.LetGo is { } letGo) _letGo[id] = letGo;
        if (seen.Uses is { } uses) lock (_gate) _uses[id] = new Dictionary<int, CommandUse>(uses);
        if (seen.Waited is { } waited) _waited[id] = waited;
    }

    /// <summary>Test seam: the terminal a process was started in, from its environment; null: none, or it cannot be read.</summary>
    internal Func<int, string?> TerminalOf { get; init; } = ReadTerminal;

    private static string? ReadTerminal(int pid)
    {
        try
        {
            return Leftovers.LinuxLeftoverHost.ReadEnv($"/proc/{pid}/environ", [SessionManagerInstance.ProcessIdEnvVar])
                .GetValueOrDefault(SessionManagerInstance.ProcessIdEnvVar);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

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
        var commands = read.SelectMany(r => r.Commands).ToList();
        var works = WorksBetweenWaits(id, commands, now);
        if (!mayWait)
        {
            _waited.TryRemove(id, out _);
            return null;
        }
        if (works || !idle) return null;
        var unknown = commands.Where(c => !c.Waits).Select(c => c.Pid).ToList();
        // Each terminal it started has to wait too: one that only sits there is the older rule's to judge.
        var restless = read.Skip(1).Any(r => r.Commands.Count == 0);
        if (unknown.Count == 0 && !restless && (read.Select(r => r.What).FirstOrDefault(w => w is not null) ?? timer) is { } what)
        {
            _waited[id] = new Wait(what, [.. commands.Select(c => c.Pid)], now);
            return what;
        }
        return unknown.Count > 0 && _waited.TryGetValue(id, out var was) && now - was.At <= PollGrace && unknown.All(was.Commands.Contains) ? was.What : null;
    }

    internal void Forget(string id)
    {
        _beside.Forget(id);
        _waited.TryRemove(id, out _);
        lock (_gate) _uses.Remove(id);
        _letGo.TryRemove(id, out _);
    }

    /// <summary>
    /// Whether one of the commands used more of this host than asking does; once it did, until a look later it no longer does. Measured while
    /// the agent works too, and for each command by itself, as others come and go beside a loop.
    /// </summary>
    private bool WorksBetweenWaits(string id, IReadOnlyList<BacklogWaitRule.Command> commands, DateTime now)
    {
        lock (_gate)
        {
            var before = _uses.GetValueOrDefault(id);
            var uses = new Dictionary<int, CommandUse>();
            foreach (var c in commands)
                uses[c.Pid] = before is not null && before.TryGetValue(c.Pid, out var was) ? Next(was, c) : new CommandUse(c.Used, now, false, c.Awaited);
            _uses[id] = uses;
            return uses.Values.Any(u => u.Works);
        }

        CommandUse Next(CommandUse was, BacklogWaitRule.Command c)
        {
            // Two askers read the clock before they come here: the later one may have looked first.
            if (now <= was.At) return was;
            // A run that ended leaves its CPU to the shell that waited for it, and that is not the shell's work.
            var ended = was.Awaited.Any(a => Time(a.Used) > PollUse && c.Awaited.All(b => b.Pid != a.Pid));
            if (ended || c.Used < was.Used) return new CommandUse(c.Used, now, was.Works, c.Awaited);
            var gap = now - was.At;
            var works = Time(c.Used - was.Used) > PollUse + (gap < HostUse.LongestGap ? gap : HostUse.LongestGap) * HostUse.QuietShare;
            return works || gap >= HostUse.LookEvery ? new CommandUse(c.Used, now, works, c.Awaited) : was with { Awaited = c.Awaited };
        }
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
        p.ParentPid == 1 || byPid.TryGetValue(p.ParentPid, out var over) && Leftovers.LeftoverRules.Adopters.Contains(BacklogWaitRule.Program([over.Name]));

    private static bool IsSame(ProcInfo a, ProcInfo b) => a.Name == b.Name && a.CpuTicks <= b.CpuTicks && a.Args.SequenceEqual(b.Args);

    private static TimeSpan Time(long ticks) => TimeSpan.FromSeconds(ticks / ProcessTreeProbe.ClockTicks);
}
