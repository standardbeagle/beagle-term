using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>The pressure (<see cref="HostCpuReading.Pressure"/>) at which starts stop, and under which they go on. Null: the processor decides nothing.</summary>
internal sealed record BacklogCpuLimits(double StopAt, double GoOnUnder)
{
    public static readonly BacklogCpuLimits Default = new(40, 25);
}

/// <summary>
/// Whether this host's processor has room for one more agent that nobody waits for (docs/design/backlog/DESIGN.md §4.1; statewalk model
/// <c>backlog-admission</c>). One look's reading and what started lately go in, why not comes out: no clock, no store.
/// </summary>
/// <param name="IsShort">Starts stopped at the upper level, and the pressure is not under the lower one yet.</param>
/// <param name="Any">Why nothing starts by itself; null: the processor is no reason.</param>
/// <param name="Low">The same for an item of low priority, which takes only what nobody else needs.</param>
internal sealed record BacklogCpuRoom(bool IsShort, string? Any, string? Low)
{
    /// <summary>
    /// How long an agent counts at what agents usually use, whatever it uses so far. As long as the pressure looks back: from then on what it
    /// uses is in there.
    /// </summary>
    internal static readonly TimeSpan YoungFor = TimeSpan.FromMinutes(5);

    internal const string ShortText = "waits: this machine is short of CPU";
    internal const string IdleText = "waits: low priority starts when this machine has CPU to spare";

    /// <summary>Before the first look. Between the two levels nobody knows then whether starts had stopped, so they wait for the lower one.</summary>
    public static readonly BacklogCpuRoom Unknown = new(true, null, null);

    /// <summary>The processor is not asked.</summary>
    public static readonly BacklogCpuRoom Open = new(false, null, null);

    /// <summary>Why <paramref name="item"/> waits for the processor; null: it does not. What the user started never does.</summary>
    public string? For(BacklogItem item) => item.MayPassLimit ? null : item.Priority == BacklogPriority.Low ? Low : Any;

    /// <param name="young">Agents younger than <see cref="YoungFor"/>: they will use more than the reading shows.</param>
    /// <param name="usual">The cores an agent usually uses (<see cref="BacklogAgentUse"/>).</param>
    public static BacklogCpuRoom Of(BacklogCpuRoom was, HostCpuReading? cpu, BacklogCpuLimits? limits, int young, double usual)
    {
        if (limits is null) return Open;
        // Not known holds nothing back, and does not end a stop either.
        if (cpu is null) return Open with { IsShort = was.IsShort };
        var goOnUnder = Math.Min(limits.GoOnUnder, limits.StopAt);
        var stopped = cpu.Pressure is { } pressure && pressure >= (was.IsShort ? goOnUnder : limits.StopAt);
        var left = cpu.FreeCores - young * usual;
        // Without young ones the pressure says it all: a full processor that nothing waits for takes one more.
        var any = stopped || young > 0 && left < usual ? ShortText : null;
        // Room for it and a quarter of the machine, but never more than half of that: a small one would never have it.
        var clear = Math.Min(usual + cpu.Cores / 4.0, cpu.Cores / 2.0);
        return new(cpu.Pressure is null ? was.IsShort : stopped, any, any ?? (cpu.Pressure >= goOnUnder || left < clear ? IdleText : null));
    }
}
