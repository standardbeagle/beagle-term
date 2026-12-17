using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// The rule for "this working terminal has gone quiet" (<see cref="ActivityQuiet"/>): silence is the last thing asked, and
/// every better signal outranks it. One case per signal.
/// </summary>
public class ActivityQuietTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
    private static readonly ActivityClassifier.Verdict Working = new(ActivityClassifier.Working);

    private static ActivityQuiet.Facts Silent(TimeSpan forHow, (string, DateTime)? running = null, bool suspended = false, DateTime? hook = null) =>
        new(T0 - forHow, hook, running, suspended, ReportsHooks: true);

    [Fact]
    public void AWorkingTerminal_SilentPastTheThreshold_IsQuiet_AndSaysWhatWasChecked()
    {
        var q = ActivityQuiet.Decide(Working, Silent(TimeSpan.FromMinutes(12)), ActivityQuiet.ChildCpu.Idle, T0);
        Assert.NotNull(q);
        Assert.Equal(T0.AddMinutes(-12), q!.Since);
        Assert.Equal("no tool or subagent is running, and no process under it is using CPU", q.Why);
    }

    [Fact]
    public void SilenceUnderTheThreshold_IsNotQuiet() =>
        Assert.Null(ActivityQuiet.Decide(Working, Silent(ActivityQuiet.After - TimeSpan.FromSeconds(1)), ActivityQuiet.ChildCpu.Idle, T0));

    [Theory]
    [InlineData(ActivityClassifier.Idle)]
    [InlineData(ActivityClassifier.NeedsInput)]
    [InlineData(ActivityClassifier.Unknown)]
    public void OnlyAWorkingTerminal_CanBeQuiet(string state) =>
        Assert.Null(ActivityQuiet.Decide(new ActivityClassifier.Verdict(state), Silent(TimeSpan.FromHours(1)), ActivityQuiet.ChildCpu.Idle, T0));

    [Fact]
    public void WaitingOnItsOwnBackgroundWork_IsNeverQuiet() =>
        Assert.Null(ActivityQuiet.Decide(Working with { InBackground = true }, Silent(TimeSpan.FromHours(1)), ActivityQuiet.ChildCpu.Idle, T0));

    [Fact]
    public void ARunningToolOrSubagent_IsNeverQuiet() =>
        Assert.Null(ActivityQuiet.Decide(Working, Silent(TimeSpan.FromHours(1), running: ("Bash", T0.AddHours(-1))), ActivityQuiet.ChildCpu.Idle, T0));

    [Fact]
    public void Suspended_IsNeverQuiet() =>
        Assert.Null(ActivityQuiet.Decide(Working, Silent(TimeSpan.FromHours(1), suspended: true), ActivityQuiet.ChildCpu.Idle, T0));

    [Fact]
    public void AHookHeardRecently_IsASignOfLife() =>
        Assert.Null(ActivityQuiet.Decide(Working, Silent(TimeSpan.FromHours(1), hook: T0.AddSeconds(-5)), ActivityQuiet.ChildCpu.Idle, T0));

    [Fact]
    public void AProcessUnderItUsingCpu_OrNotYetLookedAt_IsNotQuiet()
    {
        Assert.Null(ActivityQuiet.Decide(Working, Silent(TimeSpan.FromHours(1)), ActivityQuiet.ChildCpu.Busy, T0));
        Assert.Null(ActivityQuiet.Decide(Working, Silent(TimeSpan.FromHours(1)), ActivityQuiet.ChildCpu.Pending, T0));
    }

    [Fact]
    public void WhereTheProcessTreeCannotBeRead_ItIsQuietOnSilenceAlone_AndClaimsNothingAboutIt()
    {
        var q = ActivityQuiet.Decide(Working, Silent(TimeSpan.FromMinutes(5)) with { ReportsHooks = false }, ActivityQuiet.ChildCpu.Unavailable, T0);
        Assert.Equal("", q!.Why);
    }

    /// <summary>Stable while it holds: the same record tick after tick, so it is published once (never per tick).</summary>
    [Fact]
    public void TheQuietOfAStillTerminal_IsTheSameRecordEveryTick()
    {
        var f = Silent(TimeSpan.FromMinutes(1));
        var a = ActivityQuiet.Decide(Working, f, ActivityQuiet.ChildCpu.Idle, T0);
        var b = ActivityQuiet.Decide(Working, f, ActivityQuiet.ChildCpu.Idle, T0.AddMinutes(30));
        Assert.Equal(a, b);
    }

    [Fact]
    public void TheProcessTree_CountsToolsAndBuilds_NotTheAgentNorTheShell()
    {
        AgentProcessDetector.ProcInfo P(int pid, int ppid, string name, long cpu, params string[] args) => new(pid, ppid, name, args, cpu);
        var table = new[] { P(1, 0, "bash", 999), P(2, 1, "claude", 500), P(3, 2, "npm", 7), P(4, 3, "node", 11, "jest") };
        Assert.Equal(18, AgentProcessDetector.DescendantCpu(1, table));
        Assert.Null(AgentProcessDetector.DescendantCpu(1, [new(1, 0, "bash", []), new(2, 1, "make", [])]));
    }
}
