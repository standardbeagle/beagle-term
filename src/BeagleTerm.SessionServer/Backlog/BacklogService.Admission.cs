using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Whether one more agent may start now, and why not (docs/design/backlog/DESIGN.md §4): asked for an item, a chat's thread and a plan
/// alike. The count and the accounts are in BacklogService.Limit.cs; what the machine has is <see cref="Capacity"/>'s word, and what its
/// processor can take that of <see cref="BacklogCpuRoom"/>.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>The answer for everything that asks in one look at the backlog. Made and used under <c>_gate</c>.</summary>
    /// <param name="items">All there are, as this look sees them.</param>
    /// <param name="ahead">How many others have their turn first.</param>
    private sealed class Admission(BacklogService backlog, IReadOnlyList<BacklogItem> items, int ahead)
    {
        private readonly int _running = backlog.SlotsHeld(items);
        private readonly Dictionary<string, string?> _noPlace = new(StringComparer.Ordinal);

        /// <summary>As many run, or go first, as may.</summary>
        public bool IsAtLimit => _running + ahead >= backlog.MaxRunning;

        /// <summary>Why <paramref name="asks"/> may not start as <paramref name="agent"/>; null: it may.</summary>
        /// <param name="isNext">It is the one that starts now, so the machine is asked for its room too. Full, that holds back whoever is behind it.</param>
        public (string Wait, string Text)? HeldBack(BacklogItem asks, string? agent, bool isNext) =>
            agent is null ? (BacklogWaits.NoAgent, NoAgentText)
            : backlog.NoAccountFor(agent) is { } none ? (BacklogWaits.RunningCap, none)
            : backlog.CpuWaitOf(asks) is { } cpu ? (BacklogWaits.Capacity, cpu)
            : !asks.MayPassLimit && NoPlaceFor(agent) is { } full ? (BacklogWaits.RunningCap, full)
            : isNext ? backlog.NoRoomFor(asks) : null;

        /// <summary>It is the same for every item of an agent, and its text takes a walk through them all.</summary>
        private string? NoPlaceFor(string agent)
        {
            if (!_noPlace.TryGetValue(agent, out var full)) _noPlace[agent] = full = backlog.NoPlaceFor(agent, _running + ahead, _running, items);
            return full;
        }
    }

    /// <summary>Why the machine has no room for <paramref name="item"/>; null: it has, or nobody can tell.</summary>
    /// <param name="measured">Not known is no.</param>
    private (string Wait, string Text)? NoRoomFor(BacklogItem item, bool measured = false)
    {
        var room = RoomFor(item);
        return room.State == BacklogRoom.Full || measured && room.State != BacklogRoom.Free ? (BacklogWaits.Capacity, room.Text ?? "Waiting for capacity") : null;
    }

    private BacklogRoom RoomFor(BacklogItem item)
    {
        try { return Capacity?.Check(item) ?? BacklogRoom.Unlimited; }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: capacity check failed ({ex.GetType().Name}); deciding by the running cap alone");
            return BacklogRoom.Unlimited;
        }
    }

    /// <summary>
    /// Room for planning that nobody waits for: the machine is not full. A second plan at the same time only where its
    /// capacity is measured and free, so that what runs is not slowed by a guess.
    /// </summary>
    private bool RoomToPlan(BacklogItem item) => NoRoom is null && NoRoomFor(item, measured: _planning.Count > 0) is null;

    /// <summary>
    /// Why the machine has no room for the next item, as its capacity provider last said; null when it did not say so. Unlike
    /// <see cref="CapacityNow"/>, never the running cap, which the plan counts by itself.
    /// </summary>
    public string? NoRoom => _blocked is { Wait: BacklogWaits.Capacity } b ? b.Text ?? "the machine is full" : null;

    /// <summary>How many more agents this host could take, as it last looked: what a host with work to give away asks.</summary>
    public int FreePlaces => NoRoom is null ? Math.Max(0, MaxRunning - RunningCount) : 0;

    // ---- the processor (DESIGN.md §4.1) ---------------------------------------------------------------------------

    /// <summary>What this host's processor says; cheap, and asked at every look. Null: it decides nothing.</summary>
    public Func<HostCpuReading>? ReadCpu { get; init; }

    /// <summary>The CPU a running terminal's programs have used since they started; null when that can't be told.</summary>
    public Func<string, TimeSpan?> CpuUsedBy { get; init; } = _ => null;

    internal BacklogCpuLimits? CpuLimits { get; set; } = BacklogCpuLimits.Default;
    internal BacklogAgentUse AgentUse { get; init; } = new(null);

    /// <summary>How long an agent ran before what it used says what agents usually use: most have built and tested something by then.</summary>
    internal static readonly TimeSpan LearnedAfter = TimeSpan.FromMinutes(15);
    /// <summary>One seen later than this has mostly waited for the user.</summary>
    private static readonly TimeSpan LearnedUntil = TimeSpan.FromMinutes(30);

    private volatile HostCpuReading? _cpu;
    /// <summary>Written under <c>_gate</c>.</summary>
    private volatile BacklogCpuRoom _cpuRoom = BacklogCpuRoom.Unknown;
    internal BacklogCpuRoom CpuRoom => _cpuRoom;
    /// <summary>What the last tick left. Only the tick uses it: the planner weighs too.</summary>
    private BacklogCpuRoom _cpuRoomTold = BacklogCpuRoom.Unknown;
    /// <summary>When the threads that took a slot did so. Under <c>_gate</c>.</summary>
    private readonly Dictionary<string, DateTime> _threadsSince = new(StringComparer.Ordinal);
    /// <summary>The terminals whose use was learned. Only the tick uses it.</summary>
    private readonly HashSet<string> _learnedFrom = new(StringComparer.Ordinal);

    /// <summary>Why it waits for the processor. A chat's thread does not: the user sits before it. It counts as a young agent, though.</summary>
    private string? CpuWaitOf(BacklogItem asks) => ReferenceEquals(asks, ThreadRequest) ? null : _cpuRoom.For(asks);

    /// <summary>Reads the processor and weighs what it says. Outside <c>_gate</c>.</summary>
    private void LookAtCpu()
    {
        if (ReadCpu is not { } read) return;
        try { _cpu = read(); }
        catch (Exception ex)
        {
            // Not known holds nothing back.
            _cpu = null;
            ServerLog.Log($"backlog: this host's processor could not be read ({ex.GetType().Name})");
        }
        lock (_gate) WeighCpu();
    }

    /// <summary>Again after every start, which the next one finds counted. Under <c>_gate</c>.</summary>
    private void WeighCpu()
    {
        if (ReadCpu is null) return;
        var (was, young) = (_cpuRoom, YoungAgents());
        _cpuRoom = BacklogCpuRoom.Of(was, _cpu, CpuLimits, young, AgentUse.Cores);
        if (was.Any == _cpuRoom.Any) return;
        ServerLog.Log($"backlog: {(_cpuRoom.Any is null ? "the processor has room again" : "nothing starts by itself")} "
            + $"(pressure {_cpu?.Pressure:0.#} %, {_cpu?.FreeCores:0.#} cores free, {young} agents just started at {AgentUse.Cores:0.##} cores each)");
    }

    /// <summary>Plans wait for the processor too: the planner looks as soon as it has room again, for any or for those of low priority.</summary>
    private void WakePlanner()
    {
        var (was, now) = (_cpuRoomTold, _cpuRoom);
        _cpuRoomTold = now;
        if (was.Any is not null && now.Any is null || was.Low is not null && now.Low is null) LookSoon();
    }

    /// <summary>Why nobody plans an item that waits for its plan; null: the processor is not the reason.</summary>
    internal string? CpuWaitOfPlan(BacklogItem i, ReadyVerdict? known = null) => PlansFirst && PlanWriter is not null && PlanSettings.OnItsOwn && i is { State: BacklogStates.Entered, HeldAt: null, IsPlanDue: false }
        && _cpuRoom.For(i) is { } cpu && (known ?? NotReadyBecause(i))?.Why is NotReady.NoPlan or NotReady.PlannedAgain or NotReady.CodeChanged ? cpu : null;

    /// <summary>Agents that started so lately that the processor does not show yet what they will use. Under <c>_gate</c>.</summary>
    private int YoungAgents()
    {
        var since = Now - BacklogCpuRoom.YoungFor;
        return _store.List().Count(i => i.IsActive && ((i.Reopened ? i.ReopenedAt : null) ?? i.StartedAt ?? Now) > since)
            + _threadsSince.Values.Count(at => at > since)
            + _planning.Count(id => _store.Get(id)?.PlanLooks is [.., var at] && at > since);
    }

    /// <summary>Takes note of what each agent has used once it ran for a while. Only the tick calls it.</summary>
    private async Task LearnUseAsync()
    {
        if (ReadCpu is null) return;
        var running = _store.List().Where(i => i is { State: BacklogStates.Running, ProcessId: not null, StartedAt: not null, Reopened: false }).ToList();
        _learnedFrom.IntersectWith(running.Select(i => i.ProcessId!));
        foreach (var i in running)
        {
            var ran = Now - i.StartedAt!.Value;
            if (ran < LearnedAfter || ran > LearnedUntil || !_learnedFrom.Add(i.ProcessId!)) continue;
            if (CpuUsedBy(i.ProcessId!) is { } used) await AgentUse.LearnAsync(used / ran).ConfigureAwait(false);
        }
    }
}
