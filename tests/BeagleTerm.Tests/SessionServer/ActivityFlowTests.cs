using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// The rule for "this working terminal's activity is flowing" (<see cref="ActivityFlow"/>): what a window turns its working
/// ring for. It turns while output or tool calls arrive and holds still <see cref="ActivityFlow.Tail"/> after the last.
/// </summary>
public class ActivityFlowTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
    private static readonly ActivityClassifier.Verdict Working = new(ActivityClassifier.Working);

    private static ActivityQuiet.Facts Facts(DateTime? output, DateTime? hook = null, bool suspended = false) =>
        new(output, hook, null, suspended, ReportsHooks: hook is not null);

    [Fact]
    public void OutputJustNow_Flows() =>
        Assert.True(ActivityFlow.IsFlowing(Working, Facts(T0 - TimeSpan.FromMilliseconds(300)), T0));

    [Fact]
    public void OutputJustInsideTheTail_StillFlows() =>
        Assert.True(ActivityFlow.IsFlowing(Working, Facts(T0 - ActivityFlow.Tail + TimeSpan.FromMilliseconds(1)), T0));

    [Fact]
    public void TheTailAfterTheLastOutput_HoldsStill()
    {
        Assert.Equal(TimeSpan.FromSeconds(4), ActivityFlow.Tail);
        Assert.False(ActivityFlow.IsFlowing(Working, Facts(T0 - ActivityFlow.Tail), T0));
        Assert.False(ActivityFlow.IsFlowing(Working, Facts(T0 - TimeSpan.FromMinutes(3)), T0));
    }

    [Fact]
    public void AToolCallHook_IsActivity_ThoughNothingIsPrinted() =>
        Assert.True(ActivityFlow.IsFlowing(Working, Facts(T0 - TimeSpan.FromMinutes(2), hook: T0 - TimeSpan.FromSeconds(1)), T0));

    [Fact]
    public void TheReportThatMadeItWorking_StartsTheFlow() =>
        Assert.True(ActivityFlow.IsFlowing(Working with { ReportedAt = T0 - TimeSpan.FromSeconds(2) }, Facts(null), T0));

    [Theory]
    [InlineData(ActivityClassifier.Idle)]
    [InlineData(ActivityClassifier.NeedsInput)]
    [InlineData(ActivityClassifier.Unknown)]
    public void OnlyAWorkingTerminal_Flows(string state) =>
        Assert.False(ActivityFlow.IsFlowing(new ActivityClassifier.Verdict(state), Facts(T0), T0));

    [Fact]
    public void ATurnRestingOnBackgroundWork_DoesNotFlow() =>
        Assert.False(ActivityFlow.IsFlowing(Working with { InBackground = true }, Facts(T0), T0));

    [Fact]
    public void ASuspendedTerminal_DoesNotFlow() =>
        Assert.False(ActivityFlow.IsFlowing(Working, Facts(T0, suspended: true), T0));

    [Fact]
    public void NoVerdictOrNoSignOfLife_DoesNotFlow()
    {
        Assert.False(ActivityFlow.IsFlowing(null, Facts(T0), T0));
        Assert.False(ActivityFlow.IsFlowing(Working, Facts(null), T0));
    }
}
