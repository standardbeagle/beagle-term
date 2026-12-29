using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities.ProjectView;
using Xunit;

namespace BeagleTerm.Tests.Backlog;

/// <summary>Whether what an agent has running uses this host (docs/design/backlog/DESIGN.md §5.2).</summary>
public sealed class HostUseTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 13, 0, 0, DateTimeKind.Utc);
    private TimeSpan? _cpu = TimeSpan.FromMinutes(3);
    private readonly HostUse _use;
    private DateTime _now = T0;

    public HostUseTests() => _use = new HostUse { CpuOverride = _ => _cpu };

    /// <summary>Half a minute passes in which its processes use this share of a core.</summary>
    private DateTime? Look(double share, double seconds = 30)
    {
        _now = _now.AddSeconds(seconds);
        _cpu += TimeSpan.FromSeconds(seconds * share);
        return _use.QuietSince("p", [1], _now);
    }

    [Fact]
    public void Quiet_counts_from_the_first_look_and_ends_with_work()
    {
        Assert.Null(_use.QuietSince("p", [1], _now)); // one look says nothing
        Assert.Equal(T0, Look(0.004));
        Assert.Equal(T0, Look(0.09));
        Assert.Equal(T0, Look(0, seconds: 5)); // too soon for another look
        Assert.Null(Look(0.5));
        var again = _now;
        Assert.Equal(again, Look(0.004));
    }

    [Fact]
    public void An_asker_that_read_the_clock_before_the_last_look_does_not_end_the_quiet()
    {
        Assert.Null(_use.QuietSince("p", [1], _now));
        Assert.Equal(T0, Look(0.004));
        Assert.Equal(T0, _use.QuietSince("p", [1], _now.AddSeconds(-1)));
        Assert.Equal(T0, Look(0.004));
    }

    [Fact]
    public void What_cannot_be_told_is_not_quiet()
    {
        _use.QuietSince("p", [1], _now);
        Assert.NotNull(Look(0));
        Assert.NotNull(Look(0.004, seconds: 600)); // nobody looked while another item started
        Assert.Null(Look(0.05, seconds: 600)); // half a minute of work in a long gap
        Assert.NotNull(Look(0));
        _cpu -= TimeSpan.FromSeconds(0.4); // a polling job's last child has ended
        Assert.NotNull(Look(0));
        _cpu -= TimeSpan.FromSeconds(1); // compilers of a build came and went (Windows: only living processes count)
        Assert.Null(Look(0));
        Assert.NotNull(Look(0));
        _cpu -= TimeSpan.FromMinutes(1); // a process left the tree with what it had used
        Assert.Null(Look(0));
        Assert.NotNull(Look(0));
        _cpu = null; // no process table
        Assert.Null(Look(0));
        _cpu = TimeSpan.Zero;
        Assert.Null(Look(0));
        Assert.NotNull(Look(0));
        _use.Forget("p");
        Assert.Null(Look(0));
    }

    [Fact]
    public void The_next_daemon_goes_on_from_the_last_look()
    {
        _use.QuietSince("p", [1], _now);
        Look(0.004);
        var next = new HostUse { CpuOverride = _ => _cpu };
        next.TakeOver("p", _use.Hand("p"));
        _now = _now.AddSeconds(5);
        Assert.Equal(T0, next.QuietSince("p", [1], _now));
        _now = _now.AddSeconds(30);
        _cpu += TimeSpan.FromSeconds(20); // it worked while they changed over
        Assert.Null(next.QuietSince("p", [1], _now));
        Assert.Null(next.Hand("q"));
    }

    /// <summary>A crash leaves the last note: its look must not be so old that hours of next to nothing read as work.</summary>
    [Fact]
    public void A_look_is_a_reason_for_a_crash_note_only_once_the_noted_one_is_old()
    {
        BeagleTerm.SessionServer.LiveUpgrade.HandedRest Noted(double minutes, double cpu, bool quiet = true) =>
            new BeagleTerm.SessionServer.LiveUpgrade.HandedRest(new(TimeSpan.FromSeconds(cpu), T0.AddMinutes(minutes), quiet ? T0 : null), null).ForNoteFacts();
        var age = BeagleTerm.SessionServer.LiveUpgrade.HandedRest.NoteAge.TotalMinutes;
        var start = (age - T0.TimeOfDay.TotalMinutes % age) % age; // where a new one begins
        Assert.Equal(Noted(start, 1), Noted(start + age - 1, 2));
        Assert.NotEqual(Noted(start, 1), Noted(start + age, 2));
        Assert.NotEqual(Noted(start, 1), Noted(start, 1, quiet: false));
    }

    [Fact]
    public void The_cpu_of_several_trees_counts_each_process_once_with_its_ended_children()
    {
        var host = new ProcessTreeProbe.HostSnapshot
        {
            Stats = new Dictionary<int, ProcessTreeProbe.Stat>
                { [10] = new(1, 100, 0, Reaped: 200), [11] = new(10, 50, 0), [20] = new(1, 25, 0), [30] = new(1, 999, 0) },
            Listening = new Dictionary<ulong, int>(),
            SocketInodes = static _ => [],
        };
        Assert.Equal(TimeSpan.FromSeconds(3.75), ProcessTreeProbe.CpuOf([10, 11, 20], host));
        Assert.Null(ProcessTreeProbe.CpuOf([10, 99], host)); // gone
        Assert.Null(ProcessTreeProbe.CpuOf([10], null));
    }
}
